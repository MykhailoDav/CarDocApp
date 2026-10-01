using System.Text.RegularExpressions;
using CarDoc.Core.Dtc;

namespace CarDoc.Core.Tests.Dtc;

/// <summary>
/// Tests for <see cref="DtcCatalog"/> and for the embedded <c>dtc-codes.json</c> table itself.
/// </summary>
/// <remarks>
/// Half of these tests guard the DATA rather than the code: a table that silently fails to embed,
/// or that gains a duplicated or misspelled code, breaks the fault screen without breaking the
/// build, and the failure only shows up with a car plugged in.
/// </remarks>
public sealed class DtcCatalogTests
{
	/// <summary>The Ukrainian text the bench fixture code must resolve to, character for character.</summary>
	const string p0133Ukrainian = "Повільна реакція датчика кисню (банк 1, датчик 1)";

	static readonly Regex canonicalCode = new("^[PCBU][0-3][0-9A-F]{3}$", RegexOptions.CultureInvariant);

	readonly DtcCatalog catalog = new();

	[Fact]
	public void Table_IsActuallyEmbeddedInTheAssembly()
	{
		// The classic failure is a logical resource name that does not match, which shows up as an
		// empty catalog at runtime and nowhere else. The exact prefix is MSBuild's business, so the
		// assertion only demands that SOME embedded resource is our file.
		var names = typeof(DtcCatalog).Assembly.GetManifestResourceNames();

		names.Should().Contain(name => name.EndsWith(DtcCatalog.ResourceFileName, StringComparison.OrdinalIgnoreCase));
	}

	[Fact]
	public void Table_OpensAndIsNotEmpty()
	{
		using var stream = DtcCatalog.OpenResourceStream();

		stream.Length.Should().BeGreaterThan(0);
	}

	[Fact]
	public void Table_ParsesAndCarriesTheWholeGenericRange()
	{
		catalog.Count.Should().BeGreaterThanOrEqualTo(350);
	}

	[Fact]
	public void Table_HasNoDuplicateCodes()
	{
		// A duplicate is harmless at runtime (first definition wins) but it always means one of the
		// two rows is wrong, so it has to fail here.
		var duplicates = DtcCatalog.ReadEntries()
			.GroupBy(entry => entry.Code, StringComparer.OrdinalIgnoreCase)
			.Where(group => group.Count() > 1)
			.Select(group => group.Key)
			.ToList();

		duplicates.Should().BeEmpty();
	}

	[Fact]
	public void Table_HasCanonicalCodesAndBothLanguages()
	{
		foreach (var entry in DtcCatalog.ReadEntries())
		{
			canonicalCode.IsMatch(entry.Code).Should().BeTrue($"'{entry.Code}' has to be a canonical DTC");
			entry.English.Should().NotBeNullOrWhiteSpace();
			entry.Ukrainian.Should().NotBeNullOrWhiteSpace();
			entry.Ukrainian.Any(IsCyrillic).Should().BeTrue($"'{entry.Code}' needs a Ukrainian description");
		}
	}

	[Fact]
	public void Table_ContainsOnlyGenericCodes()
	{
		// Manufacturer-specific codes mean whatever the make decided, so a description for one
		// would be a guess. Describe() says so instead.
		var manufacturerSpecific = DtcCatalog.ReadEntries()
			.Where(entry => DtcDecoder.IsManufacturerSpecific(entry.Code))
			.Select(entry => entry.Code)
			.ToList();

		manufacturerSpecific.Should().BeEmpty();
	}

	[Fact]
	public void TryGetDescription_KnownCode_ReturnsTheUkrainianText()
	{
		var found = catalog.TryGetDescription("P0133", out var description);

		found.Should().BeTrue();
		description.Should().Be(p0133Ukrainian);
	}

	[Theory]
	[InlineData("p0133")]
	[InlineData(" P0133 ")]
	[InlineData("\tP0133\r\n")]
	public void TryGetDescription_IgnoresCaseAndSurroundingWhitespace(string code)
	{
		catalog.TryGetDescription(code, out var description).Should().BeTrue();
		description.Should().Be(p0133Ukrainian);
	}

