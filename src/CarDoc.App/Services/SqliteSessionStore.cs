using CarDoc.Core.Models;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;
using SQLite;

namespace CarDoc.Services;

/// <summary>
/// SQLite persistence for diagnostic sessions and the samples recorded during them.
/// </summary>
/// <remarks>
/// Samples are BUFFERED and written in batches, which is the only reason this can run under the
/// live dashboard at all: five parameters at 200 ms is 25 rows a second, and 25 separate INSERT
/// statements a second means 25 transactions, 25 fsyncs and a visible stutter on the gauges. One
/// batched insert every <see cref="flushThreshold"/> samples turns that into one transaction every
/// couple of seconds.
/// The buffer is the only copy of those measurements until it is written, so a failed write puts
/// the rows back instead of dropping them, and the readers flush before they query - a history
/// screen that does not show the sample taken a second ago looks broken, however correct the
/// explanation is.
/// </remarks>
public sealed class SqliteSessionStore : ISessionStore, IDisposable
{
	/// <summary>
	/// How many samples are held in memory before a write. Deliberately a COUNT and not a timer:
	/// the poller decides the rate, and at 25 rows a second this is one write every two seconds,
	/// while a parked car that polls nothing writes nothing at all.
	/// </summary>
	const int flushThreshold = 50;

	/// <summary>
	/// Hard ceiling for the buffer when writes keep failing (a full disk, a revoked file). Roughly
	/// three minutes of recording at full rate; past that the OLDEST samples are dropped, because
	/// an unbounded buffer would eventually take the whole app down with an OutOfMemoryException.
	/// </summary>
	const int maxBufferedRows = 5000;

	readonly CarDocDatabase database;
	readonly TimeProvider timeProvider;

	/// <summary>One writer at a time, so two flushes cannot write and count the same rows twice.</summary>
	readonly SemaphoreSlim writeGate = new(1, 1);

	/// <summary>Guards <see cref="buffer"/> only, and is never held across an await.</summary>
	readonly Lock bufferLock = new();
	readonly List<SessionSampleRow> buffer = [];

	bool disposed;

	/// <param name="database">The shared connection; this class never opens a file of its own.</param>
	/// <param name="timeProvider">Injectable clock so session start and end stamps are testable.</param>
	public SqliteSessionStore(CarDocDatabase database, TimeProvider? timeProvider = null)
	{
		ArgumentNullException.ThrowIfNull(database);

		this.database = database;
		this.timeProvider = timeProvider ?? TimeProvider.System;
	}

	/// <inheritdoc />
	public async Task<DiagnosticSession> StartSessionAsync(
		string? vin,
		ObdProtocol protocol,
		string? adapterIdentifier,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		var session = new DiagnosticSession(
			Guid.NewGuid(),
			SqliteConversions.NormaliseVin(vin),
			timeProvider.GetUtcNow(),
			EndedAt: null,
			protocol,
			adapterIdentifier,
			SampleCount: 0);

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

		// Written immediately, before a single sample exists: the row is the foreign key every
		// buffered sample already refers to, and a crash mid-drive should still leave the history
		// screen with an honest "session started at, never ended" entry.
		await connection.InsertAsync(ToRow(session)).ConfigureAwait(false);
		return session;
	}

	/// <inheritdoc />
	/// <remarks>
	/// Not an async method on purpose: the common call adds a row to a list and returns an already
	/// completed task, and an async state machine per sample would allocate 25 times a second for
	/// nothing. It is also why CS1998 is an error in this repository.
	/// </remarks>
	public Task AppendReadingAsync(
		Guid sessionId,
		PidReading reading,
		DateTimeOffset timestamp,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(reading);
		ObjectDisposedException.ThrowIf(disposed, this);

		var row = new SessionSampleRow
		{
			SessionId = sessionId,
			TimestampTicks = SqliteConversions.ToTicks(timestamp),
			Mode = reading.Definition.Mode,
			Pid = reading.Definition.Pid,

			// A failed or unsupported read is stored as a NULL value rather than skipped: a gap in
			// the recording is itself a measurement, and a chart that silently interpolates over a
			// dropout lies about the car.
			Value = reading.Value,
		};

		bool flushNeeded;
		lock (bufferLock)
		{
			buffer.Add(row);
			flushNeeded = buffer.Count >= flushThreshold;
		}

		return flushNeeded ? FlushSafeAsync(cancellationToken) : Task.CompletedTask;
	}

