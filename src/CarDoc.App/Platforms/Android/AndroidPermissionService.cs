using CarDoc.Core.Services;

namespace CarDoc.Services;

/// <summary>
/// The Android implementation of <see cref="IPermissionService"/>.
/// </summary>
/// <remarks>
/// The set of permissions a Bluetooth Classic SPP connection needs is NOT constant - it depends on
/// the API level of the phone, and asking for the wrong set is exactly how an OBD app ends up with
/// an empty device list on one phone and an instant denial on another:
/// API 31 (S) and newer - BLUETOOTH_CONNECT and BLUETOOTH_SCAN, both runtime permissions. Location
/// is NOT needed any more and must not be requested: the manifest caps ACCESS_FINE_LOCATION at API
/// 30, so on these phones the permission is not even declared and asking would throw;
/// API 30 and older - BLUETOOTH and BLUETOOTH_ADMIN are install-time permissions, granted by the
/// manifest with nothing to request at runtime, but enumerating paired or nearby devices counts as
/// a location lookup to the OS, so ACCESS_FINE_LOCATION is REQUIRED or the adapter never appears;
/// API 33 and newer - POST_NOTIFICATIONS, because the OBD socket and the polling loop live in a
/// foreground service and a foreground service needs a visible notification.
/// The branches go through OperatingSystem.IsAndroidVersionAtLeast so that the platform
/// compatibility analyzer can see them; a hand-rolled Build.VERSION.SdkInt comparison chain is
/// invisible to it and compiles happily into a call that does not exist on the running device.
/// Nothing here throws: a denial is an answer, not an error. The UI shows an explanation and offers
/// a retry, which is also why a silent check exists next to the requesting one.
/// </remarks>
public sealed class AndroidPermissionService : IPermissionService
{
	/// <inheritdoc />
	public Task<bool> EnsureBluetoothPermissionsAsync() =>
		// MAUI's permission API must be driven from the UI thread: the request ends in a system
		// dialog whose result is delivered to the activity, and calling it from the connection
		// screen's background task throws "Permission request must be invoked on main thread".
		// The type argument is explicit because MainThread also offers Func<Task> and Func<T>
		// overloads, and a method group that returns Task<bool> is a candidate for all three.
		MainThread.InvokeOnMainThreadAsync<bool>(RequestAllAsync);

	/// <inheritdoc />
	public Task<bool> HasBluetoothPermissionsAsync() =>
		MainThread.InvokeOnMainThreadAsync<bool>(CheckAllAsync);

	/// <summary>
	/// Asks for everything the running API level needs and reports whether the adapter may be used.
	/// </summary>
	static async Task<bool> RequestAllAsync()
	{
		bool bluetoothGranted;
		if (OperatingSystem.IsAndroidVersionAtLeast(31))
		{
			bluetoothGranted = await RequestAsync<NearbyBluetoothDevicesPermission>();
		}
		else
		{
			// The legacy pair (BLUETOOTH, BLUETOOTH_ADMIN) is install-time, so the only thing left
			// to ask for is the location permission that a pre-S device demands before it will list
			// any Bluetooth device at all.
			bluetoothGranted = await RequestAsync<Permissions.LocationWhenInUse>();
		}

		if (OperatingSystem.IsAndroidVersionAtLeast(33))
		{
			// Deliberately NOT part of the verdict. A user who refuses notifications can still talk
			// to the car; they just will not see the foreground service notification. Failing the
			// connection over a hidden notification would be the worse bug of the two.
			_ = await RequestAsync<Permissions.PostNotifications>();
		}

		return bluetoothGranted;
	}

	/// <summary>The same decision as <see cref="RequestAllAsync"/>, but without ever showing a dialog.</summary>
	static async Task<bool> CheckAllAsync()
	{
		if (OperatingSystem.IsAndroidVersionAtLeast(31))
		{
			return await CheckAsync<NearbyBluetoothDevicesPermission>();
		}

		// POST_NOTIFICATIONS is left out here as well: it is not what decides whether we may open
		// the RFCOMM socket, and a silent check that answers false because of it would send the UI
		// down the "explain and retry" path for no reason.
		return await CheckAsync<Permissions.LocationWhenInUse>();
	}

	/// <summary>
	/// Checks first, requests only if needed, and turns every failure into a plain false.
	/// </summary>
	/// <remarks>
	/// No ConfigureAwait(false) anywhere in this file, which is the opposite of the rest of the
	/// codebase and is on purpose: these continuations must stay on the UI thread, because the next
	/// call is another permission API call.
	/// </remarks>
	static async Task<bool> RequestAsync<TPermission>()
		where TPermission : Permissions.BasePermission, new()
	{
		try
		{
			var status = await Permissions.CheckStatusAsync<TPermission>();
			if (status == PermissionStatus.Granted)
			{
				return true;
			}

			status = await Permissions.RequestAsync<TPermission>();
			return status == PermissionStatus.Granted;
		}
		catch (Exception)
		{
			// A refusal, a "don't ask again", a request while another one is still open, or a
			// permission the manifest forgot all end up here and all mean the same thing to the
			// caller: not allowed. Throwing instead would take down the connection screen.
			return false;
		}
	}

	static async Task<bool> CheckAsync<TPermission>()
		where TPermission : Permissions.BasePermission, new()
	{
		try
		{
			return await Permissions.CheckStatusAsync<TPermission>() == PermissionStatus.Granted;
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// <summary>
	/// BLUETOOTH_CONNECT and BLUETOOTH_SCAN, the API 31+ runtime pair, requested together.
	/// </summary>
	/// <remarks>
	/// MAUI has no permission type for these two, so this is the documented escape hatch: a
	/// BasePlatformPermission that declares exactly which Android permissions it covers. Both belong
	/// to the NEARBY_DEVICES group, so the user sees ONE dialog and one decision, not two.
	/// The names are spelled out instead of using Android.Manifest.Permission.BluetoothConnect
	/// because those constants are annotated as API 31+ while this app supports API 26 upwards; the
	/// platform compatibility analyzer cannot see that this class is only ever instantiated behind
	/// an IsAndroidVersionAtLeast(31) check, and the string values are what the constants inline to
	/// anyway.
	/// Both are marked as runtime permissions (the true), which is what makes MAUI check them
	/// against the OS instead of treating them as granted by the manifest.
	/// </remarks>
	sealed class NearbyBluetoothDevicesPermission : Permissions.BasePlatformPermission
	{
		public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
		[
			// CONNECT ONLY, and the omission of BLUETOOTH_SCAN is the whole point.
			// Android auto-denies a runtime request for a permission the manifest does not declare,
			// without ever showing a dialog. This class used to ask for SCAN as well while the
			// manifest declared only CONNECT, so every request came back denied instantly and the
			// user was left to grant it by hand in system settings - which is exactly the bug this
			// comment exists to stop someone reintroducing.
			// SCAN is not merely undeclared, it is unnecessary: CarDoc reads the BONDED device list
			// and opens an RFCOMM socket. It never calls startDiscovery and never scans for BLE.
			("android.permission.BLUETOOTH_CONNECT", true),
		];
	}
}