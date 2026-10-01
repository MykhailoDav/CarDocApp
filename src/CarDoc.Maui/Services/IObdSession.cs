using System.Diagnostics.CodeAnalysis;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;
using CarDoc.Core.Vehicles;

namespace CarDoc.Services;

/// <summary>
/// Which byte pipe a session should open.
/// </summary>
/// <remarks>
/// Declared here rather than next to the factory because the session is what callers name a kind to:
/// <c>IObdTransportFactory.Create(ObdTransportKind, string?)</c> consumes the very same enum.
/// There is deliberately no Wi-Fi and no BLE member: the FNIRSI OBD2 this app was built against is a
/// genuine ELM327 v1.5 that speaks Bluetooth Classic SPP (RFCOMM) and nothing else.
/// </remarks>
public enum ObdTransportKind
{
	/// <summary>A replay of a recorded bench session. No hardware, no permissions, no car.</summary>
	Demo,

	/// <summary>Bluetooth Classic SPP over RFCOMM. The only real transport the adapter offers.</summary>
	Bluetooth,
}

/// <summary>
/// Where the one and only OBD session currently is.
/// </summary>
/// <remarks>
/// <see cref="Reconnecting"/> is a first class state and not an implementation detail: a phone on a
/// windscreen mount loses its RFCOMM link regularly (engine cranking browns the adapter out, the
/// user walks away from the car), and the dashboard must be able to say "hold on" instead of either
/// freezing on stale values or throwing the user back to the connection screen.
/// </remarks>
public enum ObdSessionState
{
	/// <summary>No transport open. The resting state, and where an orderly disconnect ends.</summary>
	Disconnected,

	/// <summary>Opening the transport (pairing, RFCOMM socket).</summary>
	Connecting,

	/// <summary>The socket is open and the ELM327 handshake is running (ATZ ... 0100).</summary>
	Initialising,

	/// <summary>Handshake done, the car answers. Polling is allowed only in this state.</summary>
	Connected,

	/// <summary>The link dropped and the bounded retry sequence is running.</summary>
	Reconnecting,

	/// <summary>
	/// Terminal until the user retries: either the handshake failed or every reconnect attempt did.
	/// <see cref="IObdSession.StatusMessage"/> carries the reason to print next to the retry button.
	/// </summary>
	Failed,

	/// <summary>
	/// The user has not granted the Bluetooth runtime permission, so no connection was attempted.
	/// </summary>
	/// <remarks>
	/// Deliberately distinct from <see cref="Failed"/>. "The adapter would not answer" and "Android
	/// will not let us ask" need different screens: the first offers a retry, the second has to
	/// offer the permission prompt, and on API 34+ it also explains why the foreground service never
	/// started. Collapsing them into one state is what makes a user go hunting in system settings.
	/// </remarks>
	PermissionDenied,
}

/// <summary>
/// The single owner of the connection to the adapter for the whole process.
/// </summary>
/// <remarks>
/// Registered as a DI SINGLETON, because exactly one object may hold a half-duplex socket: two
/// sessions would interleave requests on the same RFCOMM channel and the ELM327 would answer both
/// with nonsense. View models therefore never touch an <see cref="IObdTransport"/>, a socket or a
/// <see cref="Elm327Connection"/> - they inject this and subscribe.
/// Nothing here is MAUI specific and nothing here is Rx: readings arrive through a plain event plus
/// a concurrent snapshot dictionary, so the implementation stays easy to reason about and the
/// Android foreground service can host the same object the UI is bound to.
/// </remarks>
public interface IObdSession
{
	ObdSessionState State { get; }

	/// <summary>Human readable detail for the current state - the retry button's subtitle.</summary>
	string? StatusMessage { get; }

	/// <summary>The car we believe we are talking to, once the profile store has been consulted.</summary>
	VehicleProfile? Profile { get; }

	/// <summary>The protocol the handshake settled on. A property of the CAR, never a constant.</summary>
	ObdProtocol Protocol { get; }

	/// <summary>The ATZ banner, e.g. "ELM327 v1.5".</summary>
	string? AdapterIdentifier { get; }

	/// <summary>Measured full-cycle polling rate, zero when nothing is being polled.</summary>
	double RefreshRateHz { get; }

