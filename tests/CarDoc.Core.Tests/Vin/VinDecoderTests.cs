using CarDoc.Core.Vin;

namespace CarDoc.Core.Tests.Vin;

/// <summary>
/// Tests for the offline VIN decoder.
/// </summary>
/// <remarks>
/// The point most of these tests defend is that a FAILED CHECK DIGIT IS NOT A BROKEN VIN. The check
/// digit at position 9 is a North American requirement; the bench Renault Grand Espace IV carries a
/// letter there that was never computed by the ISO 3779 formula, and a diagnostic tool that refused
/// to work on that car would be useless in Europe.
/// </remarks>
public sealed class VinDecoderTests
{
	// The canonical ISO 3779 worked example: the weighted sum is 351, 351 % 11 == 10, and a
	// remainder of 10 is written as the letter 'X'. If the arithmetic ever drifts, this breaks first.
	const string northAmericanVin = "1M8GDM9AXKP042788";

	// The same VIN with position 9 changed from 'X' to '0', i.e. a deliberately broken check digit.
	const string brokenCheckDigitVin = "1M8GDM9A0KP042788";

	// A Renault-shaped VIN. The formula wants '0' at position 9, the VIN carries 'H'.
	const string renaultVin = "VF1JZ890H41234567";

	// The same Renault VIN with the check digit the formula actually implies.
	const string renaultVinWithComputedCheckDigit = "VF1JZ890041234567";

	readonly VinDecoder decoder = new();

	[Fact]
	public void Decode_NorthAmericanVin_AcceptsItAndConfirmsTheCheckDigit()
	{
		var info = decoder.Decode(northAmericanVin);

		info.IsValid.Should().BeTrue();
		info.ValidationError.Should().BeNull();
		info.CheckDigitValid.Should().BeTrue();
		info.Vin.Should().Be(northAmericanVin);
		info.Wmi.Should().Be("1M8");
		info.Country.Should().Be("США");
		info.ModelYear.Should().Be(2019);
		info.PlantCode.Should().Be('P');
		info.SerialNumber.Should().Be("042788");
	}

	[Fact]
	public void Decode_TeslaVin_ResolvesTheManufacturerFromTheExactTable()
	{
		var info = decoder.Decode("5YJ3E1EAXHF000316");

		info.IsValid.Should().BeTrue();
		info.CheckDigitValid.Should().BeTrue();
		info.Wmi.Should().Be("5YJ");
		info.Manufacturer.Should().Be("Tesla");
		info.Country.Should().Be("США");
		info.ModelYear.Should().Be(2017);
		info.PlantCode.Should().Be('F');
		info.SerialNumber.Should().Be("000316");
	}

	[Fact]
	public void Decode_BrokenCheckDigit_ReportsTheCheckDigitButKeepsTheVinUsable()
	{
		var info = decoder.Decode(brokenCheckDigitVin);

		// The whole contract in three lines: the digit is wrong, the VIN is still usable, and
		// nothing is reported as a validation error.
		info.CheckDigitValid.Should().BeFalse();
		info.IsValid.Should().BeTrue();
		info.ValidationError.Should().BeNull();

		// Everything else is still decoded, because a wrong check digit says nothing about the rest.
		info.Wmi.Should().Be("1M8");
		info.ModelYear.Should().Be(2019);
		info.SerialNumber.Should().Be("042788");
	}

	[Fact]
	public void Decode_RenaultVin_ReportsRenaultFranceAndAnUncomputedCheckDigit()
	{
		var info = decoder.Decode(renaultVin);

		info.IsValid.Should().BeTrue();
		info.ValidationError.Should().BeNull();
		info.Vin.Should().Be(renaultVin);
		info.Wmi.Should().Be("VF1");
		info.Manufacturer.Should().Be("Renault");
		info.Country.Should().Be("Франція");

		// Position 10 is '4', which is 2004 or 2034. 2034 has not happened, so a car being decoded
		// now cannot be from it - see VinModelYearCycleTests for the full resolution rule.
		info.ModelYear.Should().Be(2004);
		info.PlantCode.Should().Be('1');
		info.SerialNumber.Should().Be("234567");

		// The formula implies '0' at position 9; a genuine European VIN carries 'H' there instead.
		VinDecoder.TryComputeCheckDigit(renaultVin, out var expected).Should().BeTrue();
		expected.Should().Be('0');
		info.CheckDigitValid.Should().BeFalse();
	}

	[Fact]
	public void Decode_RenaultVinCarryingTheComputedCheckDigit_PassesTheCheck()
	{
		var info = decoder.Decode(renaultVinWithComputedCheckDigit);

		info.IsValid.Should().BeTrue();
		info.CheckDigitValid.Should().BeTrue();
		info.Manufacturer.Should().Be("Renault");
		info.Country.Should().Be("Франція");
	}

