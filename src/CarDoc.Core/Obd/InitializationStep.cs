using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Obd;

/// <summary>
/// One AT command of the handshake, as it happened. The connection screen shows these live, which is
/// the only way a user (or we) can tell WHERE a handshake died.
/// </summary>
/// <param name="Command">The command as sent, without the terminating CR, e.g. "ATSP8".</param>
/// <param name="Response">The adapter answer with the '>' prompt stripped, or null when nothing came back.</param>
/// <param name="Success">Whether the step was accepted (typically an "OK" or a meaningful payload).</param>
/// <param name="Duration">Measured round trip; the bench adapter needs roughly 56 ms per request.</param>
public sealed record InitializationStep(string Command, string? Response, bool Success, TimeSpan Duration);

/// <summary>
/// The outcome of the whole ELM327 handshake.
/// </summary>
/// <param name="Success">True when the adapter is ready to answer OBD requests.</param>
/// <param name="Protocol">The protocol actually in use afterwards.</param>
/// <param name="AdapterIdentifier">The ATZ banner, e.g. "ELM327 v1.5".</param>
/// <param name="BatteryVoltage">The ATRV reading taken at the end of the handshake, if it was read.</param>
/// <param name="ProtocolTakenFromProfile">
/// True when ATSPn was forced from a stored vehicle profile, which skips the multi-second
/// "SEARCHING..." auto-detection. False means we had to arm ATSP0, let the 0100 probe trigger the
/// search, and only then ask ATDPN.
/// </param>
/// <param name="Steps">Every step in order, for the live log and for a bug report.</param>
/// <param name="FailureReason">Set only when <paramref name="Success"/> is false.</param>
public sealed record InitializationResult(
	bool Success,
	ObdProtocol Protocol,
	string? AdapterIdentifier,
	double? BatteryVoltage,
	bool ProtocolTakenFromProfile,
	IReadOnlyList<InitializationStep> Steps,
	string? FailureReason)
{
	public static InitializationResult Failed(
		string failureReason,
		IReadOnlyList<InitializationStep> steps,
		ObdProtocol protocol = ObdProtocol.Auto,
		string? adapterIdentifier = null) =>
		new(false, protocol, adapterIdentifier, null, false, steps, failureReason);

	public static InitializationResult Succeeded(
		ObdProtocol protocol,
		string? adapterIdentifier,
		double? batteryVoltage,
		bool protocolTakenFromProfile,
		IReadOnlyList<InitializationStep> steps) =>
		new(true, protocol, adapterIdentifier, batteryVoltage, protocolTakenFromProfile, steps, null);
}
