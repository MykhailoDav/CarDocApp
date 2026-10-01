namespace CarDoc.Core.Oem;

/// <summary>
/// Supplies the OEM parameter definitions that apply to a given car.
/// </summary>
/// <remarks>
/// Matching is by VIN prefix first and manufacturer second, so a definition captured on one Renault
/// is never silently offered on a different make. Both arguments are nullable because the OEM screen
/// has to work on a car that refuses to report its VIN.
/// </remarks>
public interface IOemParameterProvider
{
	Task<IReadOnlyList<OemPidDefinition>> GetForVehicleAsync(string? vin, string? manufacturer, CancellationToken cancellationToken);

	/// <summary>Cheap check used to hide the OEM tab entirely when there is nothing to show.</summary>
	Task<bool> HasParametersForAsync(string? vin, string? manufacturer, CancellationToken cancellationToken);
}
