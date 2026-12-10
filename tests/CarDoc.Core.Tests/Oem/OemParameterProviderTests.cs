using System.Text;
using CarDoc.Core.Oem;
using CarDoc.Core.Pids;

namespace CarDoc.Core.Tests.Oem;

/// <summary>
/// The OEM catalog is pure data: the PID scanner finds something on a live car, a human writes it
/// into oem-parameters.json and the app offers it without a single line of C# changing. These tests
/// pin that contract down - including the part where the shipped catalog is EMPTY and every car
/// therefore gets nothing, which is what makes the OEM screen hide itself today.
/// </summary>
public class OemParameterProviderTests
{
	const string emptyCatalogJson = """
		{
		  "schemaVersion": 1,
		  "parameters": []
		}
		""";

	const string twoMakesJson = """
		{
		  "schemaVersion": 1,
		  "parameters": [
		    {
		      "id": "renault.7e1.22f190",
		      "manufacturer": "Renault",
		      "vinPrefix": "VF1",
		      "ecuHeader": "7E1",
		      "service": 34,
		      "pidHex": "F1 90",
		      "byteOffset": 0,
		      "byteCount": 2,
		      "formula": "(256*A+B)/4",
		      "scale": 1.0,
		      "offset": -40.0,
		      "name": "Температура КПП",
		      "unit": "°C",
		      "min": -40.0,
		      "max": 215.0,
		      "category": "Transmission"
		    },
		    {
		      "id": "toyota.7e2.2101",
		      "manufacturer": "Toyota",
		      "ecuHeader": "7E2",
		      "service": 33,
		      "pidHex": "01",
		      "formula": "A",
		      "name": "Тиск"
		    }
		  ]
		}
		""";

	[Fact]
	public async Task EmbeddedCatalog_DecodesMitsubishiCvtFluid()
	{
		var provider = new OemParameterProvider();

		var parameters = await provider.GetForVehicleAsync("JMBSNCY4AFU000000", "MITSUBISHI", CancellationToken.None);
		var temperature = parameters.Single(p => p.Id == "mitsubishi.7e1.2103");
		var degradation = parameters.Single(p => p.Id == "mitsubishi.7e1.2110");

		// Byte N (offset 13) of 21 03 is the temperature count. N = 33 is a reference reading
		// published together with Car Scanner's 11.16 °C for the same count (github.com/shlyahten/CVT).
		var reference = Convert.FromHexString("020200B4" + "EA0000FAFAF340" + "0000210000");
		temperature.Decoder!(reference).Should().BeApproximately(11.16, 0.01);

		// 2110 from the Lancer X log: bytes AC/AD (offsets 28/29) are 26 07.
		var payload = Convert.FromHexString(
			"0000000F" + "65010000000058" + "75000000130048" + "FF000000006A36" + "E4000026070000");
		degradation.Decoder!(payload).Should().Be(0x2607);
	}

	[Fact]
	public async Task EmbeddedCatalog_PutsOnlyTheCvtTemperatureOnTheDashboard()
	{
		var provider = new OemParameterProvider();

		var parameters = await provider.GetForVehicleAsync(null, "Mitsubishi", CancellationToken.None);
		var dial = parameters.Single(p => p.Dashboard);

		dial.Id.Should().Be("mitsubishi.7e1.2103");
		dial.ShortName.Should().Be("Олива CVT");
		dial.WarningHigh.Should().Be(105);
		dial.CriticalHigh.Should().Be(120);
	}

	[Fact]
	public async Task EmbeddedCatalog_OffersNothingToTheBenchEspace()
	{
		var provider = new OemParameterProvider();

		var parameters = await provider.GetForVehicleAsync("VF1JZ0N0641234567", "Renault", CancellationToken.None);
		var hasAny = await provider.HasParametersForAsync("VF1JZ0N0641234567", "Renault", CancellationToken.None);

		parameters.Should().BeEmpty();
		hasAny.Should().BeFalse("an empty catalog is the correct state today and hides the OEM tab");
	}

	[Fact]
	public async Task EmptyCatalog_YieldsNothingForAnyCar()
	{
		var provider = OemParameterProvider.FromJson(emptyCatalogJson);

		var parameters = await provider.GetForVehicleAsync(null, null, CancellationToken.None);
		var hasAny = await provider.HasParametersForAsync(null, null, CancellationToken.None);

		parameters.Should().BeEmpty();
		hasAny.Should().BeFalse();
	}

	[Fact]
	public async Task MatchesOnManufacturerWhenTheCarReportsNoVin()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync(null, "Toyota", CancellationToken.None);

