namespace CarDoc.Core.Vin;

/// <summary>
/// What can be read out of a VIN offline, with no network call.
/// </summary>
/// <param name="Vin">The VIN as given, uppercased and trimmed.</param>
/// <param name="IsValid">True when the VIN is structurally usable (17 characters, no I, O or Q).</param>
/// <param name="ValidationError">Why it was rejected; null when <paramref name="IsValid"/> is true.</param>
/// <param name="Wmi">World manufacturer identifier, the first three characters, e.g. "VF1" for Renault.</param>
/// <param name="Manufacturer">Manufacturer resolved from the WMI, when we know it.</param>
/// <param name="Country">Country of the plant, resolved from the first one or two characters.</param>
/// <param name="ModelYear">Year decoded from position 10, when the code is unambiguous.</param>
/// <param name="PlantCode">Position 11, the assembly plant.</param>
/// <param name="SerialNumber">The last six characters.</param>
/// <param name="CheckDigitValid">
/// Result of the ISO 3779 check digit test on position 9. Important: European manufacturers,
/// Renault included, do not use that check digit, so a perfectly genuine VF1 VIN routinely fails it.
/// Never gate anything on this flag alone.
/// </param>
public sealed record VinInfo(
	string Vin,
	bool IsValid,
	string? ValidationError,
	string? Wmi,
	string? Manufacturer,
	string? Country,
	int? ModelYear,
	char? PlantCode,
	string? SerialNumber,
	bool CheckDigitValid,
	bool ModelYearIsInferred = false)
{
	public static VinInfo Invalid(string vin, string validationError) =>
		new(vin, false, validationError, null, null, null, null, null, null, false);
}
