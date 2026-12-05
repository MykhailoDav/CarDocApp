using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CarDoc.Services;

/// <summary>
/// Calls the CarDoc AI backend: POST /api/v1/dtc/explain.
/// </summary>
/// <remarks>
/// Every failure the user can do something about - no network, wrong address, a timeout, a
/// backend error - comes out as a <see cref="BackendException"/> carrying a Ukrainian sentence.
/// Cancellation by the caller's own token is the one exception and propagates as is.
/// </remarks>
public sealed class DtcExplainApiClient
{
	/// <summary>Name of the pooled HttpClient registered for the backend.</summary>
	public const string HttpClientName = "cardoc-backend";

	/// <summary>Longer than the backend's own Gemini timeout (20 s), so the backend answers first.</summary>
	static readonly TimeSpan requestTimeout = TimeSpan.FromSeconds(30);

	readonly IHttpClientFactory httpClientFactory;
	readonly BackendSettings settings;

	public DtcExplainApiClient(IHttpClientFactory httpClientFactory, BackendSettings settings)
	{
		ArgumentNullException.ThrowIfNull(httpClientFactory);
		ArgumentNullException.ThrowIfNull(settings);

		this.httpClientFactory = httpClientFactory;
		this.settings = settings;
	}

	/// <summary>Asks the backend to explain one trouble code.</summary>
	/// <param name="code">The trouble code, e.g. "P0401".</param>
	/// <param name="vehicle">The car the code was read from, or null when unknown or not wanted.</param>
	/// <param name="cancellationToken">Cancels the request; the screen passes its own.</param>
	public async Task<DtcExplanationDto> ExplainAsync(
		string code,
		VehicleContextDto? vehicle,
		CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(code);

		var endpoint = new Uri($"{settings.BaseUrl}/api/v1/dtc/explain");
		var client = httpClientFactory.CreateClient(HttpClientName);

		using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		attempt.CancelAfter(requestTimeout);

		try
		{
			using var content = JsonContent.Create(new ExplainRequestDto(code.Trim(), vehicle), BackendJson.Default.ExplainRequestDto);
			using var response = await client.PostAsync(endpoint, content, attempt.Token).ConfigureAwait(false);
			var json = await response.Content.ReadAsStringAsync(attempt.Token).ConfigureAwait(false);

			if (!response.IsSuccessStatusCode)
			{
				throw new BackendException(ReadErrorMessage(json)
					?? $"Сервер відповів помилкою {(int)response.StatusCode}.");
			}

			var explanation = JsonSerializer.Deserialize(json, BackendJson.Default.DtcExplanationDto);
			if (explanation is null || string.IsNullOrWhiteSpace(explanation.Code) || string.IsNullOrWhiteSpace(explanation.Summary))
			{
				throw new BackendException("Сервер повернув неповну відповідь.");
			}

			return explanation;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException)
		{
			throw new BackendException("Сервер не відповів за 30 секунд. Перевірте, чи він запущений.");
		}
		catch (HttpRequestException)
		{
			throw new BackendException($"Немає зв'язку з сервером {settings.BaseUrl}. Перевірте адресу і мережу.");
		}
		catch (JsonException)
		{
			throw new BackendException("Сервер повернув відповідь, яку не вдалося прочитати.");
		}
	}

	static string? ReadErrorMessage(string json)
	{
		try
		{
			var envelope = JsonSerializer.Deserialize(json, BackendJson.Default.BackendErrorEnvelope);
			var message = envelope?.Error?.Message;
			return string.IsNullOrWhiteSpace(message) ? null : message;
		}
		catch (JsonException)
		{
			return null;
		}
	}
}

/// <summary>A backend call failed; <see cref="Exception.Message"/> is safe to show to the user.</summary>
public sealed class BackendException : Exception
{
	public BackendException(string message)
		: base(message)
	{
	}
}

/// <summary>Body of POST /api/v1/dtc/explain. A null vehicle is left out of the JSON entirely.</summary>
public sealed record ExplainRequestDto(string Code, VehicleContextDto? Vehicle);

/// <summary>What the app knows about the car; any field may be null.</summary>
public sealed record VehicleContextDto(string? Make, string? Model, int? Year);

/// <summary>Successful answer of POST /api/v1/dtc/explain, exactly as the backend sends it.</summary>
public sealed record DtcExplanationDto
{
	public string RequestId { get; init; } = string.Empty;

	public string Code { get; init; } = string.Empty;

	/// <summary>powertrain, chassis, body or network.</summary>
	[JsonPropertyName("system")]
	public string VehicleSystem { get; init; } = string.Empty;

	public bool ManufacturerSpecific { get; init; }

	public string Title { get; init; } = string.Empty;

	/// <summary>low, medium, high or critical.</summary>
	public string Severity { get; init; } = string.Empty;

	/// <summary>ok, caution or stop.</summary>
	public string DriveAdvice { get; init; } = string.Empty;

	/// <summary>"Renault Grand Espace 2010" when the request carried a vehicle, otherwise null.</summary>
	public string? VehicleLabel { get; init; }

	public string Summary { get; init; } = string.Empty;

	public List<string> PossibleCauses { get; init; } = [];

	public List<string> RecommendedActions { get; init; } = [];

	public string Model { get; init; } = string.Empty;

	public int LatencyMs { get; init; }

	public string Disclaimer { get; init; } = string.Empty;
}

/// <summary>The backend's error envelope: {"error": {"code", "message", "request_id"}}.</summary>
public sealed record BackendErrorEnvelope
{
	public BackendErrorDto? Error { get; init; }
}

public sealed record BackendErrorDto
{
	public string? Code { get; init; }

	public string? Message { get; init; }

	public string? RequestId { get; init; }
}

/// <summary>Source-generated JSON metadata, snake_case to match FastAPI.</summary>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ExplainRequestDto))]
[JsonSerializable(typeof(DtcExplanationDto))]
[JsonSerializable(typeof(BackendErrorEnvelope))]
sealed partial class BackendJson : JsonSerializerContext
{
}
