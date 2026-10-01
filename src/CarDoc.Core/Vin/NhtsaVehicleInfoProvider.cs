using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CarDoc.Core.Vin;

/// <summary>
/// Online VIN lookup against the NHTSA vPIC service ("DecodeVinValues").
/// </summary>
/// <remarks>
/// Two properties of this service decide the whole design of this class.
/// First, it knows North American VINs very well and European ones only patchily: a Renault
/// "VF1..." frequently comes back with empty fields, which is why <see cref="OfflineVinInfoProvider"/>
/// remains the source of truth for make and country and why the composite provider MERGES the two
/// instead of letting the online answer replace the offline one.
/// Second, it is a remote service on the other side of a phone's data connection, and a diagnostic
/// session must never wait on it or die with it: every failure - no network, DNS, a 500, malformed
/// JSON, our own short timeout - is answered with null, quietly. CarDoc.Core has no logger by
/// design, so there is nothing to log to; the caller simply falls back to the offline decode.
/// The <see cref="HttpClient"/> is injected rather than created so that the app can register it with
/// AddHttpClient (handler pooling, DNS refresh) and so that tests can plug a stub handler in. It is
/// NOT owned by this class and therefore never disposed here.
/// </remarks>
public sealed class NhtsaVehicleInfoProvider : IVehicleInfoProvider
{
	/// <summary>
	/// The absolute endpoint. Absolute on purpose: an injected client may carry any BaseAddress (or
	/// none at all), and the request must not depend on how DI happened to configure it.
	/// </summary>
	static readonly Uri decodeVinValuesEndpoint = new("https://vpic.nhtsa.dot.gov/api/vehicles/DecodeVinValues/");

	/// <summary>Short by intent: the answer is a nicety, the diagnostic session is the product.</summary>
	static readonly TimeSpan defaultTimeout = TimeSpan.FromSeconds(6);

	readonly HttpClient httpClient;
	readonly TimeSpan timeout;

	/// <param name="httpClient">Injected client; typically registered with AddHttpClient.</param>
	public NhtsaVehicleInfoProvider(HttpClient httpClient)
		: this(httpClient, defaultTimeout)
	{
	}

	/// <param name="httpClient">Injected client; typically registered with AddHttpClient.</param>
	/// <param name="timeout">
	/// Per-request budget. Applied through a linked token rather than through
	/// <see cref="HttpClient.Timeout"/>, because mutating an injected, possibly shared client is a
	/// side effect this class has no right to cause.
	/// </param>
	public NhtsaVehicleInfoProvider(HttpClient httpClient, TimeSpan timeout)
	{
		ArgumentNullException.ThrowIfNull(httpClient);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

		this.httpClient = httpClient;
		this.timeout = timeout;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Returns null for every failure. The one exception is cancellation by the CALLER's token: that
	/// is not a failure of the lookup but an explicit instruction, and it propagates.
	/// </remarks>
	public async Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (string.IsNullOrWhiteSpace(vin))
		{
			return null;
		}

		var trimmedVin = vin.Trim();
		var requestUri = new Uri(decodeVinValuesEndpoint, $"{Uri.EscapeDataString(trimmedVin)}?format=json");

		try
		{
			using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			attempt.CancelAfter(timeout);

			using var response = await httpClient.GetAsync(requestUri, attempt.Token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				return null;
			}

			var json = await response.Content.ReadAsStringAsync(attempt.Token).ConfigureAwait(false);
			var payload = JsonSerializer.Deserialize(json, NhtsaJson.Default.NhtsaDecodeVinValuesResponse);
			if (payload?.Results is not { Count: > 0 } results)
			{
				return null;
			}

			return ToDetails(trimmedVin, results[0]);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// The caller pulled the plug (screen closed, disconnect pressed). Honour it.
			throw;
		}
		catch (Exception)
		{
			// Everything else - offline phone, DNS failure, captive portal HTML instead of JSON, a
			// 500, our own timeout - means exactly one thing to the app: no online details. A car
			// diagnostic must never be blocked by a web service, so this stays deliberately silent.
			return null;
		}
	}

	/// <summary>
	/// Maps one vPIC result row. An answer whose every field is empty is reported as "no answer":
	/// vPIC returns a populated envelope even for a VIN it cannot decode at all.
	/// </summary>
	static VehicleDetails? ToDetails(string vin, NhtsaVinResult result)
	{
		var details = new VehicleDetails(
			Vin: vin,
			Make: Normalize(result.Make),
			Model: Normalize(result.Model),
			ModelYear: ParseYear(result.ModelYear),
			EngineCylinders: Normalize(result.EngineCylinders),
			DisplacementL: Normalize(result.DisplacementL),
			FuelTypePrimary: Normalize(result.FuelTypePrimary),
			BodyClass: Normalize(result.BodyClass),
			TransmissionStyle: Normalize(result.TransmissionStyle),
			DriveType: Normalize(result.DriveType),
			Source: VehicleDetailsSources.Nhtsa);

		var hasAnything = details.Make is not null
			|| details.Model is not null
			|| details.ModelYear is not null
			|| details.EngineCylinders is not null
			|| details.DisplacementL is not null
			|| details.FuelTypePrimary is not null
			|| details.BodyClass is not null
			|| details.TransmissionStyle is not null
			|| details.DriveType is not null;

		return hasAnything ? details : null;
	}

	/// <summary>vPIC writes "" - not null - for everything it does not know. Normalise it away.</summary>
	static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

	/// <summary>The model year arrives as text ("2010"), and as "" when unknown.</summary>
	static int? ParseYear(string? value) =>
		int.TryParse(Normalize(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
		&& year is >= 1900 and <= 2200
			? year
			: null;
}

/// <summary>The vPIC envelope: a count and a single result row for a DecodeVinValues call.</summary>
sealed record NhtsaDecodeVinValuesResponse
{
	[JsonPropertyName("Count")]
	public int Count { get; init; }

	[JsonPropertyName("Results")]
	public List<NhtsaVinResult>? Results { get; init; }
}

/// <summary>
/// One vPIC result row, cut down to the fields <see cref="VehicleDetails"/> actually carries.
/// </summary>
/// <remarks>
/// vPIC returns well over a hundred properties; the unmapped ones are ignored by default. Every
/// field is a string because the service formats numbers as text and uses "" for "unknown".
/// </remarks>
sealed record NhtsaVinResult
{
	[JsonPropertyName("Make")]
	public string? Make { get; init; }

	[JsonPropertyName("Model")]
	public string? Model { get; init; }

	[JsonPropertyName("ModelYear")]
	public string? ModelYear { get; init; }

	[JsonPropertyName("EngineCylinders")]
	public string? EngineCylinders { get; init; }

	[JsonPropertyName("DisplacementL")]
	public string? DisplacementL { get; init; }

	[JsonPropertyName("FuelTypePrimary")]
	public string? FuelTypePrimary { get; init; }

	[JsonPropertyName("BodyClass")]
	public string? BodyClass { get; init; }

	[JsonPropertyName("TransmissionStyle")]
	public string? TransmissionStyle { get; init; }

	[JsonPropertyName("DriveType")]
	public string? DriveType { get; init; }
}

/// <summary>
/// Source-generated metadata for the vPIC payload.
/// </summary>
/// <remarks>
/// Source generation rather than reflection so that the MAUI app can be trimmed and published AOT
/// without the serializer silently losing these types.
/// </remarks>
[JsonSerializable(typeof(NhtsaDecodeVinValuesResponse))]
sealed partial class NhtsaJson : JsonSerializerContext
{
}