	/// <summary>
	/// Mode 01 PIDs the CAR reported as supported, empty until the handshake has run.
	/// </summary>
	/// <remarks>
	/// This is the list the dashboard must filter its tiles against. The bench Espace supports
	/// neither 2F (fuel level) nor 42 (module voltage) nor 5C (oil temperature), and an empty tile
	/// for a parameter the car does not have looks exactly like a broken app.
	/// </remarks>
	IReadOnlyList<byte> SupportedPids { get; }

	/// <summary>The protocol-aware session, or null while disconnected. Read only: never poll it directly.</summary>
	IObdConnection? Connection { get; }

	/// <summary>True while the polling loop is running.</summary>
	bool IsPolling { get; }

	/// <summary>
	/// Parameters the polling loop dropped because this car answered "not supported" to them.
	/// </summary>
	/// <remarks>
	/// Distinct from <see cref="SupportedPids"/>, which is what the car's mode 01 bitmaps CLAIM.
	/// This is what actually happened on the wire, which on the bench Espace is the more reliable of
	/// the two. A tile for a parameter in this list should say "not available on this car"; a blank
	/// tile means "not polled yet", and the user must be able to tell the two apart.
	/// </remarks>
	IReadOnlyList<PidDefinition> UnsupportedPids { get; }

	/// <summary>
	/// The latest reading per PID, keyed by <see cref="PidDefinition.CommandHex"/> ("0105").
	/// </summary>
	/// <remarks>
	/// The event alone is not enough: a screen that opens half way through a cycle would show blank
	/// tiles until the loop came round again, which on six parameters at ~56 ms per request is up to
	/// a third of a second of emptiness on every navigation. The dictionary is live and thread safe,
	/// so a view model can seed itself from it and then keep up through
	/// <see cref="ReadingReceived"/>.
	/// </remarks>
	IReadOnlyDictionary<string, PidReading> LatestReadings { get; }

	/// <summary>Raised on every state transition, on whatever thread caused it.</summary>
	event EventHandler<ObdSessionState>? StateChanged;

	/// <summary>Raised once per reading, successful or not, on the polling loop's thread.</summary>
	event EventHandler<PidReading>? ReadingReceived;

	/// <summary>Raised per AT command of the handshake, so the connection screen can show it live.</summary>
	event EventHandler<InitializationStep>? InitializationProgress;

	/// <summary>
	/// Opens the transport, runs the handshake and leaves the session in
	/// <see cref="ObdSessionState.Connected"/> or <see cref="ObdSessionState.Failed"/>.
	/// </summary>
	/// <param name="kind">Which transport to resolve from the factory.</param>
	/// <param name="deviceAddress">The MAC of the paired adapter, or null to let the factory decide.</param>
	/// <param name="cancellationToken">Cancels the attempt; a cancelled attempt leaves nothing open.</param>
	/// <returns>True when the car answered the 0100 probe.</returns>
	Task<bool> ConnectAsync(ObdTransportKind kind, string? deviceAddress, CancellationToken cancellationToken);

	/// <summary>
	/// Stops polling, closes the link and stops the Android foreground host. Never throws.
	/// </summary>
	/// <remarks>
	/// No CancellationToken on purpose: a teardown that gives up half way leaves the adapter with a
	/// live RFCOMM socket that the next session cannot reopen.
	/// </remarks>
	Task DisconnectAsync();

	/// <summary>Replaces the polled set and starts the loop. Requires <see cref="ObdSessionState.Connected"/>.</summary>
	/// <param name="pids">The parameters to poll round robin.</param>
	/// <param name="cancellationToken">
	/// Cancels THIS CALL - the wait for the session's lifecycle gate - and nothing more. It does not
	/// bound the polling loop: the loop belongs to the session, which is the whole reason the session
	/// outlives every page. A page-scoped token is therefore safe to pass here and will NOT stop the
	/// dashboard when the page disappears; <see cref="StopPollingAsync"/> is what stops it.
	/// </param>
	Task StartPollingAsync(IEnumerable<PidDefinition> pids, CancellationToken cancellationToken);

	/// <summary>Stops the loop and waits for the request in flight. The link stays open.</summary>
	Task StopPollingAsync();

	/// <summary>The last reading for a parameter, without enumerating <see cref="LatestReadings"/>.</summary>
	bool TryGetLatestReading(PidDefinition definition, [MaybeNullWhen(false)] out PidReading reading);
}
