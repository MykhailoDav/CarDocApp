using CarDoc.Core.Dtc;
using CarDoc.Core.Obd;

namespace CarDoc.Core.Oem;

/// <summary>Outcome class of a UDS exchange. Keep these four apart; they mean very different things.</summary>
public enum UdsResultKind
{
	/// <summary>A positive answer (service + 0x40) with a payload.</summary>
	Data,

	/// <summary>The ECU answered 7F. It EXISTS and it refused - this is not silence.</summary>
	NegativeResponse,

	/// <summary>Nothing answered: no such ECU at this header, or it ignores this identifier.</summary>
	NoData,

	/// <summary>The adapter or the link failed; the request never reached the bus.</summary>
	TransportError,
}

/// <summary>
/// The result of one <see cref="IUdsClient.ReadByIdentifierAsync"/> call.
/// </summary>
/// <param name="Kind">See <see cref="UdsResultKind"/>.</param>
/// <param name="Data">Payload with the service and identifier echo stripped; empty unless Kind is Data.</param>
/// <param name="Negative">The refusal, set only when Kind is <see cref="UdsResultKind.NegativeResponse"/>.</param>
/// <param name="EcuHeader">The header that was addressed, e.g. "7E1".</param>
/// <param name="RawText">Untouched adapter text, which is the only evidence a scanner report can show.</param>
public sealed record UdsResult(
	UdsResultKind Kind,
	byte[] Data,
	NegativeResponse? Negative,
	string EcuHeader,
	string RawText)
{
	public bool IsSuccess => Kind == UdsResultKind.Data;

	/// <summary>
	/// True when an ECU answered at all. A negative response counts: it is proof the address is
	/// populated, which is exactly what the ECU probe is looking for.
	/// </summary>
	public bool EcuResponded => Kind is UdsResultKind.Data or UdsResultKind.NegativeResponse;

	public static UdsResult FromData(byte[] data, string ecuHeader, string rawText) =>
		new(UdsResultKind.Data, data, null, ecuHeader, rawText);

	public static UdsResult FromNegative(NegativeResponse negative, string ecuHeader, string rawText) =>
		new(UdsResultKind.NegativeResponse, [], negative, ecuHeader, rawText);

	public static UdsResult NoData(string ecuHeader, string rawText) =>
		new(UdsResultKind.NoData, [], null, ecuHeader, rawText);

	public static UdsResult TransportError(string ecuHeader, string rawText) =>
		new(UdsResultKind.TransportError, [], null, ecuHeader, rawText);
}

/// <summary>
/// What one address said when it was probed.
/// </summary>
/// <param name="Header">The CAN header probed, e.g. "7E1".</param>
/// <param name="Responded">True when anything came back, including a refusal.</param>
/// <param name="AnsweredNegatively">True when the answer was 7F: the ECU is there but said no.</param>
/// <param name="RawText">The adapter text, kept for the scanner report.</param>
public sealed record EcuProbeResult(string Header, bool Responded, bool AnsweredNegatively, string? RawText);

/// <summary>
/// A thin UDS shim over <see cref="IObdConnection"/> for manufacturer-specific reads.
/// </summary>
/// <remarks>
/// Implementations must set the target header with ATSH before the request and restore the previous
/// header afterwards, and must never leave an ATCRA receive filter behind: a stale "ATCRA 7E9" hides
/// the engine ECU on 7E8 and makes every standard 01xx request look like NO DATA.
/// </remarks>
public interface IUdsClient
{
	/// <param name="ecuHeader">Target ECU, e.g. "7E1".</param>
	/// <param name="service">0x21 or 0x22.</param>
	/// <param name="pid">Identifier bytes, e.g. [0xF1, 0x90].</param>
	Task<UdsResult> ReadByIdentifierAsync(string ecuHeader, byte service, byte[] pid, CancellationToken cancellationToken);

	/// <summary>Probes each header in order (never in parallel - the adapter is half-duplex).</summary>
	Task<IReadOnlyList<EcuProbeResult>> ProbeEcusAsync(IEnumerable<string> headers, CancellationToken cancellationToken);

	/// <summary>
	/// Reads trouble codes from modules that standard OBD-II cannot see, via UDS service 0x19.
	/// </summary>
	/// <remarks>
	/// Modes 03/07/0A are an EMISSIONS interface. A module that plays no part in emissions
	/// monitoring - ABS, airbag, body control, power steering, the instrument cluster itself - is
	/// under no obligation to answer them, and most do not. So a car can show warning lamps on the
	/// dashboard while mode 03 honestly reports no faults: the lamps are lit by modules that were
	/// never asked. This walks the given addresses and asks each one directly.
	/// A module that answers 7F is NOT an error: it exists and refused this particular request,
	/// which is still proof it is there. Only silence means nothing is at that address.
	/// </remarks>
	/// <param name="ecuHeaders">Addresses to interrogate, e.g. 7E0..7E7.</param>
	/// <param name="statusMask">
	/// ISO 14229 status mask. 0xFF asks for every code the module holds, which is what a
	/// diagnostic sweep wants; a narrower mask such as 0x08 returns confirmed faults only.
	/// </param>
	Task<IReadOnlyList<UdsDtc>> ReadExtendedDtcsAsync(
		IEnumerable<string> ecuHeaders,
		byte statusMask,
		CancellationToken cancellationToken);
}