	/// <inheritdoc />
	public async Task EndSessionAsync(Guid sessionId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		await FlushAsync(cancellationToken).ConfigureAwait(false);

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

		// The count is RECOUNTED here instead of trusted: it is the number the history list shows
		// for the rest of this file's life, and a flush that failed mid-session would otherwise
		// leave the incremented column lying about how much was recorded.
		var sampleCount = await connection
			.ExecuteScalarAsync<int>("select count(*) from session_samples where session_id = ?", sessionId)
			.ConfigureAwait(false);

		// coalesce: the FIRST end wins. Disconnect handlers and page teardown both end a session in
		// practice, and the second call must not stretch the recorded duration.
		await connection.ExecuteAsync(
			"update sessions set ended_at_ticks = coalesce(ended_at_ticks, ?), sample_count = ? where id = ?",
			SqliteConversions.ToTicks(timeProvider.GetUtcNow()),
			sampleCount,
			sessionId).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<DiagnosticSession>> GetSessionsAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		// Flushed first so the list reflects the session that is recording RIGHT NOW.
		await FlushAsync(cancellationToken).ConfigureAwait(false);

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection
			.QueryAsync<SessionRow>("select * from sessions order by started_at_ticks desc")
			.ConfigureAwait(false);

		return [.. rows.Select(ToSession)];
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<SessionSample>> GetSamplesAsync(Guid sessionId, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		await FlushAsync(cancellationToken).ConfigureAwait(false);

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

		// rowid as the tiebreak: samples written in one batch can share a tick, and the order they
		// were measured in is the order they were inserted in.
		var rows = await connection
			.QueryAsync<SessionSampleRow>(
				"select * from session_samples where session_id = ? order by timestamp_ticks asc, rowid asc",
				sessionId)
			.ConfigureAwait(false);

		return [.. rows.Select(ToSample)];
	}

	/// <summary>Writes everything buffered. Safe to call when there is nothing to write.</summary>
	public async Task FlushAsync(CancellationToken cancellationToken)
	{
		await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			List<SessionSampleRow> pending;
			lock (bufferLock)
			{
				if (buffer.Count == 0)
				{
					return;
				}

				pending = [.. buffer];
				buffer.Clear();
			}

			SQLiteAsyncConnection connection;
			try
			{
				connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

				// ONE transaction for the whole batch. This is the difference between 25 fsyncs a
				// second and one every couple of seconds, and it is what keeps the gauges smooth.
				await connection.InsertAllAsync(pending, runInTransaction: true).ConfigureAwait(false);
			}
			catch (Exception)
			{
				// Until they are on disk these rows are the only copy of those measurements, so a
				// failed write puts them back in FRONT of whatever arrived meanwhile and the next
				// flush tries again. The insert runs in a transaction, so a failure here really did
				// store nothing and re-queueing cannot duplicate a row.
				Requeue(pending);
				throw;
			}

			// Deliberately OUTSIDE the re-queue: the samples are on disk now, so a failure while
			// bumping the denormalised count must not put them back and write them twice. The count
			// is only an optimisation for the history list, and EndSessionAsync recomputes it from
			// the table anyway.
			await UpdateSampleCountsAsync(connection, pending, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			writeGate.Release();
		}
	}

	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Keeps the denormalised count on the session row up to date.
	/// </summary>
	/// <remarks>
	/// Denormalised so the history list never has to COUNT its way through a table with hundreds of
	/// thousands of samples. Grouped by session because a flush spanning two sessions is only
	/// theoretical - but the loop costs nothing and the invariant then always holds.
	/// </remarks>
	static async Task UpdateSampleCountsAsync(
		SQLiteAsyncConnection connection,
		List<SessionSampleRow> written,
		CancellationToken cancellationToken)
	{
		foreach (var group in written.GroupBy(row => row.SessionId))
		{
			cancellationToken.ThrowIfCancellationRequested();

			await connection.ExecuteAsync(
				"update sessions set sample_count = sample_count + ? where id = ?",
				group.Count(),
				group.Key).ConfigureAwait(false);
		}
	}

	static DiagnosticSession ToSession(SessionRow row) => new(
		row.Id,
		row.Vin,
		SqliteConversions.FromTicks(row.StartedAtTicks),
		row.EndedAtTicks is { } ended ? SqliteConversions.FromTicks(ended) : null,
		SqliteConversions.ToProtocol(row.Protocol),
		row.AdapterIdentifier,
		row.SampleCount);

	static SessionRow ToRow(DiagnosticSession session) => new()
	{
		Id = session.Id,
		Vin = session.Vin,
		StartedAtTicks = SqliteConversions.ToTicks(session.StartedAt),
		EndedAtTicks = session.EndedAt is { } ended ? SqliteConversions.ToTicks(ended) : null,
		Protocol = SqliteConversions.FromProtocol(session.Protocol),
		AdapterIdentifier = session.AdapterIdentifier,
		SampleCount = session.SampleCount,
	};

	static SessionSample ToSample(SessionSampleRow row) => new(
		row.SessionId,
		SqliteConversions.FromTicks(row.TimestampTicks),
		row.Mode,
		row.Pid,
		row.Value);

	/// <summary>
	/// The flush used by the hot path: a storage failure must never travel up into the polling loop.
	/// </summary>
	/// <remarks>
	/// Losing the live dashboard because the disk is full would be a far worse bug than losing the
	/// recording, and the samples are not lost anyway - they stay buffered and the next flush
	/// retries. Cancellation still propagates, because that is the caller shutting the loop down.
	/// </remarks>
	async Task FlushSafeAsync(CancellationToken cancellationToken)
	{
		try
		{
			await FlushAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// Intentionally swallowed; see the remarks above.
		}
	}

	void Requeue(List<SessionSampleRow> pending)
	{
		lock (bufferLock)
		{
			buffer.InsertRange(0, pending);

			// The ceiling exists for the case where the writes never start working again. Dropping
			// the OLDEST samples keeps the most recent minutes, which is what a driver chasing an
			// intermittent fault actually looks at.
			if (buffer.Count > maxBufferedRows)
			{
				buffer.RemoveRange(0, buffer.Count - maxBufferedRows);
			}
		}
	}

	void Dispose(bool disposing)
	{
		if (disposed)
		{
			return;
		}

		if (disposing)
		{
			// Anything still buffered is dropped here, which is why EndSessionAsync (or FlushAsync)
			// is the orderly shutdown: Dispose cannot wait for a write it is not allowed to await.
			lock (bufferLock)
			{
				buffer.Clear();
			}

			writeGate.Dispose();
		}

		disposed = true;
	}
}

/// <summary>
/// The stored shape of a <see cref="DiagnosticSession"/>.
/// </summary>
/// <remarks>
/// A row type of its own for the same reason as the vehicle profile: CarDoc.Core must not know that
/// SQLite exists. Column names are explicit so that a C# rename cannot silently create a new, empty
/// column on a phone that already has a database file.
/// </remarks>
[Table("sessions")]
sealed class SessionRow
{
	[PrimaryKey]
	[Column("id")]
	public Guid Id { get; set; }

