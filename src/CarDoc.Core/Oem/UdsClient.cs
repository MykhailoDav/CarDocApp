using CarDoc.Core.Dtc;
using System.Globalization;
using CarDoc.Core.Obd;

namespace CarDoc.Core.Oem;

/// <summary>
/// A thin UDS shim over <see cref="IObdConnection"/>: it addresses one module, asks it for one
/// identifier and classifies the answer.
/// </summary>
/// <remarks>
/// Standard mode 01 says nothing about a gearbox or a body module - no fluid temperature, no valve
/// body pressure - because those parameters live in a different control module at a manufacturer
/// address. Getting to them means addressing the module explicitly (ATSH), asking with service 0x21
/// (legacy local identifier) or 0x22 (UDS ReadDataByIdentifier), and then clearing the receive
/// filter again.
/// <para>
/// THREE OUTCOMES THAT MUST NEVER BE COLLAPSED INTO ONE "ERROR":
/// a "7F xx yy" answer means the module EXISTS and refused - a successful probe;
/// "NO DATA" means there is no module at that address;
/// a broken link means the request never reached the bus at all.
/// The scanner, the UI and the retry policy all behave differently for each.
/// </para>
/// <para>
/// A module answers from an address 8 higher than the one it was asked on: ask 7E1, hear 7E9.
/// </para>
/// </remarks>
public sealed class UdsClient : IUdsClient
{
	/// <summary>
	/// A BARE "ATCRA" clears the receive filter. Leaving "ATCRA 7E9" behind hides the engine ECU,
	/// which answers from 7E8, and then every standard 01xx read looks like NO DATA even though the
	/// bus is perfectly alive. This is why the filter is restored in a finally block.
	/// </summary>
	const string clearReceiveFilterCommand = "ATCRA";

	/// <summary>UDS ReadDataByIdentifier.</summary>
	const byte readDataByIdentifierService = 0x22;

	/// <summary>A positive answer echoes the service raised by 0x40: 0x22 comes back as 0x62.</summary>
	const byte positiveResponseOffset = 0x40;

	/// <summary>F1 90 is the UDS identifier for the VIN; every real module answers it or refuses it.</summary>
	static readonly byte[] vinIdentifier = [0xF1, 0x90];

	readonly IObdConnection connection;

	public UdsClient(IObdConnection connection)
	{
		if (connection is null)
		{
			throw new ArgumentNullException(nameof(connection));
		}

		this.connection = connection;
	}

	/// <summary>The 11 bit addresses an OBD-II compliant car answers on: 7E0 engine, 7E1.. the rest.</summary>
	public static IReadOnlyList<string> DefaultEcuHeaders { get; } =
		["7E0", "7E1", "7E2", "7E3", "7E4", "7E5", "7E6", "7E7"];

	/// <summary>
	/// Whether ATFCSH / ATFCSD / ATFCSM are sent before the request so that an answer longer than
	/// seven bytes (a VIN, for instance) can be reassembled. On by default; a test or a very chatty
	/// scan can turn it off to save three round trips of roughly 56 ms each.
	/// </summary>
	public bool UseFlowControl { get; set; } = true;

