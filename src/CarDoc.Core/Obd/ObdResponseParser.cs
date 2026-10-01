using System.Globalization;
using System.Text;

namespace CarDoc.Core.Obd;

/// <summary>
/// Turns the raw text an ELM327 prints into a typed <see cref="ObdResponse"/>.
/// </summary>
/// <remarks>
/// Everything in here is deliberately defensive, because the adapter output is not a protocol - it
/// is a terminal session. The same logical answer arrives in four different shapes depending on the
/// AT settings in force: "41 05 6A" (ATS1 ATH0), "41056A" (ATS0), "7E8 03 41 05 6A" (ATH1, where
/// "7E8" is the answering ECU and 03 is the ISO-TP single frame PCI byte, i.e. the length) and
/// "7E80341056A" (ATH1 + ATS0, three header nibbles glued to a byte aligned payload). On top of
/// that the adapter mixes in its own chatter: the command echo while ATE1 is on, "SEARCHING..."
/// while ATSP0 hunts for the protocol, and the '>' prompt at the end of every exchange.
/// The parser therefore never assumes spacing, never reads by line position and never turns an
/// empty payload into a value. "NO DATA" (the bus is alive but nothing answered), "UNABLE TO
/// CONNECT" (there is no bus), "DATA ERROR" (a physical layer problem) and "7F xx yy" (an ECU
/// answered and refused) are four different outcomes with four different retry strategies, so they
/// are kept apart all the way to the UI.
/// </remarks>
public static class ObdResponseParser
{
	/// <summary>Mode 01 answers with 0x41 and mode 09 with 0x49: a positive answer adds 0x40.</summary>
	const byte positiveResponseOffset = 0x40;

	/// <summary>First byte of a refusal, "7F &lt;service&gt; &lt;code&gt;".</summary>
	const byte negativeResponseMarker = 0x7F;

	/// <summary>An 11 bit CAN header prints as three nibbles ("7E8").</summary>
	const int canHeader11BitLength = 3;

	/// <summary>A 29 bit CAN header prints as eight nibbles ("18DAF110").</summary>
	const int canHeader29BitLength = 8;

	/// <summary>The engine ECU, which is the one a standard mode 01 request is about.</summary>
	const string engineEcuHeader = "7E8";

	/// <summary>
	/// Adapter complaints that mean "the request never made it across the wire". They are all worth
	/// retrying, unlike a malformed command, which is why they map to
	/// <see cref="ObdResponseKind.BusError"/> and not to <see cref="ObdResponseKind.Error"/>.
	/// </summary>
	static readonly string[] busErrorTokens =
	[
		"CAN ERROR",
		"BUS ERROR",
		"DATA ERROR",
		"RX ERROR",
		"FB ERROR",
		"BUS BUSY",
		"BUFFER FULL",
		"LV RESET",
	];

	/// <summary>How one frame of the answer relates to the request that produced it.</summary>
	enum FrameMatch
	{
		/// <summary>The frame answers something else, or it is the echo of our own command.</summary>
		Foreign,

		/// <summary>A positive answer with a payload.</summary>
		Positive,

		/// <summary>A "7F service code" refusal: the ECU exists and said no.</summary>
		Negative,

		/// <summary>The echo is right but the payload is missing - a cut off frame.</summary>
		Truncated,

		/// <summary>Right mode, wrong PID: this answer belongs to another request.</summary>
		WrongPid,
	}