		parameters.Select(definition => definition.Id).Should().Equal(["toyota.7e2.2101"]);
	}

	[Fact]
	public async Task MatchesTheManufacturerCaseInsensitively()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync(null, "  rEnAuLt ", CancellationToken.None);

		parameters.Select(definition => definition.Id).Should().Equal(["renault.7e1.22f190"]);
	}

	[Fact]
	public async Task MatchesOnVinPrefixWithNoManufacturerAtAll()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync("VF1JZ0N0641234567", null, CancellationToken.None);

		parameters.Select(definition => definition.Id).Should().Equal(["renault.7e1.22f190"]);
	}

	[Fact]
	public async Task DoesNotOfferAVinPrefixedDefinitionToAnotherCar()
	{
		// The VIN is the strongest evidence there is: a Renault definition must not reach a VW even
		// when something else claimed the make is Renault.
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync("WVWZZZ1JZ3W123456", "Renault", CancellationToken.None);

		parameters.Should().BeEmpty();
	}

	[Fact]
	public async Task IgnoresDefinitionsOfOtherMakes()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync(null, "Renault", CancellationToken.None);

		parameters.Should().HaveCount(1);
		parameters[0].Manufacturer.Should().Be("Renault");
	}

	[Fact]
	public async Task OffersNothingWhenNeitherVinNorManufacturerIsKnown()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync(null, null, CancellationToken.None);

		parameters.Should().BeEmpty();
	}

	[Fact]
	public async Task OffersNothingToAMakeTheCatalogNeverSaw()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var hasAny = await provider.HasParametersForAsync(null, "Skoda", CancellationToken.None);

		hasAny.Should().BeFalse();
	}

	[Fact]
	public async Task ReportsThatItHasSomethingWhenItDoes()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var hasAny = await provider.HasParametersForAsync("VF1JZ0N0641234567", null, CancellationToken.None);

		hasAny.Should().BeTrue();
	}

	[Fact]
	public async Task CompilesTheFormulaOfEveryEntryIntoAWorkingDecoder()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync("VF1JZ0N0641234567", null, CancellationToken.None);

		var decoder = parameters[0].Decoder;
		decoder.Should().NotBeNull();

		// (256 * 0x1A + 0xF8) / 4 = 1726, then the definition's own offset of -40 is applied.
		decoder!([0x1A, 0xF8]).Should().BeApproximately(1686d, 0.001d);
	}

	[Fact]
	public async Task ReadsTheRestOfTheDefinitionAsWell()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);

		var parameters = await provider.GetForVehicleAsync("VF1JZ0N0641234567", null, CancellationToken.None);

		var definition = parameters[0];
		definition.EcuHeader.Should().Be("7E1");
		definition.Category.Should().Be(PidCategory.Transmission);
		definition.Unit.Should().Be("°C");

		// Service 34 is 0x22 and the spaces in the identifier are not part of the command.
		definition.CommandHex.Should().Be("22F190");
	}

	[Fact]
	public void FromStream_ReadsTheSameCatalog()
	{
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(twoMakesJson));

		var provider = OemParameterProvider.FromStream(stream);

		provider.All.Should().HaveCount(2);
	}

	[Fact]
	public void RejectsAnUnparseableFormulaWhenTheCatalogIsLoaded()
	{
		// Load time, not read time: a typo must not turn into a dead tile three screens later.
		var json = CatalogWith("""
			{
			  "id": "broken", "manufacturer": "Renault", "ecuHeader": "7E1",
			  "service": 34, "pidHex": "01", "name": "Зламаний", "formula": "A; DROP"
			}
			""");

		var act = () => OemParameterProvider.FromJson(json);

		act.Should().Throw<OemFormulaException>();
	}

	[Fact]
	public void RejectsAServiceThatIsNeither21Nor22()
	{
		// 22 decimal is 0x16: the classic mix-up when a human copies "22" out of a UDS trace.
		var json = CatalogWith("""
			{
			  "id": "wrong-service", "manufacturer": "Renault", "ecuHeader": "7E1",
			  "service": 22, "pidHex": "01", "name": "Хибний сервіс"
			}
			""");

		var act = () => OemParameterProvider.FromJson(json);

		act.Should().Throw<InvalidOperationException>().WithMessage("*34*");
	}

	[Fact]
	public void RejectsAnEntryThatIsMissingARequiredField()
	{
		var json = CatalogWith("""
			{
			  "id": "no-name", "manufacturer": "Renault", "ecuHeader": "7E1",
			  "service": 34, "pidHex": "01"
			}
			""");

		var act = () => OemParameterProvider.FromJson(json);

		act.Should().Throw<InvalidOperationException>();
	}

	[Fact]
	public void RejectsJsonThatIsNotACatalogAtAll()
	{
		var act = () => OemParameterProvider.FromJson("{ this is not json ]");

		act.Should().Throw<InvalidOperationException>();
	}

	[Fact]
	public void RejectsNullJson()
	{
		var act = () => OemParameterProvider.FromJson(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public async Task HonoursACancelledToken()
	{
		var provider = OemParameterProvider.FromJson(twoMakesJson);
		using var cancellation = new CancellationTokenSource();
		await cancellation.CancelAsync();

		Func<Task> read = () => provider.GetForVehicleAsync(null, "Renault", cancellation.Token);

		await read.Should().ThrowAsync<OperationCanceledException>();
	}

	static string CatalogWith(string entry) => $$"""
		{
		  "schemaVersion": 1,
		  "parameters": [ {{entry}} ]
		}
		""";
}
