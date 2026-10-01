namespace CarDoc.Core.Vin;

/// <summary>
/// Offline VIN decoding: structure, ISO 3779 check digit, model year, plant, serial number and the
/// WMI lookup. Pure, synchronous and network free, exactly as <see cref="IVinDecoder"/> promises.
/// </summary>
/// <remarks>
/// The one design decision worth spelling out: a VIN whose CHECK DIGIT does not match is still a
/// perfectly usable VIN here. The check digit at position 9 is a North American (FMVSS 115)
/// requirement; European manufacturers, Renault among them, routinely leave a character there that
/// was never computed, so the bench VF1 VIN fails the test while being entirely genuine.
/// <see cref="VinInfo.IsValid"/> is therefore driven by length and alphabet only, and the check
/// digit is reported separately through <see cref="VinInfo.CheckDigitValid"/>. Nothing in the app
/// may refuse to work on a car because of that flag alone.
/// </remarks>
public sealed class VinDecoder : IVinDecoder
{
	/// <summary>A VIN is exactly 17 characters. Anything else is not a VIN.</summary>
	public const int VinLength = 17;

	/// <summary>Position 9 in human numbering: the ISO 3779 check digit.</summary>
	public const int CheckDigitIndex = 8;

	/// <summary>Position 10: the model year code.</summary>
	public const int ModelYearIndex = 9;

	/// <summary>Position 11: the assembly plant.</summary>
	public const int PlantCodeIndex = 10;

	/// <summary>Positions 12-17: the serial number.</summary>
	public const int SerialNumberIndex = 11;

	/// <summary>The letters that are excluded from the VIN alphabet.</summary>
	/// <remarks>I, O and Q are too easy to read as 1, 0 and 0, so ISO 3779 simply does not use them.</remarks>
	public const string ForbiddenLetters = "IOQ";

	// ISO 3779 positional weights; index 0 is VIN position 1. The check digit's own position carries
	// weight 0, which is exactly why it can never influence the value it is supposed to verify.
	static readonly int[] checkDigitWeights = [8, 7, 6, 5, 4, 3, 2, 10, 0, 9, 8, 7, 6, 5, 4, 3, 2];

	readonly WmiCatalog catalog;

	/// <summary>Uses the catalog embedded in the assembly.</summary>
	public VinDecoder()
		: this(WmiCatalog.Default)
	{
	}

	/// <summary>Uses an explicit catalog, which is how tests pin the WMI table down.</summary>
	public VinDecoder(WmiCatalog catalog)
	{
		if (catalog is null)
		{
			throw new ArgumentNullException(nameof(catalog));
		}

		this.catalog = catalog;
	}

	/// <summary>The WMI table this decoder resolves manufacturers and countries through.</summary>
	public WmiCatalog Catalog => catalog;

	/// <summary>Upper-cases and trims, which is all the normalisation a VIN is allowed to get.</summary>
	/// <remarks>
	/// Internal spaces are deliberately NOT removed: "VF1 JZ890..." is a malformed VIN, not a
	/// prettily formatted one, and silently repairing it would hide a broken mode 09 read.
	/// </remarks>
	public static string Normalize(string? vin) => vin is null ? string.Empty : vin.Trim().ToUpperInvariant();

	/// <summary>
	/// Computes the ISO 3779 / FMVSS 115 check digit for an already normalised 17 character VIN.
	/// </summary>
	/// <remarks>
	/// Each character is transliterated to a number (A=1 ... Z=9, digits are themselves), multiplied
	/// by its positional weight, and the sum is taken modulo 11. A remainder of 10 does not fit in a
	/// single digit and is written as the letter 'X' - which is why 'X' is a legal check digit but
	/// never a legal year code.
	/// </remarks>
	/// <returns>False when the input is not 17 characters or contains a character outside the alphabet.</returns>
	public static bool TryComputeCheckDigit(string? vin, out char checkDigit)
	{
		checkDigit = '\0';
		if (vin is not { Length: VinLength })
		{
			return false;
		}

		var sum = 0;
		for (var position = 0; position < VinLength; position++)
		{
			var value = Transliterate(vin[position]);
			if (value < 0)
			{
				return false;
			}

			sum += value * checkDigitWeights[position];
		}

		var remainder = sum % 11;
		checkDigit = remainder == 10 ? 'X' : (char)('0' + remainder);
		return true;
	}

