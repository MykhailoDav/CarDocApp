using CarDoc.Core.Models;

namespace CarDoc.Core.Services;

/// <summary>
/// Works out which car we are connected to: reads the VIN, decodes it, looks up details and merges
/// the stored profile.
/// </summary>
/// <remarks>
/// Returns null only when there is no connection at all. A car that will not report a VIN still
/// yields a <see cref="Vehicle"/>, because the protocol digit and the responding ECUs are already
/// worth remembering.
/// </remarks>
public interface IVehicleIdentityService
{
	Task<Vehicle?> IdentifyAsync(CancellationToken cancellationToken);
}
