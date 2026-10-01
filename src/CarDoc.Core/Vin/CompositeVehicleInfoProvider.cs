namespace CarDoc.Core.Vin;

/// <summary>
/// Local storage for details that were already resolved once, keyed by VIN.
/// </summary>
/// <remarks>
/// Declared here rather than next to the vehicle profile store because it
/// is a pure optimisation of the lookup: the composite works perfectly without one, it just asks the
/// network again. The implementation (a JSON file, preferences, SQLite) is an app concern.
/// </remarks>
public interface IVehicleDetailsCache
{
	/// <summary>The stored answer for this VIN, or null when there is none.</summary>
	Task<VehicleDetails?> GetAsync(string vin, CancellationToken cancellationToken);

	/// <summary>Inserts or replaces the stored answer for this VIN.</summary>
	Task SaveAsync(VehicleDetails details, CancellationToken cancellationToken);
}

/// <summary>
/// Combines the offline VIN decode with an online lookup (and an optional cache) into one answer.
/// </summary>
/// <remarks>
/// The order is cache, then online, then offline - but the important word is MERGE, not "first wins".
/// NHTSA covers European VINs patchily and answers a Renault with half of its fields empty, so the
/// offline decode is resolved FIRST and kept underneath every other source: a VF1 VIN still shows
/// Renault even when the web service has never heard of the car.
/// The other invariant is that an online failure may never make the result worse than offline alone:
/// a provider that throws, times out or answers nonsense is caught here and simply contributes
/// nothing.
/// </remarks>
public sealed class CompositeVehicleInfoProvider : IVehicleInfoProvider
{
	readonly IVehicleInfoProvider offline;
	readonly IVehicleInfoProvider online;
	readonly IVehicleDetailsCache? cache;

	/// <param name="offline">The network-free decode; the floor under every answer.</param>
	/// <param name="online">The remote lookup. Two providers of the same interface, so DI has to
	/// register this one explicitly (keyed services or a factory), never by type alone.</param>
	/// <param name="cache">Optional. When it answers, no request leaves the phone.</param>
	public CompositeVehicleInfoProvider(
		IVehicleInfoProvider offline,
		IVehicleInfoProvider online,
		IVehicleDetailsCache? cache = null)
	{
		ArgumentNullException.ThrowIfNull(offline);
		ArgumentNullException.ThrowIfNull(online);

		this.offline = offline;
		this.online = online;
		this.cache = cache;
	}

	/// <inheritdoc />
	public async Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (string.IsNullOrWhiteSpace(vin))
		{
			return null;
		}

		// Resolved first and unconditionally: it is free, it cannot fail in a way that matters, and
		// it is the only layer that reliably knows a European make.
		var offlineDetails = await TryGetAsync(offline, vin, cancellationToken).ConfigureAwait(false);

		var cached = await TryGetCachedAsync(vin, cancellationToken).ConfigureAwait(false);
		if (cached is not null)
		{
			// Re-stamped as "cache": the UI shows the source, and a replayed answer honestly
			// deserves less trust than one that was just fetched.
			return Merge(cached with { Source = VehicleDetailsSources.Cache }, offlineDetails);
		}

		var onlineDetails = await TryGetAsync(online, vin, cancellationToken).ConfigureAwait(false);
		if (onlineDetails is null)
		{
			// No network, no service, no answer - the offline decode stands exactly as it was.
			return offlineDetails;
		}

		var merged = Merge(onlineDetails, offlineDetails);
		await TryCacheAsync(merged, cancellationToken).ConfigureAwait(false);
		return merged;
	}

	/// <summary>
	/// Field by field, <paramref name="primary"/> wins and anything it leaves empty is filled from
	/// <paramref name="fallback"/>. This is what makes a half-empty NHTSA row usable.
	/// </summary>
	static VehicleDetails Merge(VehicleDetails primary, VehicleDetails? fallback)
	{
		if (fallback is null)
		{
			return primary;
		}

		return primary with
		{
			Vin = string.IsNullOrWhiteSpace(primary.Vin) ? fallback.Vin : primary.Vin,
			Make = Pick(primary.Make, fallback.Make),
			Model = Pick(primary.Model, fallback.Model),
			ModelYear = primary.ModelYear ?? fallback.ModelYear,
			EngineCylinders = Pick(primary.EngineCylinders, fallback.EngineCylinders),
			DisplacementL = Pick(primary.DisplacementL, fallback.DisplacementL),
			FuelTypePrimary = Pick(primary.FuelTypePrimary, fallback.FuelTypePrimary),
			BodyClass = Pick(primary.BodyClass, fallback.BodyClass),
			TransmissionStyle = Pick(primary.TransmissionStyle, fallback.TransmissionStyle),
			DriveType = Pick(primary.DriveType, fallback.DriveType),
		};
	}

	/// <summary>An empty string counts as "not known": that is how vPIC reports the unknown.</summary>
	static string? Pick(string? preferred, string? fallback)
	{
		if (!string.IsNullOrWhiteSpace(preferred))
		{
			return preferred;
		}

		return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
	}

	/// <summary>
	/// A provider that throws is a bug in that provider, never a reason to fail identification.
	/// Caller cancellation is the one thing that still travels upwards.
	/// </summary>
	static async Task<VehicleDetails?> TryGetAsync(
		IVehicleInfoProvider provider,
		string vin,
		CancellationToken cancellationToken)
	{
		try
		{
			return await provider.GetDetailsAsync(vin, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			return null;
		}
	}

	async Task<VehicleDetails?> TryGetCachedAsync(string vin, CancellationToken cancellationToken)
	{
		if (cache is null)
		{
			return null;
		}

		try
		{
			return await cache.GetAsync(vin, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// A corrupt cache file must cost us a network request, not the answer.
			return null;
		}
	}

	/// <summary>Writing the cache is best effort: a full disk is not a lookup failure.</summary>
	async Task TryCacheAsync(VehicleDetails details, CancellationToken cancellationToken)
	{
		if (cache is null)
		{
			return;
		}

		try
		{
			await cache.SaveAsync(details, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// Ignored on purpose.
		}
	}
}
