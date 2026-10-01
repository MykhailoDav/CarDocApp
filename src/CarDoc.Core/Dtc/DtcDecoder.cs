using CarDoc.Core.Models;

namespace CarDoc.Core.Dtc;

/// <summary>
/// Turns the two raw bytes of a diagnostic trouble code into its printable form ("P0133") and back
/// into the little that the code itself can tell us.
/// </summary>
/// <remarks>
/// The encoding is counter-intuitive in three ways, and every one of them has produced wrong
/// readings in real scanners:
/// the two most significant bits of the FIRST byte select the letter (00 = P, 01 = C, 10 = B,
/// 11 = U) and the next two bits are the first digit, so only the remaining twelve bits are printed
/// as hexadecimal nibbles;
/// those twelve bits are printed AS IS, which is why "P242F" is a perfectly normal code;
/// a pair of zero bytes is an EMPTY SLOT, not the code "P0000" - a mode 03 answer is padded to whole
/// frames and a scanner that renders the padding invents faults the car never reported.
/// </remarks>
public static class DtcDecoder
{
	/// <summary>
	/// Decodes one two-byte code, e.g. 0x01 0x33 into "P0133".
	/// </summary>
	/// <remarks>
	/// Deliberately faithful: 0x00 0x00 decodes to "P0000" here, because this method's job is the
	/// bit layout and nothing else. Skipping empty slots is <see cref="DecodeMany"/>'s job, since
	/// only a list of codes can tell padding from a real answer.
	/// </remarks>
	public static string Decode(byte high, byte low)
	{
		ReadOnlySpan<char> characters =
		[
			LetterOf(high),
			(char)('0' + ((high >> 4) & 0x03)),
			HexDigit(high & 0x0F),
			HexDigit(low >> 4),
			HexDigit(low & 0x0F),
		];

		return new string(characters);
	}

	/// <summary>
	/// Decodes the code list of a mode 03 / 07 / 0A answer, i.e. the payload with the service echo
	/// (and, on CAN, the code count byte) already stripped.
	/// </summary>
	/// <remarks>
	/// Two robustness rules the bus forces on us: "00 00" pairs are padding and are skipped, and a
	/// trailing odd byte cannot form a code, so it is ignored instead of read past the end of the
	/// array - a truncated frame must never throw in the middle of a diagnostic session.
	/// </remarks>
	public static IReadOnlyList<string> DecodeMany(byte[] payload)
	{
		if (payload is null || payload.Length < 2)
		{
			return [];
		}

		var codes = new List<string>(payload.Length / 2);
		for (var i = 0; i + 1 < payload.Length; i += 2)
		{
			var high = payload[i];
			var low = payload[i + 1];
			if (high == 0x00 && low == 0x00)
			{
				// Empty slot: the ECU pads the answer, it is not reporting "P0000".
				continue;
			}

			codes.Add(Decode(high, low));
		}

		return codes;
	}

	/// <summary>
	/// The system the code belongs to, taken from its first letter.
	/// </summary>
	/// <remarks>
	/// Anything unreadable is reported as <see cref="DtcSystem.Powertrain"/> rather than throwing:
	/// this runs while a fault list is being rendered, and a malformed string must not take the
	/// screen down.
	/// </remarks>
	public static DtcSystem SystemOf(string code) => LetterOf(code) switch
	{
		'C' => DtcSystem.Chassis,
		'B' => DtcSystem.Body,
		'U' => DtcSystem.Network,
		_ => DtcSystem.Powertrain,
	};

	/// <summary>
	/// True when only the manufacturer knows what the code means, i.e. when the first digit is
	/// 1 or 3 (P1234, P3123).
	/// </summary>
	/// <remarks>
	/// Digit 0 and digit 2 are the SAE/ISO generic ranges - P2xxx looks unusual but is generic, so
	/// treating it as manufacturer specific would hide descriptions we actually have.
	/// </remarks>
	public static bool IsManufacturerSpecific(string code)
	{
		var text = code?.Trim();
		return text is { Length: >= 2 } && text[1] is '1' or '3';
	}

	/// <summary>
	/// Uppercases and trims a code and verifies its shape: a P/C/B/U letter, a first digit of 0..3
	/// and three hexadecimal nibbles. Used by the catalog so that lookups and the fallback text
	/// agree on what "malformed" means.
	/// </summary>
	internal static bool TryNormalize(string? code, out string normalized)
	{
		normalized = string.Empty;
		if (string.IsNullOrWhiteSpace(code))
		{
			return false;
		}

		var text = code.Trim().ToUpperInvariant();
		if (text.Length != 5 || text[0] is not ('P' or 'C' or 'B' or 'U') || text[1] is < '0' or > '3')
		{
			return false;
		}

		for (var i = 2; i < text.Length; i++)
		{
			if (!Uri.IsHexDigit(text[i]))
			{
				return false;
			}
		}

		normalized = text;
		return true;
	}

	// Bits 7 and 6 of the high byte, in the order SAE J2012 assigns the letters.
	static char LetterOf(byte high) => (high >> 6) switch
	{
		0 => 'P',
		1 => 'C',
		2 => 'B',
		_ => 'U',
	};

	static char LetterOf(string? code)
	{
		var text = code?.Trim();
		return string.IsNullOrEmpty(text) ? 'P' : char.ToUpperInvariant(text[0]);
	}

	// Culture-free on purpose: a DTC is an identifier, never a localised number.
	static char HexDigit(int nibble) => (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
}
