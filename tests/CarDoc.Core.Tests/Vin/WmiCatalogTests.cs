using System.Text.Json;
using CarDoc.Core.Vin;

namespace CarDoc.Core.Tests.Vin;

/// <summary>
/// Tests for the embedded WMI table.
/// </summary>
/// <remarks>
/// Two properties matter more than any individual entry. First, the file must actually be embedded
/// and parse - a typo in the csproj glob would otherwise only surface on a user's phone. Second, the
/// ISO 3780 region ranges must cover EVERY two-character prefix exactly once, because that is what
/// guarantees an unknown WMI still yields a country instead of an empty vehicle screen.
/// </remarks>
public sealed class WmiCatalogTests
{
	readonly WmiCatalog catalog = WmiCatalog.Default;

	[Fact]
	public void Default_LoadsTheEmbeddedResource()
	{
		catalog.Should().NotBeNull();
		catalog.Count.Should().BeGreaterThanOrEqualTo(150);
		catalog.Entries.Count.Should().Be(catalog.Count);
		catalog.Regions.Should().NotBeEmpty();
	}

	[Fact]
	public void Default_IsCachedAndSharedBetweenCallers()
	{
		WmiCatalog.Default.Should().BeSameAs(catalog);
	}

	[Fact]
	public void ReadEmbeddedJson_ReturnsTheRawJsonObject()
	{
		var json = WmiCatalog.ReadEmbeddedJson();

		json.Should().NotBeNullOrWhiteSpace();
		json.TrimStart().Should().StartWith("{");
		json.Should().Contain("\"wmi\"").And.Contain("\"regions\"");
	}

	[Fact]
	public void EmbeddedJson_HasNoDuplicateWmiKeys()
	{
		// System.Text.Json silently keeps the LAST of two identical keys, so a duplicate would never
		// show up as a parse error - only as a quietly wrong manufacturer. Count the raw properties.
		using var document = JsonDocument.Parse(WmiCatalog.ReadEmbeddedJson());
		var keys = document.RootElement
			.GetProperty("wmi")
			.EnumerateObject()
			.Select(static property => property.Name)
			.ToList();

		keys.Should().OnlyHaveUniqueItems();
		keys.Select(static key => key.ToUpperInvariant()).Should().OnlyHaveUniqueItems();
		keys.Count.Should().Be(catalog.Count);
		keys.Should().OnlyContain(key => key.Length == 3);
	}

	[Fact]
	public void EmbeddedJson_HasNoDuplicateRegionRanges()
	{
		catalog.Regions.Select(static region => region.Range).Should().OnlyHaveUniqueItems();
	}

	[Theory]
	[InlineData("VF1", "Renault", "Франція")]
	[InlineData("VF2", "Renault", "Франція")]
	[InlineData("VF3", "Peugeot", "Франція")]
	[InlineData("VF7", "Citroen", "Франція")]
	[InlineData("VNK", "Toyota", "Франція")]
	[InlineData("VSS", "SEAT", "Іспанія")]
	[InlineData("JTD", "Toyota", "Японія")]
	[InlineData("JHM", "Honda", "Японія")]
	[InlineData("JN1", "Nissan", "Японія")]
	[InlineData("JN8", "Nissan", "Японія")]
	[InlineData("JMB", "Mitsubishi", "Японія")]
	[InlineData("JMY", "Mitsubishi", "Японія")]
	[InlineData("JA3", "Mitsubishi", "Японія")]
	[InlineData("JA4", "Mitsubishi", "Японія")]
	[InlineData("MMB", "Mitsubishi", "Таїланд")]
	[InlineData("MMC", "Mitsubishi", "Таїланд")]
	[InlineData("WVW", "Volkswagen", "Німеччина")]
	[InlineData("WV1", "Volkswagen", "Німеччина")]
	[InlineData("WAU", "Audi", "Німеччина")]
	[InlineData("WBA", "BMW", "Німеччина")]
	[InlineData("WBS", "BMW", "Німеччина")]
	[InlineData("WDB", "Mercedes-Benz", "Німеччина")]
	[InlineData("WDD", "Mercedes-Benz", "Німеччина")]
	[InlineData("WF0", "Ford", "Німеччина")]
	[InlineData("W0L", "Opel", "Німеччина")]
	[InlineData("W0V", "Opel", "Німеччина")]
	[InlineData("TMB", "Skoda", "Чехія")]
	[InlineData("KMH", "Hyundai", "Південна Корея")]
	[InlineData("KNA", "Kia", "Південна Корея")]
	[InlineData("YS3", "Saab", "Швеція")]
	[InlineData("YV1", "Volvo", "Швеція")]
	[InlineData("ZFA", "Fiat", "Італія")]
	[InlineData("SAL", "Land Rover", "Велика Британія")]
	[InlineData("SAJ", "Jaguar", "Велика Британія")]
	[InlineData("XTA", "LADA", "Росія")]
	[InlineData("X7L", "Renault", "Росія")]
	[InlineData("XW8", "Volkswagen", "Росія")]
	[InlineData("Y6D", "ЗАЗ", "Україна")]
	public void TryGet_ResolvesTheWmisADriverActuallyMeets(string wmi, string manufacturerFragment, string country)
	{
		catalog.TryGet(wmi, out var entry).Should().BeTrue();
		entry!.Wmi.Should().Be(wmi);
		entry.Manufacturer.Should().Contain(manufacturerFragment);
		entry.Country.Should().Be(country);
		catalog.ResolveManufacturer(wmi).Should().Contain(manufacturerFragment);
		catalog.ResolveCountry(wmi).Should().Be(country);
	}

