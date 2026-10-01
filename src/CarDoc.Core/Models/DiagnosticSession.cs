using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Models;

/// <summary>
/// One connection to one car, from handshake to disconnect. The history screen lists these.
/// </summary>
/// <param name="Id">Stable identifier, also the foreign key of the stored samples.</param>
/// <param name="Vin">VIN when the car reported one; null otherwise.</param>
/// <param name="EndedAt">Null while the session is still open.</param>
/// <param name="Protocol">The protocol that was actually used, for the session report.</param>
/// <param name="AdapterIdentifier">The ATZ banner of the adapter that was used.</param>
/// <param name="SampleCount">How many readings were stored; kept denormalised so the list is cheap.</param>
public sealed record DiagnosticSession(
	Guid Id,
	string? Vin,
	DateTimeOffset StartedAt,
	DateTimeOffset? EndedAt,
	ObdProtocol Protocol,
	string? AdapterIdentifier,
	int SampleCount)
{
	public bool IsOpen => EndedAt is null;

	public TimeSpan? Duration => EndedAt is { } ended ? ended - StartedAt : null;
}