	[Fact]
	public void TryGetDescription_UnknownCode_IsFalse()
	{
		var found = catalog.TryGetDescription("P0999", out var description);

		found.Should().BeFalse();
		description.Should().BeNull();
	}

	[Fact]
	public void TryGetDescription_Null_IsFalseAndDoesNotThrow()
	{
		Action act = () => _ = catalog.TryGetDescription(null!, out _);

		act.Should().NotThrow();
		catalog.TryGetDescription(null!, out _).Should().BeFalse();
	}

	[Fact]
	public void Describe_KnownCode_ReturnsTheUkrainianDescription()
	{
		catalog.Describe("P0133").Should().Be(p0133Ukrainian);
	}

	[Theory]
	[InlineData("P0420")]
	[InlineData("P0171")]
	[InlineData("P0301")]
	[InlineData("P0401")]
	[InlineData("U0100")]
	[InlineData("C0031")]
	[InlineData("B0001")]
	public void Describe_CoversTheEverydayCodesOfEachSystem(string code)
	{
		catalog.TryGetDescription(code, out var description).Should().BeTrue();
		description.Should().NotBeNullOrWhiteSpace();
		description.Should().NotContain(DtcCatalog.UnknownGenericText);
	}

	[Theory]
	// Unassigned, but structurally generic: the catalog may not pretend to know it, yet it still
	// has to say which system the code belongs to.
	[InlineData("P0999", "силовий агрегат")]
	[InlineData("C0999", "шасі")]
	[InlineData("B0999", "кузовна")]
	[InlineData("U0999", "мережа")]
	public void Describe_UnknownGenericCode_FallsBackToTheSystem(string code, string expectedSystemWord)
	{
		var description = catalog.Describe(code);

		description.Should().Contain(code);
		description.Should().Contain(expectedSystemWord);
		description.Should().Contain(DtcCatalog.UnknownGenericText);
		description.Should().NotContain(DtcCatalog.ManufacturerSpecificText);
	}

	[Theory]
	[InlineData("P1234")]
	[InlineData("P3123")]
	[InlineData("B1000")]
	[InlineData("u1001")]
	public void Describe_UnknownManufacturerSpecificCode_SaysItDependsOnTheMake(string code)
	{
		var description = catalog.Describe(code);

		description.Should().Contain(code.ToUpperInvariant());
		description.Should().Contain("код виробника");
		description.Should().Contain("залежить від марки автомобіля");
		description.Should().NotContain(DtcCatalog.UnknownGenericText);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("XYZ")]
	[InlineData("P01")]
	[InlineData("P013G")]
	[InlineData("Z0133")]
	[InlineData("P9133")]
	public void Describe_MalformedInput_AnswersInsteadOfThrowing(string? code)
	{
		Action act = () => _ = catalog.Describe(code!);

		act.Should().NotThrow();
		catalog.Describe(code!).Should().NotBeNullOrWhiteSpace();
	}

	[Fact]
	public void Describe_AgreesWithTryGetDescriptionForKnownCodes()
	{
		foreach (var entry in DtcCatalog.ReadEntries().Take(50))
		{
			catalog.Describe(entry.Code).Should().Be(entry.Ukrainian);
		}
	}

	[Fact]
	public void Describe_AcceptsWhateverTheDecoderProduces()
	{
		// 0x01 0x33 is the bench fixture: the decoder and the catalog have to meet in the middle.
		var code = DtcDecoder.Decode(0x01, 0x33);

		catalog.Describe(code).Should().Be(p0133Ukrainian);
	}

	[Fact]
	public void Catalog_SharesOneParsedTableAcrossInstancesAndThreads()
	{
		// The table is built lazily exactly once; several ViewModels may ask for it at the same
		// time while the adapter is mid-request.
		var results = new string[32];

		Parallel.For(0, results.Length, index => results[index] = new DtcCatalog().Describe("P0133"));

		results.Should().AllBe(p0133Ukrainian);
	}

	static bool IsCyrillic(char character) => character is >= (char)0x0400 and <= (char)0x04FF;
}
