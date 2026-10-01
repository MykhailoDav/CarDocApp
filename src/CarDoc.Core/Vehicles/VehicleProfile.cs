namespace CarDoc.Core.Vehicles;

/// <summary>
/// What we remember about one car between sessions. Keyed by VIN.
/// </summary>
/// <remarks>
/// The whole point of this type is to make the SECOND connection to a car fast and reliable: the
/// stored protocol digit lets the handshake force ATSPn instead of running ATSP0 and waiting out
/// "SEARCHING...", and the stored ECU headers let the OEM screen skip probing addresses that never
/// answered. It is a plain mutable object so any store (JSON file, SQLite, preferences) can fill it.
/// </remarks>
public sealed class VehicleProfile
{
	/// <summary>The 17 character VIN, or a stable placeholder for cars that do not report one.</summary>
	public required string Vin { get; set; }

	/// <summary>The protocol this car actually answered on. <see cref="ObdProtocol.Auto"/> = not known yet.</summary>
	public ObdProtocol Protocol { get; set; } = ObdProtocol.Auto;

	public string? Make { get; set; }

	public string? Model { get; set; }

	public int? ModelYear { get; set; }

	/// <summary>CAN headers that answered a probe, e.g. "7E8" (engine), "7E9" (gearbox).</summary>
	public IList<string> RespondingEcus { get; set; } = [];

	/// <summary>Ids of OEM parameters confirmed to work on this car; see CarDoc.Core.Oem.</summary>
	public IList<string> OemParameterIds { get; set; } = [];

	public DateTimeOffset FirstSeen { get; set; }

	public DateTimeOffset LastSeen { get; set; }
}
