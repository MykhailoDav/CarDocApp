using System.Text.Json;
using System.Text.Json.Serialization;

namespace CarDoc.Core.Oem;

/// <summary>
/// Serves the manufacturer-specific parameters that apply to a given car, read from the embedded
/// <c>oem-parameters.json</c> catalog.
/// </summary>
/// <remarks>
/// NOT ONE OEM PID IS HARDCODED IN C#, and none are known yet. The pipeline is deliberately:
/// CarDoc.PidScanner finds something that answers on a live car, a human writes it into
/// oem-parameters.json, and the app offers it with no code change at all. That is why the shipped
/// catalog is empty and why <see cref="HasParametersForAsync"/> answering false for every car today
/// is the CORRECT behaviour - the OEM screen hides itself on exactly that answer.
/// <para>
/// The catalog file looks like this (the file itself carries no comments, JSON has none):
/// <code>
/// {
///   "schemaVersion": 1,
///   "parameters": [
///     {
///       "id": "renault.7e1.22f190",      // stable, referenced from a vehicle profile
///       "manufacturer": "Renault",       // matched case-insensitively
///       "vinPrefix": "VF1",              // optional; when set it decides on its own
///       "ecuHeader": "7E1",              // ATSH target; the module answers from 7E9
///       "service": 34,                   // DECIMAL: 34 = 0x22 ReadDataByIdentifier, 33 = 0x21
///       "pidHex": "F1 90",               // identifier bytes, spaces ignored
///       "byteOffset": 0,                 // where the value starts in the stripped payload
///       "byteCount": 2,                  // how many bytes it spans (A, B, C, D)
///       "formula": "(256*A+B)/4",        // see OemFormulaCompiler for the whole language
///       "scale": 1.0,                    // value = formula * scale + offset
///       "offset": -40.0,
///       "name": "Температура КПП",
///       "unit": "°C",
///       "min": -40, "max": 215,
///       "category": "Transmission"
///     }
///   ]
/// }
/// </code>
/// </para>
/// <para>
/// Every entry is validated and its formula is compiled when the catalog is LOADED, so a typo in
/// the JSON surfaces at startup rather than as a dead tile three screens later.
/// </para>
/// </remarks>
public sealed class OemParameterProvider : IOemParameterProvider
{
	/// <summary>File name of the embedded catalog; the resource is found by this suffix.</summary>
	const string catalogResourceFileName = "oem-parameters.json";

	/// <summary>Legacy manufacturer-specific service: read local identifier.</summary>
	const byte readLocalIdentifierService = 0x21;

	/// <summary>UDS ReadDataByIdentifier.</summary>
	const byte readDataByIdentifierService = 0x22;

