using CarDoc.Core.Obd;
using CarDoc.Transports;

namespace CarDoc.Services;

/// <inheritdoc />
/// <remarks>
/// Both transports are container singletons rather than being built per call, because each one owns
/// a half-duplex link: a second instance would mean two objects believing they own the same socket,
/// and on an ELM327 that shows up as answers arriving for the PREVIOUS request rather than as a
/// clean failure. Selecting a transport therefore hands back the one instance, it does not make one.
/// </remarks>
public sealed class ObdTransportFactory : IObdTransportFactory
{
	readonly ClassicBluetoothTransport bluetooth;
	readonly DemoTransport demo;

	public ObdTransportFactory(ClassicBluetoothTransport bluetooth, DemoTransport demo)
	{
		ArgumentNullException.ThrowIfNull(bluetooth);
		ArgumentNullException.ThrowIfNull(demo);

		this.bluetooth = bluetooth;
		this.demo = demo;
	}

	/// <inheritdoc />
	public IObdTransport Create(ObdTransportKind kind, string? deviceAddress)
	{
		switch (kind)
		{
			case ObdTransportKind.Demo:
				return demo;

			case ObdTransportKind.Bluetooth:
				SelectBluetoothTarget(deviceAddress);
				return bluetooth;

			default:
				throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown transport kind.");
		}
	}

	/// <summary>
	/// Points the Bluetooth transport at the chosen adapter, if the caller named one.
	/// </summary>
	/// <remarks>
	/// The session hands us an ADDRESS, not the full device record, while the transport selects by
	/// record. Rebuilding the record from the address is safe because the MAC is what actually opens
	/// the RFCOMM socket; only the human-readable description is poorer, and the connection screen
	/// shows its own name anyway.
	/// A null address is not an error: the transport treats "no selection" as "auto-pick the paired
	/// adapter", which is the right behaviour when exactly one OBD dongle is bonded.
	/// </remarks>
	void SelectBluetoothTarget(string? deviceAddress)
	{
		if (string.IsNullOrWhiteSpace(deviceAddress))
		{
			return;
		}

		if (string.Equals(bluetooth.SelectedDevice?.Address, deviceAddress, StringComparison.OrdinalIgnoreCase))
		{
			// Already pointed there; re-selecting would throw while a socket is live.
			return;
		}

		bluetooth.SelectDevice(BluetoothDeviceInfo.Create(null, deviceAddress));
	}
}
