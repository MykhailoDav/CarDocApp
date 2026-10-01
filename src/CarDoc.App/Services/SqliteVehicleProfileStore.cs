using System.Text.Json;
using System.Text.Json.Serialization;
using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;
using SQLite;

namespace CarDoc.Services;

/// <summary>
/// SQLite persistence for what we remember about a car: its <see cref="VehicleProfile"/> and the
/// decoded <see cref="VehicleDetails"/> of its VIN.
/// </summary>
/// <remarks>
/// The domain type is NOT the row type, and that separation is the whole point of this class.
/// Decorating <see cref="VehicleProfile"/> with [PrimaryKey] would drag sqlite-net into CarDoc.Core
/// and every test that touches a profile would suddenly need a database; so the storage shape lives
/// here in <see cref="VehicleProfileRow"/> and the mapping is hand written, in one direction each.
/// Two interfaces on one class because they are two views of the same car, keyed by the same VIN:
/// <see cref="IVehicleProfileStore"/> is what the car told us, <see cref="IVehicleDetailsCache"/> is
/// what the NHTSA lookup told us about the same VIN. Their GetAsync methods differ only by return
/// type, so the cache side is implemented explicitly and exposed under the unambiguous names
/// <see cref="GetDetailsAsync"/> / <see cref="SaveDetailsAsync"/>.
/// </remarks>
public sealed class SqliteVehicleProfileStore : IVehicleProfileStore, IVehicleDetailsCache
{
	readonly CarDocDatabase database;
	readonly TimeProvider timeProvider;

	/// <param name="database">The shared connection; this class never opens a file of its own.</param>
	/// <param name="timeProvider">Injectable clock, used only to stamp when a lookup was cached.</param>
	public SqliteVehicleProfileStore(CarDocDatabase database, TimeProvider? timeProvider = null)
	{
		ArgumentNullException.ThrowIfNull(database);

		this.database = database;
		this.timeProvider = timeProvider ?? TimeProvider.System;
	}

	/// <inheritdoc />
	public async Task<VehicleProfile?> GetAsync(string vin, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var key = SqliteConversions.NormaliseVin(vin);
		if (key is null)
		{
			return null;
		}

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

		// FindAsync returns null for "no such row", which is exactly the contract here - a car we
		// have never seen is not an error, it is the first connection to it.
		var row = await connection.FindAsync<VehicleProfileRow>(key).ConfigureAwait(false);
		return row is null ? null : ToProfile(row);
	}

	/// <inheritdoc />
	public async Task SaveAsync(VehicleProfile profile, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(profile);
		cancellationToken.ThrowIfCancellationRequested();

		var key = SqliteConversions.NormaliseVin(profile.Vin);
		if (key is null)
		{
			// A profile is keyed by VIN. Storing one under a blank key would make every car without
			// a VIN share a single row and inherit the previous car's make, model and protocol.
			return;
		}

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

		// InsertOrReplace, because "save" here means "this is the current truth about this car":
		// VehicleIdentityService loads, refreshes and writes the whole profile back every session.
		await connection.InsertOrReplaceAsync(ToRow(profile, key)).ConfigureAwait(false);
	}

	/// <inheritdoc />
	public async Task<VehicleProfile?> GetLastUsedAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

		// Ordered by LastSeen descending: this is what lets the app force ATSPn on the NEXT
		// connection, before mode 09 has even been asked for the VIN.
		var rows = await connection
			.QueryAsync<VehicleProfileRow>("select * from vehicle_profiles order by last_seen_ticks desc limit 1")
			.ConfigureAwait(false);

		return rows.Count == 0 ? null : ToProfile(rows[0]);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<VehicleProfile>> GetAllAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var rows = await connection
			.QueryAsync<VehicleProfileRow>("select * from vehicle_profiles order by last_seen_ticks desc")
			.ConfigureAwait(false);

