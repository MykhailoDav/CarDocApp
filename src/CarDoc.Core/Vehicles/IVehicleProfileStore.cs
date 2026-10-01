namespace CarDoc.Core.Vehicles;

/// <summary>
/// Persistence for <see cref="VehicleProfile"/>. The implementation lives in the app, because file
/// paths and preferences are platform concerns.
/// </summary>
public interface IVehicleProfileStore
{
	Task<VehicleProfile?> GetAsync(string vin, CancellationToken cancellationToken);

	/// <summary>Inserts or replaces the profile with this VIN.</summary>
	Task SaveAsync(VehicleProfile profile, CancellationToken cancellationToken);

	/// <summary>
	/// The profile with the most recent <see cref="VehicleProfile.LastSeen"/>, so the app can force
	/// the right ATSPn before the VIN has even been read.
	/// </summary>
	Task<VehicleProfile?> GetLastUsedAsync(CancellationToken cancellationToken);

	Task<IReadOnlyList<VehicleProfile>> GetAllAsync(CancellationToken cancellationToken);
}
