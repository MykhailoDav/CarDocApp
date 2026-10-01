using CarDoc.Core.Oem;

namespace CarDoc.Core.Tests.Oem;

/// <summary>
/// The formula language is the one place where a JSON file becomes executable behaviour, so these
/// tests care about two things in equal measure: that the arithmetic of the ISO style formulas is
/// right, and that nothing which is not arithmetic ever gets through.
/// </summary>
public class OemFormulaCompilerTests
{
	[Fact]
	public void Compile_AppliesTheClassicTemperatureOffset()
	{
		// The bench answer for coolant temperature: 0x6A = 106, and 106 - 40 = 66 degrees C.
		var decode = OemFormulaCompiler.Compile("A-40");

		decode([0x6A]).Should().BeApproximately(66d, 0.001d);
	}

	[Fact]
	public void Compile_CombinesTwoBytesIntoOneValue()
	{
		// The rpm style formula: 0x1AF8 = 6904, and 6904 / 4 = 1726.
		var decode = OemFormulaCompiler.Compile("(256*A+B)/4");

		decode([0x1A, 0xF8]).Should().BeApproximately(1726d, 0.001d);
	}

	[Fact]
	public void Compile_ScalesAByteToPercent()
	{
		var decode = OemFormulaCompiler.Compile("A*100/255");

		decode([0xFF]).Should().BeApproximately(100d, 0.001d);
		decode([0x80]).Should().BeApproximately(50.196d, 0.001d);
	}

	[Fact]
	public void Compile_MultipliesBeforeItAdds()
	{
		OemFormulaCompiler.Compile("1+2*3")([]).Should().BeApproximately(7d, 0.001d);
	}

	[Fact]
	public void Compile_HonoursParentheses()
	{
		OemFormulaCompiler.Compile("(1+2)*3")([]).Should().BeApproximately(9d, 0.001d);
	}

	[Fact]
	public void Compile_SubtractsFromLeftToRight()
	{
		// (A - B) - C, not A - (B - C), which would give 9 instead of 5.
		OemFormulaCompiler.Compile("A-B-C")([10, 3, 2]).Should().BeApproximately(5d, 0.001d);
	}

	[Fact]
	public void Compile_DividesFromLeftToRight()
	{
		// (A / B) / C = 2, where A / (B / C) would be 8.
		OemFormulaCompiler.Compile("A/B/C")([16, 4, 2]).Should().BeApproximately(2d, 0.001d);
	}

	[Fact]
	public void Compile_SupportsDecimalLiterals()
	{
		OemFormulaCompiler.Compile("A*0.5")([0x0A]).Should().BeApproximately(5d, 0.001d);
	}

	[Fact]
	public void Compile_SupportsUnaryMinus()
	{
		OemFormulaCompiler.Compile("-A+300")([0x0A]).Should().BeApproximately(290d, 0.001d);
	}

	[Fact]
	public void Compile_IgnoresWhitespaceAndCase()
	{
		OemFormulaCompiler.Compile("  a  -  40  ")([0x6A]).Should().BeApproximately(66d, 0.001d);
	}

	[Fact]
	public void Compile_ReadsTheFourthByteAsD()
	{
		OemFormulaCompiler.Compile("D")([1, 2, 3, 4]).Should().BeApproximately(4d, 0.001d);
	}

	[Fact]
	public void Compile_RejectsDivisionByALiteralZero()
	{
		// A typo in the JSON must fail while the catalog is loaded, not silently print infinity.
		var act = () => OemFormulaCompiler.Compile("A/0");

		act.Should().Throw<OemFormulaException>().WithMessage("*zero*");
	}

	[Fact]
	public void Compile_RejectsDivisionByAnExpressionThatFoldsToZero()
	{
		var act = () => OemFormulaCompiler.Compile("A/(3-3)");

		act.Should().Throw<OemFormulaException>();
	}

