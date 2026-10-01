namespace CarDoc.Core.Vehicles;

/// <summary>
/// The OBD-II protocol, numbered exactly like the ELM327 ATSP digits so that the enum value IS the
/// digit: <c>ATSP</c> + <see cref="ObdProtocolExtensions.ToElmDigit"/>.
/// </summary>
/// <remarks>
/// The protocol is a property of the CAR, not a constant of the app. The bench Renault Grand Espace
/// IV 2010 2.0 dCi is protocol 8 (CAN 11 bit, 250 kbps); forcing protocol 6 (500 kbps) on it returns
/// NO DATA for every request even though the bus is perfectly alive. Detect once with ATSP0, a real
/// OBD request and THEN ATDPN - in that order, because ATSP0 only arms detection and the search
/// happens on the first request - persist the digit in the vehicle profile, then force ATSPn on
/// later sessions to skip the multi-second "SEARCHING..." delay.
/// </remarks>
public enum ObdProtocol
{
	/// <summary>ATSP0: let the adapter try everything. Slow, and only useful the first time.</summary>
	Auto = 0,
	J1850Pwm = 1,
	J1850Vpw = 2,

	/// <summary>ISO 9141-2.</summary>
	Iso9141 = 3,

	/// <summary>ISO 14230-4 KWP2000, 5 baud init.</summary>
	Iso14230KwpSlowInit = 4,

	/// <summary>ISO 14230-4 KWP2000, fast init.</summary>
	Iso14230KwpFastInit = 5,

	/// <summary>ISO 15765-4, CAN 11 bit, 500 kbps. The most common modern protocol.</summary>
	Iso15765Can11Bit500 = 6,

	/// <summary>ISO 15765-4, CAN 29 bit, 500 kbps.</summary>
	Iso15765Can29Bit500 = 7,

	/// <summary>ISO 15765-4, CAN 11 bit, 250 kbps. This is what the bench Espace speaks.</summary>
	Iso15765Can11Bit250 = 8,

	/// <summary>ISO 15765-4, CAN 29 bit, 250 kbps.</summary>
	Iso15765Can29Bit250 = 9,

	/// <summary>SAE J1939, CAN 29 bit, 250 kbps. Trucks and heavy equipment.</summary>
	J1939Can29Bit250 = 10,

	/// <summary>USER1, CAN 11 bit, 125 kbps.</summary>
	User1Can = 11,

	/// <summary>USER2, CAN 11 bit, 50 kbps.</summary>
	User2Can = 12,
}

/// <summary>Conversions between the enum, the ELM327 digit and text for the UI.</summary>
public static class ObdProtocolExtensions
{
	/// <summary>Label for the connection screen and the vehicle profile.</summary>
	public static string ToHumanName(this ObdProtocol protocol) => protocol switch
	{
		ObdProtocol.Auto => "Automatic",
		ObdProtocol.J1850Pwm => "SAE J1850 PWM (41.6 kbps)",
		ObdProtocol.J1850Vpw => "SAE J1850 VPW (10.4 kbps)",
		ObdProtocol.Iso9141 => "ISO 9141-2 (10.4 kbps)",
		ObdProtocol.Iso14230KwpSlowInit => "ISO 14230-4 KWP (5 baud init)",
		ObdProtocol.Iso14230KwpFastInit => "ISO 14230-4 KWP (fast init)",
		ObdProtocol.Iso15765Can11Bit500 => "ISO 15765-4 (CAN 11 bit, 500 kbps)",
		ObdProtocol.Iso15765Can29Bit500 => "ISO 15765-4 (CAN 29 bit, 500 kbps)",
		ObdProtocol.Iso15765Can11Bit250 => "ISO 15765-4 (CAN 11 bit, 250 kbps)",
		ObdProtocol.Iso15765Can29Bit250 => "ISO 15765-4 (CAN 29 bit, 250 kbps)",
		ObdProtocol.J1939Can29Bit250 => "SAE J1939 (CAN 29 bit, 250 kbps)",
		ObdProtocol.User1Can => "USER1 (CAN 11 bit, 125 kbps)",
		ObdProtocol.User2Can => "USER2 (CAN 11 bit, 50 kbps)",
		_ => $"Unknown protocol {(int)protocol}",
	};

	/// <summary>The ATSP digit: 0-9 then A, B, C.</summary>
	public static char ToElmDigit(this ObdProtocol protocol)
	{
		var value = (int)protocol;
		return value < 10 ? (char)('0' + value) : (char)('A' + (value - 10));
	}

	/// <summary>The command that pins the adapter to this protocol, e.g. "ATSP8".</summary>
	public static string ToSetProtocolCommand(this ObdProtocol protocol) => $"ATSP{protocol.ToElmDigit()}";

	/// <summary>
	/// Parses an ATDPN answer such as "A8".
	/// </summary>
	/// <remarks>
	/// The leading 'A' is a FLAG meaning "determined automatically", not a digit: only the last
	/// character is the protocol. Careful - a forced protocol 10 answers with a bare "A", which is
	/// why the flag is stripped only when something follows it.
	/// </remarks>
	public static bool TryParseDpn(string raw, out ObdProtocol protocol)
	{
		protocol = ObdProtocol.Auto;
		if (string.IsNullOrWhiteSpace(raw))
		{
			return false;
		}

		// Tolerate echo, line breaks and the prompt: only the last token can be the answer.
		var text = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('>', ' ').Trim().ToUpperInvariant();
		var lastSpace = text.LastIndexOf(' ');
		if (lastSpace >= 0)
		{
			text = text[(lastSpace + 1)..];
		}

		if (text.Length > 1 && text[0] == 'A')
		{
			text = text[1..];
		}

		if (text.Length != 1 || !Uri.IsHexDigit(text[0]))
		{
			return false;
		}

		var value = Uri.FromHex(text[0]);
		if (value > (int)ObdProtocol.User2Can)
		{
			return false;
		}

		protocol = (ObdProtocol)value;
		return true;
	}
}
