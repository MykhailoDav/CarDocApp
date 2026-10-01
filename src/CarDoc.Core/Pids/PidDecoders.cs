using System.Runtime.CompilerServices;

namespace CarDoc.Core.Pids;

/// <summary>
/// The ISO 15031-5 / SAE J1979 conversion formulas for the standard mode 01 parameters.
/// </summary>
/// <remarks>
/// Every function here is PURE: it takes the payload of one answer and returns a number, and it
/// touches no state whatsoever. The payload is what is left AFTER the mode echo and the PID echo have
/// been stripped, so the bench answer "41 05 6A" reaches <see cref="TemperatureC"/> as a single byte
/// 0x6A and comes back as 66 °C.
/// The formulas keep the traditional A, B, C, D letter names of the ISO tables, where A is data[0],
/// B is data[1] and so on - that is how every OBD reference prints them, and renaming them would make
/// the code impossible to check against the standard.
/// Every function validates its length instead of trusting the frame. This matters more than it
/// looks: a truncated CAN answer that silently decoded to 0 would show the driver a perfectly
/// plausible 0 °C coolant or 0 rpm, and a believable wrong number is far worse than an exception.
/// </remarks>
public static class PidDecoders
{
	/// <summary>
	/// A*100/255, the classic percentage byte: engine load, throttle position, pedal position,
	/// fuel tank level. 0x00 is 0 % and 0xFF is exactly 100 %.
	/// </summary>
	public static double Percent(byte[] data)
	{
		Require(data, 1);
		return data[0] * 100.0 / 255.0;
	}

	/// <summary>
	/// A-40: every one-byte temperature in mode 01 uses the same -40 offset, which is what lets a
	/// single byte cover -40 °C to 215 °C. Bench check: 0x6A = 106, 106 - 40 = 66 °C.
	/// </summary>
	public static double TemperatureC(byte[] data)
	{
		Require(data, 1);
		return data[0] - 40.0;
	}

	/// <summary>
	/// A/1.28-100: fuel trim in percent, where 0x80 (128) is the neutral "no correction" point.
	/// The range is -100 % (0x00) to +99.21875 % (0xFF); a real engine stays within a few percent.
	/// </summary>
	public static double FuelTrim(byte[] data)
	{
		Require(data, 1);
		return (data[0] / 1.28) - 100.0;
	}

	/// <summary>A*3: fuel pressure in kPa, gauge, relative to atmosphere. 0..765 kPa.</summary>
	public static double FuelPressureKpa(byte[] data)
	{
		Require(data, 1);
		return data[0] * 3.0;
	}

	/// <summary>
	/// A: an absolute pressure in kPa that needs no scaling at all - intake manifold pressure (0B)
	/// and barometric pressure (33). Kept as its own named formula so the catalog reads honestly.
	/// </summary>
	public static double PressureKpa(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>A: vehicle speed in km/h, straight from the byte. Bench check: 0x46 = 70 km/h.</summary>
	public static double SpeedKmh(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>
	/// A/2-64: ignition timing advance in crankshaft degrees before TDC, cylinder 1.
	/// 0x00 is -64° (retarded), 0x80 is 0° and 0xFF is +63.5°.
	/// </summary>
	public static double TimingAdvance(byte[] data)
	{
		Require(data, 1);
		return (data[0] / 2.0) - 64.0;
	}

	/// <summary>
	/// (256A+B)/4: engine speed. The quarter-rpm resolution is why the raw word is four times the
	/// rpm - forgetting the /4 is the single most common OBD bug.
	/// Bench check: "41 0C 1A F8" -> (256*26 + 248)/4 = 6904/4 = 1726 rpm.
	/// </summary>
	public static double Rpm(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) / 4.0;
	}

	/// <summary>(256A+B)/100: mass air flow in grams per second, 0..655.35 g/s.</summary>
	public static double MafGramsPerSecond(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) / 100.0;
	}

	/// <summary>
	/// 256A+B: the plain unscaled 16 bit word, used by every counter in mode 01 - run time in
	/// seconds, distance in km, time in minutes. 0..65535.
	/// </summary>
	public static double Word(byte[] data)
	{
		Require(data, 2);
		return (256.0 * data[0]) + data[1];
	}

