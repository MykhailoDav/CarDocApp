using System.Net;
using System.Text;
using CarDoc.Core.Explanations;
using CarDoc.Core.Explanations.Remote;
using CarDoc.Core.Models;

namespace CarDoc.Core.Tests.Explanations;

/// <summary>
/// The real repository against a stub HTTP handler: every transport failure must come out as one
/// category with a Ukrainian sentence, and nothing technical may leak above this class.
/// </summary>
public sealed class RemoteDtcExplanationRepositoryTests
{
	const string okBody = """
		{
		  "request_id": "3f9c1a7b2e10",
		  "code": "P0401",
		  "system": "powertrain",
		  "manufacturer_specific": false,
		  "title": "Недостатня витрата в системі EGR",
		  "severity": "medium",
		  "drive_advice": "caution",
		  "vehicle_label": "Renault Grand Espace 2010",
		  "summary": "Клапан EGR пропускає замало відпрацьованих газів.",
		  "possible_causes": ["Закоксований клапан EGR", "Забитий канал"],
		  "recommended_actions": ["Перевірити клапан EGR"],
		  "model": "gemini-3.8-flash",
		  "latency_ms": 2140,
		  "disclaimer": "Пояснення згенероване AI і є довідковим."
		}
		""";

	static readonly ExplanationQuery query = new("P0401", null);

	[Fact]
	public async Task Ok_IsMappedToTheDomainModel()
	{
		var repository = Create((request, token) => Respond(HttpStatusCode.OK, okBody));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.IsSuccess.Should().BeTrue();
		result.Value!.Severity.Should().Be(ExplanationSeverity.Medium);
		result.Value.DriveAdvice.Should().Be(DriveAdvice.Caution);
		result.Value.System.Should().Be(DtcSystem.Powertrain);
		result.Value.VehicleLabel.Should().Be("Renault Grand Espace 2010");
		result.Value.PossibleCauses.Should().HaveCount(2);
		result.Value.IsDemo.Should().BeFalse();
	}

	[Fact]
	public async Task Request_GoesToTheConfiguredAddressAndOmitsAMissingVehicle()
	{
		Uri? seenUri = null;
		string? seenBody = null;
		var repository = Create(async (request, token) =>
		{
			seenUri = request.RequestUri;
			seenBody = await request.Content!.ReadAsStringAsync(token);
			return await Respond(HttpStatusCode.OK, okBody);
		});

		await repository.ExplainAsync(query, CancellationToken.None);

		seenUri.Should().Be(new Uri("http://10.0.2.2:8000/api/v1/dtc/explain"));
		seenBody.Should().Contain("\"code\":\"P0401\"");
		seenBody.Should().NotContain("vehicle");
	}

	[Fact]
	public async Task Request_CarriesTheVehicleInSnakeCase()
	{
		string? seenBody = null;
		var repository = Create(async (request, token) =>
		{
			seenBody = await request.Content!.ReadAsStringAsync(token);
			return await Respond(HttpStatusCode.OK, okBody);
		});

		await repository.ExplainAsync(new ExplanationQuery("P0401", new ExplanationVehicle("Renault", "Grand Espace", 2010)), CancellationToken.None);

		seenBody.Should().Contain("\"vehicle\":{\"make\":\"Renault\",\"model\":\"Grand Espace\",\"year\":2010}");
	}

	[Fact]
	public async Task Lab6Fields_AreMapped()
	{
		const string body = """
			{"request_id":"1","code":"P1234","system":"powertrain","manufacturer_specific":true,
			 "status":"insufficient_data","title":"Код виробника","severity":"medium","drive_advice":"caution",
			 "summary":"Значення коду залежить від марки.","possible_causes":[],"recommended_actions":["Зверніться до дилера"],
			 "grounding":{"catalog_match":false,"catalog_title":null,"readings_used":2},
			 "model":"gemini-3.8-flash","latency_ms":900,"disclaimer":"Довідково."}
			""";
		var repository = Create((request, token) => Respond(HttpStatusCode.OK, body));

		var result = await repository.ExplainAsync(new ExplanationQuery("P1234", null), CancellationToken.None);

		result.Value!.Status.Should().Be(ExplanationStatus.InsufficientData);
		result.Value.Grounding.Should().Be(new ExplanationGrounding(false, null, 2));
	}

	[Fact]
	public async Task UnknownStatus_IsInvalidResponse()
	{
		var repository = Create((request, token) => Respond(HttpStatusCode.OK, okBody.Replace("\"code\"", "\"status\": \"maybe\", \"code\"", StringComparison.Ordinal)));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.Failure!.Kind.Should().Be(ExplanationErrorKind.InvalidResponse);
	}

