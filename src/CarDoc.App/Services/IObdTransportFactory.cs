using CarDoc.Core.Obd;

namespace CarDoc.Services;

/// <summary>Picks the byte pipe the session will talk to the car through.</summary>
/// <remarks>
/// There are exactly two real transports and that is deliberate. The adapter this app was built
/// against is Bluetooth Classic SPP, so there is no BLE and no Wi-Fi implementation: a transport
/// nobody can test on real hardware is dead code that only looks like a feature.
/// </remarks>
public interface IObdTransportFactory
{
	/// <summary>Resolves the transport for <paramref name="kind"/>.</summary>
	/// <param name="deviceAddress">
	/// MAC address of the paired adapter. Required for <see cref="ObdTransportKind.Bluetooth"/>,
	/// ignored for <see cref="ObdTransportKind.Demo"/>.
	/// </param>
	IObdTransport Create(ObdTransportKind kind, string? deviceAddress);
}