	[Theory]
	[InlineData("1M8GDM9AXKP042788", 'X')]
	[InlineData("VF1JZ890H41234567", '0')]
	[InlineData("VF1JZ8901K4123456", '1')]
	[InlineData("1FAHP2E84DG123456", '4')]
	[InlineData("TMBZZZ6Y62U123456", '6')]
	[InlineData("WVWZZZ1J93W000010", '9')]
	[InlineData("XTA210748A1234567", '8')]
	[InlineData("Y6DTF698580123456", '5')]
	public void TryComputeCheckDigit_ProducesTheIso3779Digit(string vin, char expectedDigit)
	{
		VinDecoder.TryComputeCheckDigit(vin, out var digit).Should().BeTrue();
		digit.Should().Be(expectedDigit);
	}

	[Theory]
	[InlineData((string?)null)]
	[InlineData("")]
	[InlineData("1M8GDM9AXKP04278")]
	[InlineData("1M8GDM9AXKP0427888")]
	[InlineData("1M8GDM9AXKP04278I")]
	public void TryComputeCheckDigit_RefusesAnythingThatIsNotAWholeVin(string? vin)
	{
		VinDecoder.TryComputeCheckDigit(vin, out var digit).Should().BeFalse();
		digit.Should().Be('\0');
	}

	[Theory]
	[InlineData("IM8GDM9AXKP042788", 'I')]
	[InlineData("1M8GDM9AXKP04278I", 'I')]
	[InlineData("1M8GDM9AXKO042788", 'O')]
	[InlineData("1M8GDM9AXKP04278O", 'O')]
	[InlineData("QM8GDM9AXKP042788", 'Q')]
	[InlineData("1M8GDM9AXKP04278Q", 'Q')]
	public void Decode_VinContainingIOorQ_IsRejectedWithAClearReason(string vin, char forbidden)
	{
		var info = decoder.Decode(vin);

		info.IsValid.Should().BeFalse();
		info.ValidationError.Should().NotBeNullOrWhiteSpace();
		info.ValidationError.Should().Contain($"'{forbidden}'");

		// Nothing is decoded out of a VIN we refused.
		info.Wmi.Should().BeNull();
		info.Manufacturer.Should().BeNull();
		info.Country.Should().BeNull();
		info.ModelYear.Should().BeNull();
		info.SerialNumber.Should().BeNull();
		info.CheckDigitValid.Should().BeFalse();
	}

