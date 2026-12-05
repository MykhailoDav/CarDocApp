using CarDoc.Core.Vehicles;
using SQLite;

namespace CarDoc.Services;

/// <summary>
/// Owns the one SQLite connection of the app and creates its schema exactly once.
/// </summary>
/// <remarks>
/// ONE connection for the whole process, on purpose: sqlite-net serialises statements per
/// connection, and this app writes live samples from the polling loop while the history screen
/// reads them. A second connection to the same file would turn that overlap into SQLITE_BUSY.
/// The schema is created LAZILY rather than in the constructor. The constructor runs while the DI
/// graph is built - on the UI thread, during app start - and touching the disk there is exactly the
/// kind of work that turns a cold start into an ANR.
/// </remarks>
public sealed class CarDocDatabase : IDisposable
{
	/// <summary>The database file, inside the app's private data directory.</summary>
	public const string DatabaseFileName = "cardoc.db3";

	// ReadWrite|Create because the first launch has no file yet; SharedCache so the readers and the
	// writer share one page cache instead of each opening their own view of the file.
	const SQLiteOpenFlags openFlags =
		SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache;

	// The whole schema, in one place. The stores map to these rows but never create tables
	// themselves, so there is exactly one CreateTable pass per process.
	static readonly Type[] schemaTypes =
	[
		typeof(VehicleProfileRow),
		typeof(VehicleDetailsRow),
		typeof(SessionRow),
		typeof(SessionSampleRow),
		typeof(ExplanationRow),
	];

	/// <summary>
	/// Guards the one-time open + CreateTable. Without it the first identification and the first
	/// session start - which really do happen at the same moment, right after a successful
	/// handshake - would each build their own connection and both run CreateTableAsync.
	/// </summary>
	readonly SemaphoreSlim initGate = new(1, 1);
	readonly string databasePath;

	SQLiteAsyncConnection? connection;
	bool disposed;

	/// <summary>Production constructor: the file lives in the app's private data directory.</summary>
	public CarDocDatabase()
		: this(Path.Combine(FileSystem.AppDataDirectory, DatabaseFileName))
	{
	}

	/// <param name="databasePath">Full path of the file; injectable so a test can point at a temp file.</param>
	public CarDocDatabase(string databasePath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

		this.databasePath = databasePath;
	}

	/// <summary>Where the file actually is; handy for a support screen or a bug report.</summary>
	public string DatabasePath => databasePath;

	/// <summary>The shared connection, opening the file and creating the tables on first use.</summary>
	public async Task<SQLiteAsyncConnection> GetConnectionAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		// Fast path: after the first call this is a plain volatile read, so the polling loop never
		// pays for a semaphore just to flush a batch of samples.
		var opened = Volatile.Read(ref connection);
		if (opened is not null)
		{
			return opened;
		}

		await initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Double checked inside the gate: the loser of the race reuses the winner's connection
			// instead of opening a second one.
			opened = connection;
			if (opened is not null)
			{
				return opened;
			}

			var created = new SQLiteAsyncConnection(databasePath, openFlags);
			await created.CreateTablesAsync(CreateFlags.None, schemaTypes).ConfigureAwait(false);

			// Published only after the schema exists, so no caller can ever get a connection whose
			// tables are still being created.
			Volatile.Write(ref connection, created);
			return created;
		}
		finally
		{
			initGate.Release();
		}
	}

	/// <summary>
	/// Closes the file. This is the orderly shutdown, because <see cref="Dispose()"/> cannot wait
	/// for an asynchronous close.
	/// </summary>
	public async Task CloseAsync()
	{
		if (disposed)
		{
			return;
		}

		SQLiteAsyncConnection? opened;
		await initGate.WaitAsync().ConfigureAwait(false);
		try
		{
			opened = connection;
			connection = null;
		}
		finally
		{
			initGate.Release();
		}

		if (opened is not null)
		{
			await opened.CloseAsync().ConfigureAwait(false);
		}
	}

	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	void Dispose(bool disposing)
	{
		if (disposed)
		{
			return;
		}

		if (disposing)
		{
			// SQLiteAsyncConnection is pool backed and has NO synchronous teardown: closing it is an
			// async operation, and blocking on it from here would risk deadlocking the thread that
			// disposes the service provider. CloseAsync is the orderly path; either way the handle
			// dies with the process, which is safe because the file is private to this app.
			initGate.Dispose();
		}

		disposed = true;
	}
}

/// <summary>
/// The conversions every stored row shares: column-level, deliberately dumb, and in one place so
/// that both stores agree on what a timestamp and a protocol digit look like on disk.
/// </summary>
static class SqliteConversions
{
	/// <summary>
	/// Timestamps are stored as UTC ticks rather than as a DateTimeOffset column: the offset of a
	/// phone follows its owner around, and a session recorded after crossing a timezone must still
	/// sort correctly next to one recorded the week before in the same car.
	/// </summary>
	public static long ToTicks(DateTimeOffset value) => value.UtcTicks;

	/// <summary>Reverse of <see cref="ToTicks"/>. A corrupt value degrades to default, never throws.</summary>
	public static DateTimeOffset FromTicks(long ticks)
	{
		if (ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
		{
			return default;
		}

		// TimeSpan.Zero: what was written was UTC, so what comes back is UTC. Re-applying the
		// phone's current offset here would silently shift every stored stamp after a trip.
		return new DateTimeOffset(ticks, TimeSpan.Zero);
	}

	/// <summary>
	/// The protocol is stored as the raw enum value, which IS the ELM327 ATSP digit, so the round
	/// trip is exact: 8 goes in, 8 comes back, and the next handshake sends ATSP8 and skips the
	/// multi-second "SEARCHING..." of ATSP0. That shortcut is the entire reason this column exists.
	/// </summary>
	public static int FromProtocol(ObdProtocol protocol) => (int)protocol;

	/// <summary>
	/// Reverse of <see cref="FromProtocol"/>, with one guard: a value that is not a known digit can
	/// only come from a corrupt row or from a newer schema, and it degrades to
	/// <see cref="ObdProtocol.Auto"/>. One slow auto-detection costs a few seconds; forcing a bogus
	/// ATSPn makes every request answer NO DATA on a perfectly healthy bus.
	/// </summary>
	public static ObdProtocol ToProtocol(int stored)
	{
		var protocol = (ObdProtocol)stored;
		return Enum.IsDefined(protocol) ? protocol : ObdProtocol.Auto;
	}

	/// <summary>
	/// A VIN is uppercase by definition and is the primary key of two tables, so it is normalised in
	/// exactly one place. Blank means "this car does not report one".
	/// </summary>
	public static string? NormaliseVin(string? vin)
	{
		if (string.IsNullOrWhiteSpace(vin))
		{
			return null;
		}

		return vin.Trim().ToUpperInvariant();
	}
}