	/// <summary>True when position 9 carries the check digit the rest of the VIN implies.</summary>
	public static bool IsCheckDigitValid(string? vin) =>
		TryComputeCheckDigit(vin, out var expected) && vin![CheckDigitIndex] == expected;

	/// <summary>
	/// Decodes the model year code at position 10.
	/// </summary>
	/// <remarks>
	/// The code cycles every 30 years: 'A' meant 1980 as well as 2010, and will mean 2040. This
	/// decoder deliberately targets the CURRENT cycle (2010-2039), which is the right call for a
	/// tool pointed at cars that are on the road today; a 1998 car will simply be reported as 2028.
	/// The letters I, O, Q, U and Z and the digit 0 are never issued, so they come back as null
	/// rather than as a guess.
	/// </remarks>
	public static int? DecodeModelYear(char code) => char.ToUpperInvariant(code) switch
	{
		'A' => 2010,
		'B' => 2011,
		'C' => 2012,
		'D' => 2013,
		'E' => 2014,
		'F' => 2015,
		'G' => 2016,
		'H' => 2017,
		'J' => 2018,
		'K' => 2019,
		'L' => 2020,
		'M' => 2021,
		'N' => 2022,
		'P' => 2023,
		'R' => 2024,
		'S' => 2025,
		'T' => 2026,
		'V' => 2027,
		'W' => 2028,
		'X' => 2029,
		'Y' => 2030,
		'1' => 2031,
		'2' => 2032,
		'3' => 2033,
		'4' => 2034,
		'5' => 2035,
		'6' => 2036,
		'7' => 2037,
		'8' => 2038,
		'9' => 2039,
		_ => null,
	};

	/// <inheritdoc />
	public VinInfo Decode(string vin)
	{
		var normalized = Normalize(vin);
		var error = Validate(normalized);
		if (error is not null)
		{
			return VinInfo.Invalid(normalized, error);
		}

		var wmi = normalized[..3];

		return new VinInfo(
			normalized,
			true,
			null,
			wmi,
			catalog.ResolveManufacturer(wmi),
			catalog.ResolveCountry(wmi),
			DecodeModelYear(normalized[ModelYearIndex]),
			normalized[PlantCodeIndex],
			normalized[SerialNumberIndex..],
			IsCheckDigitValid(normalized));
	}

	/// <inheritdoc />
	public bool IsValid(string vin) => Validate(Normalize(vin)) is null;

	/// <summary>
	/// Structural validation only: length and alphabet. Returns null when the VIN is usable, or the
	/// reason it is not, phrased for the user.
	/// </summary>
	/// <remarks>
	/// The check digit is intentionally absent from this test - see the remarks on the class.
	/// </remarks>
	static string? Validate(string vin)
	{
		if (vin.Length != VinLength)
		{
			return $"VIN має містити рівно {VinLength} символів, отримано {vin.Length}.";
		}

		for (var position = 0; position < vin.Length; position++)
		{
			var character = vin[position];
			if (ForbiddenLetters.Contains(character, StringComparison.Ordinal))
			{
				return $"VIN не може містити літери I, O та Q; знайдено '{character}' на позиції {position + 1}.";
			}

			if (!char.IsAsciiLetterUpper(character) && !char.IsAsciiDigit(character))
			{
				return $"VIN містить недопустимий символ '{character}' на позиції {position + 1}.";
			}
		}

		return null;
	}

	// ISO 3779 transliteration: A=1 B=2 ... with I, O and Q missing and the alphabet restarting at
	// J. Returns -1 for anything that is not a VIN character, which is how the check digit routine
	// refuses to score a malformed VIN instead of scoring it wrongly.
	static int Transliterate(char character) => character switch
	{
		>= '0' and <= '9' => character - '0',
		'A' or 'J' => 1,
		'B' or 'K' or 'S' => 2,
		'C' or 'L' or 'T' => 3,
		'D' or 'M' or 'U' => 4,
		'E' or 'N' or 'V' => 5,
		'F' or 'W' => 6,
		'G' or 'P' or 'X' => 7,
		'H' or 'Y' => 8,
		'R' or 'Z' => 9,
		_ => -1,
	};
}
