using System.Diagnostics;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;

namespace CarDoc.Core.Services;

/// <summary>
/// The sequential polling loop behind the live dashboard.
/// </summary>
/// <remarks>
/// Exactly one request is in flight at any moment. The ELM327 is half-duplex, so the loop walks its
/// subscriptions strictly round robin - 1, 2, 3, 1, 2, 3 - and only waits out <see cref="Interval"/>
/// BETWEEN cycles, never between two reads of the same cycle.
/// A read that fails is raised as a failed <see cref="PidReading"/> and the loop carries on: one PID
/// the car dislikes must never cost the driver every other parameter.
/// <see cref="RefreshRateHz"/> is measured rather than configured, because with roughly 56 ms per
/// request six parameters cannot refresh faster than about 3 Hz and the dashboard should say so
/// instead of printing the number we wish were true.
/// A parameter the car answers "I do not have this one" to is DROPPED from the rotation after
/// <see cref="UnsupportedReadsBeforeDrop"/> consecutive refusals and listed in
/// <see cref="UnsupportedPids"/>: the bench Espace refuses 2F, 42 and 5C, and polling those three
/// for ever costs three round trips of ~56 ms in every single cycle - it roughly halves the honest
/// refresh rate of a six parameter dashboard for values that will never arrive.
/// </remarks>
public sealed class LiveDataPoller : ILiveDataPoller, IDisposable
{
	/// <summary>
	/// Consecutive "not supported" answers a parameter is given before it leaves the rotation.
	/// </summary>
	/// <remarks>
	/// Three rather than one, because one NO DATA is routinely transient: a frame lost while the ECU
	/// is busy, or the bus answering late in the first moments after the handshake. Three in a row on
	/// a parameter that has never once produced a value is the car stating a fact about itself.
	/// </remarks>
	public const int UnsupportedReadsBeforeDrop = 3;

	/// <summary>Rolling window the refresh rate is averaged over.</summary>
	static readonly TimeSpan rateWindow = TimeSpan.FromSeconds(3);

	/// <summary>Wait used when nothing is subscribed, so an idle loop never spins hot.</summary>
	static readonly TimeSpan idleDelay = TimeSpan.FromMilliseconds(50);

	readonly IObdConnection connection;
	readonly Lock gate = new();
	readonly List<PidDefinition> subscriptions = [];

	/// <summary>Monotonic clock - the user moving the phone's wall clock must not move our timings.</summary>
	readonly Stopwatch clock = Stopwatch.StartNew();

	/// <summary>When each recent read completed; the source of the honest refresh rate.</summary>
	readonly Queue<TimeSpan> completions = new();

	/// <summary>Current run of refusals per parameter, keyed by <see cref="PidDefinition.CommandHex"/>.</summary>
	readonly Dictionary<string, int> refusalStreaks = new(StringComparer.Ordinal);

	/// <summary>Parameters that produced a real value at least once since the loop was started.</summary>
	readonly HashSet<string> everAnswered = new(StringComparer.Ordinal);

	/// <summary>Parameters dropped because the car does not have them; never silently forgotten.</summary>
	readonly List<PidDefinition> unsupportedPids = [];

	CancellationTokenSource? cts;
	Task? loopTask;
	TimeSpan windowOpenedAt;

	// Interval is written by the UI thread and read by the loop thread. A TimeSpan is 64 bit and
	// cannot be marked volatile, so it travels as ticks through Interlocked instead.
	long intervalTicks = TimeSpan.FromMilliseconds(200).Ticks;
	volatile bool isRunning;
	bool disposed;

	/// <param name="connection">The protocol-aware session the readings are pulled from.</param>
	public LiveDataPoller(IObdConnection connection)
	{
		ArgumentNullException.ThrowIfNull(connection);
		this.connection = connection;
	}

	/// <inheritdoc />
	public event EventHandler<PidReading>? ReadingReceived;