	// Web defaults give camelCase names and case-insensitive matching, which is what a hand edited
	// file needs. Comments and trailing commas are tolerated for the same reason.
	static readonly JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web)
	{
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,

		// A human writes this file, so the category is spelled out ("Transmission") rather than
		// being a number nobody can remember.
		Converters = { new JsonStringEnumConverter() },
	};

	readonly IReadOnlyList<OemPidDefinition> parameters;

	/// <summary>Loads the catalog embedded in CarDoc.Core.</summary>
	public OemParameterProvider()
		: this(ReadEmbeddedCatalog())
	{
	}

	/// <summary>Loads a catalog from JSON. Used by the tests and by a future user supplied file.</summary>
	internal OemParameterProvider(string json)
	{
		parameters = Parse(json);
	}

	/// <summary>Builds a provider from a JSON document instead of the embedded catalog.</summary>
	/// <exception cref="InvalidOperationException">The document is not a usable catalog.</exception>
	/// <exception cref="OemFormulaException">One of the entries has a formula that cannot be compiled.</exception>
	public static OemParameterProvider FromJson(string json)
	{
		if (json is null)
		{
			throw new ArgumentNullException(nameof(json));
		}

		return new OemParameterProvider(json);
	}

	/// <summary>Builds a provider from a stream of JSON; the stream is read to the end and disposed.</summary>
	public static OemParameterProvider FromStream(Stream stream)
	{
		if (stream is null)
		{
			throw new ArgumentNullException(nameof(stream));
		}

		using var reader = new StreamReader(stream);
		return new OemParameterProvider(reader.ReadToEnd());
	}

	/// <summary>Every definition in the loaded catalog, with its decoder already compiled.</summary>
	public IReadOnlyList<OemPidDefinition> All => parameters;

	/// <inheritdoc />
	public Task<IReadOnlyList<OemPidDefinition>> GetForVehicleAsync(string? vin, string? manufacturer, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		// Not async: nothing here awaits anything, and an async method without an await is a
		// compile error in this repo for exactly that reason.
		IReadOnlyList<OemPidDefinition> matches =
			[.. parameters.Where(definition => Matches(definition, vin, manufacturer))];
		return Task.FromResult(matches);
	}

	/// <inheritdoc />
	public Task<bool> HasParametersForAsync(string? vin, string? manufacturer, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		return Task.FromResult(parameters.Any(definition => Matches(definition, vin, manufacturer)));
	}

	/// <summary>
	/// VIN prefix first, manufacturer second.
	/// </summary>
	/// <remarks>
	/// A definition captured on a Renault must never be offered on another make, so a definition
	/// with a VIN prefix is offered only to a VIN that starts with it. When the car refuses to
	/// report a VIN at all - which happens, and the OEM screen still has to work - the make is the
	/// only evidence left, and with neither VIN nor make nothing is offered.
	/// </remarks>
	internal static bool Matches(OemPidDefinition definition, string? vin, string? manufacturer)
	{
		if (!string.IsNullOrWhiteSpace(definition.VinPrefix) && !string.IsNullOrWhiteSpace(vin))
		{
			return vin.Trim().StartsWith(definition.VinPrefix.Trim(), StringComparison.OrdinalIgnoreCase);
		}

		return ManufacturerMatches(definition, manufacturer);
	}

	static bool ManufacturerMatches(OemPidDefinition definition, string? manufacturer) =>
		!string.IsNullOrWhiteSpace(manufacturer)
		&& string.Equals(definition.Manufacturer?.Trim(), manufacturer.Trim(), StringComparison.OrdinalIgnoreCase);

	static IReadOnlyList<OemPidDefinition> Parse(string json)
	{
		if (string.IsNullOrWhiteSpace(json))
		{
			return [];
		}

		OemParameterCatalog? catalog;
		try
		{
			catalog = JsonSerializer.Deserialize<OemParameterCatalog>(json, jsonOptions);
		}
		catch (JsonException exception)
		{
			throw new InvalidOperationException(
				$"The OEM parameter catalog is not valid JSON: {exception.Message}",
				exception);
		}

		if (catalog is null)
		{
			return [];
		}

		var compiled = new List<OemPidDefinition>(catalog.Parameters.Count);
		foreach (var definition in catalog.Parameters)
		{
			if (definition is null)
			{
				continue;
			}

			Validate(definition);

			// Compiling here is the point: a broken formula must fail while the catalog is being
			// loaded, never while the value is being read.
			compiled.Add(definition with { Decoder = OemFormulaCompiler.CompileDecoder(definition) });
		}

		return compiled;
	}

	static void Validate(OemPidDefinition definition)
	{
		if (string.IsNullOrWhiteSpace(definition.Id))
		{
			throw new InvalidOperationException("Every OEM parameter needs a non-empty id.");
		}

		if (string.IsNullOrWhiteSpace(definition.EcuHeader))
		{
			throw new InvalidOperationException($"OEM parameter '{definition.Id}' has no ECU header, e.g. \"7E1\".");
		}

		if (string.IsNullOrWhiteSpace(definition.PidHex))
		{
			throw new InvalidOperationException($"OEM parameter '{definition.Id}' has no identifier bytes.");
		}

		// Catches the classic mix-up of writing 22 (decimal) when 0x22 was meant: the service field
		// is a plain JSON number, so ReadDataByIdentifier is 34 and not 22.
		if (definition.Service is not (readLocalIdentifierService or readDataByIdentifierService))
		{
			throw new InvalidOperationException(
				$"OEM parameter '{definition.Id}' uses service {definition.Service}; only 33 (0x21) and 34 (0x22) are supported.");
		}
	}

	static string ReadEmbeddedCatalog()
	{
		var assembly = typeof(OemParameterProvider).Assembly;
		var resourceName = Array.Find(
			assembly.GetManifestResourceNames(),
			candidate => candidate.EndsWith(catalogResourceFileName, StringComparison.OrdinalIgnoreCase));

		if (resourceName is null)
		{
			throw new InvalidOperationException(
				$"The embedded OEM catalog '{catalogResourceFileName}' is missing from {assembly.GetName().Name}.");
		}

		using var stream = assembly.GetManifestResourceStream(resourceName)
			?? throw new InvalidOperationException($"The embedded OEM catalog '{resourceName}' could not be opened.");
		using var reader = new StreamReader(stream);
		return reader.ReadToEnd();
	}
}

/// <summary>The shape of oem-parameters.json: a schema version and a flat list of definitions.</summary>
/// <remarks>
/// The version exists so that a catalog written for a later shape can be rejected instead of being
/// half understood. Nothing reads it yet; there is only version 1.
/// </remarks>
sealed class OemParameterCatalog
{
	public int SchemaVersion { get; init; } = 1;

	public List<OemPidDefinition> Parameters { get; init; } = [];
}
