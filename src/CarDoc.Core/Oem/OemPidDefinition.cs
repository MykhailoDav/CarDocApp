using System.Text.Json.Serialization;
using CarDoc.Core.Pids;

namespace CarDoc.Core.Oem;

/// <summary>
/// A non-standard, manufacturer-specific parameter: everything the standard mode 01 tables do not
/// contain but that the ECU will still answer to, such as Renault's UDS identifiers on 7E1.
/// </summary>
/// <remarks>
/// These definitions are DATA, discovered by the PID scanner and stored in JSON, never hardcoded in
/// C#. They are unverified by construction: a car may answer a 22 xxxx request with a plausible
/// looking number that means something else entirely, so the UI must present them as experimental.
/// </remarks>
public sealed record OemPidDefinition
{
	/// <summary>Stable id used in a vehicle profile, e.g. "renault.7e1.2221c4".</summary>
	public required string Id { get; init; }

	/// <summary>Manufacturer this definition was captured on, e.g. "Renault".</summary>
	public required string Manufacturer { get; init; }

	/// <summary>Optional VIN prefix filter, e.g. "VF1", so definitions are not offered to other cars.</summary>
	public string? VinPrefix { get; init; }

	/// <summary>
	/// The ECU to talk to, e.g. "7E1". Sent with ATSH; remember that an ATCRA filter must be cleared
	/// with a bare "ATCRA" afterwards or the engine ECU on 7E8 disappears.
	/// </summary>
	public required string EcuHeader { get; init; }

	/// <summary>0x21 (manufacturer specific local identifier) or 0x22 (UDS ReadDataByIdentifier).</summary>
	public required byte Service { get; init; }

	/// <summary>Identifier bytes as text, e.g. "F1 90" for service 0x22 or "01" for service 0x21.</summary>
	public required string PidHex { get; init; }

	/// <summary>Where the value starts inside the payload, after the service and identifier echo.</summary>
	public int ByteOffset { get; init; }

	/// <summary>How many bytes the value occupies.</summary>
	public int ByteCount { get; init; } = 1;

	/// <summary>A tiny expression over the payload bytes A, B, C, D, e.g. "((A*256)+B)/4".</summary>
	public string Formula { get; init; } = "A";

	/// <summary>Applied after <see cref="Formula"/>: value = formula * Scale + Offset.</summary>
	public double Scale { get; init; } = 1d;

	/// <summary>Applied after <see cref="Scale"/>; for temperatures this is typically -40.</summary>
	public double Offset { get; init; }

	/// <summary>Display name, Ukrainian like the standard catalog.</summary>
	public required string Name { get; init; }

	public string Unit { get; init; } = string.Empty;

	public double Min { get; init; }

	public double Max { get; init; }

	public PidCategory Category { get; init; } = PidCategory.Other;

	/// <summary>A dial on the dashboard, re-read every few seconds, instead of a row on the OEM tab.</summary>
	public bool Dashboard { get; init; }

	/// <summary>The caption under the dial; <see cref="Name"/> when absent.</summary>
	public string? ShortName { get; init; }

	/// <summary>Where the dial turns amber. Null: no warning zone.</summary>
	public double? WarningHigh { get; init; }

	/// <summary>Where the dial turns red. Null: no critical zone.</summary>
	public double? CriticalHigh { get; init; }

	/// <summary>
	/// Compiled from <see cref="Formula"/> when the definition is loaded; null until then. Not
	/// serialised - a delegate cannot round trip through JSON.
	/// </summary>
	[JsonIgnore]
	public Func<byte[], double>? Decoder { get; init; }

	/// <summary>The request as the adapter wants it, e.g. "22F190". Spaces in PidHex are ignored.</summary>
	public string CommandHex => $"{Service:X2}{PidHex.Replace(" ", string.Empty, StringComparison.Ordinal)}";
}