	/// <inheritdoc />
	public event EventHandler<PidDefinition>? PidDropped;

	/// <inheritdoc />
	public bool IsRunning => isRunning;

	/// <inheritdoc />
	public IReadOnlyList<PidDefinition> UnsupportedPids
	{
		get
		{
			lock (gate)
			{
				return [.. unsupportedPids];
			}
		}
	}

	/// <summary>
	/// Completed reads per second over the last few seconds, zero until the first reading arrives.
	/// </summary>
	/// <remarks>
	/// Failed reads count too: the round trip to the adapter happened either way, and hiding them
	/// would make a car that refuses half its PIDs look faster than one that answers everything.
	/// </remarks>
	public double RefreshRateHz
	{
		get
		{
			lock (gate)
			{
				var now = clock.Elapsed;
				TrimRateWindow(now);
				if (completions.Count == 0)
				{
					return 0d;
				}

				// Measure from the start of the run until the window is actually full, otherwise the
				// first second of a session would report a wildly deflated rate.
				var windowStart = now - rateWindow;
				if (windowStart < windowOpenedAt)
				{
					windowStart = windowOpenedAt;
				}

				var seconds = (now - windowStart).TotalSeconds;
				return seconds > 0d ? completions.Count / seconds : 0d;
			}
		}
	}

	/// <summary>Delay between cycles. Zero means "as fast as the adapter allows".</summary>
	/// <exception cref="ArgumentOutOfRangeException">A negative interval is meaningless.</exception>
	public TimeSpan Interval
	{
		get => TimeSpan.FromTicks(Interlocked.Read(ref intervalTicks));
		set
		{
			ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
			Interlocked.Exchange(ref intervalTicks, value.Ticks);
		}
	}

	/// <inheritdoc />
	public IReadOnlyList<PidDefinition> Subscriptions
	{
		get
		{
			lock (gate)
			{
				return [.. subscriptions];
			}
		}
	}

	/// <summary>
	/// Replaces the subscription set and starts the loop on its own task, without blocking the caller.
	/// </summary>
	/// <remarks>
	/// Starting an already running poller throws instead of being idempotent: silently ignoring the
	/// call would discard the new subscription set, and silently restarting would briefly leave two
	/// loops on a half-duplex adapter. Call <see cref="StopAsync"/> first.
	/// </remarks>
	/// <exception cref="InvalidOperationException">The poller is already running.</exception>
	public Task StartAsync(IEnumerable<PidDefinition> pids, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(pids);

		// Materialise outside the lock: the caller may hand us a lazy sequence.
		var requested = pids.ToList();

		lock (gate)
		{
			ObjectDisposedException.ThrowIf(disposed, this);

			if (isRunning)
			{
				throw new InvalidOperationException(
					"The poller is already running. Call StopAsync before starting it again.");
			}

			subscriptions.Clear();
			foreach (var pid in requested)
			{
				if (!subscriptions.Exists(existing => SamePid(existing, pid)))
				{
					subscriptions.Add(pid);
				}
			}

			completions.Clear();
			windowOpenedAt = clock.Elapsed;

			// A fresh run may well be a fresh car - the session restarts this loop after every
			// reconnect - so what the PREVIOUS car refused proves nothing here. Everything gets one
			// more chance, which costs at most UnsupportedReadsBeforeDrop round trips per parameter.
			refusalStreaks.Clear();
			everAnswered.Clear();
			unsupportedPids.Clear();

			var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			cts = source;
			isRunning = true;

			// The loop owns a long running task of its own; the caller (a view model) must not wait
			// for it. CancellationToken.None here is deliberate - cancellation reaches the loop
			// through the linked source, not by refusing to schedule it.
			loopTask = Task.Run(() => RunAsync(source.Token), CancellationToken.None);
		}

		return Task.CompletedTask;
	}

