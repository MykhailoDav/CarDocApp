using System.Net;
using System.Text;
using CarDoc.Core.Vin;

namespace CarDoc.Core.Tests.Vin;

/// <summary>
/// Tests for the three <see cref="IVehicleInfoProvider"/> layers: the offline decode, the NHTSA
/// lookup and the composite that merges them.
/// </summary>
/// <remarks>
/// The online tests never touch the network. A hand written <see cref="HttpMessageHandler"/> stub
/// serves the canned bodies instead, which keeps the suite deterministic and offline and spares the
/// project a mocking dependency it would otherwise carry forever.
/// Half of these tests are about FAILURE, and that is the point: this provider talks to a remote
/// service from a phone that is frequently in a garage with no signal, and every one of those
/// failures has to come back as a quiet null rather than as an exception that kills a diagnostic
/// session already in progress.
/// </remarks>
public sealed class VehicleInfoProviderTests
{
	/// <summary>A structurally valid Renault VIN: VF1 is Renault, which vPIC decodes only patchily.</summary>
	const string espaceVin = "VF1JZ090542158790";

	/// <summary>
	/// A vPIC answer in the shape the service really uses: numbers as text, "" for unknown fields.
	/// </summary>
	const string vpicEspaceBody = """
		{
		  "Count": 1,
		  "Message": "Results returned successfully",
		  "SearchCriteria": "VIN:VF1JZ090542158790",
		  "Results": [
			{
			  "Make": "RENAULT",
			  "Model": "",
			  "ModelYear": "2010",
			  "EngineCylinders": "4",
			  "DisplacementL": "2.0",
			  "FuelTypePrimary": "Diesel",
			  "BodyClass": "",
			  "TransmissionStyle": "",
			  "DriveType": ""
			}
		  ]
		}
		""";

	[Fact]
	public async Task Offline_ReportsWhatTheVinItselfSays()
	{
		var provider = new OfflineVinInfoProvider(new StubVinDecoder(RenaultVinInfo()));

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();
		details!.Make.Should().Be("Renault");
		details.ModelYear.Should().Be(2010);
		details.Source.Should().Be(VehicleDetailsSources.Offline);

		// A VIN cannot possibly reveal these, and guessing them would be worse than leaving them out.
		details.Model.Should().BeNull();
		details.DisplacementL.Should().BeNull();
		details.BodyClass.Should().BeNull();
	}

