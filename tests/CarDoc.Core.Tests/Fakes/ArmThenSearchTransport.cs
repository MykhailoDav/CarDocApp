using CarDoc.Core.Obd;

namespace CarDoc.Core.Tests.Fakes;

/// <summary>
/// An <see cref="IObdTransport"/> that reproduces the ONE ELM327 habit a canned script cannot: the
/// protocol search is performed by the first OBD REQUEST, not by ATSP0.
/// </summary>
/// <remarks>
/// <see cref="ScriptedTransport"/> answers a command the same way whenever it is asked, which is
/// exactly what hid the ATDPN bug: a fixture that says ATDPN -&gt; "A8" is happy no matter where in
/// the handshake ATDPN sits, while the real adapter answers "A0" - automatic, nothing determined
/// yet - until something has actually made it search. This fake therefore models the adapter as a
/// tiny state machine instead of a dictionary:
/// ATSP0 ARMS detection and answers "OK" immediately; the first non-AT request walks the protocols
/// and settles on <see cref="DetectedProtocolNumber"/>; ATDPN answers "A0" before that moment and
/// "A" + the digit after it. ATZ puts it all back to the cold state, because ATZ resets the
/// protocol along with everything else. ATSPn (a forced digit) skips the search altogether and makes
/// ATDPN answer the bare digit, without the 'A' flag, which is how a returning user's session looks.
/// A handshake that asks ATDPN too early fails against this fake and only against this fake, which
/// is the point.
/// </remarks>
public sealed class ArmThenSearchTransport : IObdTransport
{
	readonly List<string> sentCommands = [];
	readonly Lock gate = new();

	/// <summary>Set by ATSPn. Null while automatic detection is armed.</summary>
	char? forcedProtocolNumber;

	/// <summary>True once a non-AT request has made the adapter actually search.</summary>
	bool searchCompleted;

	public bool IsConnected { get; private set; }

	public string? Description => "Arm-then-search ELM327 v1.5";

	/// <summary>The digit a completed search reports. '8' is the bench Espace: CAN 11 bit, 250 kbps.</summary>
	public char DetectedProtocolNumber { get; set; } = '8';

	/// <summary>What 0100 answers. The bench Espace bitmap by default.</summary>
	public string SupportedPidsAnswer { get; set; } = "41 00 98 3B 80 11";

	/// <summary>Answer for any OBD request that is not 0100 - and for 0100 when the bus is dead.</summary>
	public string DefaultObdAnswer { get; set; } = "NO DATA";

	/// <summary>
	/// True when the car never answers, so the search runs and finds nothing.
	/// </summary>
	/// <remarks>
	/// An ELM327 that searched without success still has no protocol, so ATDPN keeps saying "A0" -
	/// which is exactly the case where storing a digit in the profile would be a lie.
	/// </remarks>
	public bool BusIsSilent { get; set; }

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

	/// <summary>What ATDPN would answer right now, for a test that wants to check the state.</summary>
	public string CurrentProtocolNumberAnswer
	{
		get
		{
			lock (gate)
			{
				return DescribeProtocolNumber();
			}
		}
	}

	public event EventHandler<bool>? ConnectionStateChanged;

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

	public Task<string> SendAsync(string command, CancellationToken cancellationToken)
	{
		if (command is null)
		{
			throw new ArgumentNullException(nameof(command));
		}

		cancellationToken.ThrowIfCancellationRequested();

		lock (gate)
		{
			sentCommands.Add(command);
			return Task.FromResult(Respond(Normalize(command)));
		}
	}

	// The adapter ignores spacing and case, so the fake must too.
	static string Normalize(string command) =>
		string.Concat(command.Where(static c => !char.IsWhiteSpace(c))).ToUpperInvariant();

	static bool IsProtocolDigit(char value) => Uri.IsHexDigit(value);

	string Respond(string request)
	{
		if (request.Length == 0)
		{
			return "?";
		}

		return request.StartsWith("AT", StringComparison.Ordinal)
			? RespondToAt(request[2..])
			: RespondToObd(request);
	}

	string RespondToAt(string command)
	{
		switch (command)
		{
			case "Z":
			case "WS":
				// ATZ resets the PROTOCOL too, so whatever was detected or forced is gone.
				forcedProtocolNumber = null;
				searchCompleted = false;
				return "ELM327 v1.5";

			case "DPN":
				return DescribeProtocolNumber();

			case "RV":
				return "12.4V";

			default:
				break;
		}

		if (command.StartsWith("SP", StringComparison.Ordinal) && command.Length == 3)
		{
			var digit = command[2];
			if (digit == '0')
			{
				// ATSP0 only ARMS detection: it answers OK in a millisecond and determines nothing.
				forcedProtocolNumber = null;
				searchCompleted = false;
				return "OK";
			}

			if (IsProtocolDigit(digit))
			{
				// A forced digit needs no search, so it is known the moment the command is accepted.
				forcedProtocolNumber = digit;
				searchCompleted = false;
				return "OK";
			}

			return "?";
		}

		return "OK";
	}

	string RespondToObd(string request)
	{
		// THE point of this fake: the search happens here, on the first OBD request, and not one
		// command earlier.
		if (forcedProtocolNumber is null && !BusIsSilent)
		{
			searchCompleted = true;
		}

		return request.StartsWith("0100", StringComparison.Ordinal) && !BusIsSilent
			? SupportedPidsAnswer
			: DefaultObdAnswer;
	}

	string DescribeProtocolNumber()
	{
		if (forcedProtocolNumber is { } forced)
		{
			// No 'A' flag: that flag means "determined automatically".
			return forced.ToString();
		}

		return searchCompleted ? $"A{DetectedProtocolNumber}" : "A0";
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
}
