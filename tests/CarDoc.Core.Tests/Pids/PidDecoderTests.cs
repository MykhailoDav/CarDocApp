using CarDoc.Core.Pids;

namespace CarDoc.Core.Tests.Pids;

/// <summary>
/// One test per ISO 15031-5 formula, with the arithmetic written out in a comment so that a reviewer
/// can check the expectation against the standard without running anything.
/// </summary>
/// <remarks>
/// The three fixtures marked "bench" are verbatim answers recorded from the real adapter (FNIRSI
/// ELM327 v1.5) on the real car (Renault Grand Espace IV 2010, 2.0 dCi). They are the ground truth of
/// this whole layer: if one of them ever changes, the change is a bug, not a new requirement.
/// Every formula also gets its 0x00 / 0xFF (or 0x0000 / 0xFFFF) boundary, because the ends of the
/// range are where an off-by-one in the scaling actually shows up, and a truncated-frame test,
/// because a short frame must throw rather than quietly decode to a believable 0.
/// </remarks>
public sealed class PidDecoderTests
{
	// ---------------------------------------------------------------------------------------------
	// Bench fixtures: recorded on the car, non-negotiable.
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void TemperatureC_BenchCoolantAnswer_Is66Degrees()
	{
		// "41 05 6A" -> payload [0x6A]; 0x6A = 106; 106 - 40 = 66 °C.
		byte[] payload = [0x6A];

		PidDecoders.TemperatureC(payload).Should().BeApproximately(66d, 0.001d);
	}

	[Fact]
	public void Rpm_BenchAnswer_Is1726Rpm()
	{
		// "41 0C 1A F8" -> payload [0x1A, 0xF8]; (256 * 26 + 248) / 4 = 6904 / 4 = 1726 rpm.
		byte[] payload = [0x1A, 0xF8];

		PidDecoders.Rpm(payload).Should().BeApproximately(1726d, 0.001d);
	}

	[Fact]
	public void SpeedKmh_BenchAnswer_Is70KilometresPerHour()
	{
		// "41 0D 46" -> payload [0x46]; 0x46 = 70 km/h, no scaling at all.
		byte[] payload = [0x46];

		PidDecoders.SpeedKmh(payload).Should().BeApproximately(70d, 0.001d);
	}

	// ---------------------------------------------------------------------------------------------
	// One-byte formulas, each with both boundaries.
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void Percent_AtZero_IsZero()
	{
		// 0 * 100 / 255 = 0 %.
		byte[] payload = [0x00];

		PidDecoders.Percent(payload).Should().BeApproximately(0d, 0.000001d);
	}

	[Fact]
	public void Percent_AtMax_IsExactlyOneHundred()
	{
		// 255 * 100 / 255 = 100 % exactly - the divisor is 255, not 256, which is the whole point.
		byte[] payload = [0xFF];

		PidDecoders.Percent(payload).Should().Be(100d);
	}

	[Fact]
	public void Percent_AtHalfOfTheByte_IsJustOverFifty()
	{
		// 128 * 100 / 255 = 12800 / 255 = 50.19607843137255 %; NOT 50 %, because the scale ends at 255.
		byte[] payload = [0x80];

		PidDecoders.Percent(payload).Should().BeApproximately(50.19607843137255d, 0.000001d);
	}

	[Fact]
	public void TemperatureC_AtZero_IsMinus40()
	{
		// 0 - 40 = -40 °C, the bottom of every one-byte temperature in mode 01.
		byte[] payload = [0x00];

		PidDecoders.TemperatureC(payload).Should().BeApproximately(-40d, 0.001d);
	}

	[Fact]
	public void TemperatureC_AtMax_Is215()
	{
		// 255 - 40 = 215 °C.
		byte[] payload = [0xFF];

		PidDecoders.TemperatureC(payload).Should().BeApproximately(215d, 0.001d);
	}

