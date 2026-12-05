using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using CarDoc.Core.Dtc;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;

namespace CarDoc.Services;

/// <summary>
/// The one object in the process that owns a link to the adapter: the transport, the
/// <see cref="Elm327Connection"/> on top of it, the polling loop and the vehicle profile.
/// </summary>
/// <remarks>
/// Registered as a DI SINGLETON. The ELM327 is half-duplex, so exactly one object may hold the
/// RFCOMM socket; two sessions would interleave requests and the adapter would answer both with
/// nonsense. Everything above this class - view models, pages, the Android foreground service -
/// shares this instance and never constructs a transport of its own.
/// The session deliberately outlives any page: the dashboard is exactly the screen a phone gets
/// locked on while it sits on a windscreen mount, and a link owned by a view model would die with
/// the page. Keeping the process alive is the foreground service's job; keeping the LINK alive is
/// this class's.
/// </remarks>
public sealed class ObdSession : IObdSession, IDisposable
{
	/// <summary>Standard live data. The mode whose support bitmaps the dashboard filters against.</summary>
	const byte liveDataMode = 0x01;

	/// <summary>
	/// How many times a lost link is retried before the session gives up.
	/// </summary>
	/// <remarks>
	/// BOUNDED on purpose. An endless retry loop on a phone that is no longer in the car drains the
	/// battery all night and never tells the user anything; five attempts spread over 31 seconds is
	/// long enough to ride out a cranking engine or a brief walk out of Bluetooth range, and short
	/// enough to leave the UI with an honest "it is gone, retry?".
	/// </remarks>
	const int maxReconnectAttempts = 5;

	/// <summary>
	/// Consecutive non-answers that count as a dead link.
	/// </summary>
	/// <remarks>
	/// This is the answer to the open question in the spec - "when the ignition goes off, does the
	/// socket break or does the adapter just keep saying NO DATA?". On the bench FNIRSI both happen:
	/// pulling the plug breaks the RFCOMM socket, while switching the ignition off with the adapter
	/// still powered leaves a perfectly healthy socket that answers NO DATA for ever. A session that
	/// only watched the socket would sit there "Connected" showing frozen values, so the two cases
	/// are treated identically: ten consecutive non-answers means the link is lost.
	/// </remarks>
	const int watchdogSilentReadThreshold = 10;

	/// <summary>
	/// How many DIFFERENT parameters must fall silent before the watchdog believes it.
	/// </summary>
	/// <remarks>
	/// One PID that suddenly stops answering is a quirk of that PID; several at once is the bus.
	/// This is what keeps the watchdog from firing on a car that answers most of its parameters and
	/// refuses one (the bench Espace has three such PIDs: 2F, 42 and 5C).
	/// </remarks>
	const int watchdogDistinctPidThreshold = 2;

	/// <summary>
	/// The profile key for a car that reports no VIN.
	/// </summary>
	/// <remarks>
	/// Stable rather than random, because the whole value of the profile is that the SECOND session
	/// finds it again and can force ATSPn instead of waiting out ATSP0's "SEARCHING...".
	/// </remarks>
	const string unknownVin = "UNKNOWN-VEHICLE";

	static readonly TimeSpan firstReconnectDelay = TimeSpan.FromSeconds(1);

	/// <summary>
	/// How long a synchronous <see cref="Dispose()"/> waits for the link to be given back.
	/// </summary>
	/// <remarks>
	/// Closing an RFCOMM socket takes milliseconds when the adapter is there and can take a second
	/// when it is not. Three is enough for the first and short enough that a shutdown path is never
	/// held hostage by the second; what is left over finishes on the pool.
	/// </remarks>
	static readonly TimeSpan disposeTeardownTimeout = TimeSpan.FromSeconds(3);

	/// <summary>Cap of the exponential backoff: 1 s, 2 s, 4 s, 8 s, 16 s.</summary>
	static readonly TimeSpan maxReconnectDelay = TimeSpan.FromSeconds(16);

	readonly IObdTransportFactory transportFactory;
	readonly IPermissionService permissions;
	readonly IVehicleProfileStore profileStore;
	readonly IVinDecoder? vinDecoder;

	/// <summary>
	/// The one polling loop in the process. Injected, never constructed here.
	/// </summary>
	/// <remarks>
	/// It is a container singleton sitting on the connection facade, so it always reads through
	/// whichever <see cref="Elm327Connection"/> this session currently owns and follows a reconnect
	/// by itself. Constructing a second one over the live connection would put two loops on a
	/// half-duplex adapter, which is the one thing an ELM327 cannot survive. Its lifetime belongs to
	/// the container, so this class starts and stops it but never disposes it.
	/// </remarks>
	readonly ILiveDataPoller poller;

	readonly IPidCatalog? pidCatalog;
	readonly IDtcCatalog? dtcCatalog;

	/// <summary>
	/// Serialises every change of the link: connect, disconnect, teardown, poller restart.
	/// </summary>
	/// <remarks>
	/// It is NEVER held while waiting for the reconnect loop to finish - the loop takes this same
	/// gate per attempt, so that would dead-lock the session permanently. Callers cancel the loop
	/// first and take the gate afterwards.
	/// </remarks>
	readonly SemaphoreSlim lifecycle = new(1, 1);

	/// <summary>Latest reading per parameter, keyed by <see cref="PidDefinition.CommandHex"/>.</summary>
	readonly ConcurrentDictionary<string, PidReading> readings = new(StringComparer.Ordinal);

