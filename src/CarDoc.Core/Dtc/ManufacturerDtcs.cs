using System.Diagnostics.CodeAnalysis;

namespace CarDoc.Core.Dtc;

/// <summary>
/// Descriptions of manufacturer-specific codes, keyed by make: the same B223D means something
/// else on every brand, so these must never go into the generic table.
/// </summary>
public static class ManufacturerDtcs
{
	static readonly Dictionary<(string Make, string Code), string> descriptions = new()
	{
		// Mitsubishi Lancer service manual (4B11, 2008-2011), B code charts: set by the SRS-ECU.
		[("MITSUBISHI", "B223D")] =
			"Несправність блоку класифікації пасажира (під пасажирським сидінням), про яку повідомляє блок подушок",
	};

	public static bool TryDescribe(string? make, string code, [MaybeNullWhen(false)] out string description) =>
		descriptions.TryGetValue(
			((make ?? string.Empty).Trim().ToUpperInvariant(), (code ?? string.Empty).Trim().ToUpperInvariant()),
			out description);
}
