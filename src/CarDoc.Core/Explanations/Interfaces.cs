namespace CarDoc.Core.Explanations;

/// <summary>
/// Source of trouble code explanations. The screens and the use case know only this.
/// </summary>
/// <remarks>
/// Implementations return failures as <see cref="ExplanationResult"/> rather than throwing. The one
/// exception is cancellation by the caller's own token, which propagates.
/// </remarks>
public interface IDtcExplanationRepository
{
	Task<ExplanationResult> ExplainAsync(ExplanationQuery query, CancellationToken cancellationToken);
}

/// <summary>Where the CarDoc backend is. Implemented by the app over its stored preference.</summary>
public interface IBackendEndpoint
{
	/// <summary>Absolute http(s) address without a trailing slash, e.g. http://10.0.2.2:8000.</summary>
	Uri BaseUri { get; }
}

/// <summary>One saved explanation.</summary>
/// <param name="Id">Local id assigned by the store.</param>
/// <param name="CreatedAt">When the answer arrived, UTC.</param>
/// <param name="Explanation">The answer as it was received; never modified afterwards.</param>
public sealed record ExplanationHistoryEntry(int Id, DateTimeOffset CreatedAt, DtcExplanation Explanation);

/// <summary>Local, append-only history of successful explanations. The storage is an app concern.</summary>
public interface IExplanationHistory
{
	Task<int> AddAsync(DtcExplanation explanation, CancellationToken cancellationToken);

	/// <summary>Newest first.</summary>
	Task<IReadOnlyList<ExplanationHistoryEntry>> GetAllAsync(CancellationToken cancellationToken);

	/// <summary>Null when the entry was deleted or can no longer be read.</summary>
	Task<ExplanationHistoryEntry?> GetAsync(int id, CancellationToken cancellationToken);

	Task DeleteAsync(int id, CancellationToken cancellationToken);

	Task ClearAsync(CancellationToken cancellationToken);
}
