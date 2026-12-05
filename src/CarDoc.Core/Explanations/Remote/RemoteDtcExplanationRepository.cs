using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CarDoc.Core.Explanations.Remote;

/// <summary>
/// The real <see cref="IDtcExplanationRepository"/>: POST /api/v1/dtc/explain on the CarDoc backend.
/// </summary>
/// <remarks>
/// Every technical failure is turned into one of the <see cref="ExplanationErrorKind"/> categories
/// here, and only here. Nothing above this class ever sees an HttpRequestException, a status code
/// or a JsonException. The backend's own Ukrainian message is passed through when it has one,
/// because it is written for the driver; otherwise a fixed sentence per category is used.
/// The HttpClient is injected and not owned, the same contract as NhtsaVehicleInfoProvider.
/// </remarks>
public sealed class RemoteDtcExplanationRepository : IDtcExplanationRepository
{
	/// <summary>Longer than the backend's own Gemini timeout (20 s), so the backend answers first.</summary>
	static readonly TimeSpan defaultTimeout = TimeSpan.FromSeconds(30);

	readonly HttpClient httpClient;
	readonly IBackendEndpoint endpoint;
	readonly TimeSpan timeout;

	public RemoteDtcExplanationRepository(HttpClient httpClient, IBackendEndpoint endpoint)
		: this(httpClient, endpoint, defaultTimeout)
	{
	}

	/// <param name="httpClient">Injected, not owned, never disposed here.</param>
	/// <param name="endpoint">Read per request, so a changed address applies to the next call.</param>
	/// <param name="timeout">Per-request budget, applied through a linked token.</param>
	public RemoteDtcExplanationRepository(HttpClient httpClient, IBackendEndpoint endpoint, TimeSpan timeout)
	{
		ArgumentNullException.ThrowIfNull(httpClient);
		ArgumentNullException.ThrowIfNull(endpoint);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

		this.httpClient = httpClient;
		this.endpoint = endpoint;
		this.timeout = timeout;
	}

	public async Task<ExplanationResult> ExplainAsync(ExplanationQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);
		cancellationToken.ThrowIfCancellationRequested();

		var baseUri = endpoint.BaseUri;
		var requestUri = new Uri($"{baseUri.AbsoluteUri.TrimEnd('/')}/api/v1/dtc/explain");
		var body = new ExplainRequestDto(query.Code, ExplanationMapper.ToDto(query.Vehicle), ExplanationMapper.ToDto(query.Readings));

		using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		attempt.CancelAfter(timeout);

		try
		{
			using var content = JsonContent.Create(body, ExplanationJsonContext.Default.ExplainRequestDto);
			using var response = await httpClient.PostAsync(requestUri, content, attempt.Token).ConfigureAwait(false);
			var json = await response.Content.ReadAsStringAsync(attempt.Token).ConfigureAwait(false);

			if (!response.IsSuccessStatusCode)
			{
				return FromErrorStatus(response.StatusCode, ReadServerMessage(json));
			}

			var dto = JsonSerializer.Deserialize(json, ExplanationJsonContext.Default.ExplanationDto);
			var explanation = ExplanationMapper.ToDomain(dto);
			return explanation is null
				? ExplanationResult.Fail(ExplanationErrorKind.InvalidResponse, "Сервер повернув неповну відповідь.")
				: ExplanationResult.Success(explanation);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (OperationCanceledException)
		{
			return ExplanationResult.Fail(
				ExplanationErrorKind.Timeout,
				$"Сервер не відповів за {timeout.TotalSeconds:0} с. Перевірте, чи він запущений.");
		}
		catch (HttpRequestException)
		{
			return ExplanationResult.Fail(
				ExplanationErrorKind.NoConnection,
				$"Немає зв'язку з сервером {baseUri.Authority}. Перевірте адресу і мережу.");
		}
		catch (JsonException)
		{
			return ExplanationResult.Fail(
				ExplanationErrorKind.InvalidResponse,
				"Сервер повернув відповідь, яку не вдалося прочитати.");
		}
	}

	static ExplanationResult FromErrorStatus(HttpStatusCode status, string? serverMessage)
	{
		var (kind, fallback) = status switch
		{
			HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest =>
				(ExplanationErrorKind.InvalidInput, "Сервер не прийняв код. Перевірте його формат."),
			HttpStatusCode.ServiceUnavailable =>
				(ExplanationErrorKind.AiUnavailable, "AI-сервіс тимчасово недоступний. Спробуйте ще раз."),
			HttpStatusCode.GatewayTimeout =>
				(ExplanationErrorKind.Timeout, "AI-сервіс не відповів вчасно. Спробуйте ще раз."),
			HttpStatusCode.BadGateway =>
				(ExplanationErrorKind.InvalidResponse, "AI повернув відповідь, яку не вдалося розібрати."),
			_ => (ExplanationErrorKind.Server, $"Сервер відповів помилкою {(int)status}."),
		};

		return ExplanationResult.Fail(kind, serverMessage ?? fallback);
	}

	static string? ReadServerMessage(string json)
	{
		try
		{
			var envelope = JsonSerializer.Deserialize(json, ExplanationJsonContext.Default.ErrorEnvelopeDto);
			var message = envelope?.Error?.Message;
			return string.IsNullOrWhiteSpace(message) ? null : message;
		}
		catch (JsonException)
		{
			return null;
		}
	}
}
