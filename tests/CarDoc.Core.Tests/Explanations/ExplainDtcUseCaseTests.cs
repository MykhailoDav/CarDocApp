using CarDoc.Core.Explanations;
using CarDoc.Core.Models;
using CarDoc.Core.Tests.Fakes;

namespace CarDoc.Core.Tests.Explanations;

/// <summary>
/// The scenario rules that used to live in ExplainViewModel, now testable without a backend, a
/// phone or a database: validation before the network, and what may enter the history.
/// </summary>
public sealed class ExplainDtcUseCaseTests
{
	readonly FakeDtcExplanationRepository repository = new();
	readonly InMemoryExplanationHistory history = new();

	ExplainDtcUseCase CreateUseCase(IDtcExplanationRepository? source = null) =>
		new(source ?? repository, history);

	[Theory]
	[InlineData("HELLO")]
	[InlineData("P04")]
	[InlineData("X0401")]
	[InlineData("P4401")]
	public async Task MalformedCode_FailsWithoutCallingTheRepository(string code)
	{
		var outcome = await CreateUseCase().ExecuteAsync(code, null, CancellationToken.None);

		outcome.Result.IsSuccess.Should().BeFalse();
		outcome.Result.Failure!.Kind.Should().Be(ExplanationErrorKind.InvalidInput);
		outcome.Result.Failure.CanRetry.Should().BeFalse();
		repository.CallCount.Should().Be(0);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public async Task EmptyCode_AsksForACode(string? code)
	{
		var outcome = await CreateUseCase().ExecuteAsync(code, null, CancellationToken.None);

		outcome.Result.Failure!.Message.Should().Contain("Введіть код");
		repository.CallCount.Should().Be(0);
	}

	[Fact]
	public async Task Code_IsNormalisedBeforeTheRequest()
	{
		await CreateUseCase().ExecuteAsync(" p0-401 ", null, CancellationToken.None);

		repository.LastQuery!.Code.Should().Be("P0401");
	}

	[Fact]
	public async Task RealAnswer_IsSavedToHistory()
	{
		var outcome = await CreateUseCase(new AlwaysAnswers(Sample("P0401"))).ExecuteAsync("P0401", null, CancellationToken.None);

		outcome.Result.IsSuccess.Should().BeTrue();
		outcome.SavedToHistory.Should().BeTrue();
		history.Entries.Should().ContainSingle().Which.Explanation.Code.Should().Be("P0401");
	}

	[Theory]
	[InlineData(ExplanationErrorKind.NoConnection)]
	[InlineData(ExplanationErrorKind.Timeout)]
	[InlineData(ExplanationErrorKind.AiUnavailable)]
	[InlineData(ExplanationErrorKind.InvalidResponse)]
	[InlineData(ExplanationErrorKind.Server)]
	public async Task Failure_IsReportedAndNeverSaved(ExplanationErrorKind kind)
	{
		repository.FailWith = kind;

		var outcome = await CreateUseCase().ExecuteAsync("P0401", null, CancellationToken.None);

		outcome.Result.Failure!.Kind.Should().Be(kind);
		outcome.Result.Failure.CanRetry.Should().BeTrue();
		outcome.SavedToHistory.Should().BeFalse();
		history.Entries.Should().BeEmpty();
	}

	[Fact]
	public async Task DemoAnswer_IsShownButNeverSaved()
	{
		var outcome = await CreateUseCase().ExecuteAsync("P0401", null, CancellationToken.None);

		outcome.Result.Value!.IsDemo.Should().BeTrue();
		outcome.SavedToHistory.Should().BeFalse();
		history.Entries.Should().BeEmpty();
	}

	[Fact]
	public async Task HistoryWriteFailure_StillReturnsTheExplanation()
	{
		history.FailOnAdd = true;

		var outcome = await CreateUseCase(new AlwaysAnswers(Sample("P0401"))).ExecuteAsync("P0401", null, CancellationToken.None);

		outcome.Result.IsSuccess.Should().BeTrue();
		outcome.SavedToHistory.Should().BeFalse();
	}

	[Fact]
	public async Task EmptyVehicle_IsNotSent()
	{
		await CreateUseCase().ExecuteAsync("P0401", new ExplanationVehicle(null, " ", null), CancellationToken.None);

		repository.LastQuery!.Vehicle.Should().BeNull();
	}

	[Fact]
	public async Task KnownVehicle_IsSent()
	{
		await CreateUseCase().ExecuteAsync("P0401", new ExplanationVehicle("Renault", "Grand Espace", 2010), CancellationToken.None);

		repository.LastQuery!.Vehicle.Should().Be(new ExplanationVehicle("Renault", "Grand Espace", 2010));
	}

	internal static DtcExplanation Sample(string code) => new(
		RequestId: "abc123",
		Code: code,
		System: DtcSystem.Powertrain,
		IsManufacturerSpecific: false,
		Title: "Недостатня витрата EGR",
		Severity: ExplanationSeverity.Medium,
		DriveAdvice: DriveAdvice.Caution,
		VehicleLabel: null,
		Summary: "Клапан EGR пропускає замало газів.",
		PossibleCauses: ["Закоксований клапан EGR"],
		RecommendedActions: ["Перевірити клапан EGR"],
		Model: "gemini-test",
		LatencyMs: 1200,
		Disclaimer: "Довідкова інформація.");

	sealed class AlwaysAnswers(DtcExplanation answer) : IDtcExplanationRepository
	{
		public Task<ExplanationResult> ExplainAsync(ExplanationQuery query, CancellationToken cancellationToken) =>
			Task.FromResult(ExplanationResult.Success(answer with { Code = query.Code }));
	}
}