	[Fact]
	public async Task Offline_UnparseableVin_ReturnsNull()
	{
		var broken = VinInfo.Invalid("NOPE", "A VIN must be 17 characters long.");
		var provider = new OfflineVinInfoProvider(new StubVinDecoder(broken));

		var details = await provider.GetDetailsAsync("NOPE", CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Offline_NoVin_ReturnsNullWithoutAskingTheDecoder()
	{
		var decoder = new StubVinDecoder(RenaultVinInfo());
		var provider = new OfflineVinInfoProvider(decoder);

		var details = await provider.GetDetailsAsync(" \t", CancellationToken.None);

		details.Should().BeNull();
		decoder.CallCount.Should().Be(0);
	}

	[Fact]
	public async Task Nhtsa_DecodesTheAnswerAndTurnsEmptyStringsIntoNulls()
	{
		var handler = new StubHandler((request, token) => Respond(HttpStatusCode.OK, vpicEspaceBody));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();
		details!.Make.Should().Be("RENAULT");
		details.ModelYear.Should().Be(2010);
		details.EngineCylinders.Should().Be("4");
		details.DisplacementL.Should().Be("2.0");
		details.FuelTypePrimary.Should().Be("Diesel");
		details.Source.Should().Be(VehicleDetailsSources.Nhtsa);

		// vPIC writes "" rather than null for everything it does not know.
		details.Model.Should().BeNull();
		details.BodyClass.Should().BeNull();
		details.TransmissionStyle.Should().BeNull();
		details.DriveType.Should().BeNull();
	}

	[Fact]
	public async Task Nhtsa_AsksTheDecodeVinValuesEndpointForJson()
	{
		var handler = new StubHandler((request, token) => Respond(HttpStatusCode.OK, vpicEspaceBody));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		handler.LastRequestUri.Should().NotBeNull();
		handler.LastRequestUri!.ToString()
			.Should()
			.Be($"https://vpic.nhtsa.dot.gov/api/vehicles/DecodeVinValues/{espaceVin}?format=json");
	}

	[Fact]
	public async Task Nhtsa_ServerError_ReturnsNullQuietly()
	{
		var handler = new StubHandler((request, token) => Respond(HttpStatusCode.InternalServerError, "oops"));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Nhtsa_MalformedJson_ReturnsNullQuietly()
	{
		// Exactly what a captive portal in a car park hands back instead of the API.
		var handler = new StubHandler((request, token) => Respond(HttpStatusCode.OK, "<html>Sign in to WiFi</html>"));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Nhtsa_NoNetwork_ReturnsNullQuietly()
	{
		var handler = new StubHandler((request, token) =>
			Task.FromException<HttpResponseMessage>(new HttpRequestException("No such host is known.")));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Nhtsa_Timeout_ReturnsNullQuietlyInsteadOfBlockingTheApp()
	{
		var handler = new StubHandler(async (request, token) =>
		{
			// Much longer than the provider's budget; the linked timeout token cuts it short.
			await Task.Delay(TimeSpan.FromSeconds(30), token);
			return new HttpResponseMessage(HttpStatusCode.OK);
		});

		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http, TimeSpan.FromMilliseconds(50));

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Nhtsa_CallerCancellation_Propagates()
	{
		// The caller closing the screen is an instruction, not a lookup failure: it must NOT be
		// swallowed into a null the way a service outage is.
		var handler = new StubHandler((request, token) => Respond(HttpStatusCode.OK, vpicEspaceBody));
		using var http = new HttpClient(handler);
		using var cts = new CancellationTokenSource();
		var provider = new NhtsaVehicleInfoProvider(http);
		await cts.CancelAsync();

		Func<Task> act = () => provider.GetDetailsAsync(espaceVin, cts.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		handler.CallCount.Should().Be(0);
	}

	[Fact]
	public async Task Nhtsa_EmptyResultArray_ReturnsNull()
	{
		var handler = new StubHandler((request, token) =>
			Respond(HttpStatusCode.OK, """{ "Count": 0, "Results": [] }"""));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Nhtsa_ResultWithNothingInIt_CountsAsNoAnswer()
	{
		// This is the usual fate of a European VIN: HTTP 200, one result row, every field empty.
		var body = """
			{
			  "Count": 1,
			  "Results": [ { "Make": "", "Model": "", "ModelYear": "", "BodyClass": "" } ]
			}
			""";

		var handler = new StubHandler((request, token) => Respond(HttpStatusCode.OK, body));
		using var http = new HttpClient(handler);
		var provider = new NhtsaVehicleInfoProvider(http);

		var details = await provider.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Composite_FillsTheGapsInTheOnlineAnswerFromTheOfflineDecode()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault", modelYear: 2010));
		var online = new StubProvider(Details(
			VehicleDetailsSources.Nhtsa,
			model: "Grand Espace",
			cylinders: "4",
			displacement: "2.0",
			fuel: "Diesel"));

		var composite = new CompositeVehicleInfoProvider(offline, online);

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();

		// The online row knows the model; only the WMI table knows it is a Renault built in 2010.
		details!.Make.Should().Be("Renault");
		details.ModelYear.Should().Be(2010);
		details.Model.Should().Be("Grand Espace");
		details.DisplacementL.Should().Be("2.0");
		details.Source.Should().Be(VehicleDetailsSources.Nhtsa);
	}

	[Fact]
	public async Task Composite_OnlineValueWinsOverTheOfflineOne()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault", modelYear: 2009));
		var online = new StubProvider(Details(VehicleDetailsSources.Nhtsa, make: "RENAULT", modelYear: 2010));
		var composite = new CompositeVehicleInfoProvider(offline, online);

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();
		details!.Make.Should().Be("RENAULT");
		details.ModelYear.Should().Be(2010);
	}

	[Fact]
	public async Task Composite_CacheHitIsPreferredAndKeepsTheRequestOffTheNetwork()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault", modelYear: 2010));
		var online = new StubProvider(Details(VehicleDetailsSources.Nhtsa, make: "SHOULD NOT BE ASKED"));
		var cache = new StubCache
		{
			Stored = Details(VehicleDetailsSources.Nhtsa, model: "Grand Espace", fuel: "Diesel"),
		};

		var composite = new CompositeVehicleInfoProvider(offline, online, cache);

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();
		details!.Model.Should().Be("Grand Espace");

		// Still merged with the offline decode, so a cached row that never had a make still shows one.
		details.Make.Should().Be("Renault");

		// Re-stamped: a replayed answer must not claim to be a fresh one.
		details.Source.Should().Be(VehicleDetailsSources.Cache);
		online.CallCount.Should().Be(0);
	}

	[Fact]
	public async Task Composite_OnlineProviderThrows_StillReturnsTheOfflineAnswer()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault", modelYear: 2010));
		var online = new StubProvider(null, new InvalidOperationException("the provider is broken"));
		var composite = new CompositeVehicleInfoProvider(offline, online);

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();
		details!.Make.Should().Be("Renault");
		details.Source.Should().Be(VehicleDetailsSources.Offline);
	}

	[Fact]
	public async Task Composite_OnlineProviderKnowsNothing_LeavesTheOfflineAnswerUntouched()
	{
		var expected = Details(VehicleDetailsSources.Offline, make: "Renault", modelYear: 2010);
		var composite = new CompositeVehicleInfoProvider(new StubProvider(expected), new StubProvider(null));

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().Be(expected);
	}

	[Fact]
	public async Task Composite_BrokenCache_CostsANetworkRequestButNotTheAnswer()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault"));
		var online = new StubProvider(Details(VehicleDetailsSources.Nhtsa, model: "Grand Espace"));
		var cache = new StubCache { ReadFailure = new IOException("the cache file is corrupt") };
		var composite = new CompositeVehicleInfoProvider(offline, online, cache);

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().NotBeNull();
		details!.Model.Should().Be("Grand Espace");
		details.Make.Should().Be("Renault");
		online.CallCount.Should().Be(1);
	}

	[Fact]
	public async Task Composite_StoresTheMergedAnswerSoTheNextLookupIsFree()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault", modelYear: 2010));
		var online = new StubProvider(Details(VehicleDetailsSources.Nhtsa, model: "Grand Espace"));
		var cache = new StubCache();
		var composite = new CompositeVehicleInfoProvider(offline, online, cache);

		await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		cache.Saved.Should().NotBeNull();
		cache.Saved!.Make.Should().Be("Renault");
		cache.Saved.Model.Should().Be("Grand Espace");
		cache.Saved.ModelYear.Should().Be(2010);
	}

	[Fact]
	public async Task Composite_NobodyKnowsAnything_ReturnsNull()
	{
		var composite = new CompositeVehicleInfoProvider(new StubProvider(null), new StubProvider(null));

		var details = await composite.GetDetailsAsync(espaceVin, CancellationToken.None);

		details.Should().BeNull();
	}

	[Fact]
	public async Task Composite_NoVin_AsksNobody()
	{
		var offline = new StubProvider(Details(VehicleDetailsSources.Offline, make: "Renault"));
		var online = new StubProvider(Details(VehicleDetailsSources.Nhtsa, make: "Renault"));
		var composite = new CompositeVehicleInfoProvider(offline, online);

		var details = await composite.GetDetailsAsync(string.Empty, CancellationToken.None);

		details.Should().BeNull();
		offline.CallCount.Should().Be(0);
		online.CallCount.Should().Be(0);
	}

	/// <summary>What the offline decoder makes of a Renault VIN, check digit failure included.</summary>
	/// <remarks>
	/// CheckDigitValid is false on purpose: European manufacturers do not use position 9, so a
	/// genuine VF1 VIN fails that test and nothing may be gated on it.
	/// </remarks>
	static VinInfo RenaultVinInfo() =>
		new(espaceVin, true, null, "VF1", "Renault", "France", 2010, '5', "158790", false);

	/// <summary>Builds a details row with only the fields a given test cares about.</summary>
	static VehicleDetails Details(
		string source,
		string? make = null,
		string? model = null,
		int? modelYear = null,
		string? cylinders = null,
		string? displacement = null,
		string? fuel = null,
		string? bodyClass = null,
		string? transmission = null,
		string? driveType = null) =>
		new(
			espaceVin,
			make,
			model,
			modelYear,
			cylinders,
			displacement,
			fuel,
			bodyClass,
			transmission,
			driveType,
			source);

	static Task<HttpResponseMessage> Respond(HttpStatusCode status, string body) =>
		Task.FromResult(new HttpResponseMessage(status)
		{
			Content = new StringContent(body, Encoding.UTF8, "application/json"),
		});

	/// <summary>
	/// A handler that answers from a lambda instead of from the network.
	/// </summary>
	/// <remarks>
	/// Hand written on purpose: four lines of behaviour do not justify adding a mocking package to
	/// a project that otherwise has none.
	/// </remarks>
	sealed class StubHandler : HttpMessageHandler
	{
		readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder;

		public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
		{
			ArgumentNullException.ThrowIfNull(responder);
			this.responder = responder;
		}

		public Uri? LastRequestUri { get; private set; }

		public int CallCount { get; private set; }

		protected override Task<HttpResponseMessage> SendAsync(
			HttpRequestMessage request,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(request);

			LastRequestUri = request.RequestUri;
			CallCount++;
			return responder(request, cancellationToken);
		}
	}

	/// <summary>An <see cref="IVinDecoder"/> that always answers with one prepared decode.</summary>
	sealed class StubVinDecoder : IVinDecoder
	{
		readonly VinInfo info;

		public StubVinDecoder(VinInfo info)
		{
			ArgumentNullException.ThrowIfNull(info);
			this.info = info;
		}

		public int CallCount { get; private set; }

		public VinInfo Decode(string vin)
		{
			CallCount++;
			return info;
		}

		public bool IsValid(string vin) => info.IsValid;
	}

	/// <summary>A provider that either answers with one prepared row or blows up on demand.</summary>
	sealed class StubProvider : IVehicleInfoProvider
	{
		readonly VehicleDetails? details;
		readonly Exception? failure;

		public StubProvider(VehicleDetails? details, Exception? failure = null)
		{
			this.details = details;
			this.failure = failure;
		}

		public int CallCount { get; private set; }

		public Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken)
		{
			CallCount++;
			return failure is not null
				? Task.FromException<VehicleDetails?>(failure)
				: Task.FromResult<VehicleDetails?>(details);
		}
	}

	/// <summary>An in-memory stand-in for whatever the app ends up persisting details in.</summary>
	sealed class StubCache : IVehicleDetailsCache
	{
		public VehicleDetails? Stored { get; set; }

		public VehicleDetails? Saved { get; private set; }

		public Exception? ReadFailure { get; set; }

		public Task<VehicleDetails?> GetAsync(string vin, CancellationToken cancellationToken) =>
			ReadFailure is not null
				? Task.FromException<VehicleDetails?>(ReadFailure)
				: Task.FromResult<VehicleDetails?>(Stored);

		public Task SaveAsync(VehicleDetails details, CancellationToken cancellationToken)
		{
			Saved = details;
			return Task.CompletedTask;
		}
	}
}
