namespace CarDoc.Core.Oem;

/// <summary>
/// What a diagnostic module is called, by the header it is addressed on, so a list can say
/// "Подушки (SRS)" where the bus only says 6E0.
/// </summary>
/// <remarks>
/// 7E0 and 7E1 follow the ISO 15765-4 convention and mean the same on every make. Everything else
/// is a manufacturer's own address plan, so those names apply only to the make they were found on;
/// the Mitsubishi ones are the Lancer X modules behind <see cref="UdsClient.KnownResponseHeaders"/>.
/// </remarks>
public static class EcuNames
{
	static readonly Dictionary<string, string> obd = new(StringComparer.OrdinalIgnoreCase)
	{
		["7E0"] = "Двигун",
		["7E1"] = "Коробка передач",
	};

	static readonly Dictionary<string, Dictionary<string, string>> byMake = new(StringComparer.OrdinalIgnoreCase)
	{
		["MITSUBISHI"] = new(StringComparer.OrdinalIgnoreCase)
		{
			["610"] = "Стоянкове гальмо",
			["620"] = "ETACS (кузов)",
			["622"] = "Кут керма",
			["688"] = "Клімат",
			["6A0"] = "Панель приладів",
			["6E0"] = "Подушки (SRS)",
			["790"] = "Мультимедіа",
			["7A8"] = "Аудіо",
		},
	};

	/// <summary>The module's Ukrainian name, or null when nothing is known about this address.</summary>
	public static string? Describe(string? make, string? header)
	{
		var key = (header ?? string.Empty).Trim();
		if (obd.TryGetValue(key, out var name))
		{
			return name;
		}

		return byMake.TryGetValue((make ?? string.Empty).Trim(), out var plan) && plan.TryGetValue(key, out name)
			? name
			: null;
	}
}