	/// <summary>
	/// Cancels the loop and awaits it, so that once this returns no further reading can be raised.
	/// </summary>
	public async Task StopAsync()
	{
		CancellationTokenSource? source;
		Task? running;

		lock (gate)
		{
			source = cts;
			running = loopTask;
			cts = null;
			loopTask = null;
		}

		if (source is null)
		{
			isRunning = false;
			return;
		}

		await source.CancelAsync().ConfigureAwait(false);

		if (running is not null)
		{
			try
			{
				// Awaiting the loop is what makes the contract honest: the request in flight is
				// finished and no queued ReadingReceived can still be on its way out.
				await running.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// An orderly stop, not a failure.
			}
		}

		source.Dispose();
		isRunning = false;
	}

	/// <summary>Adds a parameter to the loop; the next cycle picks it up. A duplicate is ignored.</summary>
	/// <remarks>
	/// Subscribing a parameter that was dropped as unsupported RE-ARMS it: the user (or a screen)
	/// asked for it explicitly, and the loop owes them a fresh set of attempts rather than a silent
	/// refusal to try.
	/// </remarks>
	public void Subscribe(PidDefinition pid)
	{
		ArgumentNullException.ThrowIfNull(pid);

		lock (gate)
		{
			refusalStreaks.Remove(pid.CommandHex);
			unsupportedPids.RemoveAll(existing => SamePid(existing, pid));

			if (!subscriptions.Exists(existing => SamePid(existing, pid)))
			{
				subscriptions.Add(pid);
			}
		}
	}

	/// <summary>Removes a parameter from the loop. The cycle in flight may still finish it.</summary>
	public void Unsubscribe(PidDefinition pid)
	{
		ArgumentNullException.ThrowIfNull(pid);

		lock (gate)
		{
			subscriptions.RemoveAll(existing => SamePid(existing, pid));
		}
	}

	/// <summary>
	/// Abrupt shutdown. <see cref="StopAsync"/> is the orderly one; this only cancels and releases
	/// the token source without waiting for the request in flight.
	/// </summary>
	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	// PidDefinition is a record carrying a delegate, so two definitions of the same parameter are
	// never equal by value. For subscription purposes the identity of a parameter is mode + PID.
	static bool SamePid(PidDefinition left, PidDefinition right) =>
		left.Mode == right.Mode && left.Pid == right.Pid;

	void Dispose(bool disposing)
	{
		if (disposed)
		{
			return;
		}

		if (disposing)
		{
			CancellationTokenSource? source;
			lock (gate)
			{
				source = cts;
				cts = null;
				loopTask = null;
				disposed = true;
			}

			// Cancel before disposing: the loop then only ever sees an already cancelled token, and
			// Task.Delay short circuits instead of registering a callback on a dead source.
			source?.Cancel();
			source?.Dispose();
			isRunning = false;
			return;
		}

		disposed = true;
	}