	readonly Lock watchdogGate = new();

	/// <summary>Parameters that answered at least once on this link; only these feed the watchdog.</summary>
	readonly HashSet<string> answeringPids = new(StringComparer.Ordinal);

	/// <summary>The distinct parameters in the current run of non-answers.</summary>
	readonly HashSet<string> silentPids = new(StringComparer.Ordinal);

	readonly Lock reconnectGate = new();

	/// <summary>
	/// The only token the polling loop is ever linked to. Owned by the SESSION, never by a caller.
	/// </summary>
	/// <remarks>
	/// <see cref="ILiveDataPoller.StartAsync"/> ties the loop's lifetime to the token it is given.
	/// Forwarding the caller's token would mean a view model that cancels in OnDisappearing - the
	/// normal MVVM habit - stops the dashboard the instant the user backgrounds the app, which is
	/// exactly the loop the Android foreground service exists to keep alive. So every start, on the
	/// normal path and on the reconnect path alike, is linked to this source and to nothing else; it
	/// is cancelled only when the session itself is disposed. Stopping polling is
	/// <see cref="StopPollingAsync"/>, which awaits the request in flight instead of shooting it.
	/// </remarks>
	readonly CancellationTokenSource pollingLifetime = new();

	volatile IObdTransport? transport;
	volatile Elm327Connection? connection;
	volatile string? statusMessage;
	volatile VehicleProfile? profile;
	volatile string? adapterIdentifier;
	volatile IReadOnlyList<byte> supportedPids = [];

	/// <summary>True between the first and the last step of <see cref="TearDownLinkAsync"/>.</summary>
	volatile bool tearingDown;

	CancellationTokenSource? reconnectCts;
	Task? reconnectTask;
	List<PidDefinition> polledPids = [];
	ObdTransportKind transportKind;
	string? deviceAddress;
	bool pollingRequested;
	int silentStreak;
	int stateValue = (int)ObdSessionState.Disconnected;
	int protocolValue = (int)ObdProtocol.Auto;
	bool disposed;

	/// <summary>
	/// 0 until disposal has begun, 1 afterwards. Exchanged, so the body runs exactly once.
	/// </summary>
	/// <remarks>
	/// Separate from <see cref="disposed"/>, which every public member reads as a plain flag: what
	/// this one guards is the TEARDOWN, which must not run twice - a second pass would stop a poller
	/// and close a socket the first pass has already handed on.
	/// </remarks>
	int disposeGuard;

	/// <param name="transportFactory">Resolves the byte pipe for a <see cref="ObdTransportKind"/>.</param>
	/// <param name="profileStore">Remembers the protocol digit per car, so the next start is fast.</param>
	/// <param name="poller">The process-wide polling loop, which reads through this session's connection.</param>
	/// <param name="pidCatalog">Optional: lets the connection resolve supported PIDs to definitions.</param>
	/// <param name="dtcCatalog">Optional: turns a raw trouble code into text.</param>
	/// <param name="vinDecoder">Optional: fills in the make from the VIN, which the OEM tab matches on.</param>
	/// <param name="permissions">Gate for the Bluetooth path; never consulted in demo mode.</param>
	public ObdSession(
		IObdTransportFactory transportFactory,
		IVehicleProfileStore profileStore,
		ILiveDataPoller poller,
		IPermissionService permissions,
		IPidCatalog? pidCatalog = null,
		IDtcCatalog? dtcCatalog = null,
		IVinDecoder? vinDecoder = null)
	{
		ArgumentNullException.ThrowIfNull(transportFactory);
		ArgumentNullException.ThrowIfNull(profileStore);
		ArgumentNullException.ThrowIfNull(poller);
		ArgumentNullException.ThrowIfNull(permissions);

		this.transportFactory = transportFactory;
		this.profileStore = profileStore;
		this.poller = poller;
		this.permissions = permissions;
		this.pidCatalog = pidCatalog;
		this.dtcCatalog = dtcCatalog;
		this.vinDecoder = vinDecoder;
	}

	/// <inheritdoc />
	public event EventHandler<ObdSessionState>? StateChanged;

	/// <inheritdoc />
	public event EventHandler<PidReading>? ReadingReceived;

	/// <inheritdoc />
	public event EventHandler<InitializationStep>? InitializationProgress;

	/// <inheritdoc />
	public ObdSessionState State => (ObdSessionState)Volatile.Read(ref stateValue);

	/// <inheritdoc />
	public string? StatusMessage => statusMessage;

	/// <inheritdoc />
	public VehicleProfile? Profile => profile;

	/// <inheritdoc />
	public ObdProtocol Protocol => (ObdProtocol)Volatile.Read(ref protocolValue);

	/// <inheritdoc />
	public string? AdapterIdentifier => adapterIdentifier;

	/// <inheritdoc />
	/// <remarks>Zero while the loop is stopped: a stale rate is worse than an honest nothing.</remarks>
	public double RefreshRateHz => poller.IsRunning ? poller.RefreshRateHz : 0d;

	/// <inheritdoc />
	public IReadOnlyList<byte> SupportedPids => supportedPids;

	/// <inheritdoc />
	public IObdConnection? Connection => connection;

	/// <inheritdoc />
	public bool IsPolling => poller.IsRunning;

	/// <inheritdoc />
	public IReadOnlyList<PidDefinition> UnsupportedPids => poller.UnsupportedPids;

	/// <inheritdoc />
	public IReadOnlyDictionary<string, PidReading> LatestReadings => readings;

