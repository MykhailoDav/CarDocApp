using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CarDoc.Core.Vin;

/// <summary>
/// One World Manufacturer Identifier: the first three characters of a VIN and what they mean.
/// </summary>
/// <param name="Wmi">The three leading VIN characters, upper case, e.g. "VF1".</param>
/// <param name="Manufacturer">The brand as it is written on the car, e.g. "Renault".</param>
/// <param name="Country">Country of the plant, in Ukrainian, e.g. "Франція".</param>
public sealed record WmiEntry(string Wmi, string Manufacturer, string Country);

/// <summary>
/// One ISO 3780 region block, expressed as an inclusive range of two-character VIN prefixes.
/// </summary>
/// <remarks>
/// A range such as "AP-A0" only makes sense in the VIN alphabet order (see
/// <see cref="WmiCatalog.Alphabet"/>): I, O and Q do not exist and '0' sorts LAST, after '9'.
/// Ranking the characters by their position in that alphabet - instead of by their char code - is
/// the whole trick that makes the region table systematic rather than a pile of special cases.
/// </remarks>
/// <param name="Range">Inclusive range of two-character prefixes, e.g. "VF-VR".</param>
/// <param name="Country">Country (or, for unassigned blocks, the region) in Ukrainian.</param>
public sealed record WmiRegion(string Range, string Country)
{
	/// <summary>The inclusive first prefix, e.g. "VF" of "VF-VR".</summary>
	public string Start => Range.Length == WmiCatalog.RangeLength ? Range[..2] : Range;

	/// <summary>The inclusive last prefix, e.g. "VR" of "VF-VR".</summary>
	public string End => Range.Length == WmiCatalog.RangeLength ? Range[3..] : Range;
}

/// <summary>
/// The offline WMI table: which manufacturer and which country a VIN prefix belongs to.
/// </summary>
/// <remarks>
/// The data lives in the embedded <c>Resources/wmi.json</c> and never in C#, so that adding a make
/// is a data change. Two layers answer a lookup, and the order matters:
/// first the exact three-character WMI (VF1 -&gt; Renault, Франція), then the systematic ISO 3780
/// region range (VF-VR -&gt; Франція). The region table covers EVERY possible two-character prefix,
/// which is why an unknown WMI still yields a country instead of a blank vehicle screen.
/// The catalog is immutable once loaded and therefore safe to share between threads.
/// </remarks>
public sealed class WmiCatalog
{
	/// <summary>
	/// The VIN alphabet in ISO 3780 order. I, O and Q are missing on purpose (they would be
	/// confused with 1 and 0) and '0' comes LAST, after '9' - ranges like "AP-A0" depend on it.
	/// </summary>
	public const string Alphabet = "ABCDEFGHJKLMNPRSTUVWXYZ1234567890";

	/// <summary>Length of a region range string, e.g. "VF-VR".</summary>
	public const int RangeLength = 5;

	/// <summary>
	/// Manifest name of the embedded table. The csproj globs <c>Resources\**\*.json</c>, so the
	/// name is the root namespace plus the path with separators turned into dots.
	/// </summary>
	public const string ResourceName = "CarDoc.Core.Resources.wmi.json";

	static readonly JsonSerializerOptions jsonOptions = new()
	{
		PropertyNameCaseInsensitive = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
	};

	// Reading the resource and parsing ~230 entries costs a few milliseconds, so it happens once
	// and only if something actually decodes a VIN.
	static readonly Lazy<WmiCatalog> lazyDefault =
		new(static () => FromJson(ReadEmbeddedJson()), LazyThreadSafetyMode.ExecutionAndPublication);

	readonly Dictionary<string, WmiEntry> entries;

	// One slot per two-character prefix (33 x 33 = 1089). Flattening the ranges once turns every
	// later region lookup into a single array index instead of a scan over ~110 ranges.
	readonly string?[] countryByPrefix;

	WmiCatalog(Dictionary<string, WmiEntry> entries, IReadOnlyList<WmiRegion> regions)
	{
		this.entries = entries;
		Regions = regions;
		countryByPrefix = BuildPrefixTable(regions);
	}

	/// <summary>The catalog loaded from the embedded <c>wmi.json</c>, built on first use.</summary>
	public static WmiCatalog Default => lazyDefault.Value;

	/// <summary>Every known WMI, keyed case-insensitively by its three characters.</summary>
	public IReadOnlyDictionary<string, WmiEntry> Entries => entries;

	/// <summary>The region ranges in file order.</summary>
	public IReadOnlyList<WmiRegion> Regions { get; }

	/// <summary>How many exact WMI entries the catalog holds.</summary>
	public int Count => entries.Count;

	/// <summary>Reads the embedded <c>wmi.json</c> as text. Exposed so tests can audit the raw file.</summary>
	/// <exception cref="InvalidOperationException">The resource is missing from the assembly.</exception>
	public static string ReadEmbeddedJson()
	{
		var assembly = typeof(WmiCatalog).Assembly;

		// Match by suffix rather than by the exact manifest name: a rename of the root namespace
		// would otherwise turn a working catalog into a runtime failure.
		var name = assembly.GetManifestResourceNames()
			.FirstOrDefault(static candidate => candidate.EndsWith(".wmi.json", StringComparison.OrdinalIgnoreCase))
			?? throw new InvalidOperationException(
				$"Embedded resource '{ResourceName}' was not found in {assembly.GetName().Name}.");

		using var stream = assembly.GetManifestResourceStream(name)
			?? throw new InvalidOperationException($"Embedded resource '{name}' could not be opened.");
		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	}