	/// <summary>
	/// (256A+B)*0.079: fuel rail pressure relative to manifold vacuum, in kPa. The odd 0.079 factor
	/// is straight out of the standard, not a typo. 0..5177.265 kPa.
	/// </summary>
	public static double FuelRailPressureKpa(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) * 0.079;
	}

	/// <summary>
	/// (256A+B)*10: fuel rail gauge pressure for diesel and direct injection, in kPa. The huge range
	/// (0..655350 kPa) is deliberate - a common rail diesel such as the bench 2.0 dCi runs at
	/// 25000..180000 kPa (250..1800 bar).
	/// </summary>
	public static double FuelRailGaugePressureKpa(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) * 10.0;
	}

	/// <summary>
	/// (256A+B)/1000: the supply voltage the control module sees, in volts. Note this is the ECU's
	/// own measurement, unlike the adapter's ATRV reading, and plenty of cars (the bench Espace
	/// included) do not support it at all.
	/// </summary>
	public static double ControlModuleVoltage(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) / 1000.0;
	}

	/// <summary>
	/// (256A+B)*100/255: the two-byte percentage used by absolute load value. Its range goes far
	/// beyond 100 % (up to 25700 %) because absolute load is normalised against naturally aspirated
	/// air mass, and a turbocharged engine happily exceeds that reference.
	/// </summary>
	public static double WordPercent(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) * 100.0 / 255.0;
	}

	/// <summary>
	/// (256A+B)/32768: commanded air-fuel equivalence ratio (lambda). 0x8000 is exactly 1.00, i.e.
	/// the stoichiometric mixture; the maximum is 65535/32768 = 1.999969482421875, not 2, and the
	/// catalog's gauge Max for PID 44 says the same number.
	/// </summary>
	public static double EquivalenceRatio(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) / 32768.0;
	}

	/// <summary>(256A+B)/20: engine fuel rate in litres per hour, 0..3276.75 L/h.</summary>
	public static double FuelRateLitersPerHour(byte[] data)
	{
		Require(data, 2);
		return ((256.0 * data[0]) + data[1]) / 20.0;
	}

	/// <summary>
	/// PID 01 byte A, lower 7 bits: how many confirmed trouble codes the ECU has stored.
	/// </summary>
	/// <remarks>
	/// PID 01 is a four byte BITFIELD (MIL flag plus the readiness monitor matrix), so there is no
	/// single "value" for it. The DTC count is the one genuinely numeric field in it, and it is the
	/// one the dashboard can show, so that is what the catalog decodes. The MIL flag lives in the top
	/// bit of the same byte and is exposed separately by <see cref="MonitorStatusMilOn"/>; the
	/// readiness monitors in bytes B, C and D are deliberately NOT invented into a number here.
	/// All four bytes are still required, because a shorter frame is a corrupt frame.
	/// </remarks>
	public static double MonitorStatusDtcCount(byte[] data)
	{
		Require(data, 4);
		return data[0] & 0x7F;
	}

	/// <summary>
	/// PID 01 byte A, bit 7: 1 when the Check Engine lamp is commanded on, 0 when it is off.
	/// </summary>
	/// <remarks>
	/// Returned as a double so it shares the <see cref="PidDefinition.Decode"/> shape, even though it
	/// is a flag. A lit MIL and a non-zero DTC count usually travel together, but not always: mode 0A
	/// permanent codes can keep the lamp on after mode 03 has been cleared.
	/// </remarks>
	public static double MonitorStatusMilOn(byte[] data)
	{
		Require(data, 4);
		return (data[0] & 0x80) != 0 ? 1.0 : 0.0;
	}

	/// <summary>
	/// PID 03 byte A: the fuel system 1 status as the raw standard code (1 = open loop, engine cold,
	/// 2 = closed loop on the oxygen sensor, 4 = open loop under load or deceleration,
	/// 8 = open loop after a detected fault, 16 = closed loop with a faulty sensor).
	/// </summary>
	/// <remarks>
	/// ONE byte is required, not two. The standard frame reports both fuel systems, A for system 1
	/// and B for system 2, but an ECU with a single bank legitimately answers with byte A alone -
	/// demanding B would turn every reading from such a car into a permanently failed parameter.
	/// Only A is decoded either way, because a single PidDefinition carries a single number and
	/// inventing a combined value would mean nothing. Byte B, when the ECU sends it, stays in
	/// <see cref="PidReading.RawBytes"/> for anyone who needs it.
	/// </remarks>
	public static double FuelSystemStatus(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>
	/// PID 12 byte A: secondary air system status as its raw standard code (1 = upstream,
	/// 2 = downstream of the catalyst, 4 = off or to the atmosphere, 8 = on for diagnostics).
	/// </summary>
	public static double SecondaryAirStatus(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>
	/// PID 13 (or 1D) byte A: the bitmask of oxygen sensors physically present, one bit per sensor
	/// position. Returned as the raw number - a bitmask has no meaningful scaling, and turning it
	/// into a sensor count would throw away which positions are populated.
	/// </summary>
	public static double OxygenSensorsPresent(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>
	/// PID 1C byte A: the OBD standard this vehicle conforms to, as its raw code. European cars
	/// typically answer 6 (EOBD) and American ones 1 (OBD-II as defined by CARB).
	/// </summary>
	public static double ObdStandard(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>
	/// PID 51 byte A: fuel type as its raw standard code (1 = petrol, 4 = diesel, 8 = electric,
	/// and so on). The bench Espace is a 2.0 dCi, i.e. code 4 when it answers at all.
	/// </summary>
	public static double FuelType(byte[] data)
	{
		Require(data, 1);
		return data[0];
	}

	/// <summary>
	/// The length guard shared by every formula above.
	/// </summary>
	/// <remarks>
	/// <see cref="CallerMemberNameAttribute"/> puts the name of the formula that refused the frame
	/// into the message, which is what makes a bad answer diagnosable from a log alone. Extra trailing
	/// bytes are tolerated on purpose: some ECUs pad a CAN frame to 8 bytes, and the formula only ever
	/// reads the leading ones.
	/// </remarks>
	static void Require(byte[] data, int required, [CallerMemberName] string formula = "")
	{
		if (data is null)
		{
			throw new ArgumentNullException(
				nameof(data),
				$"{formula} needs {required} payload byte(s) but no payload was given at all.");
		}

		if (data.Length < required)
		{
			throw new ArgumentException(
				$"{formula} needs {required} payload byte(s) but the frame carried {data.Length}. " +
				"A truncated answer must never decode to a plausible looking number.",
				nameof(data));
		}
	}
}