		return [.. rows.Select(ToProfile)];
	}

	/// <summary>The cached decode for this VIN, or null when this car has never been looked up.</summary>
	/// <remarks>
	/// There is deliberately NO expiry. A VIN describes how a car left the factory, which does not
	/// change, so one successful NHTSA lookup per car is meant to be the last one forever - that is
	/// the difference between a vehicle screen that opens instantly in an underground car park and
	/// one that waits for a network timeout every time.
	/// </remarks>
	public async Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		var key = SqliteConversions.NormaliseVin(vin);
		if (key is null)
		{
			return null;
		}

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		var row = await connection.FindAsync<VehicleDetailsRow>(key).ConfigureAwait(false);
		return row is null ? null : ToDetails(row);
	}

	/// <summary>Inserts or replaces the stored decode for this VIN.</summary>
	public async Task SaveDetailsAsync(VehicleDetails details, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(details);
		cancellationToken.ThrowIfCancellationRequested();

		var key = SqliteConversions.NormaliseVin(details.Vin);
		if (key is null)
		{
			return;
		}

		var connection = await database.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
		await connection.InsertOrReplaceAsync(ToRow(details, key, timeProvider.GetUtcNow())).ConfigureAwait(false);
	}

	/// <inheritdoc />
	Task<VehicleDetails?> IVehicleDetailsCache.GetAsync(string vin, CancellationToken cancellationToken) =>
		GetDetailsAsync(vin, cancellationToken);

	/// <inheritdoc />
	Task IVehicleDetailsCache.SaveAsync(VehicleDetails details, CancellationToken cancellationToken) =>
		SaveDetailsAsync(details, cancellationToken);

	static VehicleProfile ToProfile(VehicleProfileRow row) => new()
	{
		Vin = row.Vin,
		Protocol = SqliteConversions.ToProtocol(row.Protocol),
		Make = row.Make,
		Model = row.Model,
		ModelYear = row.ModelYear,
		RespondingEcus = FromJsonList(row.RespondingEcusJson),
		OemParameterIds = FromJsonList(row.OemParameterIdsJson),
		FirstSeen = SqliteConversions.FromTicks(row.FirstSeenTicks),
		LastSeen = SqliteConversions.FromTicks(row.LastSeenTicks),
	};

	static VehicleProfileRow ToRow(VehicleProfile profile, string vin) => new()
	{
		Vin = vin,
		Protocol = SqliteConversions.FromProtocol(profile.Protocol),
		Make = profile.Make,
		Model = profile.Model,
		ModelYear = profile.ModelYear,
		RespondingEcusJson = ToJsonList(profile.RespondingEcus),
		OemParameterIdsJson = ToJsonList(profile.OemParameterIds),
		FirstSeenTicks = SqliteConversions.ToTicks(profile.FirstSeen),
		LastSeenTicks = SqliteConversions.ToTicks(profile.LastSeen),
	};

	static VehicleDetails ToDetails(VehicleDetailsRow row) => new(
		row.Vin,
		row.Make,
		row.Model,
		row.ModelYear,
		row.EngineCylinders,
		row.DisplacementL,
		row.FuelTypePrimary,
		row.BodyClass,
		row.TransmissionStyle,
		row.DriveType,
		// The ORIGINAL source is returned, not "cache". CompositeVehicleInfoProvider re-stamps a
		// replayed answer itself; writing "cache" in here would lose the provenance permanently
		// after the first read-write cycle.
		row.Source);

	static VehicleDetailsRow ToRow(VehicleDetails details, string vin, DateTimeOffset cachedAt) => new()
	{
		Vin = vin,
		Make = details.Make,
		Model = details.Model,
		ModelYear = details.ModelYear,
		EngineCylinders = details.EngineCylinders,
		DisplacementL = details.DisplacementL,
		FuelTypePrimary = details.FuelTypePrimary,
		BodyClass = details.BodyClass,
		TransmissionStyle = details.TransmissionStyle,
		DriveType = details.DriveType,
		Source = details.Source,
		CachedAtTicks = SqliteConversions.ToTicks(cachedAt),
	};

	/// <summary>
	/// The two list columns are JSON text. A child table would be the textbook answer, but these
	/// lists are short (three ECU headers, a handful of OEM parameter ids), they are always read and
	/// written whole, and nothing ever queries INTO them - so a join per profile would buy nothing.
	/// </summary>
	static string ToJsonList(IList<string>? values)
	{
		if (values is null || values.Count == 0)
		{
			return "[]";
		}

		var list = values as List<string> ?? new List<string>(values);
		return JsonSerializer.Serialize(list, CarDocStorageJson.Default.ListString);
	}

	/// <summary>Reverse of <see cref="ToJsonList"/>; a damaged cell costs the list, never the car.</summary>
	static IList<string> FromJsonList(string? json)
	{
		if (string.IsNullOrWhiteSpace(json))
		{
			return [];
		}

		try
		{
			return JsonSerializer.Deserialize(json, CarDocStorageJson.Default.ListString) ?? [];
		}
		catch (JsonException)
		{
			// An unreadable column means we re-probe the ECUs on this connection, which is exactly
			// what happens for a car we have never seen. It must never break identification.
			return [];
		}
	}
}