	[Fact]
	public void FuelTrim_AtZero_IsMinusOneHundredPercent()
	{
		// 0 / 1.28 - 100 = -100 %.
		byte[] payload = [0x00];

		PidDecoders.FuelTrim(payload).Should().BeApproximately(-100d, 0.000001d);
	}

	[Fact]
	public void FuelTrim_AtNeutralByte_IsZeroPercent()
	{
		// 128 / 1.28 - 100 = 100 - 100 = 0 %: 0x80 is the "ECU is not correcting anything" point.
		byte[] payload = [0x80];

		PidDecoders.FuelTrim(payload).Should().BeApproximately(0d, 0.000001d);
	}

	[Fact]
	public void FuelTrim_AtMax_Is99Point21875Percent()
	{
		// 255 / 1.28 - 100 = 199.21875 - 100 = 99.21875 %. Note it is not +100 %: the scale is
		// asymmetric, which is exactly the kind of detail a "roughly right" formula would lose.
		byte[] payload = [0xFF];

		PidDecoders.FuelTrim(payload).Should().BeApproximately(99.21875d, 0.000001d);
	}

	[Fact]
	public void FuelPressureKpa_AtZero_IsZero()
	{
		// 0 * 3 = 0 kPa.
		byte[] payload = [0x00];

		PidDecoders.FuelPressureKpa(payload).Should().BeApproximately(0d, 0.001d);
	}

	[Fact]
	public void FuelPressureKpa_AtMax_Is765()
	{
		// 255 * 3 = 765 kPa.
		byte[] payload = [0xFF];

		PidDecoders.FuelPressureKpa(payload).Should().BeApproximately(765d, 0.001d);
	}

	[Fact]
	public void PressureKpa_IsTheByteItself()
	{
		// 0x64 = 100 kPa, i.e. roughly atmospheric pressure in the intake manifold with the key on.
		byte[] payload = [0x64];

		PidDecoders.PressureKpa(payload).Should().BeApproximately(100d, 0.001d);
	}

