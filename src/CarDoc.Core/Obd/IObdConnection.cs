using CarDoc.Core.Models;
using CarDoc.Core.Pids;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Obd;

/// <summary>
/// The protocol-aware session on top of <see cref="IObdTransport"/>: it owns the ELM327 handshake,
/// turns commands into typed answers and keeps every exchange serialised.
/// </summary>
/// <remarks>
/// Ordering rules that cost real bench time to learn:
/// ATZ resets EVERYTHING (echo, headers, ATSH, ATCRA and the selected protocol), so it must come
/// first and every other setting has to be re-applied after it;
/// a header filter set with "ATCRA 7E9" silently hides the engine ECU, which answers from 7E8, and
/// every 01xx then looks like NO DATA - always clear it again with a BARE "ATCRA".
/// </remarks>
public interface IObdConnection : IObdExchange
{
	bool IsConnected { get; }

	/// <summary>The protocol in use. A property of the CAR, never a constant.</summary>
	ObdProtocol Protocol { get; }

	/// <summary>The ATZ banner, e.g. "ELM327 v1.5".</summary>
	string? AdapterIdentifier { get; }

	/// <summary>Fires once per handshake step so the UI can show the AT log while it happens.</summary>
	event EventHandler<InitializationStep>? InitializationProgress;

	/// <summary>
	/// Runs the handshake. When <paramref name="profile"/> carries a known protocol we force ATSPn
	/// directly and skip auto-detection; otherwise ATSP0 arms detection, the 0100 probe makes the
	/// adapter actually search, and only THEN does ATDPN report the digit - which the caller is
	/// expected to persist into the profile.
	/// </summary>
	Task<InitializationResult> InitializeAsync(VehicleProfile? profile, CancellationToken cancellationToken);

	/// <summary>
	/// Runs <paramref name="body"/> as ONE uninterruptible exchange with the adapter.
	/// </summary>
	/// <remarks>
	/// The half-duplex gate is taken once, for the whole body, and released when it returns or
	/// throws. This is what makes an ADDRESSED sequence safe: "ATSH 7E1", the flow control triple,
	/// the request and the closing bare "ATCRA" belong together, and a PID read that landed between
	/// any two of them would either be answered while the adapter is addressed to another module or
	/// - far worse - run with that module's receive filter still in place and come back NO DATA.
	/// <para>
	/// The body must talk through the <see cref="IObdExchange"/> it is handed and must not fan out:
	/// exclusivity is per call chain. Calling back into the connection from the same chain is safe,
	/// the gate is not taken twice; handing work to another thread is not.
	/// </para>
	/// </remarks>
	Task<T> RunExclusiveAsync<T>(
		Func<IObdExchange, CancellationToken, Task<T>> body,
		CancellationToken cancellationToken);

	/// <summary>Reads one PID and decodes it with the definition's own formula.</summary>
	Task<PidReading> ReadPidAsync(PidDefinition pid, CancellationToken cancellationToken);

	/// <summary>
	/// Walks the support bitmaps of a mode (0100, 0120, 0140 ...) and returns the supported PIDs.
	/// Each bitmap's last bit means "a further range exists"; when it is clear the walk must stop,
	/// otherwise the loop never terminates.
	/// </summary>
	Task<IReadOnlyList<byte>> ReadSupportedPidsAsync(byte mode, CancellationToken cancellationToken);

	/// <summary>Reads mode 03 (stored), 07 (pending) or 0A (permanent) trouble codes.</summary>
	Task<IReadOnlyList<DtcRecord>> ReadDtcsAsync(DtcKind kind, CancellationToken cancellationToken);

	/// <summary>Mode 04. Also clears freeze frame data and turns the MIL off.</summary>
	Task<bool> ClearDtcsAsync(CancellationToken cancellationToken);

	/// <summary>Mode 09 PID 02. Null when the car does not report a VIN.</summary>
	Task<string?> ReadVinAsync(CancellationToken cancellationToken);

	/// <summary>Mode 09 PID 04, the calibration identifier of the engine ECU.</summary>
	Task<string?> ReadCalibrationIdAsync(CancellationToken cancellationToken);

	/// <summary>
	/// ATRV. This is measured by the ADAPTER on its own supply pin, not read from the ECU, so it
	/// works even on cars that do not support PID 0142.
	/// </summary>
	Task<double?> ReadBatteryVoltageAsync(CancellationToken cancellationToken);
}