	[Theory]
	[InlineData("1M8GDM9AXKP04278")]
	[InlineData("1M8GDM9AXKP0427888")]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("VF1")]
	public void Decode_WrongLength_IsRejectedAndSaysSo(string vin)
	{
		var info = decoder.Decode(vin);

		info.IsValid.Should().BeFalse();
		info.ValidationError.Should().NotBeNullOrWhiteSpace();
		info.ValidationError.Should().Contain("17");
		info.Wmi.Should().BeNull();
	}

	[Theory]
	[InlineData("1M8GDM9AXKP04278-")]
	[InlineData("1M8GDM9A*KP042788")]
	[InlineData("VF1 JZ890H4123456")]
	public void Decode_CharacterOutsideTheAlphabet_IsRejected(string vin)
	{
		var info = decoder.Decode(vin);

		info.IsValid.Should().BeFalse();
		info.ValidationError.Should().NotBeNullOrWhiteSpace();
	}

	[Fact]
	public void Decode_LowercaseAndPaddedInput_IsTrimmedAndUpperCased()
	{
		var info = decoder.Decode("  vf1jz890h41234567  ");

		info.IsValid.Should().BeTrue();
		info.Vin.Should().Be(renaultVin);
		info.Wmi.Should().Be("VF1");
		info.Manufacturer.Should().Be("Renault");
		info.Country.Should().Be("Франція");
		info.SerialNumber.Should().Be("234567");
	}

	[Theory]
	[InlineData(null, "")]
	[InlineData("", "")]
	[InlineData("  vf1  ", "VF1")]
	[InlineData("\tvf1jz890h41234567\r\n", "VF1JZ890H41234567")]
	public void Normalize_TrimsAndUpperCases(string? raw, string expected)
	{
		VinDecoder.Normalize(raw).Should().Be(expected);
	}

	[Theory]
	[InlineData('A', 2010)]
	[InlineData('B', 2011)]
	[InlineData('H', 2017)]
	[InlineData('J', 2018)]
	[InlineData('K', 2019)]
	[InlineData('R', 2024)]
	[InlineData('S', 2025)]
	[InlineData('X', 1999)]
	[InlineData('Y', 2000)]
	[InlineData('1', 2001)]
	[InlineData('4', 2004)]
	[InlineData('9', 2009)]
	public void DecodeModelYear_KnownCode_ReturnsTheYearOfTheCurrentCycle(char code, int expectedYear)
	{
		VinDecoder.DecodeModelYear(code).Should().Be(expectedYear);
	}

	[Theory]
	[InlineData('a', 2010)]
	[InlineData('k', 2019)]
	public void DecodeModelYear_IsCaseInsensitive(char code, int expectedYear)
	{
		VinDecoder.DecodeModelYear(code).Should().Be(expectedYear);
	}

	[Theory]
	[InlineData('U')]
	[InlineData('Z')]
	[InlineData('0')]
	[InlineData('I')]
	[InlineData('O')]
	[InlineData('Q')]
	[InlineData('-')]
	public void DecodeModelYear_CodeThatIsNeverIssued_ReturnsNull(char code)
	{
		// U, Z and 0 are legal VIN characters but were never handed out as year codes, so the
		// honest answer is "unknown", not a guessed year.
		VinDecoder.DecodeModelYear(code).Should().BeNull();
	}

	[Fact]
	public void Decode_VinWithAYearCodeThatIsNeverIssued_ReportsNoYear()
	{
		// Position 10 of this Fiat VIN is '0', which is not a year code.
		var info = decoder.Decode("ZFA31200200123456");

		info.IsValid.Should().BeTrue();
		info.Manufacturer.Should().Be("Fiat");
		info.Country.Should().Be("Італія");
		info.ModelYear.Should().BeNull();
	}

	[Fact]
	public void Decode_UnknownWmi_StillReportsACountryFromTheRegionTable()
	{
		// VF5 is not in the exact table, but VF-VR is the French block, so the country survives
		// while the manufacturer honestly stays unknown.
		var info = decoder.Decode("VF5JZ890H41234567");

		info.IsValid.Should().BeTrue();
		info.Wmi.Should().Be("VF5");
		info.Manufacturer.Should().BeNull();
		info.Country.Should().Be("Франція");
	}

	[Theory]
	[InlineData("VF1JZ8901K4123456", "Renault", "Франція", 2019)]
	[InlineData("TMBZZZ6Y62U123456", "Skoda", "Чехія", 2002)]
	[InlineData("WVWZZZ1J93W000010", "Volkswagen", "Німеччина", 2003)]
	[InlineData("W0L000055T2123456", "Opel", "Німеччина", 2026)]
	[InlineData("KMHCT41D6FU123456", "Hyundai", "Південна Корея", 2015)]
	[InlineData("YV1MS382872261307", "Volvo", "Швеція", 2007)]
	[InlineData("XTA210748A1234567", "LADA (АвтоВАЗ)", "Росія", 2010)]
	[InlineData("Y6DTF698580123456", "ЗАЗ", "Україна", 2008)]
	public void Decode_KnownVin_ResolvesManufacturerCountryAndYear(
		string vin,
		string manufacturer,
		string country,
		int modelYear)
	{
		var info = decoder.Decode(vin);

		info.IsValid.Should().BeTrue();
		info.Manufacturer.Should().Be(manufacturer);
		info.Country.Should().Be(country);
		info.ModelYear.Should().Be(modelYear);

		// Every VIN in this table carries the check digit its own bytes imply.
		info.CheckDigitValid.Should().BeTrue();
	}

	[Theory]
	[InlineData("1M8GDM9AXKP042788", true)]
	[InlineData("VF1JZ890H41234567", true)]
	[InlineData("  vf1jz890h41234567  ", true)]
	[InlineData("1M8GDM9AXKP04278", false)]
	[InlineData("1M8GDM9AXKP04278I", false)]
	[InlineData("", false)]
	public void IsValid_AgreesWithDecode(string vin, bool expected)
	{
		decoder.IsValid(vin).Should().Be(expected);
		decoder.Decode(vin).IsValid.Should().Be(expected);
	}

	[Fact]
	public void Decode_RejectedVin_StillEchoesTheNormalisedText()
	{
		// The connection screen shows what we actually looked at, not what was typed.
		var info = decoder.Decode("  vf1jz890h4123456i  ");

		info.Vin.Should().Be("VF1JZ890H4123456I");
		info.IsValid.Should().BeFalse();
	}

	[Fact]
	public void Constructor_WithoutACatalog_UsesTheEmbeddedOne()
	{
		// Proves the whole chain end to end: embedded resource -> catalog -> decoded manufacturer.
		IVinDecoder viaInterface = new VinDecoder();

		viaInterface.Decode(renaultVin).Manufacturer.Should().Be("Renault");
		viaInterface.IsValid(renaultVin).Should().BeTrue();
	}

	[Fact]
	public void Constructor_NullCatalog_Throws()
	{
		var act = () => new VinDecoder(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public void Decode_WithAnExplicitCatalog_UsesThatCatalogOnly()
	{
		const string json =
			"{ \"wmi\": { \"VF1\": { \"manufacturer\": \"Test Motors\", \"country\": \"Тестленд\" } }, " +
			"\"regions\": [ { \"range\": \"AA-00\", \"country\": \"Нікуди\" } ] }";

		var info = new VinDecoder(WmiCatalog.FromJson(json)).Decode(renaultVin);

		info.Manufacturer.Should().Be("Test Motors");
		info.Country.Should().Be("Тестленд");
	}
}