	[Fact]
	public async Task Request_CarriesReadings()
	{
		string? seenBody = null;
		var repository = Create(async (request, token) =>
		{
			seenBody = await request.Content!.ReadAsStringAsync(token);
			return await Respond(HttpStatusCode.OK, okBody);
		});

		await repository.ExplainAsync(new ExplanationQuery("P0128", null, [new("Температура ОР", 62, "°C")]), CancellationToken.None);

		seenBody.Should().Contain("\"readings\":[{\"name\":");
		seenBody.Should().Contain("\"value\":62");
	}

	[Theory]
	[InlineData(HttpStatusCode.UnprocessableEntity, ExplanationErrorKind.InvalidInput)]
	[InlineData(HttpStatusCode.ServiceUnavailable, ExplanationErrorKind.AiUnavailable)]
	[InlineData(HttpStatusCode.GatewayTimeout, ExplanationErrorKind.Timeout)]
	[InlineData(HttpStatusCode.BadGateway, ExplanationErrorKind.InvalidResponse)]
	[InlineData(HttpStatusCode.InternalServerError, ExplanationErrorKind.Server)]
	public async Task ErrorStatus_IsMappedToItsCategoryWithTheServerMessage(HttpStatusCode status, ExplanationErrorKind kind)
	{
		const string body = """{"error": {"code": "x", "message": "Повідомлення сервера", "request_id": "1"}}""";
		var repository = Create((request, token) => Respond(status, body));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.Failure!.Kind.Should().Be(kind);
		result.Failure.Message.Should().Be("Повідомлення сервера");
	}

	[Fact]
	public async Task ErrorStatusWithoutEnvelope_GetsAFixedUkrainianSentence()
	{
		var repository = Create((request, token) => Respond(HttpStatusCode.ServiceUnavailable, "<html>nginx</html>"));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.Failure!.Kind.Should().Be(ExplanationErrorKind.AiUnavailable);
		result.Failure.Message.Should().Contain("AI-сервіс");
		result.Failure.Message.Should().NotContain("nginx");
	}

	[Fact]
	public async Task NoServer_IsNoConnection()
	{
		var repository = Create((request, token) => throw new HttpRequestException("Connection refused"));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.Failure!.Kind.Should().Be(ExplanationErrorKind.NoConnection);
		result.Failure.Message.Should().Contain("10.0.2.2:8000");
		result.Failure.Message.Should().NotContain("refused");
	}

	[Fact]
	public async Task SlowServer_IsTimeout()
	{
		var repository = Create(
			async (request, token) =>
			{
				await Task.Delay(Timeout.Infinite, token);
				return new HttpResponseMessage(HttpStatusCode.OK);
			},
			TimeSpan.FromMilliseconds(50));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.Failure!.Kind.Should().Be(ExplanationErrorKind.Timeout);
	}

	[Fact]
	public async Task CallerCancellation_Propagates()
	{
		using var cancellation = new CancellationTokenSource();
		await cancellation.CancelAsync();
		var repository = Create((request, token) => Respond(HttpStatusCode.OK, okBody));

		var act = () => repository.ExplainAsync(query, cancellation.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
	}

	[Theory]
	[InlineData("not json at all")]
	[InlineData("""{"code": "P0401", "title": "x", "summary": "y", "severity": "extreme", "drive_advice": "ok", "system": "powertrain"}""")]
	[InlineData("""{"code": "P0401", "severity": "low", "drive_advice": "ok", "system": "powertrain"}""")]
	public async Task UnusableAnswer_IsInvalidResponse(string body)
	{
		var repository = Create((request, token) => Respond(HttpStatusCode.OK, body));

		var result = await repository.ExplainAsync(query, CancellationToken.None);

		result.Failure!.Kind.Should().Be(ExplanationErrorKind.InvalidResponse);
	}

	static RemoteDtcExplanationRepository Create(
		Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
		TimeSpan? timeout = null)
	{
		var http = new HttpClient(new StubHandler(responder));
		var endpoint = new FixedEndpoint(new Uri("http://10.0.2.2:8000"));
		return timeout is { } budget
			? new RemoteDtcExplanationRepository(http, endpoint, budget)
			: new RemoteDtcExplanationRepository(http, endpoint);
	}

	static Task<HttpResponseMessage> Respond(HttpStatusCode status, string body) =>
		Task.FromResult(new HttpResponseMessage(status)
		{
			Content = new StringContent(body, Encoding.UTF8, "application/json"),
		});

	sealed class FixedEndpoint(Uri baseUri) : IBackendEndpoint
	{
		public Uri BaseUri => baseUri;
	}

	sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
		: HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			responder(request, cancellationToken);
	}
}
