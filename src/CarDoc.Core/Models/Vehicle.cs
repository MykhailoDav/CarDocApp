using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;

namespace CarDoc.Core.Models;

/// <summary>
/// Everything known about the connected car, from all three sources at once: the decoded VIN, an
/// external lookup and what we remembered from previous sessions.
/// </summary>
/// <remarks>
/// Every part is optional on purpose. A car that refuses mode 09 still has a profile and can still
/// be diagnosed, so the vehicle screen must render with nothing but a protocol digit if need be.
/// </remarks>
public sealed record Vehicle
{
	/// <summary>The VIN as read from the car, or null when it does not report one.</summary>
	public string? Vin { get; init; }

	/// <summary>Offline decoding of <see cref="Vin"/>.</summary>
	public VinInfo? VinInfo { get; init; }

	/// <summary>Details from an external decoder (or its cache). Null when no lookup succeeded.</summary>
	public VehicleDetails? Details { get; init; }

	/// <summary>What we persisted about this car, including its protocol digit.</summary>
	public VehicleProfile? Profile { get; init; }

	/// <summary>External lookup first, then the stored profile, then the WMI table.</summary>
	public string? Make => Details?.Make ?? Profile?.Make ?? VinInfo?.Manufacturer;

	public string? Model => Details?.Model ?? Profile?.Model;

	public int? ModelYear => Details?.ModelYear ?? Profile?.ModelYear ?? VinInfo?.ModelYear;

	/// <summary>Falls back to the VIN, then to a neutral placeholder the UI may localise.</summary>
	public string DisplayName
	{
		get
		{
			var name = $"{Make} {Model}".Trim();
			return name.Length > 0 ? name : Vin ?? "—";
		}
	}
}