	[Theory]
	[InlineData("vf1")]
	[InlineData("Vf1")]
	[InlineData("VF1")]
	public void TryGet_IsCaseInsensitive(string wmi)
	{
		catalog.TryGet(wmi, out var entry).Should().BeTrue();
		entry!.Manufacturer.Should().Be("Renault");

		// The entry always reports the canonical upper-case key, whatever was asked for.
		entry.Wmi.Should().Be("VF1");
	}

	[Fact]
	public void TryGet_AcceptsAFullVinAndLooksAtItsFirstThreeCharacters()
	{
		catalog.TryGet("VF1JZ890H41234567", out var entry).Should().BeTrue();
		entry!.Manufacturer.Should().Be("Renault");
	}

	[Theory]
	[InlineData((string?)null)]
	[InlineData("")]
	[InlineData("V")]
	[InlineData("VF")]
	public void TryGet_TooShortToBeAWmi_ReturnsFalse(string? wmi)
	{
		catalog.TryGet(wmi, out var entry).Should().BeFalse();
		entry.Should().BeNull();
	}

	[Theory]
	[InlineData("VF5", "Франція")]
	[InlineData("VFZ", "Франція")]
	[InlineData("SAZ", "Велика Британія")]
	[InlineData("JZZ", "Японія")]
	[InlineData("1ZZ", "США")]
	[InlineData("2ZZ", "Канада")]
	[InlineData("WZZ", "Німеччина")]
	[InlineData("ZAZ", "Італія")]
	[InlineData("Y6Z", "Україна")]
	[InlineData("XT5", "Росія")]
	public void ResolveCountry_UnknownWmi_FallsBackToTheRegionTable(string wmi, string expectedCountry)
	{
		// These prefixes are absent from the exact table on purpose: the systematic ISO 3780 block
		// must still name the country.
		catalog.TryGet(wmi, out _).Should().BeFalse();
		catalog.ResolveCountry(wmi).Should().Be(expectedCountry);
		catalog.ResolveRegionCountry(wmi).Should().Be(expectedCountry);
	}

	[Fact]
	public void ResolveManufacturer_UnknownWmi_StaysNull()
	{
		// A region tells us a country, never a brand. Guessing "probably a Renault" from "made in
		// France" would be a lie on the vehicle screen.
		catalog.ResolveManufacturer("VF5").Should().BeNull();
		catalog.ResolveCountry("VF5").Should().Be("Франція");
	}

	[Theory]
	[InlineData((string?)null)]
	[InlineData("")]
	[InlineData("V")]
	public void ResolveRegionCountry_NeedsTwoCharacters(string? prefix)
	{
		catalog.ResolveRegionCountry(prefix).Should().BeNull();
	}

	[Fact]
	public void ResolveRegionCountry_OnlyNeedsTheFirstTwoCharacters()
	{
		// Two characters are enough, which is why the fallback works even for a truncated VIN.
		catalog.ResolveRegionCountry("VF").Should().Be("Франція");
		catalog.ResolveRegionCountry("WA").Should().Be("Німеччина");
	}

	[Fact]
	public void EveryPossiblePrefix_ResolvesToSomeCountry()
	{
		foreach (var first in WmiCatalog.Alphabet)
		{
			foreach (var second in WmiCatalog.Alphabet)
			{
				var prefix = $"{first}{second}";
				catalog.ResolveRegionCountry(prefix)
					.Should().NotBeNullOrWhiteSpace($"prefix '{prefix}' must resolve to a country");
			}
		}
	}

