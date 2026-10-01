namespace CarDoc.Services;

/// <summary>
/// Why a read of the paired device list returned what it returned.
/// </summary>
/// <remarks>
/// An empty list has four completely different meanings to a user - "this phone has no Bluetooth",
/// "Bluetooth is off", "nothing is paired" and "you did not let us look" - and only one of them is
/// fixed by pairing the adapter. The picker used to be handed the same empty list for all four, so
/// this enum travels alongside it and lets the UI say the right sentence.
/// It exists because <see cref="ClassicBluetoothTransport.GetPairedDevicesAsync"/> now CATCHES the
/// SecurityException that BondedDevices throws without BLUETOOTH_CONNECT instead of letting it
/// escape from a pool thread into whatever happened to be awaiting it.
/// </remarks>
public enum BluetoothDeviceListStatus
{
	/// <summary>The list has not been read yet on this instance.</summary>
	NotRead,

	/// <summary>The list was read. It may still be empty - then nothing is paired.</summary>
	Ok,

	/// <summary>This device has no Bluetooth adapter at all. Nothing the user can do.</summary>
	NoAdapter,

	/// <summary>The adapter exists but is switched off.</summary>
	AdapterDisabled,

	/// <summary>BLUETOOTH_CONNECT is not granted, so the OS refused to hand over the bond list.</summary>
	PermissionDenied,
}