	async Task RunAsync(CancellationToken cancellationToken)
	{
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				// A snapshot per cycle: Subscribe/Unsubscribe may run on another thread while we
				// are half way through, and mutating the enumerated list would throw.
				var cycle = Subscriptions;

				foreach (var pid in cycle)
				{
					if (cancellationToken.IsCancellationRequested)
					{
						return;
					}

					var reading = await ReadOneAsync(pid, cancellationToken).ConfigureAwait(false);
					RecordCompletion();

					// Raised BEFORE the bookkeeping, so the reading that gets a parameter dropped is
					// itself the final one the UI sees for it - and it carries IsSupported = false,
					// which is how a tile learns to say "not available on this car" instead of
					// sitting blank for ever.
					Raise(reading);
					NoteSupport(pid, reading);
				}

				var wait = Interval;
				if (cycle.Count == 0 && wait <= TimeSpan.Zero)
				{
					wait = idleDelay;
				}

				if (wait > TimeSpan.Zero)
				{
					await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
				}
				else
				{
					// "As fast as the adapter allows" still has to yield, or a transport that
					// completes synchronously would monopolise a thread pool thread.
					await Task.Yield();
				}
			}
		}
		catch (OperationCanceledException)
		{
			// StopAsync, Dispose or the caller's own token. Not a failure.
		}
		catch (ObjectDisposedException)
		{
			// Dispose raced the loop and took the token source with it. Also a stop, not a failure;
			// a disposed transport would have been caught per read and reported as a reading.
		}
		finally
		{
			isRunning = false;
		}
	}

	async Task<PidReading> ReadOneAsync(PidDefinition pid, CancellationToken cancellationToken)
	{
		var startedAt = clock.Elapsed;

		try
		{
			return await connection.ReadPidAsync(pid, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// Shutdown in the middle of a read: let the loop unwind instead of inventing a reading.
			throw;
		}
		catch (Exception ex)
		{
			// Everything else - a dropped socket, a decode bug, a refused PID - is reported as a
			// failed reading and the loop moves on to the next parameter. This is the whole point:
			// one bad PID may not take the dashboard down with it.
			return PidReading.Failed(pid, $"{ex.GetType().Name}: {ex.Message}", clock.Elapsed - startedAt);
		}
	}

	void Raise(PidReading reading)
	{
		try
		{
			ReadingReceived?.Invoke(this, reading);
		}
		catch (Exception)
		{
			// A subscriber that throws (a view model bound to a page that is already gone, say)
			// must not kill the polling loop. Nothing else can be done with its exception here.
		}
	}

	/// <summary>
	/// Acts on <see cref="PidReading.IsSupported"/>: a parameter the car keeps refusing is dropped.
	/// </summary>
	/// <remarks>
	/// Two rules make this safe on a real car.
	/// First, only a parameter that has NEVER produced a value can be dropped. A parameter that
	/// answered a moment ago and now says NO DATA is not unsupported, it is a bus that went quiet -
	/// ignition off with the adapter still powered looks exactly like this - and dropping those would
	/// empty the rotation within a few cycles and rob the session watchdog of the very silence it
	/// watches for, leaving a frozen dashboard that still claims to be connected.
	/// Second, a FAILED reading (an exception, a dropped frame) counts as supported, because a
	/// failure proves nothing about support; it clears the streak instead of building it.
	/// </remarks>
	void NoteSupport(PidDefinition pid, PidReading reading)
	{
		var key = pid.CommandHex;
		PidDefinition? dropped = null;

		lock (gate)
		{
			if (reading.IsSupported)
			{
				if (reading.IsSuccess)
				{
					everAnswered.Add(key);
				}

				refusalStreaks.Remove(key);
			}
			else if (!everAnswered.Contains(key))
			{
				var streak = refusalStreaks.TryGetValue(key, out var seen) ? seen + 1 : 1;
				refusalStreaks[key] = streak;

				if (streak >= UnsupportedReadsBeforeDrop
					&& subscriptions.RemoveAll(existing => SamePid(existing, pid)) > 0)
				{
					if (!unsupportedPids.Exists(existing => SamePid(existing, pid)))
					{
						unsupportedPids.Add(pid);
					}

					dropped = pid;
				}
			}
		}

		if (dropped is not null)
		{
			RaiseDropped(dropped);
		}
	}

	void RaiseDropped(PidDefinition pid)
	{
		try
		{
			PidDropped?.Invoke(this, pid);
		}
		catch (Exception)
		{
			// Same reasoning as Raise: a subscriber's exception may not take the loop down.
		}
	}

	void RecordCompletion()
	{
		lock (gate)
		{
			var now = clock.Elapsed;
			completions.Enqueue(now);
			TrimRateWindow(now);
		}
	}

	// Callers hold the lock.
	void TrimRateWindow(TimeSpan now)
	{
		while (completions.Count > 0 && now - completions.Peek() > rateWindow)
		{
			completions.Dequeue();
		}
	}
}