	/// <summary>
	/// Parses one adapter answer into a typed response.
	/// </summary>
	/// <param name="raw">Everything the adapter said before the '>' prompt.</param>
	/// <param name="expectedMode">The mode that was requested, e.g. 0x01.</param>
	/// <param name="expectedPid">
	/// The PID that was requested, when the mode takes one. Supplying it is what stops the answer to
	/// a different parameter (or a stale answer still sitting in the buffer) from being reported as
	/// a reading of this one.
	/// </param>
	/// <remarks>
	/// Never throws: a flaky Bluetooth link produces every kind of rubbish, and a diagnostic session
	/// must degrade into a typed failure instead of an exception.
	/// </remarks>
	public static ObdResponse Parse(string raw, byte expectedMode, byte? expectedPid = null)
	{
		var text = raw ?? string.Empty;
		var cleaned = StripNoise(text);
		if (cleaned.Length == 0)
		{
			// Nothing but noise: either the adapter is still hunting for the protocol, or all that
			// came back was the prompt (which is what ATE0 looks like from the outside).
			return ContainsSearching(text) ? ObdResponse.Searching(text) : ObdResponse.Prompt(text);
		}

		var frames = WithoutRequestEcho(SplitFrames(cleaned), expectedMode, expectedPid);
		var truncated = false;
		var wrongPid = false;

		// A long answer (VIN, calibration id) arrives as several ISO-TP frames. Assemble it before
		// looking at single frames, because a first frame on its own starts with the PCI byte 0x10
		// and would look like the answer to a completely different request.
		var assembled = AssembleMultiFrame(cleaned);
		if (assembled is not null)
		{
			var assembledBytes = ParseHexBytes(assembled);
			var multiHeader = FirstHeader(frames);
			switch (Classify(assembledBytes, expectedMode, expectedPid, out var multiPayload, out var multiNegative))
			{
				case FrameMatch.Positive:
					return ObdResponse.FromData(expectedMode, expectedPid, multiPayload, text, multiHeader, frames);
				case FrameMatch.Negative when multiNegative is not null:
					return ObdResponse.FromNegative(multiNegative, expectedMode, expectedPid, text, multiHeader) with
					{
						Frames = frames,
					};
				case FrameMatch.Truncated:
					truncated = true;
					break;
				case FrameMatch.WrongPid:
					wrongPid = true;
					break;
				default:
					break;
			}
		}

		ObdFrame? positiveFrame = null;
		byte[] positivePayload = [];
		NegativeResponse? negative = null;
		string? negativeHeader = null;

		foreach (var frame in frames)
		{
			var bytes = StripSingleFramePci(frame);
			switch (Classify(bytes, expectedMode, expectedPid, out var payload, out var frameNegative))
			{
				case FrameMatch.Positive:
					if (IsBetterEcu(frame, positiveFrame))
					{
						positiveFrame = frame;
						positivePayload = payload;
					}

					break;
				case FrameMatch.Negative when frameNegative is not null:
					// The first refusal wins; a second one carries no extra information.
					if (negative is null)
					{
						negative = frameNegative;
						negativeHeader = frame.Header;
					}

					break;
				case FrameMatch.Truncated:
					truncated = true;
					break;
				case FrameMatch.WrongPid:
					wrongPid = true;
					break;
				default:
					break;
			}
		}

		if (positiveFrame is not null)
		{
			return ObdResponse.FromData(expectedMode, expectedPid, positivePayload, text, positiveFrame.Header, frames);
		}

		if (negative is not null)
		{
			return ObdResponse.FromNegative(negative, expectedMode, expectedPid, text, negativeHeader) with
			{
				Frames = frames,
			};
		}

		foreach (var line in cleaned.Split('\n'))
		{
			if (TryMatchStatus(line, out var kind))
			{
				return kind == ObdResponseKind.NoData
					? ObdResponse.NoData(expectedMode, expectedPid, text)
					: ObdResponse.Status(kind, text, expectedMode, expectedPid);
			}
		}

		if (truncated || wrongPid || frames.Count > 0)
		{
			// Somebody answered something we did not ask for, or the frame was cut short. This is
			// NOT "NO DATA": the bus was not silent, the exchange is out of step, and the cure is to
			// resynchronise the adapter rather than to retry the same PID for ever.
			return ObdResponse.Status(ObdResponseKind.Error, text, expectedMode, expectedPid);
		}

		// Plain adapter chatter: "OK", the ATZ banner, an ATRV voltage. No payload, but nothing
		// failed either, so this must not be reported as an error.
		return ObdResponse.Status(ObdResponseKind.Prompt, text, expectedMode, expectedPid);
	}

