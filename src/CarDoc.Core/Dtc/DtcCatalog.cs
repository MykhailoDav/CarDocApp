using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using CarDoc.Core.Models;

namespace CarDoc.Core.Dtc;

/// <summary>One row of the embedded <c>dtc-codes.json</c> table.</summary>
/// <remarks>
/// Both languages are stored: the UI speaks Ukrainian, while the English text is what makes a bug
/// report or a web search possible when a user sends us a screenshot.
/// </remarks>
sealed class DtcCatalogEntry
{
	[JsonPropertyName("code")]
	public string Code { get; set; } = string.Empty;

	[JsonPropertyName("en")]
	public string English { get; set; } = string.Empty;

	[JsonPropertyName("uk")]
	public string Ukrainian { get; set; } = string.Empty;
}

/// <summary>
/// Source-generated metadata for the table. Reflection-free deserialisation keeps the catalog
/// working when the Android app is published trimmed, which a plain
/// <c>JsonSerializer.Deserialize&lt;T&gt;</c> would not.
/// </summary>
[JsonSerializable(typeof(DtcCatalogEntry[]), TypeInfoPropertyName = "DtcCatalogEntryArray")]
sealed partial class DtcCatalogSerializerContext : JsonSerializerContext
{
}

/// <summary>
/// Offline catalog of generic (SAE J2012) trouble code descriptions, loaded once from the JSON
/// table embedded in this assembly.
/// </summary>
/// <remarks>
/// The table is DATA, not C#: adding a code must never mean recompiling logic. Loading is lazy and
/// thread-safe and the parsed dictionary is shared by every instance, because a diagnostic session
/// may construct the catalog from several places at once while the adapter is busy.
/// Only generic codes can live here. A manufacturer-specific code (first digit 1 or 3) means
/// whatever Renault, VAG or Toyota decided it means, so <see cref="Describe"/> says exactly that
/// instead of inventing a description.
/// </remarks>
public sealed class DtcCatalog : IDtcCatalog
{
	/// <summary>File name of the embedded table, without the namespace prefix MSBuild adds.</summary>
	internal const string ResourceFileName = "dtc-codes.json";

	/// <summary>
	/// The logical name MSBuild gives the file: root namespace + folder + file name. A mismatch
	/// here is THE classic way this class breaks, which is why the lookup below falls back to a
	/// suffix match and the failure message lists what the assembly actually contains.
	/// </summary>
	internal const string ExpectedResourceName = "CarDoc.Core.Resources.dtc-codes.json";

	internal const string MalformedCodeText = "Невідомий код несправності";

	internal const string UnknownGenericText = "загальний код, опис відсутній у словнику";

	internal const string ManufacturerSpecificText = "код виробника, значення залежить від марки автомобіля";

	// Parsing 700-odd rows costs a few milliseconds and the result never changes, so it is built
	// exactly once per process, on whichever thread happens to ask first.
	static readonly Lazy<IReadOnlyDictionary<string, DtcCatalogEntry>> descriptions = new(BuildIndex);

	/// <summary>How many generic codes the embedded table knows.</summary>
	public int Count => descriptions.Value.Count;

	/// <summary>Ukrainian description of a known generic code; false for anything else.</summary>
	public bool TryGetDescription(string code, [MaybeNullWhen(false)] out string description)
	{
		if (DtcDecoder.TryNormalize(code, out var normalized)
			&& descriptions.Value.TryGetValue(normalized, out var entry))
		{
			description = entry.Ukrainian;
			return true;
		}

		description = null;
		return false;
	}

	/// <summary>
	/// Always returns something printable, and never throws - this text goes straight into the
	/// fault list, where a malformed code is somebody else's bug and not the driver's problem.
	/// </summary>
	public string Describe(string code)
	{
		if (!DtcDecoder.TryNormalize(code, out var normalized))
		{
			return MalformedCodeText;
		}

		if (descriptions.Value.TryGetValue(normalized, out var entry))
		{
			return entry.Ukrainian;
		}

		// Nothing in the table: say what the code structurally IS rather than pretending to know
		// what it means. A manufacturer-specific code deserves a different sentence, because for
		// it no dictionary in the world would help - only the make's own documentation.
		var system = SystemName(DtcDecoder.SystemOf(normalized));
		return DtcDecoder.IsManufacturerSpecific(normalized)
			? $"{normalized}: {system} - {ManufacturerSpecificText}"
			: $"{normalized}: {system} - {UnknownGenericText}";
	}

	/// <summary>
	/// The raw rows of the embedded file, duplicates included and in file order. Exists so the
	/// test suite can prove the resource is really embedded and the table really is clean.
	/// </summary>
	internal static IReadOnlyList<DtcCatalogEntry> ReadEntries()
	{
		using var stream = OpenResourceStream();
		var entries = JsonSerializer.Deserialize(stream, DtcCatalogSerializerContext.Default.DtcCatalogEntryArray);
		return entries ?? throw new InvalidOperationException($"'{ResourceFileName}' is not a JSON array.");
	}

	/// <summary>Opens the embedded table, by exact logical name when possible.</summary>
	internal static Stream OpenResourceStream()
	{
		var assembly = typeof(DtcCatalog).Assembly;
		var names = assembly.GetManifestResourceNames();
		var name = Array.Find(names, candidate => string.Equals(candidate, ExpectedResourceName, StringComparison.Ordinal))
			?? Array.Find(names, candidate => candidate.EndsWith(ResourceFileName, StringComparison.OrdinalIgnoreCase));

		if (name is null)
		{
			throw new InvalidOperationException(
				$"Embedded resource '{ExpectedResourceName}' was not found. The assembly contains: "
				+ (names.Length == 0 ? "(nothing)" : string.Join(", ", names)));
		}

		return assembly.GetManifestResourceStream(name)
			?? throw new InvalidOperationException($"Embedded resource '{name}' could not be opened.");
	}

	static IReadOnlyDictionary<string, DtcCatalogEntry> BuildIndex()
	{
		var index = new Dictionary<string, DtcCatalogEntry>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in ReadEntries())
		{
			if (string.IsNullOrWhiteSpace(entry.Code))
			{
				continue;
			}

			// First definition wins. A duplicated line is a data bug that the test suite catches;
			// it must not throw here, in the middle of reading fault codes from a car.
			index.TryAdd(entry.Code.Trim().ToUpperInvariant(), entry);
		}

		return index;
	}

	// Ukrainian names of the four systems, used only by the fallback text.
	static string SystemName(DtcSystem system) => system switch
	{
		DtcSystem.Chassis => "шасі (гальма, підвіска, кермо)",
		DtcSystem.Body => "кузовна електроніка",
		DtcSystem.Network => "мережа обміну даними",
		_ => "силовий агрегат (двигун і трансмісія)",
	};
}