	[Fact]
	public void CompiledFormula_DividingByAZeroByteYieldsInfinity()
	{
		// A byte that happens to be zero is a runtime condition, not a broken formula: IEEE rules
		// apply and the caller can spot it with double.IsFinite.
		var decode = OemFormulaCompiler.Compile("A/B");

		double.IsPositiveInfinity(decode([0x0A, 0x00])).Should().BeTrue();
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("System.IO.File.Delete(\"x\")")]
	[InlineData("A; DROP")]
	[InlineData("A B")]
	[InlineData("A +")]
	[InlineData("((A)")]
	[InlineData("A)")]
	[InlineData("E")]
	[InlineData("AB")]
	[InlineData("A & B")]
	[InlineData("A % 3")]
	[InlineData("A^2")]
	[InlineData("$A")]
	[InlineData("A-40;")]
	public void Compile_RejectsAnythingThatIsNotArithmetic(string formula)
	{
		var act = () => OemFormulaCompiler.Compile(formula);

		act.Should().Throw<OemFormulaException>();
	}

	[Fact]
	public void Compile_RejectsAFormulaNestedTooDeeply()
	{
		var formula = new string('(', 40) + "A" + new string(')', 40);

		var act = () => OemFormulaCompiler.Compile(formula);

		act.Should().Throw<OemFormulaException>();
	}

	[Fact]
	public void Compile_RejectsNull()
	{
		var act = () => OemFormulaCompiler.Compile(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public void CompiledFormula_SaysWhichByteIsMissing()
	{
		var decode = OemFormulaCompiler.Compile("(256*A+B)/4");

		var act = () => decode([0x1A]);

		act.Should().Throw<ArgumentException>().WithMessage("*only 1 byte*");
	}

	[Fact]
	public void CompileDecoder_CutsTheValueWindowOutOfThePayload()
	{
		// ByteOffset skips a byte of the payload, so A is 0x1A and B is 0xF8.
		var decode = OemFormulaCompiler.CompileDecoder(Definition("(256*A+B)/4", byteOffset: 1, byteCount: 2));

		decode([0xFF, 0x1A, 0xF8]).Should().BeApproximately(1726d, 0.001d);
	}

	[Fact]
	public void CompileDecoder_AppliesScaleThenOffset()
	{
		// value = formula * scale + offset = 106 * 0.5 - 40 = 13.
		var decode = OemFormulaCompiler.CompileDecoder(Definition("A", scale: 0.5d, offset: -40d));

		decode([0x6A]).Should().BeApproximately(13d, 0.001d);
	}

	[Fact]
	public void CompileDecoder_RejectsAByteCountOfZero()
	{
		var act = () => OemFormulaCompiler.CompileDecoder(Definition("A", byteCount: 0));

		act.Should().Throw<OemFormulaException>();
	}

	[Fact]
	public void CompileDecoder_RejectsANegativeByteOffset()
	{
		var act = () => OemFormulaCompiler.CompileDecoder(Definition("A", byteOffset: -1));

		act.Should().Throw<OemFormulaException>();
	}

	[Fact]
	public void CompileDecoder_RejectsAPayloadShorterThanTheValueWindow()
	{
		var decode = OemFormulaCompiler.CompileDecoder(Definition("A", byteOffset: 2, byteCount: 2));

		var act = () => decode([0x01, 0x02, 0x03]);

		act.Should().Throw<ArgumentException>();
	}

	[Fact]
	public void CompileDecoder_RejectsABrokenFormulaBeforeAnythingIsRead()
	{
		var act = () => OemFormulaCompiler.CompileDecoder(Definition("A + File.Delete"));

		act.Should().Throw<OemFormulaException>();
	}

	static OemPidDefinition Definition(
		string formula,
		int byteOffset = 0,
		int byteCount = 1,
		double scale = 1d,
		double offset = 0d) => new()
		{
			Id = "test.7e1.22f190",
			Manufacturer = "Renault",
			EcuHeader = "7E1",
			Service = 0x22,
			PidHex = "F1 90",
			Name = "Тестовий параметр",
			Formula = formula,
			ByteOffset = byteOffset,
			ByteCount = byteCount,
			Scale = scale,
			Offset = offset,
		};
}
