namespace CarDoc.Core.Obd;

/// <summary>
/// The dumb byte pipe to the ELM327 adapter. It knows nothing about OBD-II semantics: it writes a
/// command and hands back whatever text came back before the adapter prompt.
/// </summary>
/// <remarks>
/// Everything platform specific (Bluetooth Classic SPP on Android, a TCP socket, a replay of a
/// recorded bench session) lives behind this interface, which is the only way platform code is
/// allowed to enter CarDoc.Core.
/// The adapter is strictly half-duplex: implementations MUST serialise <see cref="SendAsync"/>,
/// because two overlapping requests corrupt the ELM327 receive buffer and the answers come back
/// interleaved or not at all.
/// </remarks>
public interface IObdTransport
{
	/// <summary>True while the underlying socket/stream is open.</summary>
	bool IsConnected { get; }

	/// <summary>Human readable name of the pipe, e.g. "OBDII (Bluetooth SPP)" or "Demo".</summary>
	string? Description { get; }

	Task ConnectAsync(CancellationToken cancellationToken);

	Task DisconnectAsync(CancellationToken cancellationToken);

	/// <summary>
	/// Writes <paramref name="command"/> VERBATIM, then reads until the '>' prompt and returns
	/// everything before it, prompt excluded.
	/// </summary>
	/// <remarks>
	/// The CALLER owns the terminator: <paramref name="command"/> arrives ALREADY terminated by a
	/// single CR (0x0D). The transport appends nothing, strips nothing and trims nothing - it writes
	/// exactly the bytes it was handed. Appending a second CR is not harmless: a bare CR on its own
	/// makes an ELM327 repeat the previous command, so a "helpful" transport silently doubles every
	/// request. <see cref="Elm327Connection.CommandTerminator"/> is where the CR comes from, which is
	/// what keeps the "bare CR, never CRLF" rule unit-testable in CarDoc.Core against a recording
	/// fake instead of only on a car.
	/// Two hardware facts are part of this contract and must not be "improved":
	/// a command is terminated by a BARE CR - sending CRLF makes the adapter go silent;
	/// a response ends at the '>' prompt character - never read by timeout and never line by line,
	/// because a single logical answer may arrive as several lines (multi-frame / multi-ECU).
	/// </remarks>
	Task<string> SendAsync(string command, CancellationToken cancellationToken);

	/// <summary>Raised with the new state whenever the pipe opens or drops.</summary>
	event EventHandler<bool>? ConnectionStateChanged;
}
