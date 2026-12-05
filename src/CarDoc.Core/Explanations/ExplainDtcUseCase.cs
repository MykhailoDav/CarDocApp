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

	public async Task<ExplainOutcome> ExecuteAsync(string? code, ExplanationVehicle? vehicle, CancellationToken cancellationToken)
	{
		if (!TryNormalize(code, out var normalized))
		{
			var message = string.IsNullOrWhiteSpace(code)
				? "Введіть код помилки, наприклад P0401."
				: "Невірний формат коду. Очікується літера P, C, B або U, цифра 0-3 і ще три символи 0-9 або A-F, наприклад P0401.";
			return new ExplainOutcome(ExplanationResult.Fail(ExplanationErrorKind.InvalidInput, message), false);
		}

		var query = new ExplanationQuery(normalized, vehicle is { IsEmpty: false } ? vehicle : null);
		var result = await repository.ExplainAsync(query, cancellationToken).ConfigureAwait(false);

		if (!result.IsSuccess || result.Value.IsDemo)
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
