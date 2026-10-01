using System.Diagnostics.CodeAnalysis;

namespace CarDoc.Core.Dtc;

/// <summary>
/// Turns a trouble code such as "P0301" into text a driver can read.
/// </summary>
/// <remarks>
/// Only the generic (SAE) codes have a public meaning. A manufacturer-specific code - the second
/// digit is 1 or 2, e.g. "P1234" - means whatever Renault decided it means, so the catalog must not
/// invent a description for it; <see cref="Describe"/> returns an honest fallback instead.
/// </remarks>
public interface IDtcCatalog
{
	bool TryGetDescription(string code, [MaybeNullWhen(false)] out string description);

	/// <summary>
	/// Always returns something printable: the known description, or a fallback that names the
	/// system and says the code is manufacturer specific.
	/// </summary>
	string Describe(string code);
}
