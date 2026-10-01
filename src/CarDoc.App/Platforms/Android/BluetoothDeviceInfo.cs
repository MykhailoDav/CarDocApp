namespace CarDoc.Services;

/// <summary>
/// One paired Bluetooth Classic device, as the adapter picker shows it.
/// </summary>
/// <remarks>
/// The ADDRESS and not the name is the identity of an adapter: the MAC is burned into the adapter
/// and never changes, while the friendly name is whatever the clone firmware advertises - it is
/// renameable, localisable and null on a device the phone has not resolved yet. Anything persisted
/// as "the user's adapter" must therefore be the address.
/// This type lives under Platforms/Android because it is produced from Android bond-list data, but
/// it carries no Android types at all, so a view model can bind to it without a platform reference.
/// </remarks>
/// <param name="Name">Friendly name as Android reports it, e.g. "OBDII". Falls back to the address.</param>
/// <param name="Address">MAC address, e.g. "00:1D:A5:68:98:8B". The stable key for reconnecting.</param>
/// <param name="IsObdCandidate">True when the name looks like an OBD adapter rather than a headset.</param>
public sealed record BluetoothDeviceInfo(string Name, string Address, bool IsObdCandidate)
{
	/// <summary>
	/// Name fragments that mark a paired device as an OBD adapter.
	/// </summary>
	/// <remarks>
	/// A phone is normally paired with headphones, a car kit and a watch as well, and offering those
	/// as diagnostics targets is how a user ends up waiting twelve seconds for an RFCOMM connect to
	/// a speaker. The bench FNIRSI advertises as exactly "OBDII"; the other fragments cover the
	/// common clone families (ELM327 boards, vLinker, Vgate iCar, Konnwei).
	/// This is a HINT used for sorting and highlighting, never a filter: an adapter whose SPP name
	/// was changed must still be selectable by hand.
	/// </remarks>
	static readonly string[] obdNameMarkers = ["OBD", "ELM", "VLINK", "VGATE", "KONNWEI"];

	/// <summary>
	/// Builds an entry from the raw Android values and classifies the name.
	/// </summary>
	/// <param name="name">
	/// <c>BluetoothDevice.Name</c>, which really can be null: the name is resolved lazily by the
	/// stack and is simply missing until a first connection. The address is shown instead.
	/// </param>
	/// <param name="address">
	/// <c>BluetoothDevice.Address</c>. Required - a bonded device without an address is unusable.
	/// </param>
	public static BluetoothDeviceInfo Create(string? name, string address)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(address);

		// Classify the REAL name only. Falling back to the address first and then matching would be
		// harmless today (a MAC contains no 'O', 'L' or 'M') but is an accident waiting to happen.
		var isCandidate = LooksLikeObdAdapter(name);
		var label = string.IsNullOrWhiteSpace(name) ? address : name.Trim();
		return new BluetoothDeviceInfo(label, address, isCandidate);
	}

	/// <summary>Case-insensitive match of a device name against the known adapter families.</summary>
	public static bool LooksLikeObdAdapter(string? name)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			return false;
		}

		foreach (var marker in obdNameMarkers)
		{
			if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	public override string ToString() => $"{Name} ({Address})";
}