	[Fact]
	public void RegionRanges_CoverEveryPrefixExactlyOnce()
	{
		var owners = new Dictionary<int, string>();

		foreach (var region in catalog.Regions)
		{
			region.Range.Should().HaveLength(WmiCatalog.RangeLength);

			var start = RankOfPrefix(region.Start);
			var end = RankOfPrefix(region.End);
			start.Should().BeGreaterThanOrEqualTo(0, $"'{region.Range}' must start with VIN characters");
			end.Should().BeGreaterThanOrEqualTo(start, $"'{region.Range}' must not run backwards");

			for (var index = start; index <= end; index++)
			{
				owners.ContainsKey(index)
					.Should().BeFalse($"'{region.Range}' overlaps '{owners.GetValueOrDefault(index)}'");
				owners[index] = region.Range;
			}
		}

		owners.Count.Should().Be(WmiCatalog.Alphabet.Length * WmiCatalog.Alphabet.Length);
	}

	[Fact]
	public void EveryExactEntry_AgreesWithItsOwnRegionBlock()
	{
		// A plant sits in the country its WMI block says it does. Catching a drift here is what
		// keeps "unknown WMI" and "known WMI" from reporting two different countries for one car.
		foreach (var entry in catalog.Entries.Values)
		{
			catalog.ResolveRegionCountry(entry.Wmi)
				.Should().Be(entry.Country, $"{entry.Wmi} ({entry.Manufacturer}) must match its region");
		}
	}

	[Fact]
	public void Alphabet_IsTheIso3780OrderingWithoutIOandQ()
	{
		WmiCatalog.Alphabet.Should().HaveLength(33);
		WmiCatalog.Alphabet.Should().NotContain("I").And.NotContain("O").And.NotContain("Q");

		// '0' sorts LAST, after '9'. Ranges such as "AP-A0" are meaningless in any other order.
		WmiCatalog.Alphabet.Should().EndWith("7890");
		WmiCatalog.Alphabet.Should().StartWith("ABCDEFGHJKLMN");
	}

	[Theory]
	[InlineData('A', 0)]
	[InlineData('B', 1)]
	[InlineData('Z', 22)]
	[InlineData('1', 23)]
	[InlineData('9', 31)]
	[InlineData('0', 32)]
	[InlineData('a', 0)]
	[InlineData('I', -1)]
	[InlineData('O', -1)]
	[InlineData('Q', -1)]
	[InlineData('-', -1)]
	public void RankOf_PlacesCharactersInVinAlphabetOrder(char character, int expectedRank)
	{
		WmiCatalog.RankOf(character).Should().Be(expectedRank);
	}

	[Fact]
	public void FromJson_ParsesTheDocumentedShape()
	{
		const string json =
			"{ \"wmi\": { \"vf1\": { \"manufacturer\": \"Renault\", \"country\": \"Франція\" } }, " +
			"\"regions\": [ { \"range\": \"VF-VR\", \"country\": \"Франція\" } ] }";

		var parsed = WmiCatalog.FromJson(json);

		parsed.Count.Should().Be(1);
		parsed.Regions.Should().ContainSingle();
		parsed.Regions[0].Start.Should().Be("VF");
		parsed.Regions[0].End.Should().Be("VR");

		// Keys are canonicalised to upper case on load, so a sloppy data file still matches.
		parsed.TryGet("VF1", out var entry).Should().BeTrue();
		entry!.Wmi.Should().Be("VF1");
		parsed.ResolveCountry("VFX").Should().Be("Франція");

		// Nothing outside the single declared block is covered by this hand-made catalog.
		parsed.ResolveCountry("WAU").Should().BeNull();
	}

	[Theory]
	[InlineData("\"V-VR\"")]
	[InlineData("\"VFVR\"")]
	[InlineData("\"VR-VF\"")]
	[InlineData("\"VI-VR\"")]
	public void FromJson_MalformedRegionRange_FailsLoudly(string range)
	{
		var json = "{ \"wmi\": {}, \"regions\": [ { \"range\": " + range + ", \"country\": \"X\" } ] }";

		var act = () => WmiCatalog.FromJson(json);

		act.Should().Throw<InvalidOperationException>();
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	public void FromJson_EmptyText_Throws(string json)
	{
		var act = () => WmiCatalog.FromJson(json);

		act.Should().Throw<ArgumentException>();
	}

	[Fact]
	public void FromJson_NullText_Throws()
	{
		var act = () => WmiCatalog.FromJson(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	static int RankOfPrefix(string prefix) =>
		WmiCatalog.RankOf(prefix[0]) < 0 || WmiCatalog.RankOf(prefix[1]) < 0
			? -1
			: (WmiCatalog.RankOf(prefix[0]) * WmiCatalog.Alphabet.Length) + WmiCatalog.RankOf(prefix[1]);
}