	[Fact]
	public void PressureKpa_AtBoundaries_Is0And255()
	{
		byte[] zero = [0x00];
		byte[] max = [0xFF];

		PidDecoders.PressureKpa(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.PressureKpa(max).Should().BeApproximately(255d, 0.001d);
	}

	[Fact]
	public void SpeedKmh_AtBoundaries_Is0And255()
	{
		// The single byte is why no OBD-II car can report more than 255 km/h.
		byte[] zero = [0x00];
		byte[] max = [0xFF];

		PidDecoders.SpeedKmh(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.SpeedKmh(max).Should().BeApproximately(255d, 0.001d);
	}

	[Fact]
	public void TimingAdvance_AtZero_IsMinus64Degrees()
	{
		// 0 / 2 - 64 = -64°, i.e. fully retarded.
		byte[] payload = [0x00];

		PidDecoders.TimingAdvance(payload).Should().BeApproximately(-64d, 0.001d);
	}

	[Fact]
	public void TimingAdvance_AtNeutralByte_IsZeroDegrees()
	{
		// 128 / 2 - 64 = 64 - 64 = 0°.
		byte[] payload = [0x80];

		PidDecoders.TimingAdvance(payload).Should().BeApproximately(0d, 0.001d);
	}

	[Fact]
	public void TimingAdvance_AtMax_Is63Point5Degrees()
	{
		// 255 / 2 - 64 = 127.5 - 64 = 63.5°.
		byte[] payload = [0xFF];

		PidDecoders.TimingAdvance(payload).Should().BeApproximately(63.5d, 0.001d);
	}

	[Fact]
	public void SecondaryAirStatus_ReturnsTheRawStandardCode()
	{
		// 0x04 = "off or pumping to the atmosphere"; a status code must not be scaled.
		byte[] payload = [0x04];

		PidDecoders.SecondaryAirStatus(payload).Should().BeApproximately(4d, 0.001d);
	}

	[Fact]
	public void OxygenSensorsPresent_ReturnsTheRawBitmask()
	{
		// 0x33 = 0b0011_0011 = 51: sensors 1 and 2 on both banks. Turning the mask into a count
		// would throw away which positions are populated, so the raw number is what we report.
		byte[] payload = [0x33];

		PidDecoders.OxygenSensorsPresent(payload).Should().BeApproximately(51d, 0.001d);
	}

	[Fact]
	public void ObdStandard_ForAEuropeanCar_IsSix()
	{
		// 0x06 = EOBD, which is what a European car such as the bench Espace reports.
		byte[] payload = [0x06];

		PidDecoders.ObdStandard(payload).Should().BeApproximately(6d, 0.001d);
	}

	[Fact]
	public void FuelType_ForADiesel_IsFour()
	{
		// 0x04 = diesel, matching the bench 2.0 dCi.
		byte[] payload = [0x04];

		PidDecoders.FuelType(payload).Should().BeApproximately(4d, 0.001d);
	}

	// ---------------------------------------------------------------------------------------------
	// Two-byte formulas, each with both boundaries.
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void Rpm_AtZero_IsZero()
	{
		// (256 * 0 + 0) / 4 = 0 rpm - engine stopped.
		byte[] payload = [0x00, 0x00];

		PidDecoders.Rpm(payload).Should().BeApproximately(0d, 0.001d);
	}

	[Fact]
	public void Rpm_AtMax_Is16383Point75()
	{
		// (256 * 255 + 255) / 4 = 65535 / 4 = 16383.75 rpm. The quarter is real: the PID has
		// 0.25 rpm resolution, which is why the raw word is four times the rpm.
		byte[] payload = [0xFF, 0xFF];

		PidDecoders.Rpm(payload).Should().BeApproximately(16383.75d, 0.001d);
	}

	[Fact]
	public void MafGramsPerSecond_AtATypicalIdleValue_Is5()
	{
		// (256 * 1 + 244) / 100 = 500 / 100 = 5.00 g/s.
		byte[] payload = [0x01, 0xF4];

		PidDecoders.MafGramsPerSecond(payload).Should().BeApproximately(5d, 0.001d);
	}

	[Fact]
	public void MafGramsPerSecond_AtBoundaries_Is0And655Point35()
	{
		// 0 / 100 = 0 g/s; 65535 / 100 = 655.35 g/s.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.MafGramsPerSecond(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.MafGramsPerSecond(max).Should().BeApproximately(655.35d, 0.001d);
	}

	[Fact]
	public void Word_IsTheUnscaledSixteenBitValue()
	{
		// 256 * 14 + 16 = 3584 + 16 = 3600, e.g. one hour of engine run time in seconds.
		byte[] payload = [0x0E, 0x10];

		PidDecoders.Word(payload).Should().BeApproximately(3600d, 0.001d);
	}

	[Fact]
	public void Word_AtBoundaries_Is0And65535()
	{
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.Word(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.Word(max).Should().BeApproximately(65535d, 0.001d);
	}

	[Fact]
	public void FuelRailPressureKpa_AtAMidRangeValue_Is368Point14()
	{
		// 256 * 18 + 52 = 4660; 4660 * 0.079 = 368.14 kPa. The 0.079 factor is from the standard.
		byte[] payload = [0x12, 0x34];

		PidDecoders.FuelRailPressureKpa(payload).Should().BeApproximately(368.14d, 0.001d);
	}

	[Fact]
	public void FuelRailPressureKpa_AtBoundaries_Is0And5177Point265()
	{
		// 65535 * 0.079 = 5177.265 kPa.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.FuelRailPressureKpa(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.FuelRailPressureKpa(max).Should().BeApproximately(5177.265d, 0.001d);
	}

	[Fact]
	public void FuelRailGaugePressureKpa_AtATypicalDieselValue_Is30000()
	{
		// 256 * 11 + 184 = 2816 + 184 = 3000; 3000 * 10 = 30000 kPa = 300 bar, a plausible common
		// rail pressure for the bench 2.0 dCi at idle.
		byte[] payload = [0x0B, 0xB8];

		PidDecoders.FuelRailGaugePressureKpa(payload).Should().BeApproximately(30000d, 0.001d);
	}

	[Fact]
	public void FuelRailGaugePressureKpa_AtBoundaries_Is0And655350()
	{
		// 65535 * 10 = 655350 kPa.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.FuelRailGaugePressureKpa(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.FuelRailGaugePressureKpa(max).Should().BeApproximately(655350d, 0.001d);
	}

	[Fact]
	public void ControlModuleVoltage_AtAChargingAlternatorValue_Is14Point16()
	{
		// 256 * 55 + 80 = 14080 + 80 = 14160; 14160 / 1000 = 14.16 V.
		byte[] payload = [0x37, 0x50];

		PidDecoders.ControlModuleVoltage(payload).Should().BeApproximately(14.16d, 0.001d);
	}

	[Fact]
	public void ControlModuleVoltage_AtBoundaries_Is0And65Point535()
	{
		// 65535 / 1000 = 65.535 V - nonsense on a car, but it is the end of the scale.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.ControlModuleVoltage(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.ControlModuleVoltage(max).Should().BeApproximately(65.535d, 0.001d);
	}

	[Fact]
	public void WordPercent_AtTwoHundredAndFiftyFive_IsExactlyOneHundred()
	{
		// 256 * 0 + 255 = 255; 255 * 100 / 255 = 100 %.
		byte[] payload = [0x00, 0xFF];

		PidDecoders.WordPercent(payload).Should().BeApproximately(100d, 0.000001d);
	}

	[Fact]
	public void WordPercent_AtMax_Is25700()
	{
		// 65535 * 100 / 255 = 6553500 / 255 = 25700 %. Far beyond 100 % on purpose: absolute load is
		// normalised against naturally aspirated air mass and a turbo engine exceeds that reference.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.WordPercent(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.WordPercent(max).Should().BeApproximately(25700d, 0.001d);
	}

	[Fact]
	public void EquivalenceRatio_AtHalfScale_IsExactlyOneLambda()
	{
		// 256 * 128 + 0 = 32768; 32768 / 32768 = 1.0 lambda, the stoichiometric mixture.
		byte[] payload = [0x80, 0x00];

		PidDecoders.EquivalenceRatio(payload).Should().Be(1d);
	}

	[Fact]
	public void EquivalenceRatio_AtBoundaries_Is0AndJustUnderTwo()
	{
		// 65535 / 32768 = 1.999969482421875 - it never actually reaches 2.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.EquivalenceRatio(zero).Should().BeApproximately(0d, 0.000001d);
		PidDecoders.EquivalenceRatio(max).Should().BeApproximately(1.999969482421875d, 0.000001d);
	}

	[Fact]
	public void FuelRateLitersPerHour_AtATypicalCruiseValue_Is10()
	{
		// 256 * 0 + 200 = 200; 200 / 20 = 10.0 L/h.
		byte[] payload = [0x00, 0xC8];

		PidDecoders.FuelRateLitersPerHour(payload).Should().BeApproximately(10d, 0.001d);
	}

	[Fact]
	public void FuelRateLitersPerHour_AtBoundaries_Is0And3276Point75()
	{
		// 65535 / 20 = 3276.75 L/h.
		byte[] zero = [0x00, 0x00];
		byte[] max = [0xFF, 0xFF];

		PidDecoders.FuelRateLitersPerHour(zero).Should().BeApproximately(0d, 0.001d);
		PidDecoders.FuelRateLitersPerHour(max).Should().BeApproximately(3276.75d, 0.001d);
	}

	[Fact]
	public void FuelSystemStatus_ReturnsBankOnesRawCode()
	{
		// [0x02, 0x00]: bank 1 is 2 = closed loop on the oxygen sensor, bank 2 is 0 = not present.
		// Only byte A is decoded; byte B stays in the raw payload for whoever needs it.
		byte[] payload = [0x02, 0x00];

		PidDecoders.FuelSystemStatus(payload).Should().BeApproximately(2d, 0.001d);
	}

	[Fact]
	public void FuelSystemStatus_AcceptsASingleByteFromASingleBankEcu()
	{
		// An ECU with only one fuel system answers "41 03 02" - byte B is simply not there. Byte A
		// is all this formula ever reads, so requiring two bytes would turn a perfectly good
		// reading into a permanently failed parameter on such a car.
		byte[] oneBank = [0x02];

		PidDecoders.FuelSystemStatus(oneBank).Should().BeApproximately(2d, 0.001d);

		// The two byte frame must keep decoding to exactly the same value.
		PidDecoders.FuelSystemStatus([0x02, 0x00]).Should().Be(PidDecoders.FuelSystemStatus(oneBank));
	}

	[Fact]
	public void FuelSystemStatus_StillRefusesAnEmptyFrame()
	{
		// One byte is the floor, not "anything goes": an empty payload is a corrupt frame and must
		// never decode to a believable 0 (which would read as a valid status code).
		Action act = () => PidDecoders.FuelSystemStatus([]);

		act.Should().Throw<ArgumentException>();
	}

	// ---------------------------------------------------------------------------------------------
	// PID 01: a bitfield, so only the two genuinely numeric fields are decoded.
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void MonitorStatusDtcCount_TakesTheLowerSevenBitsOfByteA()
	{
		// 0x83 = 0b1000_0011: bit 7 is the MIL flag and must NOT leak into the count,
		// 0x83 & 0x7F = 0x03 = 3 stored codes.
		byte[] payload = [0x83, 0x07, 0xFF, 0x00];

		PidDecoders.MonitorStatusDtcCount(payload).Should().BeApproximately(3d, 0.001d);
	}

	[Fact]
	public void MonitorStatusDtcCount_AtMax_Is127()
	{
		// 0xFF & 0x7F = 0x7F = 127, the largest count the field can hold.
		byte[] payload = [0xFF, 0x00, 0x00, 0x00];

		PidDecoders.MonitorStatusDtcCount(payload).Should().BeApproximately(127d, 0.001d);
	}

	[Fact]
	public void MonitorStatusMilOn_WhenTheTopBitIsSet_IsOne()
	{
		// 0x83 & 0x80 != 0 -> the Check Engine lamp is commanded on.
		byte[] payload = [0x83, 0x07, 0xFF, 0x00];

		PidDecoders.MonitorStatusMilOn(payload).Should().Be(1d);
	}

	[Fact]
	public void MonitorStatusMilOn_WhenTheTopBitIsClear_IsZero()
	{
		// 0x03 & 0x80 == 0 -> three codes stored but the lamp is off, which is a perfectly normal
		// state for pending codes.
		byte[] payload = [0x03, 0x07, 0xFF, 0x00];

		PidDecoders.MonitorStatusMilOn(payload).Should().Be(0d);
	}

	// ---------------------------------------------------------------------------------------------
	// Truncated and missing frames: they must throw, never decode.
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void TemperatureC_OnAnEmptyFrame_Throws()
	{
		// The failure mode this guards against: an empty payload silently decoding to 0 - 40 = -40 °C,
		// which looks like a plausible winter reading and would be believed.
		byte[] empty = [];
		Action act = () => PidDecoders.TemperatureC(empty);

		act.Should().Throw<ArgumentException>().WithMessage("*payload byte*");
	}

	[Fact]
	public void Rpm_OnASingleByteFrame_Throws()
	{
		// Half of a two-byte answer is not "the high byte", it is a corrupt frame.
		byte[] halfAFrame = [0x1A];
		Action act = () => PidDecoders.Rpm(halfAFrame);

		act.Should().Throw<ArgumentException>().WithMessage("*Rpm*");
	}

	[Fact]
	public void MonitorStatusDtcCount_OnAThreeByteFrame_Throws()
	{
		// PID 01 always answers with four bytes; three means the frame was cut short.
		byte[] short3 = [0x83, 0x07, 0xFF];
		Action act = () => PidDecoders.MonitorStatusDtcCount(short3);

		act.Should().Throw<ArgumentException>();
	}

	[Fact]
	public void AnyDecoder_OnANullFrame_ThrowsArgumentNullException()
	{
		Action act = () => PidDecoders.Percent(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public void EveryDecoder_RefusesAFrameShorterThanItNeeds()
	{
		// One place that lists every formula with the length it needs, so a formula added later
		// without a guard is caught here even if nobody writes a dedicated test for it.
		(string Name, Func<byte[], double> Decode, int Required)[] formulas =
		[
			("Percent", PidDecoders.Percent, 1),
			("TemperatureC", PidDecoders.TemperatureC, 1),
			("FuelTrim", PidDecoders.FuelTrim, 1),
			("FuelPressureKpa", PidDecoders.FuelPressureKpa, 1),
			("PressureKpa", PidDecoders.PressureKpa, 1),
			("SpeedKmh", PidDecoders.SpeedKmh, 1),
			("TimingAdvance", PidDecoders.TimingAdvance, 1),
			("SecondaryAirStatus", PidDecoders.SecondaryAirStatus, 1),
			("OxygenSensorsPresent", PidDecoders.OxygenSensorsPresent, 1),
			("ObdStandard", PidDecoders.ObdStandard, 1),
			("FuelType", PidDecoders.FuelType, 1),
			("Rpm", PidDecoders.Rpm, 2),
			("MafGramsPerSecond", PidDecoders.MafGramsPerSecond, 2),
			("Word", PidDecoders.Word, 2),
			("FuelRailPressureKpa", PidDecoders.FuelRailPressureKpa, 2),
			("FuelRailGaugePressureKpa", PidDecoders.FuelRailGaugePressureKpa, 2),
			("ControlModuleVoltage", PidDecoders.ControlModuleVoltage, 2),
			("WordPercent", PidDecoders.WordPercent, 2),
			("EquivalenceRatio", PidDecoders.EquivalenceRatio, 2),
			("FuelRateLitersPerHour", PidDecoders.FuelRateLitersPerHour, 2),
			// One byte, not two: a single-bank ECU legitimately answers with byte A alone.
			("FuelSystemStatus", PidDecoders.FuelSystemStatus, 1),
			("MonitorStatusDtcCount", PidDecoders.MonitorStatusDtcCount, 4),
			("MonitorStatusMilOn", PidDecoders.MonitorStatusMilOn, 4),
		];

		foreach (var (name, decode, required) in formulas)
		{
			var truncated = new byte[required - 1];
			Action act = () => decode(truncated);

			act.Should().Throw<ArgumentException>($"{name} needs {required} payload byte(s)");
		}
	}

	[Fact]
	public void EveryDecoder_ToleratesExtraTrailingBytes()
	{
		// Some ECUs pad a CAN frame out to 8 bytes. Padding is not corruption: the formula reads the
		// leading bytes it needs and ignores the rest, exactly as it does on the real car.
		byte[] paddedRpm = [0x1A, 0xF8, 0x00, 0x00, 0x00, 0x00];
		byte[] paddedCoolant = [0x6A, 0x00, 0x00];

		PidDecoders.Rpm(paddedRpm).Should().BeApproximately(1726d, 0.001d);
		PidDecoders.TemperatureC(paddedCoolant).Should().BeApproximately(66d, 0.001d);
	}
}
