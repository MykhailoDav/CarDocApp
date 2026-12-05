using CarDoc.Core.Explanations;

namespace CarDoc.Core.Tests.Explanations;

/// <summary>
/// The lab 5 control extension (debug switch between the real and the fake repository) and the
/// storage format that keeps lab 4 history rows readable after the refactoring.
/// </summary>
public sealed class ExplanationExtensionTests
{
	[Fact]
	public async Task Switch_UsesTheFakeOnlyWhileTheFlagIsOn()
	{
		var real = new FakeDtcExplanationRepository();
		var fake = new FakeDtcExplanationRepository();
		var useFake = false;
		var repository = new SwitchableDtcExplanationRepository(real, fake, () => useFake);
		var query = new ExplanationQuery("P0401", null);

		await repository.ExplainAsync(query, CancellationToken.None);
		useFake = true;
		await repository.ExplainAsync(query, CancellationToken.None);
		await repository.ExplainAsync(query, CancellationToken.None);

		real.CallCount.Should().Be(1);
		fake.CallCount.Should().Be(2);
	}

	[Fact]
	public async Task FakeAnswer_SaysItIsADemo()
	{
		var result = await new FakeDtcExplanationRepository().ExplainAsync(new ExplanationQuery("P0299", null), CancellationToken.None);

		result.Value!.IsDemo.Should().BeTrue();
		result.Value.Title.Should().StartWith("ДЕМО");
		result.Value.Code.Should().Be("P0299");
	}

	[Fact]
	public void StorageFormat_RoundTrips()
	{
		var original = ExplainDtcUseCaseTests.Sample("P0401") with { VehicleLabel = "Renault Grand Espace 2010" };

		var restored = ExplanationStorageFormat.Deserialize(ExplanationStorageFormat.Serialize(original));

		restored.Should().BeEquivalentTo(original);
	}

	[Fact]
	public void StorageFormat_KeepsLab6Grounding()
	{
		var original = ExplainDtcUseCaseTests.Sample("P0128") with
		{
			Grounding = new ExplanationGrounding(true, "Термостат: температура нижча за робочу", 2),
		};

		var restored = ExplanationStorageFormat.Deserialize(ExplanationStorageFormat.Serialize(original));

		restored!.Grounding.Should().Be(original.Grounding);
		restored.Status.Should().Be(ExplanationStatus.Ok);
	}

	[Fact]
	public void StorageFormat_ReadsARowWrittenByTheLab4Version()
	{
		// Lab 4 stored the backend's raw JSON. The refactored store must still show those rows.
		const string lab4Row = """
			{"request_id":"3f9c1a7b2e10","code":"P0299","system":"powertrain","manufacturer_specific":false,
			 "title":"Недостатній тиск наддуву","severity":"high","drive_advice":"caution",
			 "summary":"Турбіна не створює потрібного тиску.","possible_causes":["Тріснутий патрубок"],
			 "recommended_actions":["Перевірити патрубки"],"model":"gemini-3.8-flash","latency_ms":1800,
			 "disclaimer":"Довідкова інформація."}
			""";

		var restored = ExplanationStorageFormat.Deserialize(lab4Row);

		restored.Should().NotBeNull();
		restored!.Severity.Should().Be(ExplanationSeverity.High);
		restored.VehicleLabel.Should().BeNull();
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("{broken")]
	[InlineData("""{"code":"P0401"}""")]
	public void StorageFormat_RejectsWhatIsNotAnExplanation(string? json)
	{
		ExplanationStorageFormat.Deserialize(json).Should().BeNull();
	}
}