	/// <inheritdoc />
	/// <remarks>
	/// The WHOLE addressed sequence runs inside ONE exclusive region
	/// (<see cref="IObdConnection.RunExclusiveAsync{T}"/>), because the six commands it is made of are
	/// not independent: "ATSH 7E1" re-addresses the adapter, ATFCSH/ATFCSD/ATFCSM arm the flow control
	/// for THAT module, the request belongs to both, and the closing bare "ATCRA" is what gives the
	/// bus back to everyone else. Sending them as six separate gated calls - which is what this used
	/// to do - leaves two windows a concurrent poll can fall into: one between the ATSH and the
	/// request, where a standard 01xx is answered by the wrong module, and one between the request and
	/// the ATCRA, where it is answered by nobody at all because the receive filter is still pointed at
	/// 7E9. The second one is the nastier of the two: the car looks dead while the bus is perfectly
	/// alive.
	/// </remarks>
	public Task<UdsResult> ReadByIdentifierAsync(string ecuHeader, byte service, byte[] pid, CancellationToken cancellationToken)
	{
		if (ecuHeader is null)
		{
			throw new ArgumentNullException(nameof(ecuHeader));
		}

		if (pid is null)
		{
			throw new ArgumentNullException(nameof(pid));
		}

		if (string.IsNullOrWhiteSpace(ecuHeader))
		{
			throw new ArgumentException("An ECU header is required, e.g. \"7E1\".", nameof(ecuHeader));
		}

		if (pid.Length == 0)
		{
			throw new ArgumentException("A UDS request needs at least one identifier byte.", nameof(pid));
		}

		var header = Normalize(ecuHeader);
		var request = BuildRequestCommand(service, pid);

		// The builder owns the ATSH/ATCRA framing and already appends the trailing bare ATCRA.
		var restore = BuildRestoreCommands(header);
		var sequence = Elm327Initializer.BuildAddressedSequence(header, [.. BuildCommands(header, request), .. restore]);

		// Not an async method: the body below is what runs inside the gate, and wrapping it in a
		// second state machine here would only hide where the exclusive region begins and ends.
		return connection.RunExclusiveAsync(
			(exchange, token) => RunSequenceAsync(exchange, sequence, restore, header, service, pid, request, token),
			cancellationToken);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Strictly one header at a time: the adapter is half-duplex and two overlapping requests
	/// corrupt its receive buffer. Every address is asked for the VIN (22 F1 90) because a module
	/// that does not know that identifier still has to say so, and saying so is proof it exists.
	/// </remarks>
	public async Task<IReadOnlyList<EcuProbeResult>> ProbeEcusAsync(IEnumerable<string> headers, CancellationToken cancellationToken)
	{
		if (headers is null)
		{
			throw new ArgumentNullException(nameof(headers));
		}

		var results = new List<EcuProbeResult>();
		foreach (var header in headers)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var result = await ReadByIdentifierAsync(header, readDataByIdentifierService, vinIdentifier, cancellationToken)
				.ConfigureAwait(false);

			results.Add(new EcuProbeResult(
				header,
				result.EcuResponded,
				result.Kind == UdsResultKind.NegativeResponse,
				result.RawText));
		}

		return results;
	}

	/// <summary>Classifies one adapter answer. Kept static and pure so it can be reasoned about.</summary>
	internal static UdsResult Interpret(ObdResponse response, string header, byte service, byte[] pid)
	{
		var raw = response.RawText;

		// The connection may already have recognised the refusal; there is no point re-parsing it.
		if (response.Negative is { } alreadyParsed)
		{
			return UdsResult.FromNegative(alreadyParsed, header, raw);
		}

		var payload = Reassemble(ParseFrames(raw), header, [service, .. pid]);
		var negativeIndex = IndexOfNegative(payload, service);
		var positiveIndex = IndexOfPositive(payload, (byte)(service + positiveResponseOffset), pid);

		if (negativeIndex >= 0
			&& (positiveIndex < 0 || negativeIndex < positiveIndex)
			&& NegativeResponse.TryParse(payload[negativeIndex..], out var negative))
		{
			return UdsResult.FromNegative(negative, header, raw);
		}

		if (positiveIndex >= 0)
		{
			return UdsResult.FromData(StripEcho(payload, positiveIndex, pid), header, raw);
		}

		// Nothing answered. "NO DATA" is the adapter telling us the bus is fine but this address is
		// empty; anything else unrecognisable means the exchange itself went wrong.
		return response.Kind == ObdResponseKind.NoData || ContainsStatus(raw, "NO DATA")
			? UdsResult.NoData(header, raw)
			: UdsResult.TransportError(header, raw);
	}

