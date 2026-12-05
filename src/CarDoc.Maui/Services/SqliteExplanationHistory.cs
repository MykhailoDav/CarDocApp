using CarDoc.Core.Explanations;
using SQLite;

namespace CarDoc.Services;

/// <summary>
/// <see cref="IExplanationHistory"/> over the app's one SQLite file.
/// </summary>
/// <remarks>
/// A thin mapper and nothing more: what may be stored (only successful, non-demo answers) is
/// decided by <see cref="ExplainDtcUseCase"/>, and how an explanation becomes text by
/// <see cref="ExplanationStorageFormat"/>. Rows are append-only; asking about the same code again
/// creates a new row and never rewrites an old one.
/// </remarks>
public sealed class SqliteExplanationHistory : IExplanationHistory
{
	const string doneStatus = "done";

	readonly CarDocDatabase database;
	readonly TimeProvider timeProvider;

	public SqliteExplanationHistory(CarDocDatabase database, TimeProvider timeProvider)
	{
		ArgumentNullException.ThrowIfNull(database);
		ArgumentNullException.ThrowIfNull(timeProvider);

		this.database = database;
		this.timeProvider = timeProvider;
	}

	public async Task<int> AddAsync(DtcExplanation explanation, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(explanation);

		var row = new ExplanationRow
		{
			CreatedAtTicks = SqliteConversions.ToTicks(timeProvider.GetUtcNow()),
			Code = explanation.Code,
			VehicleLabel = explanation.VehicleLabel,
			Severity = explanation.Severity.ToString().ToLowerInvariant(),
			Title = explanation.Title,
			Status = doneStatus,
			PayloadJson = ExplanationStorageFormat.Serialize(explanation),
		};

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		await connection.InsertAsync(row).ConfigureAwait(false);
		return row.Id;
	}

	public async Task<IReadOnlyList<ExplanationHistoryEntry>> GetAllAsync(CancellationToken cancellationToken)
	{
		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection.Table<ExplanationRow>()
			.OrderByDescending(row => row.CreatedAtTicks)
			.ThenByDescending(row => row.Id)
			.ToListAsync()
			.ConfigureAwait(false);

		var entries = new List<ExplanationHistoryEntry>(rows.Count);
		foreach (var row in rows)
		{
			if (ToEntry(row) is { } entry)
			{
				entries.Add(entry);
			}
		}

		return entries;
	}

	public async Task<ExplanationHistoryEntry?> GetAsync(int id, CancellationToken cancellationToken)
	{
		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var row = await connection.FindAsync<ExplanationRow>(id).ConfigureAwait(false);
		return row is null ? null : ToEntry(row);
	}

	public async Task DeleteAsync(int id, CancellationToken cancellationToken)
	{
		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		await connection.DeleteAsync<ExplanationRow>(id).ConfigureAwait(false);
	}

	public async Task ClearAsync(CancellationToken cancellationToken)
	{
		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		await connection.DeleteAllAsync<ExplanationRow>().ConfigureAwait(false);
	}

	/// <summary>A row whose payload no longer parses is skipped, not shown half empty.</summary>
	static ExplanationHistoryEntry? ToEntry(ExplanationRow row)
	{
		var explanation = ExplanationStorageFormat.Deserialize(row.PayloadJson);
		return explanation is null
			? null
			: new ExplanationHistoryEntry(row.Id, SqliteConversions.FromTicks(row.CreatedAtTicks), explanation);
	}
}

/// <summary>
/// One stored explanation. The summary columns (code, title, severity) exist so the list could be
/// queried without parsing JSON; the full answer lives in <see cref="PayloadJson"/>.
/// </summary>
[Table("ai_explanations")]
sealed class ExplanationRow
{
	[PrimaryKey]
	[AutoIncrement]
	[Column("id")]
	public int Id { get; set; }

	/// <summary>UTC ticks, same convention as every other table in this file.</summary>
	[Indexed]
	[Column("created_at_ticks")]
	public long CreatedAtTicks { get; set; }

	[Column("code")]
	public string Code { get; set; } = string.Empty;

	[Column("vehicle_label")]
	public string? VehicleLabel { get; set; }

	[Column("severity")]
	public string Severity { get; set; } = string.Empty;

	[Column("title")]
	public string Title { get; set; } = string.Empty;

	/// <summary>Always "done": only finished answers are stored.</summary>
	[Column("status")]
	public string Status { get; set; } = string.Empty;

	[Column("payload_json")]
	public string PayloadJson { get; set; } = string.Empty;
}
