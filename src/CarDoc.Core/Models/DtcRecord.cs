namespace CarDoc.Core.Models;

/// <summary>Which trouble code list a code came from. The mode differs for each.</summary>
public enum DtcKind
{
	/// <summary>Mode 03: confirmed faults, the ones that light the MIL.</summary>
	Stored,

	/// <summary>Mode 07: seen once in the current or last drive cycle, not yet confirmed.</summary>
	Pending,

	/// <summary>Mode 0A: cleared by the ECU itself only, mode 04 cannot erase these.</summary>
	Permanent,
}

/// <summary>The system a code belongs to, taken from its first letter.</summary>
public enum DtcSystem
{
	/// <summary>P - engine and gearbox.</summary>
	Powertrain,

	/// <summary>C - brakes, steering, suspension.</summary>
	Chassis,

	/// <summary>B - body electronics.</summary>
	Body,

	/// <summary>U - bus and network communication.</summary>
	Network,
}

/// <summary>
/// One diagnostic trouble code as read from the car.
/// </summary>
/// <param name="Code">Canonical form, e.g. "P0301".</param>
/// <param name="Kind">Which list it came from; the same code can appear in more than one.</param>
/// <param name="Description">Resolved text, or an honest fallback for manufacturer-specific codes.</param>
/// <param name="System">Powertrain, chassis, body or network.</param>
/// <param name="IsManufacturerSpecific">
/// True when the second digit is 1 or 2, which means only the manufacturer knows what it means.
/// </param>
public sealed record DtcRecord(
	string Code,
	DtcKind Kind,
	string Description,
	DtcSystem System,
	bool IsManufacturerSpecific);

/// <summary>Maps a code list to the OBD-II service that reads it.</summary>
public static class DtcKindExtensions
{
	/// <summary>
	/// 03 stored, 07 pending, 0A permanent. Worth spelling out because 0A is easy to guess wrong
	/// (it is not 08) and because permanent codes ignore mode 04 entirely.
	/// </summary>
	public static byte ToMode(this DtcKind kind) => kind switch
	{
		DtcKind.Stored => 0x03,
		DtcKind.Pending => 0x07,
		DtcKind.Permanent => 0x0A,
		_ => 0x03,
	};
}