	/// <summary>
	/// Scrapes every hex digit out of one line and pairs them into bytes.
	/// </summary>
	/// <remarks>
	/// Deliberately tolerant: spaces (ATS1) and their absence (ATS0), the '>' prompt, stray CR/LF
	/// and any punctuation are all ignored, because the adapter's spacing is a display setting and
	/// never part of the data. A lone trailing nibble is dropped - half a byte is not a byte, and
	/// inventing the missing one would fabricate a measurement.
	/// The caller is expected to have established that the line IS hex data; feeding it arbitrary
	/// text would happily scrape the A, C and E out of "SEARCHING".
	/// </remarks>
	public static byte[] ParseHexBytes(string raw)
	{
		if (string.IsNullOrEmpty(raw))
		{
			return [];
		}

		var digits = new StringBuilder(raw.Length);
		foreach (var character in raw)
		{
			if (Uri.IsHexDigit(character))
			{
				digits.Append(character);
			}
		}

		var count = digits.Length / 2;
		var bytes = new byte[count];
		for (var i = 0; i < count; i++)
		{
			bytes[i] = (byte)((Uri.FromHex(digits[2 * i]) << 4) | Uri.FromHex(digits[(2 * i) + 1]));
		}

		return bytes;
	}

	/// <summary>
	/// Splits an answer into one <see cref="ObdFrame"/> per printed line, header included.
	/// </summary>
	/// <remarks>
	/// With ATH1 several ECUs answer the same request, each on its own line with its own CAN header
	/// ("7E8" is the engine, "7E9" the gearbox on the bench car), which is why a single answer can
	/// never be read as a single line of bytes. The PCI byte is left in
	/// <see cref="ObdFrame.Bytes"/> here; stripping it is a decision for the caller, since a first
	/// or consecutive frame of a multi-frame answer needs it.
	/// </remarks>
	public static IReadOnlyList<ObdFrame> SplitFrames(string raw)
	{
		var cleaned = StripNoise(raw);
		if (cleaned.Length == 0)
		{
			return [];
		}

		var frames = new List<ObdFrame>();
		foreach (var line in cleaned.Split('\n'))
		{
			// Status text such as "NO DATA" contains hex letters too, so only a line made up of
			// nothing but hex digits may be scraped into bytes.
			if (!LooksLikeHexData(line))
			{
				continue;
			}

			frames.Add(ParseFrame(line));
		}

		return frames;
	}

