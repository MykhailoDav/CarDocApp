using System.Globalization;
using CarDoc.Core.Dtc;

namespace CarDoc.Core.Explanations;

/// <summary>
/// An <see cref="IDtcExplanationRepository"/> with canned answers and no network.
/// </summary>
/// <remarks>
/// Two jobs. In tests it stands in for the backend and can be told to fail with any
/// <see cref="ExplanationErrorKind"/>. In the app it is the debug switch "demo answers without a
/// server", so the whole screen can be shown with no laptop nearby. Every answer it gives says
/// so in its title and carries <see cref="ModelName"/>, which keeps demo answers out of the history:
/// a canned text must never be mistaken for an AI result.
/// </remarks>
public sealed class FakeDtcExplanationRepository : IDtcExplanationRepository
{
	/// <summary>The model name every fake answer carries; <see cref="DtcExplanation.IsDemo"/> keys on it.</summary>
	public const string ModelName = "demo-fake";

	/// <summary>When set, every call fails with this kind instead of answering.</summary>
	public ExplanationErrorKind? FailWith { get; set; }

	/// <summary>Artificial latency, so the loading state can be seen and cancellation tested.</summary>
	public TimeSpan Delay { get; set; } = TimeSpan.Zero;

	public int CallCount { get; private set; }

	public ExplanationQuery? LastQuery { get; private set; }

	public async Task<ExplanationResult> ExplainAsync(ExplanationQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);

		CallCount++;
		LastQuery = query;

		await Task.Delay(Delay, cancellationToken).ConfigureAwait(false);

		if (FailWith is { } kind)
		{
			return ExplanationResult.Fail(kind, $"Демо-помилка: {kind}.");
		}

		var vehicleLabel = query.Vehicle is { IsEmpty: false } vehicle
			? string.Join(' ', new[] { vehicle.Make, vehicle.Model, vehicle.Year?.ToString(CultureInfo.InvariantCulture) }
				.Where(static part => !string.IsNullOrWhiteSpace(part)))
			: null;

		return ExplanationResult.Success(new DtcExplanation(
			RequestId: "demo",
			Code: query.Code,
			System: DtcDecoder.SystemOf(query.Code),
			IsManufacturerSpecific: DtcDecoder.IsManufacturerSpecific(query.Code),
			Title: $"ДЕМО: приклад пояснення для {query.Code}",
			Severity: ExplanationSeverity.Medium,
			DriveAdvice: DriveAdvice.Caution,
			VehicleLabel: vehicleLabel,
			Summary: "Це заготовлена відповідь режиму налагодження, а не результат AI. Вимкніть «Демо-відповіді», щоб отримати справжнє пояснення від сервера.",
			PossibleCauses: ["Приклад причини 1", "Приклад причини 2"],
			RecommendedActions: ["Приклад дії 1"],
			Model: ModelName,
			LatencyMs: (int)Delay.TotalMilliseconds,
			Disclaimer: "Демо-відповідь без AI."));
	}
}

/// <summary>
/// Picks the real or the fake repository on every call, from a flag the app stores.
/// </summary>
/// <remarks>
/// The lab 5 control extension: a debug switch between real and fake data that goes through the
/// new interface and needs no change in the use case or the view model.
/// </remarks>
public sealed class SwitchableDtcExplanationRepository : IDtcExplanationRepository
{
	readonly IDtcExplanationRepository real;
	readonly IDtcExplanationRepository fake;
	readonly Func<bool> useFake;

	public SwitchableDtcExplanationRepository(
		IDtcExplanationRepository real,
		IDtcExplanationRepository fake,
		Func<bool> useFake)
	{
		ArgumentNullException.ThrowIfNull(real);
		ArgumentNullException.ThrowIfNull(fake);
		ArgumentNullException.ThrowIfNull(useFake);

		this.real = real;
		this.fake = fake;
		this.useFake = useFake;
	}

	public Task<ExplanationResult> ExplainAsync(ExplanationQuery query, CancellationToken cancellationToken) =>
		(useFake() ? fake : real).ExplainAsync(query, cancellationToken);
}
