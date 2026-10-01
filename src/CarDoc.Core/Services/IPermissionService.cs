namespace CarDoc.Core.Services;

/// <summary>
/// The one platform capability Core is allowed to ask about: Bluetooth permissions.
/// </summary>
/// <remarks>
/// No CancellationToken here on purpose - these calls end in a system dialog that the app cannot
/// cancel. On Android 12 and newer this means BLUETOOTH_CONNECT and BLUETOOTH_SCAN; on older
/// releases it means the location permission, which is why this has to stay behind an interface.
/// </remarks>
public interface IPermissionService
{
	/// <summary>Asks the user if needed. True when the app may talk to the adapter afterwards.</summary>
	Task<bool> EnsureBluetoothPermissionsAsync();

	/// <summary>Silent check, no dialog.</summary>
	Task<bool> HasBluetoothPermissionsAsync();
}