	/// <inheritdoc />
	public async Task<bool> ConnectAsync(ObdTransportKind kind, string? deviceAddress, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		// Cancel a retry sequence BEFORE taking the gate: the loop takes the same gate per attempt,
		// so awaiting it while holding the gate would dead-lock the session for good.
		await StopReconnectLoopAsync().ConfigureAwait(false);
		await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (State == ObdSessionState.Connected
				&& transport is { IsConnected: true }
				&& kind == transportKind
				&& string.Equals(deviceAddress, this.deviceAddress, StringComparison.OrdinalIgnoreCase))
			{
				// Two screens racing to connect to the same adapter must not close a live socket.
				return true;
			}

			// The permission gate comes BEFORE the foreground service and before the socket.
			// On API 34+ a connectedDevice foreground service may only start when a prerequisite
			// runtime permission is already held, so starting the host first turns a refusal into a
			// SecurityException from the platform instead of a state the UI can explain.
			// Demo mode is deliberately exempt: there is no radio behind the replay, and prompting
			// for Bluetooth to run a simulation would be both pointless and obnoxious.
			if (kind == ObdTransportKind.Bluetooth
				&& !await permissions.EnsureBluetoothPermissionsAsync().ConfigureAwait(false))
			{
				SetState(
					ObdSessionState.PermissionDenied,
					"CarDoc has no Bluetooth permission, so the adapter cannot be opened.");
				return false;
			}

			await TearDownLinkAsync().ConfigureAwait(false);
			readings.Clear();
			transportKind = kind;
			this.deviceAddress = deviceAddress;

			// Announced BEFORE the host starts, and not only for the UI: the foreground service reads
			// the session's state as soon as Android delivers its start command, and a session still
			// claiming Disconnected at that moment looks to it like an orphaned restart.
			SetState(ObdSessionState.Connecting, "Connecting to the adapter...");

			// The host goes up only AFTER the link is open, and the order matters more than it looks.
			// Starting it first and stopping it on failure is what crashed the app on a real phone:
			// Context.startForegroundService() starts a promise to call startForeground(), and a
			// connect that fails fast - Bluetooth off, no adapter chosen, device out of range -
			// stopped the service about 15 ms later, long before OnStartCommand could run. Android
			// reports that as "Bringing down service while still waiting for start foreground" and
			// kills the process with ForegroundServiceDidNotStartInTimeException.
			// Nothing is lost by waiting: there is no socket to protect until OpenLinkAsync returns,
			// and the screen is still on while the user watches the handshake.
			var opened = await OpenLinkAsync(ObdSessionState.Connecting, cancellationToken).ConfigureAwait(false);
			if (opened)
			{
				StartPlatformHost();
			}

			return opened;
		}
		finally
		{
			lifecycle.Release();
		}
	}

	/// <inheritdoc />
	public async Task DisconnectAsync()
	{
		if (disposed)
		{
			return;
		}

		await StopReconnectLoopAsync().ConfigureAwait(false);
		await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			pollingRequested = false;
			polledPids = [];
			await TearDownLinkAsync().ConfigureAwait(false);
			readings.Clear();
			supportedPids = [];

			// Forgotten deliberately: the next connect may well be a different car, and it should
			// identify itself from the store again rather than inherit this one's protocol digit.
			profile = null;
			SetState(ObdSessionState.Disconnected, "Disconnected.");
		}
		finally
		{
			lifecycle.Release();
		}

		StopPlatformHost();
	}

	/// <inheritdoc />
	public async Task StartPollingAsync(IEnumerable<PidDefinition> pids, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(pids);
		ObjectDisposedException.ThrowIf(disposed, this);

		// Materialise outside the gate: the caller may hand us a lazy sequence over its own state.
		var requested = pids.ToList();

		await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (connection is null)
			{
				throw new InvalidOperationException(
					"The session holds no link. Call ConnectAsync before StartPollingAsync.");
			}

			// Remembered so that a reconnect can bring the same dashboard back by itself.
			polledPids = requested;
			pollingRequested = true;

			// cancellationToken is deliberately NOT forwarded: it cancelled the wait for the
			// lifecycle gate above, which is a property of this CALL. The loop it starts belongs to
			// the session - see the pollingLifetime field.
			await RestartPollerAsync(requested).ConfigureAwait(false);
		}
		finally
		{
			lifecycle.Release();
		}
	}

	/// <inheritdoc />
	public async Task StopPollingAsync()
	{
		if (disposed)
		{
			return;
		}

		await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			// Cleared so that a reconnect does not resurrect a loop the user switched off.
			pollingRequested = false;
			await poller.StopAsync().ConfigureAwait(false);
		}
		finally
		{
			lifecycle.Release();
		}
	}

	/// <inheritdoc />
	public bool TryGetLatestReading(PidDefinition definition, [MaybeNullWhen(false)] out PidReading reading)
	{
		ArgumentNullException.ThrowIfNull(definition);
		return readings.TryGetValue(definition.CommandHex, out reading);
	}

	/// <summary>
	/// Last-resort teardown for application shutdown. <see cref="DisconnectAsync"/> is the orderly one.
	/// </summary>
	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	static string DescribeConnection(InitializationResult result)
	{
		var protocol = result.Protocol.ToHumanName();
		return result.ProtocolTakenFromProfile
			? $"Connected on {protocol}, forced from the stored profile."
			: $"Connected on {protocol}, detected by the adapter.";
	}

	/// <summary>Starts the Android foreground host. A no-op on any other platform.</summary>
	static void StartPlatformHost()
	{
#if ANDROID
		ObdForegroundService.Start();
#endif
	}

	static void StopPlatformHost()
	{
#if ANDROID
		ObdForegroundService.Stop();
#endif
	}

	/// <summary>
	/// Last-resort teardown. It really does close the link, and it is bounded while it does.
	/// </summary>
	/// <remarks>
	/// It used to detach the handlers and stop there: the polling loop kept spinning and the RFCOMM
	/// socket stayed OPEN. The transport is a container singleton, so nothing else was ever going to
	/// close it - the adapter stayed bound to this process and the next one could not open it at
	/// all, which on a phone means "reinstall the app and it still says the adapter is busy".
	/// So the poller is stopped and the pipe is disconnected here too. Both are asynchronous and
	/// this method is not, so the work runs on the pool and is awaited for at most
	/// <see cref="disposeTeardownTimeout"/>: long enough for an RFCOMM close, short enough that a
	/// shutdown path never hangs on a dead adapter. Task.Run and not an inline wait, because Dispose
	/// may well be called on the UI thread and a continuation trying to get back to it while we
	/// block here would dead-lock. <see cref="DisconnectAsync"/> remains the orderly path; this is
	/// the one that has to work when nobody called it.
	/// </remarks>
	void Dispose(bool disposing)
	{
		// Interlocked, so two threads racing into Dispose cannot both run the body: the second one
		// would tear down what the first is still using. Double dispose is a no-op, as it must be.
		if (Interlocked.Exchange(ref disposeGuard, 1) != 0)
		{
			return;
		}

		disposed = true;
		if (!disposing)
		{
			return;
		}

		CancellationTokenSource? source;
		lock (reconnectGate)
		{
			source = reconnectCts;
			reconnectCts = null;
			reconnectTask = null;
		}

		try
		{
			source?.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// Already gone; cancelling a dead source is not an error worth propagating from Dispose.
		}

		source?.Dispose();

		// Events come off FIRST, exactly as in TearDownLinkAsync: a transport reporting its own
		// close, or a reading from the dying loop, must not look like a dropped link and start a
		// reconnect on top of the teardown that is already running.
		poller.ReadingReceived -= OnReadingReceived;

		var session = connection;
		connection = null;
		if (session is not null)
		{
			session.InitializationProgress -= OnInitializationProgress;
		}

		var pipe = transport;
		transport = null;
		if (pipe is not null)
		{
			pipe.ConnectionStateChanged -= OnTransportConnectionStateChanged;
		}

		// The one place the polling loop's lifetime ends: the session is going away, so the loop it
		// owns has to go with it. Cancelled BEFORE the loop is stopped, so StopAsync has nothing
		// left to wait for; disposed only afterwards, or the loop would touch a dead source.
		try
		{
			pollingLifetime.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// Already gone; cancelling a dead source is not an error worth propagating from Dispose.
		}

		// The lifecycle gate is taken, never blocked on: if a connect or a disconnect is inside it
		// we let it be and simply do not dispose the semaphore, because disposing it under its owner
		// would make THAT caller's finally throw ObjectDisposedException instead of doing its job.
		var lifecycleOwned = lifecycle.Wait(TimeSpan.Zero);

		TearDownOnDispose(poller, session, pipe);

		pollingLifetime.Dispose();
		if (lifecycleOwned)
		{
			// Never released again: the session is dead, and holding it is what proves nobody else
			// is inside the semaphore we are about to dispose.
			lifecycle.Dispose();
		}
		else
		{
			Debug.WriteLine(
				"ObdSession: a lifecycle operation was still in flight at Dispose; "
				+ "the gate is left to the GC rather than disposed under its owner.");
		}

		StopPlatformHost();
	}

	/// <summary>
	/// Stops the loop, closes the ELM327 session and gives the RFCOMM socket back, bounded.
	/// </summary>
	/// <remarks>
	/// The transport belongs to the CONTAINER, so it is disconnected and never disposed: a disposed
	/// singleton pipe would leave the next session - in a process that is still running - with a
	/// dead object it cannot reopen. Disconnecting is exactly the right amount of teardown.
	/// </remarks>
	static void TearDownOnDispose(ILiveDataPoller poller, Elm327Connection? session, IObdTransport? pipe)
	{
		try
		{
			var teardown = Task.Run(async () =>
			{
				try
				{
					await poller.StopAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Debug.WriteLine($"ObdSession: stopping the polling loop during disposal failed: {ex.Message}");
				}

				if (session is not null)
				{
					try
					{
						// DisposeAsync closes the transport with it, under the connection's own
						// half-duplex gate, so an exchange in flight is never cut in half.
						await session.DisposeAsync().ConfigureAwait(false);
					}
					catch (Exception ex)
					{
						Debug.WriteLine($"ObdSession: disposing the ELM327 session failed: {ex.Message}");
					}
				}

				if (pipe is not null)
				{
					try
					{
						// Idempotent, and the case that matters: a session that never built a
						// connection still left the socket open behind it.
						await pipe.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
					}
					catch (Exception ex)
					{
						Debug.WriteLine($"ObdSession: closing the transport during disposal failed: {ex.Message}");
					}
				}
			});

			if (!teardown.Wait(disposeTeardownTimeout))
			{
				// It keeps running on the pool and will still close the socket; we simply stop
				// waiting for it, because a Dispose that blocks for ever is worse than a late close.
				Debug.WriteLine(
					"ObdSession: the link was not closed within "
					+ $"{disposeTeardownTimeout.TotalSeconds:0.#} s; the teardown continues in the background.");
			}
		}
		catch (Exception ex)
		{
			// Nothing above is allowed to throw out of Dispose, whatever the state of the link.
			Debug.WriteLine($"ObdSession: teardown during disposal failed: {ex.Message}");
		}
	}

	/// <summary>
	/// Opens the transport, runs the handshake and leaves the session ready to poll.
	/// </summary>
	/// <param name="workingState">
	/// <see cref="ObdSessionState.Connecting"/> for a user initiated connect, or
	/// <see cref="ObdSessionState.Reconnecting"/> while the retry loop owns the attempt - the retry
	/// loop is the only thing allowed to decide that a link is finally <see cref="ObdSessionState.Failed"/>.
	/// </param>
	/// <param name="cancellationToken">Cancels the attempt; a cancelled attempt leaves nothing open.</param>
	async Task<bool> OpenLinkAsync(ObdSessionState workingState, CancellationToken cancellationToken)
	{
		var reconnecting = workingState == ObdSessionState.Reconnecting;
		try
		{
			SetState(workingState, "Opening the link to the adapter...");

			var pipe = transportFactory.Create(transportKind, deviceAddress);
			await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
			transport = pipe;

			// Subscribed only once the socket is really open, so our own teardown of a failed attempt
			// can never look like a dropped link and trigger a reconnect. Minus before plus because
			// the factory hands out a SHARED transport: a handler added once per connect would
			// otherwise pile up across reconnects.
			pipe.ConnectionStateChanged -= OnTransportConnectionStateChanged;
			pipe.ConnectionStateChanged += OnTransportConnectionStateChanged;

			var session = new Elm327Connection(pipe, pidCatalog, dtcCatalog);
			session.InitializationProgress += OnInitializationProgress;
			connection = session;

			SetState(
				reconnecting ? workingState : ObdSessionState.Initialising,
				"Running the ELM327 handshake...");

			// The LAST USED car, because a VIN cannot be read before the handshake and the handshake
			// is exactly what a stored protocol digit shortens: ATSPn instead of ATSP0 + SEARCHING.
			// It is a SEED and nothing more - PersistProfileAsync reads the VIN afterwards and
			// decides whether this really was that car before writing anything back.
			var stored = profile ?? await LoadProfileAsync(cancellationToken).ConfigureAwait(false);
			var result = await session.InitializeAsync(stored, cancellationToken).ConfigureAwait(false);

			if (!result.Success && stored is { Protocol: not ObdProtocol.Auto })
			{
				// One phone, two cars: the stored digit may belong to the OTHER one, and a forced
				// ATSPn that nothing answers looks exactly like a dead bus ("NO DATA" to every
				// request, on a perfectly healthy adapter). Auto-detection is retried once before we
				// blame the car - ATZ resets the protocol too, so a second handshake really does
				// start from scratch. The misleading profile is dropped, and the VIN read in
				// PersistProfileAsync then finds or creates the right one.
				Debug.WriteLine(
					$"ObdSession: the stored protocol {stored.Protocol} did not answer; retrying with ATSP0.");
				profile = null;
				stored = null;
				result = await session.InitializeAsync(null, cancellationToken).ConfigureAwait(false);
			}

			Volatile.Write(ref protocolValue, (int)result.Protocol);
			adapterIdentifier = result.AdapterIdentifier ?? adapterIdentifier;

			if (!result.Success)
			{
				await TearDownLinkAsync().ConfigureAwait(false);
				ReportOpenFailure(reconnecting, result.FailureReason ?? "The ELM327 handshake failed.");
				return false;
			}

			supportedPids = await QuerySupportedPidsAsync(session, cancellationToken).ConfigureAwait(false);
			await PersistProfileAsync(session, stored, result, cancellationToken).ConfigureAwait(false);

			// Minus before plus: the poller outlives every individual link, so subscribing on each
			// reconnect would otherwise leave us raising the same reading two, three, four times.
			poller.ReadingReceived -= OnReadingReceived;
			poller.ReadingReceived += OnReadingReceived;
			ResetWatchdog();

			SetState(ObdSessionState.Connected, DescribeConnection(result));
			return true;
		}
		catch (OperationCanceledException)
		{
			await TearDownLinkAsync().ConfigureAwait(false);
			if (!reconnecting)
			{
				SetState(ObdSessionState.Disconnected, "The connection attempt was cancelled.");
			}

			throw;
		}
		catch (Exception ex)
		{
			// Anything the transport or the adapter throws is a failed ATTEMPT, never a crash: the
			// user is standing next to a car with a phone, and an unhandled exception here would take
			// the whole app down instead of offering them a retry button.
			await TearDownLinkAsync().ConfigureAwait(false);
			ReportOpenFailure(reconnecting, $"Could not open the adapter: {ex.Message}");
			return false;
		}
	}

	void ReportOpenFailure(bool reconnecting, string message)
	{
		// While the retry loop is running the session stays Reconnecting: only the loop, after its
		// last attempt, is allowed to settle in Failed.
		SetState(reconnecting ? ObdSessionState.Reconnecting : ObdSessionState.Failed, message);
	}

	async Task<VehicleProfile?> LoadProfileAsync(CancellationToken cancellationToken)
	{
		try
		{
			var stored = await profileStore.GetLastUsedAsync(cancellationToken).ConfigureAwait(false);
			if (stored is not null)
			{
				profile = stored;
			}

			return stored;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// A broken profile store costs us ATSP0 instead of ATSPn. It must never cost the session.
			Debug.WriteLine($"ObdSession: reading the stored vehicle profile failed: {ex.Message}");
			return null;
		}
	}

	async Task<IReadOnlyList<byte>> QuerySupportedPidsAsync(IObdConnection session, CancellationToken cancellationToken)
	{
		try
		{
			return await session.ReadSupportedPidsAsync(liveDataMode, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// Not fatal: 0100 already answered during the handshake, so the car talks. An empty list
			// only means the dashboard has to fall back to its preset instead of the car's own map.
			Debug.WriteLine($"ObdSession: walking the mode 01 support bitmaps failed: {ex.Message}");
			return [];
		}
	}

	/// <summary>Writes the protocol the handshake settled on back into the RIGHT car's profile.</summary>
	/// <param name="session">The live connection, used for the one 0902 that identifies the car.</param>
	/// <param name="seed">
	/// The profile the handshake was seeded with - the LAST USED car, which is a guess and not an
	/// identification.
	/// </param>
	/// <param name="result">What the handshake settled on.</param>
	/// <param name="cancellationToken">Cancels the VIN read and the store access.</param>
	/// <remarks>
	/// The VIN is read on EVERY successful handshake, not only when nothing was seeded, and that is
	/// the whole point of this method. The seed comes from GetLastUsedAsync, i.e. the last car ANY
	/// session touched; on a phone that sees two cars - the Espace and the Lancer here - the forced
	/// ATSPn from car A very often succeeds on car B, because most modern cars are protocol digit 6
	/// or 8. Trusting the seed then writes B's protocol into A's row and both cars end up with a
	/// profile that is subtly wrong. One extra 0902 with nothing polling costs a single round trip.
	/// </remarks>
	async Task PersistProfileAsync(
		IObdConnection session,
		VehicleProfile? seed,
		InitializationResult result,
		CancellationToken cancellationToken)
	{
		try
		{
			var vin = await ReadVinOrNullAsync(session, cancellationToken).ConfigureAwait(false);

			// A car that will not identify itself may not be allowed to overwrite a row that belongs
			// to a car that DID. Without a VIN there is no way to tell "the Espace, being shy today"
			// from "some other car entirely", and guessing wrong corrupts a good profile. So the
			// handshake result is kept in memory for this session only and the store is left alone.
			if (vin is null && seed is not null && !string.Equals(seed.Vin, unknownVin, StringComparison.Ordinal))
			{
				Debug.WriteLine(
					$"ObdSession: no VIN from this car; the stored profile for {seed.Vin} is left untouched.");
				profile = new VehicleProfile
				{
					Vin = unknownVin,
					Protocol = result.Protocol,
					FirstSeen = DateTimeOffset.Now,
					LastSeen = DateTimeOffset.Now,
				};

				return;
			}

			var key = vin ?? unknownVin;

			// The seed is reused ONLY when the VIN proves it really is this car. Otherwise the actual
			// car's row is loaded (or created), and the seed's row is never written to.
			var known = seed is not null && string.Equals(seed.Vin, key, StringComparison.OrdinalIgnoreCase)
				? seed
				: await profileStore.GetAsync(key, cancellationToken).ConfigureAwait(false)
					?? new VehicleProfile { Vin = key, FirstSeen = DateTimeOffset.Now };

			if (!ReferenceEquals(known, seed) && seed is not null)
			{
				Debug.WriteLine(
					$"ObdSession: the car reports {key}, the handshake was seeded from {seed.Vin}; "
					+ "persisting against the car that is actually connected.");
			}

			// The ADAPTER is the authority on the protocol, so whatever the handshake ended up on is
			// what gets remembered - including when it contradicts a stored digit that no longer
			// matches the car in front of us.
			if (result.Protocol != ObdProtocol.Auto)
			{
				known.Protocol = result.Protocol;
			}

			known.LastSeen = DateTimeOffset.Now;

			// The OEM tab matches on make, and only the Vehicle screen used to fill it in - so a car
			// whose screen was never opened got no OEM parameters at all. The offline WMI decode is free.
			if (vin is not null)
			{
				known.Make ??= vinDecoder?.Decode(vin).Manufacturer;
			}

			// Published before the write: the UI should show the car even if the store is broken.
			profile = known;
			await profileStore.SaveAsync(known, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Debug.WriteLine($"ObdSession: persisting the vehicle profile failed: {ex.Message}");
		}
	}

	/// <summary>The car's VIN, trimmed, or null when it does not report one or the read failed.</summary>
	/// <remarks>
	/// Failure is swallowed rather than propagated: a car that refuses 0902 is common (the bench
	/// Espace answers, plenty of 2010 era cars do not), and it must cost us the profile update at
	/// worst, never the connection the user just waited for.
	/// </remarks>
	static async Task<string?> ReadVinOrNullAsync(IObdConnection session, CancellationToken cancellationToken)
	{
		try
		{
			var vin = await session.ReadVinAsync(cancellationToken).ConfigureAwait(false);
			return string.IsNullOrWhiteSpace(vin) ? null : vin.Trim();
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Debug.WriteLine($"ObdSession: reading the VIN failed: {ex.Message}");
			return null;
		}
	}

	/// <summary>Stops the loop that is running and starts a fresh one over <paramref name="pids"/>.</summary>
	/// <remarks>
	/// Takes no CancellationToken on purpose. The loop is bound to <see cref="pollingLifetime"/> and
	/// to nothing else, so the first start and every restart after a reconnect behave identically -
	/// the reconnect path used to work around a caller's token by passing None, which was the tell
	/// that forwarding one was wrong in the first place.
	/// </remarks>
	async Task RestartPollerAsync(IReadOnlyList<PidDefinition> pids)
	{
		// LiveDataPoller.StartAsync throws when it is already running, and two loops on a half-duplex
		// adapter - even for a moment - corrupt its receive buffer. Always stop first.
		await poller.StopAsync().ConfigureAwait(false);
		ResetWatchdog();
		await poller.StartAsync(pids, pollingLifetime.Token).ConfigureAwait(false);
	}

	/// <summary>
	/// Closes everything this session owns, in the one order that cannot fire our own handlers.
	/// </summary>
	/// <remarks>
	/// Events come off FIRST. A transport that reports its own close, or a reading still in flight
	/// from the dying loop, would otherwise look exactly like a dropped link and start a reconnect on
	/// top of the teardown that is already running.
	/// </remarks>
	async Task TearDownLinkAsync()
	{
		tearingDown = true;
		try
		{
			var pipe = transport;
			transport = null;
			if (pipe is not null)
			{
				pipe.ConnectionStateChanged -= OnTransportConnectionStateChanged;
			}

			poller.ReadingReceived -= OnReadingReceived;
			try
			{
				await poller.StopAsync().ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"ObdSession: stopping the polling loop failed: {ex.Message}");
			}

			var session = connection;
			connection = null;
			if (session is not null)
			{
				session.InitializationProgress -= OnInitializationProgress;
				try
				{
					// DisposeAsync also closes the transport, with CancellationToken.None: a teardown
					// that gives up half way leaves the adapter with a live RFCOMM socket that the
					// next session cannot reopen.
					await session.DisposeAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Debug.WriteLine($"ObdSession: disposing the ELM327 session failed: {ex.Message}");
				}
			}

			// The transport is a CONTAINER SINGLETON handed out by the factory, so it is closed but
			// never disposed: disposing it here would leave the next connect - and every reconnect -
			// with a dead pipe. This catches both the case where no connection was ever built and
			// the case where the connection failed to close it.
			if (pipe is { IsConnected: true })
			{
				try
				{
					await pipe.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					Debug.WriteLine($"ObdSession: closing the transport failed: {ex.Message}");
				}
			}
		}
		finally
		{
			tearingDown = false;
		}
	}

	/// <summary>The transport told us the socket opened or dropped.</summary>
	void OnTransportConnectionStateChanged(object? sender, bool connected)
	{
		if (!connected)
		{
			RequestReconnect("The link to the adapter dropped.");
		}
	}

	void OnInitializationProgress(object? sender, InitializationStep step) =>
		InitializationProgress?.Invoke(this, step);

	/// <summary>
	/// Publishes one reading to the snapshot and to subscribers, and feeds the link watchdog.
	/// </summary>
	/// <remarks>
	/// The snapshot is written BEFORE the event so that a subscriber which throws (a view model bound
	/// to a page that is already gone, say) cannot cost the next screen its seed values. The poller
	/// swallows exceptions from this handler, so the loop survives either way.
	/// </remarks>
	void OnReadingReceived(object? sender, PidReading reading)
	{
		readings[reading.Definition.CommandHex] = reading;

		if (EvaluateWatchdog(reading))
		{
			RequestReconnect("The car stopped answering (ten reads in a row came back empty).");
		}

		ReadingReceived?.Invoke(this, reading);
	}

	/// <summary>
	/// Decides whether a run of non-answers means the link is gone.
	/// </summary>
	/// <remarks>
	/// The rule only counts parameters that ANSWERED AT LEAST ONCE on this link. A PID the car never
	/// supported answers NO DATA for ever by design - the bench Espace has three of them (2F fuel
	/// level, 42 module voltage, 5C oil temperature) - and counting those would declare a perfectly
	/// healthy car dead within seconds of connecting.
	/// </remarks>
	/// <returns>True exactly once per detected outage.</returns>
	bool EvaluateWatchdog(PidReading reading)
	{
		var key = reading.Definition.CommandHex;
		lock (watchdogGate)
		{
			if (reading.IsSuccess)
			{
				answeringPids.Add(key);
				silentStreak = 0;
				silentPids.Clear();
				return false;
			}

			if (!answeringPids.Contains(key))
			{
				return false;
			}

			silentStreak++;
			silentPids.Add(key);

			// On a car that only ever answered one parameter, one is all we can ask for.
			var distinctNeeded = Math.Min(watchdogDistinctPidThreshold, answeringPids.Count);
			if (silentStreak < watchdogSilentReadThreshold || silentPids.Count < distinctNeeded)
			{
				return false;
			}

			// Armed again from scratch, so a reconnect that lands on a still-silent bus gets a full
			// fresh window instead of tripping on its first reading.
			silentStreak = 0;
			silentPids.Clear();
			answeringPids.Clear();
			return true;
		}
	}

	void ResetWatchdog()
	{
		lock (watchdogGate)
		{
			silentStreak = 0;
			silentPids.Clear();
			answeringPids.Clear();
		}
	}

	/// <summary>
	/// Starts the bounded retry sequence, unless one is already running.
	/// </summary>
	/// <remarks>
	/// Called from the polling loop's thread and from whatever thread the transport raises its socket
	/// events on, so it must never block: the work goes onto a task of its own.
	/// </remarks>
	void RequestReconnect(string reason)
	{
		lock (reconnectGate)
		{
			if (disposed || tearingDown || State != ObdSessionState.Connected)
			{
				// Only a live session can lose its link. A teardown, a failed handshake or a retry
				// sequence that is already running all handle themselves.
				return;
			}

			if (reconnectTask is { IsCompleted: false })
			{
				return;
			}

			reconnectCts?.Dispose();
			var source = new CancellationTokenSource();
			reconnectCts = source;

			// Assigned rather than awaited on purpose (CS4014): the caller is the polling loop or a
			// socket reader thread, and blocking either of them is how a reconnect becomes a freeze.
			reconnectTask = Task.Run(() => ReconnectLoopAsync(reason, source.Token), CancellationToken.None);
		}
	}

	/// <summary>
	/// Retries a lost link five times with 1 s, 2 s, 4 s, 8 s, 16 s of backoff, then gives up.
	/// </summary>
	/// <remarks>
	/// Bounded and backed off for two different reasons. Bounded, because a phone left on a
	/// windscreen mount overnight must not retry a car that is not there until the battery is flat.
	/// Backed off, because an adapter that has just browned out during cranking needs a moment before
	/// its RFCOMM stack accepts a socket again - hammering it immediately reliably fails.
	/// </remarks>
	async Task ReconnectLoopAsync(string reason, CancellationToken cancellationToken)
	{
		var delay = firstReconnectDelay;

		for (var attempt = 1; attempt <= maxReconnectAttempts; attempt++)
		{
			if (cancellationToken.IsCancellationRequested)
			{
				return;
			}

			SetState(
				ObdSessionState.Reconnecting,
				$"{reason} Retrying in {delay.TotalSeconds:0} s (attempt {attempt} of {maxReconnectAttempts}).");

			try
			{
				await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
				await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// The user disconnected, or started a connection of their own. Either wins over a retry.
				return;
			}

			bool reopened;
			try
			{
				if (State is ObdSessionState.Disconnected or ObdSessionState.Failed)
				{
					// Something took the session down while we were waiting for the gate.
					return;
				}

				// The old poller and socket die here; the reopened link gets a fresh pair.
				await TearDownLinkAsync().ConfigureAwait(false);
				reopened = await OpenLinkAsync(ObdSessionState.Reconnecting, cancellationToken).ConfigureAwait(false);
				if (reopened && pollingRequested && polledPids.Count > 0)
				{
					// The dashboard comes back by itself: the user never asked for the link to drop,
					// so they should not have to ask for their parameters again either.
					await RestartPollerAsync(polledPids).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"ObdSession: reconnect attempt {attempt} failed: {ex.Message}");
				reopened = false;
			}
			finally
			{
				lifecycle.Release();
			}

			if (reopened)
			{
				return;
			}

			delay = delay >= maxReconnectDelay ? maxReconnectDelay : delay * 2;
		}

		await GiveUpAsync(reason).ConfigureAwait(false);
	}

	/// <summary>Settles in <see cref="ObdSessionState.Failed"/> with a message the UI can print.</summary>
	async Task GiveUpAsync(string reason)
	{
		await lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
		try
		{
			// Everything is released, so the adapter is free for the retry button - and for any other
			// app the user may try in the meantime.
			await TearDownLinkAsync().ConfigureAwait(false);
			SetState(
				ObdSessionState.Failed,
				$"{reason} {maxReconnectAttempts} reconnection attempts failed. Check that the adapter is "
				+ "seated in the OBD socket and the ignition is on, then try again.");
		}
		finally
		{
			lifecycle.Release();
		}

		StopPlatformHost();
	}

	async Task StopReconnectLoopAsync()
	{
		CancellationTokenSource? source;
		Task? running;

		lock (reconnectGate)
		{
			source = reconnectCts;
			running = reconnectTask;
			reconnectCts = null;
			reconnectTask = null;
		}

		if (source is null)
		{
			return;
		}

		try
		{
			await source.CancelAsync().ConfigureAwait(false);
		}
		catch (ObjectDisposedException)
		{
			// The loop finished and disposed its own source. Nothing left to cancel.
		}

		if (running is not null)
		{
			try
			{
				// Awaited without the lifecycle gate held - see the comment on that field.
				await running.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// An orderly stop, not a failure.
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"ObdSession: the reconnect loop ended with {ex.GetType().Name}: {ex.Message}");
			}
		}

		source.Dispose();
	}

	/// <summary>
	/// Moves the session and raises <see cref="StateChanged"/>.
	/// </summary>
	/// <remarks>
	/// The event also fires when only the message changed - the connection screen shows the AT log
	/// and the retry countdown from it, and a silent message change would leave stale text on screen.
	/// Raised on the calling thread: marshalling to the UI thread is a view model's job, not a
	/// session's, which is also what keeps this class free of MAUI types.
	/// </remarks>
	void SetState(ObdSessionState next, string? message)
	{
		var previousMessage = statusMessage;
		statusMessage = message;
		var previous = (ObdSessionState)Interlocked.Exchange(ref stateValue, (int)next);
		if (previous == next && string.Equals(previousMessage, message, StringComparison.Ordinal))
		{
			return;
		}

		// The reconnect reason (dropped socket vs. silent car) only ever lives in this message.
		Android.Util.Log.Info("CarDoc", $"session {previous} -> {next}: {message}");
		StateChanged?.Invoke(this, next);
	}
}