	/// <summary>
	/// Removes everything that is not part of the answer: the '>' prompt, CR and LF, blank lines,
	/// the "SEARCHING..." progress line and the echo of an AT command.
	/// </summary>
	/// <remarks>
	/// The surviving lines are returned joined by a single '\n', so the caller can keep working line
	/// by line without caring whether the adapter used CR, LF or both.
	/// An AT echo is safe to drop by shape alone: no adapter answer ever starts with "AT", because
	/// 'T' is not a hex digit and no status word begins that way. The echo of an OBD command
	/// ("0105") is indistinguishable from data at this level and is removed later, in
	/// <see cref="Parse"/>, where the expected mode is known.
	/// </remarks>
	public static string StripNoise(string raw)
	{
		if (string.IsNullOrEmpty(raw))
		{
			return string.Empty;
		}

		var builder = new StringBuilder(raw.Length);
		foreach (var rawLine in raw.Split('\r', '\n'))
		{
			var line = rawLine.Replace(">", string.Empty, StringComparison.Ordinal).Trim();
			if (line.Length == 0)
			{
				continue;
			}

			if (line.StartsWith("SEARCHING", StringComparison.OrdinalIgnoreCase))
			{
				// "SEARCHING..." is progress, not an answer - but the answer is sometimes printed
				// on the very same line, right behind the dots.
				line = line["SEARCHING".Length..].Trim('.', ' ', '\t');
				if (line.Length == 0)
				{
					continue;
				}
			}

			if (line.StartsWith("AT", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (builder.Length > 0)
			{
				builder.Append('\n');
			}

			builder.Append(line);
		}

		return builder.ToString();
	}

	/// <summary>
	/// True when the adapter answered "NO DATA", i.e. the bus is alive but nothing replied.
	/// </summary>
	/// <remarks>
	/// This is the cheap check a support scan uses to mark a PID as unsupported. It is emphatically
	/// not the same as a 7F refusal, which proves that an ECU is there.
	/// </remarks>
	public static bool IsNoData(string raw)
	{
		foreach (var line in StripNoise(raw).Split('\n'))
		{
			if (line.ToUpperInvariant().Contains("NO DATA", StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Reassembles a multi-frame answer into one continuous upper case hex string, or returns null
	/// when there is nothing multi-frame to assemble.
	/// </summary>
	/// <remarks>
	/// Both forms that appear in the wild are handled.
	/// The raw ISO-TP form (ATH1, the adapter forwards the frames untouched): a first frame
	/// "7E8 10 14 ..." whose PCI 0x1L LL declares the total length (0x014 = 20 bytes), followed by
	/// consecutive frames "7E8 21 ...", "7E8 22 ..." whose first byte is a sequence counter and not
	/// data. Only the ECU that started the transfer may continue it, so a second ECU answering the
	/// same request is skipped instead of being spliced into the middle of the VIN.
	/// The ELM line form, where the adapter did the reassembly itself and prints "0:", "1:", "2:"
	/// prefixes, optionally preceded by a bare length line such as "014".
	/// The declared length is honoured: the tail of the last CAN frame is padding and must be cut
	/// off, and an answer that is SHORTER than declared is an incomplete read, reported as null
	/// rather than as a short VIN.
	/// </remarks>
	public static string? AssembleMultiFrame(string raw)
	{
		var cleaned = StripNoise(raw);
		if (cleaned.Length == 0)
		{
			return null;
		}

		var lines = cleaned.Split('\n');
		return AssembleElmLineForm(lines) ?? AssembleIsoTpFrames(lines);
	}

	/// <summary>"0: 49 02 ...", "1: 41 5A ..." - the adapter already did the reassembly.</summary>
	static string? AssembleElmLineForm(string[] lines)
	{
		var payload = new StringBuilder();
		var declaredLength = -1;
		var numberedLines = 0;

		foreach (var line in lines)
		{
			var colon = line.IndexOf(':');
			if (colon < 0)
			{
				// The total length is printed on a line of its own, before the numbered ones.
				var candidate = line.Trim();
				if (numberedLines == 0 && declaredLength < 0 && candidate.Length is 2 or 3 && IsPureHex(candidate))
				{
					declaredLength = HexValue(candidate);
				}

				continue;
			}

			var index = line[..colon].Trim();
			if (index.Length == 0 || !IsPureHex(index))
			{
				continue;
			}

			numberedLines++;
			AppendHexDigits(payload, line[(colon + 1)..]);
		}

		return numberedLines == 0 ? null : Finish(payload, declaredLength);
	}

	/// <summary>The raw ISO-TP form: one first frame (0x1L LL) plus consecutive frames (0x2N).</summary>
	static string? AssembleIsoTpFrames(string[] lines)
	{
		var payload = new StringBuilder();
		var declaredLength = -1;
		string? ecuHeader = null;
		var started = false;

		foreach (var line in lines)
		{
			if (!LooksLikeHexData(line))
			{
				continue;
			}

			var frame = ParseFrame(line);
			var bytes = frame.Bytes;
			if (bytes.Length == 0)
			{
				continue;
			}

			var pciType = bytes[0] >> 4;
			if (!started)
			{
				// Anything printed before the first frame (an echo, another ECU's single frame) is
				// not part of this transfer.
				if (pciType != 1 || bytes.Length < 3)
				{
					continue;
				}

				started = true;
				ecuHeader = frame.Header;
				declaredLength = ((bytes[0] & 0x0F) << 8) | bytes[1];
				AppendBytes(payload, bytes, 2);
				continue;
			}

			if (ecuHeader is not null && frame.Header is not null
				&& !string.Equals(ecuHeader, frame.Header, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			// 0x2N is a consecutive frame; 0x3N is flow control and carries no payload at all.
			if (pciType == 2)
			{
				AppendBytes(payload, bytes, 1);
			}
		}

		return started ? Finish(payload, declaredLength) : null;
	}

	/// <summary>Cuts the assembled payload to the declared length, or rejects a short read.</summary>
	static string? Finish(StringBuilder payload, int declaredLength)
	{
		var hex = payload.ToString();
		if (hex.Length % 2 == 1)
		{
			hex = hex[..^1];
		}

		if (hex.Length == 0)
		{
			return null;
		}

		if (declaredLength < 0)
		{
			return hex;
		}

		var required = declaredLength * 2;
		return hex.Length < required ? null : hex[..required];
	}

	static void AppendHexDigits(StringBuilder builder, string text)
	{
		foreach (var character in text)
		{
			if (Uri.IsHexDigit(character))
			{
				builder.Append(char.ToUpperInvariant(character));
			}
		}
	}

	static void AppendBytes(StringBuilder builder, byte[] bytes, int offset)
	{
		for (var i = offset; i < bytes.Length; i++)
		{
			builder.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
		}
	}

	/// <summary>Turns one printed line into a frame, separating the CAN header from the bytes.</summary>
	static ObdFrame ParseFrame(string line)
	{
		var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length > 1 && IsHeaderToken(tokens[0]))
		{
			// Data bytes always print as two nibbles, so a three or eight nibble first token can
			// only be a CAN header.
			return new ObdFrame(tokens[0].ToUpperInvariant(), ParseHexBytes(string.Concat(tokens[1..])));
		}

		if (tokens.Length == 1 && tokens[0].Length >= canHeader11BitLength + 2 && tokens[0].Length % 2 == 1)
		{
			// ATH1 + ATS0: "7E80341056A". The payload is byte aligned, so the three header nibbles
			// are exactly what makes the total number of hex digits odd.
			var single = tokens[0];
			return new ObdFrame(
				single[..canHeader11BitLength].ToUpperInvariant(),
				ParseHexBytes(single[canHeader11BitLength..]));
		}

		return new ObdFrame(null, ParseHexBytes(line));
	}

	static bool IsHeaderToken(string token) =>
		token.Length is canHeader11BitLength or canHeader29BitLength;

	/// <summary>
	/// Drops the ISO-TP single frame PCI byte, which is a length and not data.
	/// </summary>
	/// <remarks>
	/// Only frames printed with their CAN header carry it: with ATH0 the adapter prints the data
	/// bytes alone. Taking exactly the declared number of bytes also throws away the 0x00 padding
	/// that a CAN frame carries to its fixed length of eight.
	/// </remarks>
	static byte[] StripSingleFramePci(ObdFrame frame)
	{
		var bytes = frame.Bytes;
		if (frame.Header is null || bytes.Length < 2)
		{
			return bytes;
		}

		var pci = bytes[0];
		return pci is >= 1 and <= 7 && bytes.Length - 1 >= pci ? bytes[1..(1 + pci)] : bytes;
	}

	/// <summary>Decides what one frame of bytes is, relative to the request that was sent.</summary>
	static FrameMatch Classify(
		byte[] bytes,
		byte expectedMode,
		byte? expectedPid,
		out byte[] payload,
		out NegativeResponse? negative)
	{
		payload = [];
		negative = null;

		if (bytes.Length == 0)
		{
			return FrameMatch.Foreign;
		}

		if (bytes[0] == negativeResponseMarker)
		{
			return NegativeResponse.TryParse(bytes, out negative) ? FrameMatch.Negative : FrameMatch.Foreign;
		}

		if (bytes[0] != (byte)(expectedMode + positiveResponseOffset))
		{
			return FrameMatch.Foreign;
		}

		if (expectedPid is null)
		{
			// Modes 03, 04 and 0A take no PID, and mode 04 answers with a bare "44": an empty
			// payload is a perfectly good acknowledgement there.
			payload = bytes[1..];
			return FrameMatch.Positive;
		}

		if (bytes.Length < 2)
		{
			return FrameMatch.Truncated;
		}

		if (bytes[1] != expectedPid.Value)
		{
			return FrameMatch.WrongPid;
		}

		payload = bytes[2..];
		return payload.Length == 0 ? FrameMatch.Truncated : FrameMatch.Positive;
	}

	/// <summary>Removes the adapter's echo of the request, which ATE1 prints before the answer.</summary>
	static IReadOnlyList<ObdFrame> WithoutRequestEcho(
		IReadOnlyList<ObdFrame> frames,
		byte expectedMode,
		byte? expectedPid)
	{
		var kept = new List<ObdFrame>(frames.Count);
		foreach (var frame in frames)
		{
			if (!IsRequestEcho(frame, expectedMode, expectedPid))
			{
				kept.Add(frame);
			}
		}

		return kept;
	}

	/// <summary>
	/// True for a frame that is exactly the command we sent. An answer can never look like this,
	/// because a positive answer adds 0x40 to the mode and a refusal starts with 0x7F.
	/// </summary>
	static bool IsRequestEcho(ObdFrame frame, byte expectedMode, byte? expectedPid)
	{
		if (frame.Header is not null || frame.Bytes.Length == 0 || frame.Bytes[0] != expectedMode)
		{
			return false;
		}

		return expectedPid is null
			? frame.Bytes.Length == 1
			: frame.Bytes.Length == 2 && frame.Bytes[1] == expectedPid.Value;
	}

	/// <summary>
	/// Picks which answering ECU to believe: the engine ECU first, then the lowest header.
	/// </summary>
	/// <remarks>
	/// A standard mode 01 request is about the engine, which answers from 7E8; the gearbox on 7E9
	/// may answer the same request with a completely different value.
	/// </remarks>
	static bool IsBetterEcu(ObdFrame candidate, ObdFrame? current)
	{
		if (current is null)
		{
			return true;
		}

		if (IsEngineEcu(current))
		{
			return false;
		}

		return IsEngineEcu(candidate) || HeaderRank(candidate) < HeaderRank(current);
	}

	static bool IsEngineEcu(ObdFrame frame) =>
		string.Equals(frame.Header, engineEcuHeader, StringComparison.OrdinalIgnoreCase);

	/// <summary>A headerless frame ranks last, so it never displaces an identified ECU.</summary>
	static long HeaderRank(ObdFrame frame) =>
		frame.Header is { } header
		&& long.TryParse(header, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
			? value
			: long.MaxValue;

	static string? FirstHeader(IReadOnlyList<ObdFrame> frames)
	{
		foreach (var frame in frames)
		{
			if (frame.Header is not null)
			{
				return frame.Header;
			}
		}

		return null;
	}

	/// <summary>Maps one line of adapter text to the outcome it stands for.</summary>
	static bool TryMatchStatus(string line, out ObdResponseKind kind)
	{
		kind = ObdResponseKind.Error;
		var text = line.Trim().ToUpperInvariant();
		if (text.Length == 0)
		{
			return false;
		}

		// A '?' means the adapter did not understand the command at all.
		if (text.Contains('?'))
		{
			kind = ObdResponseKind.Error;
			return true;
		}

		if (text.Contains("NO DATA", StringComparison.Ordinal))
		{
			kind = ObdResponseKind.NoData;
			return true;
		}

		if (text.Contains("UNABLE TO CONNECT", StringComparison.Ordinal)
			|| text.Contains("STOPPED", StringComparison.Ordinal))
		{
			kind = ObdResponseKind.NoResponse;
			return true;
		}

		if (text.StartsWith("BUS INIT", StringComparison.Ordinal))
		{
			// "BUS INIT: OK" is progress and the answer follows it; only a failed init is an error.
			if (!text.Contains("ERROR", StringComparison.Ordinal))
			{
				return false;
			}

			kind = ObdResponseKind.BusError;
			return true;
		}

		foreach (var token in busErrorTokens)
		{
			if (text.Contains(token, StringComparison.Ordinal))
			{
				kind = ObdResponseKind.BusError;
				return true;
			}
		}

		if (text.Contains("ERROR", StringComparison.Ordinal))
		{
			kind = ObdResponseKind.Error;
			return true;
		}

		return false;
	}

	static bool ContainsSearching(string text) =>
		text.Contains("SEARCHING", StringComparison.OrdinalIgnoreCase);

	/// <summary>True when the line is nothing but hex digits and spacing, i.e. printable data.</summary>
	static bool LooksLikeHexData(string line)
	{
		var digits = 0;
		foreach (var character in line)
		{
			if (char.IsWhiteSpace(character))
			{
				continue;
			}

			if (!Uri.IsHexDigit(character))
			{
				return false;
			}

			digits++;
		}

		return digits >= 2;
	}

	static bool IsPureHex(string text)
	{
		if (text.Length == 0)
		{
			return false;
		}

		foreach (var character in text)
		{
			if (!Uri.IsHexDigit(character))
			{
				return false;
			}
		}

		return true;
	}

	static int HexValue(string text)
	{
		var value = 0;
		foreach (var character in text)
		{
			value = (value << 4) | Uri.FromHex(character);
		}

		return value;
	}
}
