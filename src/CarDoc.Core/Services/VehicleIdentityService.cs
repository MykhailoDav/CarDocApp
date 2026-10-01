using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;

namespace CarDoc.Core.Services;

/// <summary>
/// Works out which car is on the other end of the adapter and remembers it for next time.
/// </summary>
/// <remarks>
/// The flow is: read the VIN (mode 09 PID 02), decode it offline, ask the details provider, then
/// merge everything into the stored <see cref="VehicleProfile"/>.
/// The single most valuable thing this service persists is the PROTOCOL DIGIT that the handshake
/// discovered. With it the next session forces ATSPn and skips the multi-second "SEARCHING..."
/// auto-detection; without it every connection pays that cost again. The bench Renault Grand Espace
/// IV is protocol 8 (CAN 11 bit, 250 kbps) - a digit no app can guess, only measure.
/// Nothing here is allowed to be fatal except having no connection at all. Cars that refuse mode 09
/// exist and are perfectly diagnosable, a VIN service outage is not our problem, and a storage
/// failure must not hide the car that is sitting right there on the bus.
/// </remarks>
public sealed class VehicleIdentityService : IVehicleIdentityService
{
	readonly IObdConnection connection;
	readonly IVinDecoder vinDecoder;
	readonly IVehicleInfoProvider infoProvider;
	readonly IVehicleProfileStore profileStore;
	readonly TimeProvider timeProvider;

	/// <param name="connection">The live session; its <see cref="IObdConnection.Protocol"/> is what gets persisted.</param>
	/// <param name="vinDecoder">Offline VIN parsing.</param>
	/// <param name="infoProvider">Normally the composite (cache + online + offline) provider.</param>
	/// <param name="profileStore">Where the protocol digit and the known make survive between sessions.</param>
	/// <param name="timeProvider">Injectable clock so the first/last-seen stamps are testable.</param>
	public VehicleIdentityService(
		IObdConnection connection,
		IVinDecoder vinDecoder,
		IVehicleInfoProvider infoProvider,
		IVehicleProfileStore profileStore,
		TimeProvider? timeProvider = null)
	{
		ArgumentNullException.ThrowIfNull(connection);
		ArgumentNullException.ThrowIfNull(vinDecoder);
		ArgumentNullException.ThrowIfNull(infoProvider);
		ArgumentNullException.ThrowIfNull(profileStore);

		this.connection = connection;
		this.vinDecoder = vinDecoder;
		this.infoProvider = infoProvider;
		this.profileStore = profileStore;
		this.timeProvider = timeProvider ?? TimeProvider.System;
	}

	/// <inheritdoc />
	public async Task<Vehicle?> IdentifyAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();

		if (!connection.IsConnected)
		{
			// The ONLY null this method ever returns: there is nothing to identify without a pipe.
			return null;
		}

		var vin = await TryReadVinAsync(cancellationToken).ConfigureAwait(false);
		if (vin is null)
		{
			// Plenty of cars simply do not answer 0902, and some answer it only with the engine
			// running. That is not a failed identification, it is a car without a VIN: the dashboard,
			// the trouble codes and the live data all work exactly the same afterwards.
			// No profile is invented here on purpose - a profile is keyed by VIN, and attaching the
			// last used one would cheerfully label this car with the previous car's make.
			return new Vehicle();
		}

		var vinInfo = TryDecode(vin);
		var details = await TryGetDetailsAsync(vin, cancellationToken).ConfigureAwait(false);
		var profile = await ResolveProfileAsync(vin, vinInfo, details, cancellationToken).ConfigureAwait(false);

		return new Vehicle
		{
			Vin = vin,
			VinInfo = vinInfo,
			Details = details,
			Profile = profile,
		};
	}

	/// <summary>
	/// Loads the stored profile (or starts one), refreshes it from what we just learned and writes
	/// it back. The protocol digit is the payload that matters.
	/// </summary>
	async Task<VehicleProfile> ResolveProfileAsync(
		string vin,
		VinInfo? vinInfo,
		VehicleDetails? details,
		CancellationToken cancellationToken)
	{
		var now = timeProvider.GetUtcNow();
		var profile = await TryLoadProfileAsync(vin, cancellationToken).ConfigureAwait(false)
			?? new VehicleProfile { Vin = vin, FirstSeen = now };

		// Auto means "the handshake determined nothing", e.g. because it was forced from this very
		// profile. Writing it back would throw away a digit that cost a real auto-detection.
		if (connection.Protocol != ObdProtocol.Auto)
		{
			profile.Protocol = connection.Protocol;
		}

		// Freshest source first, and never downgrade a stored value to null.
		profile.Make = details?.Make ?? vinInfo?.Manufacturer ?? profile.Make;
		profile.Model = details?.Model ?? profile.Model;
		profile.ModelYear = details?.ModelYear ?? vinInfo?.ModelYear ?? profile.ModelYear;

		if (profile.FirstSeen == default)
		{
			profile.FirstSeen = now;
		}

		profile.LastSeen = now;

		await TrySaveProfileAsync(profile, cancellationToken).ConfigureAwait(false);
		return profile;
	}

	async Task<string?> TryReadVinAsync(CancellationToken cancellationToken)
	{
		try
		{
			var vin = await connection.ReadVinAsync(cancellationToken).ConfigureAwait(false);

			// Mode 09 answers in ASCII and some ECUs pad it; a VIN is uppercase by definition.
			return string.IsNullOrWhiteSpace(vin) ? null : vin.Trim().ToUpperInvariant();
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// A refused, garbled or timed out 0902 is indistinguishable from a car that has no VIN
			// to give, and both lead to the same, still useful, half-identified vehicle.
			return null;
		}
	}

	VinInfo? TryDecode(string vin)
	{
		try
		{
			return vinDecoder.Decode(vin);
		}
		catch (Exception)
		{
			// IVinDecoder promises never to throw. Trust, but do not let a broken promise cost the
			// user their diagnostic session.
			return null;
		}
	}

	async Task<VehicleDetails?> TryGetDetailsAsync(string vin, CancellationToken cancellationToken)
	{
		try
		{
			return await infoProvider.GetDetailsAsync(vin, cancellationToken).ConfigureAwait(false);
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

	async Task<VehicleProfile?> TryLoadProfileAsync(string vin, CancellationToken cancellationToken)
	{
		try
		{
			return await profileStore.GetAsync(vin, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// An unreadable store means we start a fresh profile, not that we stop identifying.
			return null;
		}
	}

	async Task TrySaveProfileAsync(VehicleProfile profile, CancellationToken cancellationToken)
	{
		try
		{
			await profileStore.SaveAsync(profile, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// Best effort: the in-memory profile is still returned and the session carries on. The
			// only thing lost is the shortcut on the NEXT connection.
		}
	}
}
