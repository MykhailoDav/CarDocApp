namespace CarDoc.Core.Vin;

/// <summary>
/// Everything an external decoder can add on top of the VIN itself.
/// </summary>
/// <param name="Source">
/// Where the answer came from: <see cref="VehicleDetailsSources"/>. The UI shows this, because a
/// cached or offline answer deserves less trust than a fresh lookup.
/// </param>
public sealed record VehicleDetails(
	string Vin,
	string? Make,
	string? Model,
	int? ModelYear,
	string? EngineCylinders,
	string? DisplacementL,
	string? FuelTypePrimary,
	string? BodyClass,
	string? TransmissionStyle,
	string? DriveType,
	string Source);

/// <summary>The accepted values of <see cref="VehicleDetails.Source"/>.</summary>
public static class VehicleDetailsSources
{
	/// <summary>Resolved from the built-in WMI table, no network involved.</summary>
	public const string Offline = "offline";

	/// <summary>Fresh answer from the NHTSA vPIC web service.</summary>
	public const string Nhtsa = "nhtsa";

	/// <summary>A previous answer replayed from local storage.</summary>
	public const string Cache = "cache";
}

/// <summary>
/// Looks up vehicle details for a VIN. Implementations must degrade gracefully: no network, a
/// timeout or a VIN the service does not know all mean "return null", never an exception.
/// </summary>
public interface IVehicleInfoProvider
{
	Task<VehicleDetails?> GetDetailsAsync(string vin, CancellationToken cancellationToken);
}
