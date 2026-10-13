using CarDoc.Core.Vin;

namespace CarDoc.Core.Tests.Vin;

/// <summary>
/// Resolution of the VIN model-year code's 30 year ambiguity.
/// </summary>
/// <remarks>
/// Position 10 repeats every 30 years: 'A' meant 1980 and again 2010, and the digits 1-9 meant
/// 2001-2009 and will mean 2031-2039. Picking the newer cycle unconditionally puts cars in the
/// FUTURE, which is never the right answer for a tool pointed at a car that is physically present.
/// Fixture from the bench car: VF1JK01C643694650, a Renault Grand Espace read over OBD.
/// </remarks>
public class VinModelYearCycleTests
{
	/// <summary>Stand-in for "today" so the suite does not change behaviour as years pass.</summary>
	const int referenceYear = 2026;

	[Fact]
	public void DecodeModelYear_DigitFromThePreviousCycle_IsNotPlacedInTheFuture()
	{
		// '4' is either 2004 or 2034. 2034 has not happened, so the car cannot be from it.
		VinDecoder.DecodeModelYear('4', referenceYear).Should().Be(2004);
	}

	[Theory]
	[InlineData('1', 2001)]
	[InlineData('5', 2005)]
	[InlineData('9', 2009)]
	public void DecodeModelYear_EveryDigit_ResolvesToTheCycleThatHasAlreadyHappened(char code, int expected) =>
		VinDecoder.DecodeModelYear(code, referenceYear).Should().Be(expected);

	[Theory]
	[InlineData('A', 2010)]
	[InlineData('K', 2019)]
	[InlineData('S', 2025)]
	public void DecodeModelYear_LettersWithinReach_StayInTheCurrentCycle(char code, int expected) =>
		VinDecoder.DecodeModelYear(code, referenceYear).Should().Be(expected);

	[Theory]
	[InlineData('W', 1998)]
	[InlineData('Y', 2000)]
	public void DecodeModelYear_LettersBeyondToday_FallBackThirtyYears(char code, int expected) =>
		VinDecoder.DecodeModelYear(code, referenceYear).Should().Be(expected);

	[Fact]
	public void DecodeModelYear_NextModelYear_IsAllowed()
	{
		// Model years run ahead of the calendar: a 2027 car is on sale during 2026.
		VinDecoder.DecodeModelYear('T', referenceYear).Should().Be(2026);
		VinDecoder.DecodeModelYear('V', referenceYear).Should().Be(2027);
	}

	[Theory]
	[InlineData('I')]
	[InlineData('O')]
	[InlineData('Q')]
	[InlineData('U')]
	[InlineData('Z')]
	[InlineData('0')]
	public void DecodeModelYear_CharactersNeverIssued_ReturnNull(char code) =>
		VinDecoder.DecodeModelYear(code, referenceYear).Should().BeNull();

	[Fact]
	public void Decode_TheBenchCarsVin_ReadsPositionTenAsTwoThousandAndFour()
	{
		// The real VIN read from the Renault over OBD. Whether the CAR is a 2004 is a separate
		// question - Renault is not obliged to encode a model year here at all - but the standard
		// reading of this character is unambiguous once the future cycle is ruled out.
		var info = new VinDecoder().Decode("VF1JK01C643694650");

		info.IsValid.Should().BeTrue();
		info.Wmi.Should().Be("VF1");
		info.Manufacturer.Should().Contain("Renault");
		info.ModelYear.Should().Be(2004);
		info.ModelYearIsInferred.Should().BeTrue(
			"outside North America position 10 is not a regulated model-year field");
	}

	[Fact]
	public void Decode_NorthAmericanVin_TreatsTheModelYearAsRegulatedRatherThanInferred()
	{
		// First character 1-5 means the VIN was issued under 49 CFR 565, where position 10 really
		// is a mandated model-year code.
		var info = new VinDecoder().Decode("1HGCM82633A004352");

		info.ModelYearIsInferred.Should().BeFalse();
	}
}
