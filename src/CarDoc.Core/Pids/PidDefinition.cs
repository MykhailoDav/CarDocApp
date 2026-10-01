namespace CarDoc.Core.Pids;

/// <summary>Grouping used by the parameter picker and by the dashboard presets.</summary>
public enum PidCategory
{
	Engine,
	FuelSystem,
	AirAndEmissions,
	Temperatures,
	Transmission,
	Other,
}

/// <summary>Where a measured value sits relative to the definition's thresholds.</summary>
public enum ValueZone
{
	Normal,
	Warning,
	Critical,
}

/// <summary>
/// Everything needed to request one standard OBD-II parameter and to turn its bytes into a number.
/// </summary>
/// <remarks>
/// <see cref="Decode"/> receives ONLY the payload bytes, with the mode echo and the PID echo already
/// stripped: for the bench answer "41 05 6A" it gets a single byte 0x6A and returns 106 - 40 = 66.
/// Records compare delegates and arrays by reference, so two definitions are equal only when they
/// share the same <see cref="Decode"/> instance; compare <see cref="CommandHex"/> in tests instead.
/// </remarks>
public sealed record PidDefinition
{
	/// <summary>Service byte, normally 0x01 for live data and 0x09 for vehicle information.</summary>
	public required byte Mode { get; init; }

	/// <summary>Parameter id inside the mode, e.g. 0x05 for coolant temperature.</summary>
	public required byte Pid { get; init; }

	/// <summary>Display name in Ukrainian, e.g. "Температура охолоджувальної рідини".</summary>
	public required string Name { get; init; }

	/// <summary>Short Ukrainian label for tiles and chart legends, e.g. "Охолодж. рідина".</summary>
	public required string ShortName { get; init; }

	/// <summary>Unit as shown to the user, e.g. "°C", "об/хв", "км/год", "%".</summary>
	public required string Unit { get; init; }

	/// <summary>How many payload bytes the ECU returns for this PID (A, B, C, D = 1..4).</summary>
	public required int ByteCount { get; init; }

	/// <summary>Formula from the ISO 15031 tables. Gets the stripped payload, returns the real value.</summary>
	public required Func<byte[], double> Decode { get; init; }

	/// <summary>Lower end of the physically possible range, for gauge scaling.</summary>
	public double Min { get; init; }

	/// <summary>Upper end of the physically possible range, for gauge scaling.</summary>
	public double Max { get; init; }

	public double? WarningLow { get; init; }

	public double? WarningHigh { get; init; }

	public double? CriticalLow { get; init; }

	public double? CriticalHigh { get; init; }

	public PidCategory Category { get; init; } = PidCategory.Other;

	/// <summary>True when this parameter makes sense on the main dashboard by default.</summary>
	public bool IsDashboardCandidate { get; init; }

	/// <summary>The request as the adapter wants it, e.g. "0105". Never add a space or a CR here.</summary>
	public string CommandHex => $"{Mode:X2}{Pid:X2}";

	/// <summary>
	/// Thresholds live in the definition so that no view, converter or style ever hardcodes them.
	/// Critical wins over warning, and a missing threshold simply never triggers.
	/// </summary>
	public ValueZone Evaluate(double value) => value switch
	{
		_ when CriticalLow is { } low && value <= low => ValueZone.Critical,
		_ when CriticalHigh is { } high && value >= high => ValueZone.Critical,
		_ when WarningLow is { } low && value <= low => ValueZone.Warning,
		_ when WarningHigh is { } high && value >= high => ValueZone.Warning,
		_ => ValueZone.Normal,
	};
}

/// <summary>
/// One measurement of one parameter, successful or not.
/// </summary>
/// <param name="Definition">The parameter that was asked for.</param>
/// <param name="Value">The decoded value, or null when the read failed or the PID is unsupported.</param>
/// <param name="RawBytes">The stripped payload, kept for the raw log and for OEM reverse engineering.</param>
/// <param name="IsSupported">False only when the car explicitly does not support this PID.</param>
/// <param name="Error">Set when the exchange failed; <see cref="Value"/> is then null.</param>
/// <param name="Latency">Measured round trip, which is what the honest refresh rate is computed from.</param>
public sealed record PidReading(
	PidDefinition Definition,
	double? Value,
	byte[] RawBytes,
	bool IsSupported,
	string? Error,
	TimeSpan Latency)
{
	public bool IsSuccess => Value.HasValue && Error is null;

	/// <summary>Zone of the current value; unreadable parameters are reported as normal, not critical.</summary>
	public ValueZone Zone => Value is { } value ? Definition.Evaluate(value) : ValueZone.Normal;

	public static PidReading Success(PidDefinition definition, double value, byte[] rawBytes, TimeSpan latency) =>
		new(definition, value, rawBytes, true, null, latency);

	/// <summary>The car answered "not supported": stop polling this one.</summary>
	public static PidReading Unsupported(PidDefinition definition) =>
		new(definition, null, [], false, null, TimeSpan.Zero);

	/// <summary>The exchange failed. Support is left as true because a failure proves nothing about it.</summary>
	public static PidReading Failed(PidDefinition definition, string error, TimeSpan latency) =>
		new(definition, null, [], true, error, latency);
}