/// <summary>
/// The stored shape of a <see cref="VehicleProfile"/>, keyed by VIN.
/// </summary>
/// <remarks>
/// This type exists so that CarDoc.Core can stay persistence ignorant. Column names are explicit
/// rather than inherited from the property names, because a rename in C# must not silently create a
/// new, empty column on every phone that already has a database file.
/// </remarks>
[Table("vehicle_profiles")]
sealed class VehicleProfileRow
{
	[PrimaryKey]
	[Column("vin")]
	public string Vin { get; set; } = string.Empty;

	/// <summary>The ObdProtocol value, which IS the ELM327 ATSP digit (8 for the bench Espace).</summary>
	[Column("protocol")]
	public int Protocol { get; set; }

	[Column("make")]
	public string? Make { get; set; }

	[Column("model")]
	public string? Model { get; set; }

	[Column("model_year")]
	public int? ModelYear { get; set; }

	/// <summary>JSON array of CAN headers that answered, e.g. ["7E8","7E9"].</summary>
	[Column("responding_ecus_json")]
	public string RespondingEcusJson { get; set; } = "[]";

	/// <summary>JSON array of OEM parameter ids confirmed on this car.</summary>
	[Column("oem_parameter_ids_json")]
	public string OemParameterIdsJson { get; set; } = "[]";

	[Column("first_seen_ticks")]
	public long FirstSeenTicks { get; set; }

	/// <summary>UTC ticks. <see cref="IVehicleProfileStore.GetLastUsedAsync"/> sorts on this.</summary>
	[Column("last_seen_ticks")]
	public long LastSeenTicks { get; set; }
}

/// <summary>
/// The cached NHTSA decode of one VIN. A table of its own rather than more columns on the profile:
/// the two have different lifetimes (the profile changes every session, this one never does) and
/// the composite provider asks for them independently.
/// </summary>
[Table("vehicle_details")]
sealed class VehicleDetailsRow
{
	[PrimaryKey]
	[Column("vin")]
	public string Vin { get; set; } = string.Empty;

	[Column("make")]
	public string? Make { get; set; }

	[Column("model")]
	public string? Model { get; set; }

	[Column("model_year")]
	public int? ModelYear { get; set; }

	[Column("engine_cylinders")]
	public string? EngineCylinders { get; set; }

	[Column("displacement_l")]
	public string? DisplacementL { get; set; }

	[Column("fuel_type_primary")]
	public string? FuelTypePrimary { get; set; }

	[Column("body_class")]
	public string? BodyClass { get; set; }

	[Column("transmission_style")]
	public string? TransmissionStyle { get; set; }

	[Column("drive_type")]
	public string? DriveType { get; set; }

	/// <summary>Where the answer originally came from; see VehicleDetailsSources.</summary>
	[Column("source")]
	public string Source { get; set; } = VehicleDetailsSources.Cache;

	/// <summary>UTC ticks. Kept for diagnostics only - this cache deliberately never expires.</summary>
	[Column("cached_at_ticks")]
	public long CachedAtTicks { get; set; }
}

/// <summary>
/// Source-generated JSON for the list columns.
/// </summary>
/// <remarks>
/// Source generation rather than reflection, for the same reason as in CarDoc.Core: a trimmed or
/// AOT-published MAUI build silently loses reflection-only metadata, and the failure shows up as an
/// empty list on a real phone while every debug build works perfectly.
/// </remarks>
[JsonSerializable(typeof(List<string>))]
sealed partial class CarDocStorageJson : JsonSerializerContext
{
}