	/// <summary>Builds a catalog from the JSON shape of <c>wmi.json</c>.</summary>
	/// <exception cref="ArgumentException">The text is empty or is not the expected object.</exception>
	/// <exception cref="InvalidOperationException">A region range is malformed.</exception>
	public static WmiCatalog FromJson(string json)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(json);

		var file = JsonSerializer.Deserialize<CatalogFile>(json, jsonOptions)
			?? throw new ArgumentException("wmi.json did not deserialise into an object.", nameof(json));

		var parsed = new Dictionary<string, WmiEntry>(file.Wmi.Count, StringComparer.OrdinalIgnoreCase);
		foreach (var pair in file.Wmi)
		{
			var key = pair.Key.Trim().ToUpperInvariant();
			parsed[key] = new WmiEntry(key, pair.Value.Manufacturer, pair.Value.Country);
		}

		var regions = file.Regions
			.Select(static region => new WmiRegion(region.Range.Trim().ToUpperInvariant(), region.Country))
			.ToArray();

		return new WmiCatalog(parsed, regions);
	}

	/// <summary>Position of a character in the VIN alphabet, or -1 when it is not a VIN character.</summary>
	public static int RankOf(char character) => Alphabet.IndexOf(char.ToUpperInvariant(character), StringComparison.Ordinal);

	/// <summary>Exact WMI lookup. The first three characters are enough; longer input is truncated.</summary>
	public bool TryGet(string? wmi, [NotNullWhen(true)] out WmiEntry? entry)
	{
		entry = null;
		if (wmi is null || wmi.Length < 3)
		{
			return false;
		}

		if (entries.TryGetValue(wmi[..3], out var found))
		{
			entry = found;
			return true;
		}

		return false;
	}

	/// <summary>The manufacturer for this WMI, or null when the exact prefix is unknown to us.</summary>
	/// <remarks>
	/// There is deliberately no region fallback here: a region tells us a country, never a brand,
	/// and inventing "probably a Renault" from "made in France" would be a lie on the vehicle screen.
	/// </remarks>
	public string? ResolveManufacturer(string? wmi) => TryGet(wmi, out var entry) ? entry.Manufacturer : null;

	/// <summary>The exact country when we know the WMI, otherwise the ISO 3780 region country.</summary>
	public string? ResolveCountry(string? wmi) =>
		TryGet(wmi, out var entry) ? entry.Country : ResolveRegionCountry(wmi);

	/// <summary>
	/// The country of the region block alone, ignoring the exact table. Needs only the first two
	/// characters, so it answers for any VIN whose alphabet is valid.
	/// </summary>
	public string? ResolveRegionCountry(string? wmiOrPrefix)
	{
		if (wmiOrPrefix is null || wmiOrPrefix.Length < 2)
		{
			return null;
		}

		var index = PrefixIndex(wmiOrPrefix[0], wmiOrPrefix[1]);
		return index < 0 ? null : countryByPrefix[index];
	}

	// Flattens every range into the per-prefix lookup array. A malformed range is a bug in our own
	// data file, so it fails loudly at load time rather than silently leaving a hole.
	static string?[] BuildPrefixTable(IReadOnlyList<WmiRegion> regions)
	{
		var table = new string?[Alphabet.Length * Alphabet.Length];
		foreach (var region in regions)
		{
			var (start, end) = ParseRange(region.Range);
			for (var index = start; index <= end; index++)
			{
				table[index] = region.Country;
			}
		}

		return table;
	}

	static (int Start, int End) ParseRange(string range)
	{
		if (range is not { Length: RangeLength } || range[2] != '-')
		{
			throw new InvalidOperationException($"Region range '{range}' must look like \"AA-AH\".");
		}

		var start = PrefixIndex(range[0], range[1]);
		var end = PrefixIndex(range[3], range[4]);
		if (start < 0 || end < 0 || end < start)
		{
			throw new InvalidOperationException($"Region range '{range}' is not a valid VIN prefix range.");
		}

		return (start, end);
	}

	// Rank of a two-character prefix in the VIN alphabet, i.e. its slot in countryByPrefix.
	static int PrefixIndex(char first, char second)
	{
		var firstRank = RankOf(first);
		var secondRank = RankOf(second);
		return firstRank < 0 || secondRank < 0 ? -1 : (firstRank * Alphabet.Length) + secondRank;
	}

	/// <summary>The on-disk shape of wmi.json. Private because the file format is an implementation detail.</summary>
	sealed record CatalogFile
	{
		[JsonPropertyName("wmi")]
		public Dictionary<string, CatalogEntry> Wmi { get; init; } = new();

		[JsonPropertyName("regions")]
		public List<CatalogRegion> Regions { get; init; } = [];
	}

	sealed record CatalogEntry
	{
		[JsonPropertyName("manufacturer")]
		public string Manufacturer { get; init; } = string.Empty;

		[JsonPropertyName("country")]
		public string Country { get; init; } = string.Empty;
	}

	sealed record CatalogRegion
	{
		[JsonPropertyName("range")]
		public string Range { get; init; } = string.Empty;

		[JsonPropertyName("country")]
		public string Country { get; init; } = string.Empty;
	}
}