	[Column("vin")]
	public string? Vin { get; set; }

	[Column("started_at_ticks")]
	public long StartedAtTicks { get; set; }

	/// <summary>UTC ticks, or NULL while the session is still open.</summary>
	[Column("ended_at_ticks")]
	public long? EndedAtTicks { get; set; }

	/// <summary>The ObdProtocol value, which IS the ELM327 ATSP digit.</summary>
	[Column("protocol")]
	public int Protocol { get; set; }

	[Column("adapter_identifier")]
	public string? AdapterIdentifier { get; set; }

	/// <summary>Denormalised count, kept current by the flush and recounted when the session ends.</summary>
	[Column("sample_count")]
	public int SampleCount { get; set; }
}

/// <summary>
/// One stored measurement.
/// </summary>
/// <remarks>
/// No explicit primary key on purpose: samples are append only, nothing ever updates or deletes one
/// by id, and SQLite's implicit rowid already gives them a stable insertion order. An
/// [AutoIncrement] key would cost a second b-tree and a sqlite_sequence write per batch for
/// nothing. The index on the session is not optional though - without it every history query and
/// every end-of-session recount scans the whole table.
/// </remarks>
[Table("session_samples")]
sealed class SessionSampleRow
{
	[Indexed]
	[Column("session_id")]
	public Guid SessionId { get; set; }

	[Column("timestamp_ticks")]
	public long TimestampTicks { get; set; }

	/// <summary>Request mode, normally 0x01.</summary>
	[Column("mode")]
	public byte Mode { get; set; }

	[Column("pid")]
	public byte Pid { get; set; }

	/// <summary>The decoded value, or NULL when that read failed or the PID is unsupported.</summary>
	[Column("value")]
	public double? Value { get; set; }
}