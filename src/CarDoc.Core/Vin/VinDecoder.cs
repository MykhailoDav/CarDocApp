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
	/// <summary>
	/// Position 10 of the issuing cycle, i.e. how many years after 2010 this code stands for.
	/// </summary>
	/// <remarks>
	/// The alphabet skips I, O, Q, U and Z (too easily misread) and the digit 0, so this is a
	/// lookup rather than arithmetic. Anything not on the list was never issued.
	/// </remarks>
	static int? CycleOffset(char code) => char.ToUpperInvariant(code) switch
	{
		'A' => 0, 'B' => 1, 'C' => 2, 'D' => 3, 'E' => 4, 'F' => 5, 'G' => 6, 'H' => 7,
		'J' => 8, 'K' => 9, 'L' => 10, 'M' => 11, 'N' => 12, 'P' => 13, 'R' => 14, 'S' => 15,
		'T' => 16, 'V' => 17, 'W' => 18, 'X' => 19, 'Y' => 20,
		'1' => 21, '2' => 22, '3' => 23, '4' => 24, '5' => 25, '6' => 26, '7' => 27,
		'8' => 28, '9' => 29,
		_ => null,
	};

	/// <summary>
	/// Decodes the model-year code against the calendar, resolving its 30 year ambiguity.
	/// </summary>
	/// <remarks>
	/// The code repeats every 30 years: 'A' meant 1980 and again 2010, and the digits 1-9 meant
	/// 2001-2009 before they will mean 2031-2039. Choosing the newer cycle unconditionally - which
	/// this decoder used to do - puts cars in the FUTURE, and that is never the right answer about a
	/// vehicle somebody is standing next to. The bench Renault made the bug obvious: its position 10
	/// is '4', which was being reported as 2034.
	/// So the newer cycle is used only when it has actually happened. One model year of headroom is
	/// allowed, because model years run ahead of the calendar - a 2027 car is on sale during 2026.
	/// <para>
	/// This resolves the CODE. Whether the code is a model year at all is a different question:
	/// see <see cref="UsesRegulatedModelYear"/>.
	/// </para>
	/// </remarks>
	/// <param name="code">The character at position 10.</param>
	/// <param name="referenceYear">The current year; injected so the suite does not drift with time.</param>
	public static int? DecodeModelYear(char code, int referenceYear)
	{
		if (CycleOffset(code) is not { } offset)
		{
			return null;
		}

		const int cycleLength = 30;
		const int cycleStart = 2010;

		var candidate = cycleStart + offset;

		// Model years run ahead of the calendar, so allow exactly one year of headroom before
		// deciding a code must belong to the previous cycle.
		return candidate > referenceYear + 1 ? candidate - cycleLength : candidate;
	}

	/// <summary>Decodes against the current calendar year.</summary>
	public static int? DecodeModelYear(char code) => DecodeModelYear(code, DateTime.UtcNow.Year);

	/// <summary>
	/// Whether position 10 of this VIN is a REGULATED model-year field rather than an inference.
	/// </summary>
	/// <remarks>
	/// The model-year-in-position-10 rule comes from the US regulation 49 CFR Part 565, which binds
	/// vehicles built for the North American market. ISO 3779, which governs everywhere else, fixes
	/// only the WMI and the descriptor section and leaves positions 10-17 to the manufacturer.
	/// A European VIN may therefore follow the convention, or may use that character for an internal
	/// series code - and nothing in the VIN says which. The first character encodes the region, and
	/// 1 to 5 are North America, so that is the one case where the reading is guaranteed.
	/// Everywhere else the year is reported as an INFERENCE, so the screen can say so instead of
	/// presenting a guess as a fact read from the car.
	/// </remarks>
	public static bool UsesRegulatedModelYear(string vin) =>
		!string.IsNullOrEmpty(vin) && vin[0] is >= '1' and <= '5';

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
			IsCheckDigitValid(normalized),
			!UsesRegulatedModelYear(normalized));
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
