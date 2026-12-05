using System.Text.Json;
using SQLite;

namespace CarDoc.Services;

/// <summary>One saved AI explanation as the history list and the details screen need it.</summary>
/// <param name="Id">Local id, assigned by SQLite.</param>
/// <param name="CreatedAt">When the answer arrived, UTC.</param>
/// <param name="Explanation">The answer exactly as the backend sent it.</param>
public sealed record ExplanationHistoryItem(int Id, DateTimeOffset CreatedAt, DtcExplanationDto Explanation);

/// <summary>
/// Local history of AI explanations, in the app's one SQLite file.
/// </summary>
/// <remarks>
/// Only SUCCESSFUL answers ever get here: the view model calls <see cref="AddAsync"/> after the
/// backend answered 200 and the payload passed validation. Errors, timeouts and half answers are
/// never stored, so nothing in the history can look like a result that was not one.
/// Rows are append-only. Asking about the same code again creates a NEW row instead of replacing
/// the old one: a stored explanation is a historical record and must not change behind the
/// user's back.
/// </remarks>
public sealed class ExplanationHistoryStore
{
	const string doneStatus = "done";

	readonly CarDocDatabase database;
	readonly TimeProvider timeProvider;

	public ExplanationHistoryStore(CarDocDatabase database, TimeProvider timeProvider)
	{
		ArgumentNullException.ThrowIfNull(database);
		ArgumentNullException.ThrowIfNull(timeProvider);

		this.database = database;
		this.timeProvider = timeProvider;
	}

	/// <summary>Stores one successful explanation and returns its local id.</summary>
	public async Task<int> AddAsync(DtcExplanationDto explanation, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(explanation);

		var row = new ExplanationRow
		{
			CreatedAtTicks = SqliteConversions.ToTicks(timeProvider.GetUtcNow()),
			Code = explanation.Code,
			VehicleLabel = explanation.VehicleLabel,
			Severity = explanation.Severity,
			Title = explanation.Title,
			Status = doneStatus,
			PayloadJson = JsonSerializer.Serialize(explanation, BackendJson.Default.DtcExplanationDto),
		};

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		await connection.InsertAsync(row).ConfigureAwait(false);
		return row.Id;
	}

	/// <summary>Every stored explanation, newest first.</summary>
	public async Task<IReadOnlyList<ExplanationHistoryItem>> GetAllAsync(CancellationToken cancellationToken)
	{
		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection.Table<ExplanationRow>()
			.OrderByDescending(row => row.CreatedAtTicks)
			.ThenByDescending(row => row.Id)
			.ToListAsync()
			.ConfigureAwait(false);

		var items = new List<ExplanationHistoryItem>(rows.Count);
		foreach (var row in rows)
		{
			if (ToItem(row) is { } item)
			{
				items.Add(item);
			}
		}

		return items;
	}

	/// <summary>One explanation by id, or null when it was deleted or cannot be read.</summary>
	public async Task<ExplanationHistoryItem?> GetAsync(int id, CancellationToken cancellationToken)
	{
		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var row = await connection.FindAsync<ExplanationRow>(id).ConfigureAwait(false);
		return row is null ? null : ToItem(row);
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
	static ExplanationHistoryItem? ToItem(ExplanationRow row)
	{
		try
		{
			var explanation = JsonSerializer.Deserialize(row.PayloadJson, BackendJson.Default.DtcExplanationDto);
			return explanation is null
				? null
				: new ExplanationHistoryItem(row.Id, SqliteConversions.FromTicks(row.CreatedAtTicks), explanation);
		}
		catch (JsonException)
		{
			return null;
		}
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
