using CarDoc.Core.Explanations;

namespace CarDoc.Core.Tests.Fakes;

/// <summary>An <see cref="IExplanationHistory"/> in a list, with a switch to make writes fail.</summary>
sealed class InMemoryExplanationHistory : IExplanationHistory
{
	readonly List<ExplanationHistoryEntry> entries = [];
	int nextId = 1;

	/// <summary>When true, <see cref="AddAsync"/> throws like a full disk would.</summary>
	public bool FailOnAdd { get; set; }

	public IReadOnlyList<ExplanationHistoryEntry> Entries => entries;

	public Task<int> AddAsync(DtcExplanation explanation, CancellationToken cancellationToken)
	{
		if (FailOnAdd)
		{
			throw new IOException("disk full");
		}

		var id = nextId++;
		entries.Add(new ExplanationHistoryEntry(id, DateTimeOffset.UtcNow, explanation));
		return Task.FromResult(id);
	}

	public Task<IReadOnlyList<ExplanationHistoryEntry>> GetAllAsync(CancellationToken cancellationToken) =>
		Task.FromResult<IReadOnlyList<ExplanationHistoryEntry>>([.. entries.OrderByDescending(static e => e.Id)]);

	public Task<ExplanationHistoryEntry?> GetAsync(int id, CancellationToken cancellationToken) =>
		Task.FromResult(entries.FirstOrDefault(e => e.Id == id));

	public Task DeleteAsync(int id, CancellationToken cancellationToken)
	{
		entries.RemoveAll(e => e.Id == id);
		return Task.CompletedTask;
	}

	public Task ClearAsync(CancellationToken cancellationToken)
	{
		entries.Clear();
		return Task.CompletedTask;
	}
}
