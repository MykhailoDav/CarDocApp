using CarDoc.Core.Obd;

namespace CarDoc.Core.Tests.Fakes;

/// <summary>
/// An <see cref="IObdTransport"/> that replays canned ELM327 text instead of talking to hardware.
/// </summary>
/// <remarks>
/// Script keys are matched case-insensitively and whitespace-insensitively, so "01 0C", "010c" and
/// "01\t0C" all hit the same entry. Responses come back WITHOUT the '>' prompt, exactly like the real
/// transport, so fixtures are written the way the bench recorded them: "41 05 6A".
/// The fake also watches for overlapping calls: the adapter is half-duplex, and
/// <see cref="ConcurrentAccessDetected"/> lets a test prove that production code serialises its
/// exchanges instead of merely hoping it does.
/// </remarks>
public sealed class ScriptedTransport : IObdTransport
{
	readonly Dictionary<string, Queue<string>> script = new(StringComparer.OrdinalIgnoreCase);
	readonly Dictionary<string, TimeSpan> delays = new(StringComparer.OrdinalIgnoreCase);
	readonly List<string> sentCommands = [];
	readonly Lock gate = new();
	int callCount;
	int inFlight;
	int throwOnCall = -1;
	Exception? throwOnCallException;

	public ScriptedTransport()
	{
	}

	/// <summary>One canned response per command, the common case.</summary>
	public ScriptedTransport(IDictionary<string, string> responses)
	{
		if (responses is null)
		{
			throw new ArgumentNullException(nameof(responses));
		}

		foreach (var pair in responses)
		{
			Script(pair.Key, pair.Value);
		}
	}

	/// <summary>Several responses per command, so a poller test can watch a value change.</summary>
	public ScriptedTransport(IDictionary<string, IEnumerable<string>> responses)
	{
		if (responses is null)
		{
			throw new ArgumentNullException(nameof(responses));
		}

		foreach (var pair in responses)
		{
			foreach (var response in pair.Value)
			{
				Script(pair.Key, response);
			}
		}
	}

	public bool IsConnected { get; private set; }

	public string? Description { get; set; } = "Scripted";

	/// <summary>Returned for a command with no script entry - what a real adapter says, too.</summary>
	public string DefaultResponse { get; set; } = "NO DATA";

	/// <summary>Delay used when a command has no specific one. The bench adapter needs about 56 ms.</summary>
	public TimeSpan DefaultDelay { get; set; } = TimeSpan.Zero;

	/// <summary>Set the moment SendAsync is entered while another SendAsync is still in flight.</summary>
	public bool ConcurrentAccessDetected { get; private set; }

	/// <summary>Every command handed to SendAsync, in order, exactly as the caller passed it.</summary>
	public IReadOnlyList<string> SentCommands
	{
		get
		{
			lock (gate)
			{
				return [.. sentCommands];
			}
		}
	}

	public int CallCount
	{
		get
		{
			lock (gate)
			{
				return callCount;
			}
		}
	}

	public event EventHandler<bool>? ConnectionStateChanged;

	/// <summary>
	/// Adds a response for a command. Call it twice for the same command to queue two different
	/// answers; the last one stays in place once the queue is down to it.
	/// </summary>
	public ScriptedTransport Script(string command, string response)
	{
		if (command is null)
		{
			throw new ArgumentNullException(nameof(command));
		}

		if (response is null)
		{
			throw new ArgumentNullException(nameof(response));
		}

		lock (gate)
		{
			var key = Normalize(command);
			if (!script.TryGetValue(key, out var queue))
			{
				queue = new Queue<string>();
				script[key] = queue;
			}

			queue.Enqueue(response);
		}

		return this;
	}

	/// <summary>Makes one command slow, e.g. to emulate the "SEARCHING..." pause of ATSP0.</summary>
	public ScriptedTransport WithDelay(string command, TimeSpan delay)
	{
		if (command is null)
		{
			throw new ArgumentNullException(nameof(command));
		}

		lock (gate)
		{
			delays[Normalize(command)] = delay;
		}

		return this;
	}

	/// <summary>Makes the Nth SendAsync call (1-based) throw, to exercise the reconnect paths.</summary>
	public ScriptedTransport ThrowOnCall(int callNumber, Exception? exception = null)
	{
		lock (gate)
		{
			throwOnCall = callNumber;
			throwOnCallException = exception;
		}

		return this;
	}

	public Task ConnectAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		SetConnected(true);
		return Task.CompletedTask;
	}

	public Task DisconnectAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		SetConnected(false);
		return Task.CompletedTask;
	}

	public async Task<string> SendAsync(string command, CancellationToken cancellationToken)
	{
		if (command is null)
		{
			throw new ArgumentNullException(nameof(command));
		}

		cancellationToken.ThrowIfCancellationRequested();

		// Half-duplex guard: two overlapping requests corrupt a real ELM327, so remember that it
		// happened instead of quietly serving both.
		if (Interlocked.Increment(ref inFlight) > 1)
		{
			ConcurrentAccessDetected = true;
		}

		try
		{
			var key = Normalize(command);
			TimeSpan delay;
			Exception? failure = null;

			lock (gate)
			{
				sentCommands.Add(command);
				callCount++;
				delay = delays.TryGetValue(key, out var configured) ? configured : DefaultDelay;
				if (callCount == throwOnCall)
				{
					failure = throwOnCallException
						?? new IOException($"ScriptedTransport was told to fail on call {callCount}.");
				}
			}

			if (failure is not null)
			{
				throw failure;
			}

			if (delay > TimeSpan.Zero)
			{
				await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
			}

			lock (gate)
			{
				if (script.TryGetValue(key, out var queue) && queue.Count > 0)
				{
					// The last scripted answer is sticky, so a polling loop can keep reading a PID
					// after the interesting values have been consumed.
					return queue.Count == 1 ? queue.Peek() : queue.Dequeue();
				}
			}

			return DefaultResponse;
		}
		finally
		{
			Interlocked.Decrement(ref inFlight);
		}
	}

	void SetConnected(bool value)
	{
		if (IsConnected == value)
		{
			return;
		}

		IsConnected = value;
		ConnectionStateChanged?.Invoke(this, value);
	}

	// The adapter ignores spacing and case, so the script must too.
	static string Normalize(string command) =>
		string.Concat(command.Where(static c => !char.IsWhiteSpace(c))).ToUpperInvariant();
}
