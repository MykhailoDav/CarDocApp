using CarDoc.Core.Dtc;

namespace CarDoc.Core.Explanations;

/// <summary>What one run of the scenario produced.</summary>
/// <param name="Result">The explanation or the failure.</param>
/// <param name="SavedToHistory">True when the answer was stored; false for failures, demo answers and a failed write.</param>
public sealed record ExplainOutcome(ExplanationResult Result, bool SavedToHistory);

/// <summary>
/// The "explain a trouble code" scenario: validate, ask, keep.
/// </summary>
/// <remarks>
/// It owns the rules that used to sit in the view model: a malformed code is rejected here
/// without a network round trip, and only a real, successful answer is written to the history.
/// A history write that fails does not turn a good answer into an error: the driver still sees
/// the explanation, and <see cref="ExplainOutcome.SavedToHistory"/> says it was not kept.
/// </remarks>
public sealed class ExplainDtcUseCase
{
	readonly IDtcExplanationRepository repository;
	readonly IExplanationHistory history;

	public ExplainDtcUseCase(IDtcExplanationRepository repository, IExplanationHistory history)
	{
		ArgumentNullException.ThrowIfNull(repository);
		ArgumentNullException.ThrowIfNull(history);

		this.repository = repository;
		this.history = history;
	}

	/// <summary>The most live values sent with one request; the backend refuses more.</summary>
	public const int MaxReadings = 12;

	/// <summary>The backend's limit for a reading name; longer names are cut, not refused.</summary>
	public const int MaxReadingNameLength = 80;

	/// <summary>Code and car only: the lab 2-5 call, kept for callers that have no live values.</summary>
	public Task<ExplainOutcome> ExecuteAsync(string? code, ExplanationVehicle? vehicle, CancellationToken cancellationToken) =>
		ExecuteAsync(code, vehicle, null, cancellationToken);

	/// <summary>Validates, asks, and keeps only a usable, real answer.</summary>
	/// <param name="code">As typed or tapped; spaces and dashes are tolerated.</param>
	/// <param name="vehicle">The car, or null; an all-empty car is not sent.</param>
	/// <param name="readings">Live values when connected; non-finite and unnamed ones are dropped, names cut to <see cref="MaxReadingNameLength"/>, at most <see cref="MaxReadings"/>.</param>
	/// <param name="cancellationToken">The screen's token.</param>
	public async Task<ExplainOutcome> ExecuteAsync(
		string? code,
		ExplanationVehicle? vehicle,
		IReadOnlyList<LiveReadingSnapshot>? readings,
		CancellationToken cancellationToken)
	{
		if (!TryNormalize(code, out var normalized))
		{
			var message = string.IsNullOrWhiteSpace(code)
				? "Введіть код помилки, наприклад P0401."
				: "Невірний формат коду. Очікується літера P, C, B або U, цифра 0-3 і ще три символи 0-9 або A-F, наприклад P0401.";
			return new ExplainOutcome(ExplanationResult.Fail(ExplanationErrorKind.InvalidInput, message), false);
		}

		var query = new ExplanationQuery(normalized, vehicle is { IsEmpty: false } ? vehicle : null, CleanReadings(readings));
		var result = await repository.ExplainAsync(query, cancellationToken).ConfigureAwait(false);

		// Only a usable, real answer is history: not a failure, not a demo, not "nobody knows this code".
		if (!result.IsSuccess || result.Value.IsDemo || result.Value.Status != ExplanationStatus.Ok)
		{
			return new ExplainOutcome(result, false);
		}

		try
		{
			await history.AddAsync(result.Value, cancellationToken).ConfigureAwait(false);
			return new ExplainOutcome(result, true);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			return new ExplainOutcome(result, false);
		}
	}

	static IReadOnlyList<LiveReadingSnapshot>? CleanReadings(IReadOnlyList<LiveReadingSnapshot>? readings)
	{
		if (readings is null)
		{
			return null;
		}

		var clean = readings
			.Where(static reading => !string.IsNullOrWhiteSpace(reading.Name) && double.IsFinite(reading.Value))
			.Select(static reading => reading.Name.Length > MaxReadingNameLength
				? reading with { Name = reading.Name[..MaxReadingNameLength] }
				: reading)
			.DistinctBy(static reading => reading.Name, StringComparer.OrdinalIgnoreCase)
			.Take(MaxReadings)
			.ToList();

		return clean.Count == 0 ? null : clean;
	}

	/// <summary>Same rule as the backend: spaces and dashes are dropped, then the J2012 shape is checked.</summary>
	static bool TryNormalize(string? code, out string normalized)
	{
		normalized = string.Empty;
		if (string.IsNullOrWhiteSpace(code))
		{
			return false;
		}

		var compact = string.Concat(code.Where(static ch => !char.IsWhiteSpace(ch) && ch != '-'));
		return DtcDecoder.TryNormalize(compact, out normalized);
	}
}