	/// <summary>
	/// Splits the adapter text into frames. One logical answer can be several lines, and with ATH1
	/// each line starts with the CAN header of the module that sent it.
	/// </summary>
	internal static List<ObdFrame> ParseFrames(string rawText)
	{
		var frames = new List<ObdFrame>();
		if (string.IsNullOrWhiteSpace(rawText))
		{
			return frames;
		}

		var lines = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		foreach (var line in lines)
		{
			var cleaned = line.Replace(">", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
			if (cleaned.Length == 0 || IsNoise(cleaned))
			{
				continue;
			}

			var tokens = cleaned.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
			if (tokens.Length == 0)
			{
				continue;
			}

			// "0:", "1:" ... are the line numbers the adapter prints for an answer it reassembled
			// itself; they carry no data.
			var colon = tokens[0].IndexOf(':');
			if (colon >= 0)
			{
				var remainder = tokens[0][(colon + 1)..];
				if (remainder.Length == 0)
				{
					tokens = tokens[1..];
				}
				else
				{
					tokens[0] = remainder;
				}
			}

			if (tokens.Length == 0)
			{
				continue;
			}

			// A line that is nothing but three hex digits is the total length of such an answer.
			if (tokens.Length == 1 && tokens[0].Length == 3 && IsHex(tokens[0]))
			{
				continue;
			}

			// ATH1 + ATS0 glue the 11 bit header to byte aligned data ("7E91012610302021D7F"): the
			// three header nibbles are what make the digit count odd.
			if (tokens.Length == 1 && tokens[0].Length >= 5 && tokens[0].Length % 2 == 1 && IsHex(tokens[0]))
			{
				tokens = [tokens[0][..3], tokens[0][3..]];
			}

			string? frameHeader = null;
			if (tokens.Length > 1 && tokens[0].Length is 3 or 6 or 8 && IsHex(tokens[0]))
			{
				frameHeader = tokens[0];
				tokens = tokens[1..];
			}

			if (TryReadBytes(tokens, out var bytes))
			{
				frames.Add(new ObdFrame(frameHeader, bytes));
			}
		}

		return frames;
	}

	/// <summary>
	/// Turns the frames of one answer into a flat payload: drops our own echo, keeps the module we
	/// addressed and undoes the ISO-TP framing.
	/// </summary>
	internal static byte[] Reassemble(List<ObdFrame> frames, string requestHeader, byte[] requestEcho)
	{
		// With ATE1 the adapter echoes the request back before the answer; that echo is not data.
		var usable = frames.Where(frame => !frame.Bytes.SequenceEqual(requestEcho)).ToList();
		if (usable.Count == 0)
		{
			return [];
		}

		// A module answers from an address 8 higher than the one it was asked on: ask 7E1, hear
		// 7E9. When more than one module speaks, keep only the one we addressed - but never throw
		// everything away if nobody used the expected header.
		if (TryGetResponseHeader(requestHeader, out var expected))
		{
			var addressed = usable
				.Where(frame => string.Equals(frame.Header, expected, StringComparison.OrdinalIgnoreCase))
				.ToList();
			if (addressed.Count > 0)
			{
				usable = addressed;
			}
		}

		var first = usable[0].Bytes;

		// ISO-TP First Frame: "1L LL" then six payload bytes, followed by consecutive frames "2N"
		// plus seven bytes each. This is what raw frames look like when ATCAF0 or ATH1 is in play.
		if (usable.Count > 1 && first.Length >= 2 && (first[0] & 0xF0) == 0x10)
		{
			var declared = ((first[0] & 0x0F) << 8) | first[1];
			var assembled = new List<byte>(first[2..]);
			foreach (var frame in usable.Skip(1))
			{
				var bytes = frame.Bytes;
				assembled.AddRange(bytes.Length > 0 && (bytes[0] & 0xF0) == 0x20 ? bytes[1..] : bytes);
			}

			return declared > 0 && declared < assembled.Count ? [.. assembled.Take(declared)] : [.. assembled];
		}

		if (usable.Count > 1)
		{
			// The adapter already reassembled the answer and printed it as numbered lines.
			return [.. usable.SelectMany(frame => frame.Bytes)];
		}

		// Single frame. With headers on the leading byte is the ISO-TP length ("06 62 F1 90 ..."),
		// with headers off the adapter has stripped it already ("62 F1 90 ..."). A service echo is
		// never 0x01..0x07, so the two cases cannot be confused.
		return first.Length > 1 && first[0] is > 0 and <= 7 && first.Length - 1 >= first[0]
			? first[1..(1 + first[0])]
			: first;
	}

	static bool TryReadBytes(string[] tokens, out byte[] bytes)
	{
		var parsed = new List<byte>();
		foreach (var token in tokens)
		{
			// Adapters print "41 05 6A" but also "41056A"; both are the same three bytes.
			if (token.Length == 0 || token.Length % 2 != 0 || !IsHex(token))
			{
				bytes = [];
				return false;
			}

			for (var index = 0; index < token.Length; index += 2)
			{
				parsed.Add(byte.Parse(token.AsSpan(index, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
			}
		}

		bytes = [.. parsed];
		return bytes.Length > 0;
	}

	/// <summary>Finds "7F &lt;service&gt;", falling back to any 0x7F when the echo is unexpected.</summary>
	static int IndexOfNegative(byte[] payload, byte service)
	{
		for (var index = 0; index + 1 < payload.Length; index++)
		{
			if (payload[index] == 0x7F && payload[index + 1] == service)
			{
				return index;
			}
		}

		return Array.IndexOf(payload, (byte)0x7F);
	}

	/// <summary>Finds the positive service echo, preferring the one followed by our identifier.</summary>
	static int IndexOfPositive(byte[] payload, byte positive, byte[] pid)
	{
		for (var index = 0; index < payload.Length; index++)
		{
			if (payload[index] == positive && EchoMatches(payload, index + 1, pid))
			{
				return index;
			}
		}

		return Array.IndexOf(payload, positive);
	}

	static bool EchoMatches(byte[] payload, int start, byte[] pid)
	{
		if (start + pid.Length > payload.Length)
		{
			return false;
		}

		for (var index = 0; index < pid.Length; index++)
		{
			if (payload[start + index] != pid[index])
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>Removes the service echo and, when it is really there, the identifier echo.</summary>
	static byte[] StripEcho(byte[] payload, int serviceIndex, byte[] pid)
	{
		var start = serviceIndex + 1;
		if (EchoMatches(payload, start, pid))
		{
			start += pid.Length;
		}

		return start >= payload.Length ? [] : payload[start..];
	}

	static bool TryGetResponseHeader(string requestHeader, out string responseHeader)
	{
		responseHeader = string.Empty;

		// Only 11 bit headers follow the "+8" rule in a way we can compute; a 29 bit header is left
		// alone and every frame is then accepted.
		if (requestHeader.Length != 3
			|| !IsHex(requestHeader)
			|| !int.TryParse(requestHeader, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
		{
			return false;
		}

		var answering = value + 8;
		if (answering > 0x7FF)
		{
			return false;
		}

		responseHeader = answering.ToString("X3", CultureInfo.InvariantCulture);
		return true;
	}

	static bool IsObdRange(string header) =>
		header.Length == 3 && header.StartsWith("7E", StringComparison.Ordinal) && header[2] is >= '0' and <= '7';

	static bool IsNoise(string line) =>
		line.StartsWith("SEARCHING", StringComparison.Ordinal)
		|| line.StartsWith("BUS INIT", StringComparison.Ordinal)
		|| line.StartsWith("ELM327", StringComparison.Ordinal)
		|| line == "OK"
		|| line == "?";

	static bool ContainsStatus(string rawText, string status) =>
		rawText.Contains(status, StringComparison.OrdinalIgnoreCase);

	static bool IsHex(string token)
	{
		foreach (var character in token)
		{
			if (!Uri.IsHexDigit(character))
			{
				return false;
			}
		}

		return token.Length > 0;
	}

	static string BuildRequestCommand(byte service, byte[] pid) =>
		service.ToString("X2", CultureInfo.InvariantCulture) + Convert.ToHexString(pid);

	static bool IsBareClearFilter(string command) =>
		string.Equals(Normalize(command), clearReceiveFilterCommand, StringComparison.Ordinal);

	static bool IsSameCommand(string command, string other) =>
		string.Equals(Normalize(command), Normalize(other), StringComparison.Ordinal);

	// The adapter ignores spacing and case, so command comparisons have to as well.
	static string Normalize(string command) =>
		string.Concat(command.Where(static character => !char.IsWhiteSpace(character))).ToUpperInvariant();

	/// <summary>
	/// Request id to answer id for modules that answer neither on request + 8 nor inside 7xx.
	/// </summary>
	/// <remarks>
	/// Mitsubishi body modules, from github.com/edgarsenrarocha/MPS-Android. The Lancer X answers
	/// nothing in 700..7F7 except the engine and CVT, yet its SRS logs CAN timeouts (U0141), so it
	/// is on CAN somewhere: these pairs are the best known guess.
	/// </remarks>
	public static IReadOnlyDictionary<string, string> KnownResponseHeaders { get; } =
		new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["610"] = "611", // electric parking brake
			["620"] = "504", // ETACS
			["622"] = "484", // steering angle sensor
			["688"] = "511", // air conditioning
			["6A0"] = "514", // instrument cluster
			["6E0"] = "51C", // SRS airbag
			["790"] = "532", // multimedia
			["7A8"] = "535", // audio
		};

	List<string> BuildCommands(string header, string request)
	{
		var commands = new List<string>(5);

		// The adapter only hears 7E8..7EF by default; any other module's answer needs a filter.
		// The finally in RunSequenceAsync clears it again with a bare ATCRA.
		if (KnownResponseHeaders.TryGetValue(header, out var known))
		{
			commands.Add($"ATCRA {known}");
		}
		else if (header.Length == 3 && !IsObdRange(header))
		{
			// Mitsubishi body modules are not known to answer on request + 8, so hear every 7xx id.
			// Should the bare ATCRA not reset it, 7E8..7EF still pass and the engine stays visible.
			commands.AddRange(["ATCF 700", "ATCM 700"]);
		}
		else if (!IsObdRange(header) && TryGetResponseHeader(header, out var answering))
		{
			commands.Add($"ATCRA {answering}");
		}

		if (UseFlowControl)
		{
			// Anything longer than seven bytes - a VIN, a calibration id - comes back as a
			// multi-frame transfer, and the module only keeps sending once it has been given a flow
			// control frame. The exact ATFCSH / ATFCSD / ATFCSM spelling belongs to the ELM327
			// module, so it is asked for it rather than repeated here.
			commands.AddRange(Elm327Initializer.BuildFlowControlSequence(header));
		}

		commands.Add(request);
		return commands;
	}

	/// <summary>
	/// Undoes what the addressed exchange changed on the adapter, apart from the receive filter.
	/// </summary>
	/// <remarks>
	/// ATSH and a user flow control mode outlive the exchange. Left on 7E1, every later standard
	/// request goes to that one module (the engine's PIDs all read NO DATA), and the flow control of
	/// every later multi-frame answer goes there too. 7DF and DB33F1 are the functional broadcast
	/// addresses the adapter starts with after ATZ, for 11-bit and 29-bit CAN.
	/// </remarks>
	List<string> BuildRestoreCommands(string header)
	{
		List<string> commands = UseFlowControl ? ["ATFCSM 0"] : [];
		commands.Add(header.Length <= 3 ? "ATSH 7DF" : "ATSH DB33F1");
		return commands;
	}

	/// <summary>
	/// The addressed exchange itself, running inside the connection's exclusive region.
	/// </summary>
	/// <remarks>
	/// Everything here - including the finally that restores the receive filter - talks through
	/// <paramref name="exchange"/>, which is the handle that does NOT re-take the gate. That is what
	/// keeps the cleanup inside the same region as the failure it is cleaning up after: a bare ATCRA
	/// sent after the gate had been given back could itself be overtaken by a poll, and that poll
	/// would be the one reading through 7E9's filter.
	/// </remarks>
	static async Task<UdsResult> RunSequenceAsync(
		IObdExchange exchange,
		IReadOnlyList<string> sequence,
		IReadOnlyList<string> restore,
		string header,
		byte service,
		byte[] pid,
		string request,
		CancellationToken cancellationToken)
	{
		var filterCleared = false;
		ObdResponse? reply = null;
		string? transportFailure = null;

		try
		{
			foreach (var command in sequence)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var response = await exchange.SendRawAsync(command, cancellationToken).ConfigureAwait(false);

				// Assigned, never just set: only a bare ATCRA that was the LAST thing we managed to
				// send leaves the adapter unfiltered. A builder that opens the sequence with one
				// must not talk the finally block out of doing its job.
				filterCleared = IsBareClearFilter(command);
				if (!filterCleared && IsSameCommand(command, request))
				{
					reply = response;
				}
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			// The link died mid exchange. This is NOT "the ECU said no" and must never be reported
			// as one: nothing was learned about whether a module lives at this address.
			transportFailure = exception.Message;
		}
		finally
		{
			// The whole point of this try/finally: a half finished exchange must not leave a
			// receive filter behind, or every later standard PID read silently returns NO DATA.
			// It runs on the cancellation path too, which is exactly when it matters most.
			// The header and flow control are restored on the same path: the closing bare ATCRA
			// is the last command of the sequence, so if it went out, so did they.
			if (!filterCleared)
			{
				await RestoreAdapterAsync(exchange, restore).ConfigureAwait(false);
			}
		}

		if (transportFailure is not null)
		{
			return UdsResult.TransportError(header, transportFailure);
		}

		return reply is null
			? UdsResult.TransportError(header, $"The request '{request}' was never sent to {header}.")
			: Interpret(reply, header, service, pid);
	}

	static async Task RestoreAdapterAsync(IObdExchange exchange, IReadOnlyList<string> restore)
	{
		try
		{
			// CancellationToken.None on purpose: the adapter MUST be restored even when the caller
			// cancelled, otherwise the next standard PID read is the one that pays for it.
			foreach (var command in restore)
			{
				await exchange.SendRawAsync(command, CancellationToken.None).ConfigureAwait(false);
			}

			await exchange.SendRawAsync(clearReceiveFilterCommand, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception)
		{
			// Already unwinding. Throwing here would replace the real failure with a secondary one,
			// and there is nothing left to try: the link is gone anyway.
		}
	}
	/// <inheritdoc />
	public async Task<IReadOnlyList<UdsDtc>> ReadExtendedDtcsAsync(
		IEnumerable<string> ecuHeaders,
		byte statusMask,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(ecuHeaders);

		var found = new List<UdsDtc>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var header in ecuHeaders)
		{
			if (string.IsNullOrWhiteSpace(header))
			{
				continue;
			}

			cancellationToken.ThrowIfCancellationRequested();

			// 19 02 <mask>: ReadDTCInformation / reportDTCByStatusMask. The subfunction and the mask
			// travel as the "identifier", which is exactly the shape ReadByIdentifierAsync sends.
			var result = await ReadByIdentifierAsync(
				header,
				readDtcInformationService,
				[reportDtcByStatusMask, statusMask],
				cancellationToken).ConfigureAwait(false);

			// NegativeResponse and NoData are both "no codes from here" for this purpose, and both
			// are expected: a module that does not implement 0x19 answers 7F 19 11, and an address
			// with nothing behind it stays silent. Neither is worth failing the whole sweep over -
			// one unlucky address must not hide the codes the next one is holding.
			var decoded = result.IsSuccess ? DtcDecoder.DecodeUds(result.Data, header) : [];

			// Pre-UDS modules (Mitsubishi SRS, ABS) speak KWP2000. Silence gets the KWP question too:
			// it is not proof of an empty address.
			if (result.Kind is UdsResultKind.NegativeResponse or UdsResultKind.NoData)
			{
				// Mitsubishi's own order (github.com/edgarsenrarocha/MPS-Android): extended session
				// 10 92, then 18 00 FF 00. 10 81 hands 7E0..7E7 back to the default session, outside
				// of which they ignore OBD-II requests.
				await ReadByIdentifierAsync(header, startSessionService, [mitsubishiExtendedSession], cancellationToken)
					.ConfigureAwait(false);
				var kwp = await ReadByIdentifierAsync(header, kwpReadDtcByStatusService, kwpAllDtcs, cancellationToken)
					.ConfigureAwait(false);
				await ReadByIdentifierAsync(header, startSessionService, [kwpDefaultSession], cancellationToken)
					.ConfigureAwait(false);
				if (kwp.IsSuccess)
				{
					decoded = DtcDecoder.DecodeKwp(kwp.Data, header);
				}
			}

			foreach (var dtc in decoded)
			{
				// The same fault often appears at several addresses on a CAN bus, because a module
				// mirrors a bus-off reported by its neighbour. Key on code AND address so a genuine
				// duplicate is dropped while the same code from two modules is kept - knowing WHICH
				// module complains is most of the diagnosis.
				if (seen.Add($"{header}|{dtc.FullCode}"))
				{
					found.Add(dtc);
				}
			}
		}

		return found;
	}

	/// <summary>ISO 14229 ReadDTCInformation.</summary>
	const byte readDtcInformationService = 0x19;

	/// <summary>Subfunction 0x02, reportDTCByStatusMask.</summary>
	const byte reportDtcByStatusMask = 0x02;

	/// <summary>ISO 14230 readDiagnosticTroubleCodesByStatus.</summary>
	const byte kwpReadDtcByStatusService = 0x18;

	/// <summary>00 FF 00: status 00, every group.</summary>
	/// <remarks>Not 02 FF 00: the Lancer X engine and CVT refuse that with 7F 18 12.</remarks>
	static readonly byte[] kwpAllDtcs = [0x00, 0xFF, 0x00];

	/// <summary>ISO 14230 / ISO 14229 startDiagnosticSession.</summary>
	const byte startSessionService = 0x10;

	/// <summary>The Mitsubishi extended diagnostic session.</summary>
	const byte mitsubishiExtendedSession = 0x92;

	/// <summary>KWP2000 default session.</summary>
	const byte kwpDefaultSession = 0x81;

}
