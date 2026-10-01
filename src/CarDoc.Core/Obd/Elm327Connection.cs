using System.Diagnostics;
using System.Globalization;
using System.Text;
using CarDoc.Core.Dtc;
using CarDoc.Core.Models;
using CarDoc.Core.Pids;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Obd;

/// <summary>
/// The protocol-aware ELM327 session on top of a dumb <see cref="IObdTransport"/>: it frames every
/// command, keeps every exchange strictly serialised and turns adapter text into typed answers.
/// </summary>
/// <remarks>
/// Two hardware facts shape this whole class and must not be "improved":
/// a command is terminated by a BARE CR - CRLF makes a genuine ELM327 go silent, so the terminator
/// is appended HERE, exactly once (see <see cref="CommandTerminator"/>);
/// the adapter is half-duplex - two overlapping requests corrupt its receive buffer, so every single
/// exchange goes through one <see cref="SemaphoreSlim"/> and there is no code path around it.
/// Nothing platform specific lives here: the transport is the only door to the outside world.
/// <para>
/// Some things are not one exchange but one SEQUENCE - the handshake, and any addressed read that
/// sets ATSH and has to clear ATCRA again. Those hold the gate for their whole length:
/// <see cref="InitializeAsync"/> does it for the handshake and <see cref="RunExclusiveAsync{T}"/>
/// offers it to anyone else, re-entrantly, so a body may call back in without dead-locking.
/// </para>
/// <para>
/// Disposal obeys the same gate. The semaphore is never destroyed while a caller may still be
/// inside it: releasing a disposed semaphore throws from the caller's FINALLY, which would hide the
/// real failure behind a bookkeeping one. <see cref="DisposeAsync"/> takes the gate before it closes
/// the link, and <see cref="Dispose()"/> only disposes the gate if it can take it on the spot.
/// </para>
/// </remarks>
public sealed class Elm327Connection : IObdConnection, IDisposable, IAsyncDisposable
{
	/// <summary>
	/// The single carriage return that ends every command.
	/// </summary>
	/// <remarks>
	/// The terminator is appended by the CALLER - this class for every OBD exchange, and
	/// <see cref="Elm327Initializer.RunAsync"/> for the handshake - so that it is unit-testable
	/// without hardware. An <see cref="IObdTransport"/> implementation must therefore write the
	/// string it is handed VERBATIM: no extra CR, no LF, no trimming. Adding a second terminator is
	/// not harmless - a bare CR on its own makes an ELM327 repeat the previous command.
	/// </remarks>
	public const string CommandTerminator = "\r";

	/// <summary>A positive answer echoes the mode with bit 6 set: 01 -> 41, 03 -> 43, 09 -> 49.</summary>
	const byte positiveResponseOffset = 0x40;

	/// <summary>Mode 04 carries no payload at all; the bare 44 echo is the only acknowledgement.</summary>
	const byte clearDtcAcknowledgement = 0x44;

	/// <summary>Mode 09 (vehicle information) answers with 49 &lt;pid&gt; &lt;count&gt; &lt;ascii&gt;.</summary>
	const byte vehicleInfoResponseMode = 0x49;

	const byte vehicleInfoVinPid = 0x02;

	const byte vehicleInfoCalibrationIdPid = 0x04;

	const int vinLength = 17;

	/// <summary>A calibration id is up to 16 ASCII characters per data item.</summary>
	const int calibrationIdLength = 16;

	/// <summary>
	/// Text the adapter produces INSTEAD of data. None of it is hex, so the byte reader would drop
	/// it anyway, but checking explicitly keeps a stray "NO DATA" from ever being read as bytes.
	/// </summary>
	static readonly string[] adapterFailureMarkers =
	[
		"NO DATA",
		"UNABLE TO CONNECT",
		"CAN ERROR",
		"BUS INIT",
		"BUS BUSY",
		"BUS ERROR",
		"DATA ERROR",
		"STOPPED",
		"ERROR",
		"?",
	];

	/// <summary>
	/// How long disposal waits for an exchange that is still in flight to hand the gate back.
	/// </summary>
	/// <remarks>
	/// The transport's own give-up limit is five seconds, so a request either finishes or fails
	/// inside this window. Waiting is not optional: disposing the semaphore under a caller makes
	/// that caller's finally throw ObjectDisposedException and MASK the real failure.
	/// </remarks>
	static readonly TimeSpan disposalGateTimeout = TimeSpan.FromSeconds(6);

	/// <summary>
	/// One request in flight, ever. Every exchange goes through <see cref="ExchangeAsync"/>, which is
	/// the only member that touches the transport, so nothing can bypass this gate.
	/// </summary>
	readonly SemaphoreSlim gate = new(1, 1);

	/// <summary>
	/// True on a call chain that is already inside the gate, i.e. inside
	/// <see cref="RunExclusiveAsync{T}"/>.
	/// </summary>
	/// <remarks>
	/// <see cref="SemaphoreSlim"/> is NOT re-entrant: a body that called back into
	/// <see cref="SendRawAsync"/> would wait for a gate its own call chain is holding and dead-lock
	/// the session for good. An <see cref="AsyncLocal{T}"/> is what carries that fact across the
	/// awaits inside the body - and only inside it: the flag is a copy private to the logical call
	/// chain of <see cref="RunExclusiveAsync{T}"/>, so a concurrent poll on another chain still sees
	/// false and still queues at the gate, which is the entire point.
	/// </remarks>
	readonly AsyncLocal<bool> gateHeld = new();

	readonly IObdTransport transport;

	/// <summary>0 while the session is live, 1 once disposal has begun. Written with Interlocked.</summary>
	int disposeState;

	/// <param name="transport">The byte pipe to the adapter; the only platform-specific dependency.</param>
	/// <param name="pidCatalog">Optional: lets callers resolve the PIDs a car reports as supported.</param>
	/// <param name="dtcCatalog">Optional: turns a raw trouble code into text. Without it we print the code.</param>
	public Elm327Connection(IObdTransport transport, IPidCatalog? pidCatalog = null, IDtcCatalog? dtcCatalog = null)
	{
		ArgumentNullException.ThrowIfNull(transport);

		this.transport = transport;
		PidCatalog = pidCatalog;
		DtcCatalog = dtcCatalog;
	}

	public bool IsConnected => transport.IsConnected;

	/// <summary>True once <see cref="Dispose()"/> or <see cref="DisposeAsync"/> has begun.</summary>
	bool disposed => Volatile.Read(ref disposeState) != 0;

	/// <summary>The protocol in use. A property of the CAR, established by the handshake.</summary>
	public ObdProtocol Protocol { get; private set; } = ObdProtocol.Auto;

	/// <summary>The ATZ banner, e.g. "ELM327 v1.5".</summary>
	public string? AdapterIdentifier { get; private set; }

	/// <summary>The parameter table, when one was injected. The catalog never says what a car supports.</summary>
	public IPidCatalog? PidCatalog { get; }

	/// <summary>The trouble code table, when one was injected.</summary>
	public IDtcCatalog? DtcCatalog { get; }

	public event EventHandler<InitializationStep>? InitializationProgress;

	/// <inheritdoc />
	public async Task<InitializationResult> InitializeAsync(VehicleProfile? profile, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		// The handshake is a SEQUENCE of commands (ATZ resets echo, headers, ATSH, ATCRA and the
		// protocol, so everything after it depends on it), which is why the gate is held for the
		// whole of it: no PID read may slip in between ATZ and ATSPn.
		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var progress = new ImmediateProgress(step => InitializationProgress?.Invoke(this, step));
			var result = await Elm327Initializer
				.RunAsync(transport, profile, progress, cancellationToken)
				.ConfigureAwait(false);

			Protocol = result.Protocol;
			AdapterIdentifier = result.AdapterIdentifier ?? AdapterIdentifier;
			return result;
		}
		finally
		{
			gate.Release();
		}
	}

	/// <inheritdoc />
	public async Task<ObdResponse> SendRawAsync(string command, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(command);

		var (mode, pid) = DescribeRequest(command);
		var raw = await ExchangeAsync(command, cancellationToken).ConfigureAwait(false);
		return ObdResponseParser.Parse(raw, mode, pid);
	}

	/// <inheritdoc />
	/// <remarks>
	/// The gate is taken ONCE, around the whole body, exactly as <see cref="InitializeAsync"/> holds
	/// it around the whole handshake: nothing may slip in between an "ATSH 7E1" and the request it
	/// addresses, and nothing may slip in between that request and the bare "ATCRA" that clears the
	/// receive filter again.
	/// The handle handed to the body is this very connection, which is safe because
	/// <see cref="gateHeld"/> makes every member re-entrant FOR THIS CALL CHAIN ONLY - a body may
	/// therefore call back in without dead-locking, while every other caller still queues.
	/// </remarks>
	public async Task<T> RunExclusiveAsync<T>(
		Func<IObdExchange, CancellationToken, Task<T>> body,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(body);
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		if (gateHeld.Value)
		{
			// Nested region on a chain that already owns the gate: run the body straight away.
			// Taking the non-reentrant semaphore a second time here would hang for ever.
			return await body(this, cancellationToken).ConfigureAwait(false);
		}

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		gateHeld.Value = true;
		try
		{
			return await body(this, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// Cleared BEFORE the release, so the flag can never outlive the ownership it describes.
			gateHeld.Value = false;

			// try/finally, not a using-scope: a body that throws must still hand the gate back or
			// the session dead-locks on the very next request.
			gate.Release();
		}
	}

	/// <inheritdoc />
	public async Task<PidReading> ReadPidAsync(PidDefinition definition, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(definition);

		// Stopwatch, never DateTime.Now: the honest refresh rate shown on the dashboard is computed
		// from this latency and a wall clock that jumps would poison it.
		var stopwatch = Stopwatch.StartNew();
		try
		{
			var raw = await ExchangeAsync(definition.CommandHex, cancellationToken).ConfigureAwait(false);
			var response = ObdResponseParser.Parse(raw, definition.Mode, definition.Pid);
			stopwatch.Stop();

			if (response.Kind is ObdResponseKind.NoData or ObdResponseKind.Unsupported)
			{
				// The car answered "I do not have this one" - stop polling it. Not a failure.
				return PidReading.Unsupported(definition);
			}

			if (response.Kind != ObdResponseKind.Data)
			{
				return PidReading.Failed(definition, DescribeFailure(response), stopwatch.Elapsed);
			}

			try
			{
				var value = definition.Decode(response.Data);
				return PidReading.Success(definition, value, response.Data, stopwatch.Elapsed);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				// A formula that trips over a short or malformed frame must never kill the polling
				// loop: report this ONE reading as failed and carry on.
				return PidReading.Failed(
					definition,
					$"Decoding {definition.CommandHex} failed: {ex.Message}",
					stopwatch.Elapsed);
			}
		}
		catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
		{
			// Same reasoning one level up: a dropped frame or a hiccup on the link is one bad
			// reading, not the end of the session. Cancellation and disposal still propagate.
			stopwatch.Stop();
			return PidReading.Failed(definition, ex.Message, stopwatch.Elapsed);
		}
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<byte>> ReadSupportedPidsAsync(byte mode, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);

		// The walk is a LOOP of exchanges, so the gate is taken per exchange inside ExchangeAsync and
		// never around the whole scan - holding it here would dead-lock on the very first query.
		return SupportedPidMap.ScanAsync(
			(basePid, token) => QuerySupportBitmapAsync(mode, basePid, token),
			cancellationToken);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<DtcRecord>> ReadDtcsAsync(DtcKind kind, CancellationToken cancellationToken)
	{
		// 03 stored, 07 pending, 0A permanent - and 0A really is 0A, not 08.
		var mode = kind.ToMode();
		var raw = await ExchangeAsync($"{mode:X2}", cancellationToken).ConfigureAwait(false);

		// A car with a clean fault memory answers "43 00" or, on many adapters, plain "NO DATA".
		// BOTH mean "no faults", which is a SUCCESS with an empty list and never an error.
		if (IsAdapterFailure(raw))
		{
			return [];
		}

		// Several codes do not fit one CAN frame, so the answer arrives as numbered lines that only
		// mean anything once they are glued back together.
		var assembled = ObdResponseParser.AssembleMultiFrame(raw) ?? raw;
		var payload = StripEcho(ReadHexBytes(assembled), (byte)(mode + positiveResponseOffset));

		// On CAN a DTC counter sits right after the echo; other protocols do not send one. Trouble
		// codes always come in PAIRS, so an odd payload length is exactly that counter and nothing
		// else - which makes this test reliable instead of a guess.
		if (payload.Length % 2 == 1)
		{
			payload = payload[1..];
		}

		if (payload.Length == 0)
		{
			return [];
		}

		var codes = DtcDecoder.DecodeMany(payload);
		var records = new List<DtcRecord>(codes.Count);
		foreach (var code in codes)
		{
			records.Add(CreateRecord(code, kind));
		}

		return records;
	}

	/// <inheritdoc />
	public async Task<bool> ClearDtcsAsync(CancellationToken cancellationToken)
	{
		var raw = await ExchangeAsync("04", cancellationToken).ConfigureAwait(false);
		if (IsAdapterFailure(raw))
		{
			return false;
		}

		// Mode 04 has no payload whatsoever: the bare 44 echo is the only proof the ECU accepted it
		// (and cleared the freeze frame and switched the MIL off with it).
		return Array.IndexOf(ReadHexBytes(raw), clearDtcAcknowledgement) >= 0;
	}

	/// <inheritdoc />
	public Task<string?> ReadVinAsync(CancellationToken cancellationToken) =>
		ReadVehicleInfoAsync(vehicleInfoVinPid, vinLength, cancellationToken);

	/// <inheritdoc />
	public Task<string?> ReadCalibrationIdAsync(CancellationToken cancellationToken) =>
		ReadVehicleInfoAsync(vehicleInfoCalibrationIdPid, calibrationIdLength, cancellationToken);

	/// <inheritdoc />
	public async Task<double?> ReadBatteryVoltageAsync(CancellationToken cancellationToken)
	{
		// ATRV is measured by the ADAPTER on its own supply pin, not read from an ECU, so it works
		// even on cars that do not support PID 0142 - the bench Espace is one of them.
		var raw = await ExchangeAsync("ATRV", cancellationToken).ConfigureAwait(false);
		return ParseVoltage(raw);
	}

	/// <summary>
	/// Marks the session dead and gives the gate up, WITHOUT closing the link.
	/// </summary>
	/// <remarks>
	/// A synchronous Dispose must not block on a socket, so the transport is left alone here -
	/// <see cref="DisposeAsync"/> is the path that closes it, and it is the one the session layer
	/// uses. The gate is only disposed when it can be taken on the spot: destroying a semaphore
	/// while a caller is still inside it makes THAT caller's finally throw
	/// ObjectDisposedException, which masks the real failure (an IOException from the dropped link)
	/// with a bookkeeping one.
	/// </remarks>
	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <summary>Closes the link and releases the gate. Preferred over <see cref="Dispose()"/>.</summary>
	/// <remarks>
	/// The gate is taken FIRST and the disconnect happens inside it, so the socket is never pulled
	/// out from under an exchange that is still reading its answer - the class doc promises there is
	/// no code path around the gate, and this is the teardown path that makes that true.
	/// </remarks>
	public async ValueTask DisposeAsync()
	{
		if (disposed)
		{
			return;
		}

		var acquired = false;
		try
		{
			// Bounded: an exchange that is wedged in a native read must not hold teardown hostage
			// for ever. The link is closed anyway afterwards, and the gate is then simply left to
			// the GC rather than disposed under its owner.
			acquired = await gate.WaitAsync(disposalGateTimeout, CancellationToken.None).ConfigureAwait(false);
			if (!acquired)
			{
				Debug.WriteLine(
					"Elm327Connection: an exchange was still in flight after "
					+ $"{disposalGateTimeout.TotalSeconds:0.#} s; disposing without the gate.");
			}

			// CancellationToken.None on purpose: a teardown that gives up half way leaves the
			// adapter with a live RFCOMM socket that the next session cannot reopen.
			await transport.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
		}
		catch (ObjectDisposedException)
		{
			// A concurrent Dispose won the race and took the gate away. Nothing left to tear down.
			return;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			// A link that is already gone is not a reason for disposal to throw.
			Debug.WriteLine($"Elm327Connection: disconnect during disposal failed: {ex.Message}");
		}
		finally
		{
			if (acquired)
			{
				try
				{
					// Handed back before the gate is disposed: Dispose() takes it again, and taking
					// it is precisely how it proves nobody else is inside.
					gate.Release();
				}
				catch (ObjectDisposedException)
				{
					// Already gone. Only a concurrent Dispose can do that, and it owns the cleanup.
				}
			}

			Dispose();
		}
	}

	/// <summary>
	/// The ONE place that talks to the transport: it frames the command and holds the half-duplex
	/// gate for the whole round trip.
	/// </summary>
	async Task<string> ExchangeAsync(string command, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		if (gateHeld.Value)
		{
			// Inside RunExclusiveAsync: this call chain ALREADY owns the gate and the semaphore is
			// not re-entrant, so taking it again would wait on ourselves for ever.
			return await transport.SendAsync(Frame(command), cancellationToken).ConfigureAwait(false);
		}

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return await transport.SendAsync(Frame(command), cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// try/finally, not a using-scope: an exception from the transport must still hand the
			// gate back or the session dead-locks on the very next request.
			gate.Release();
		}
	}

	async Task<string?> ReadVehicleInfoAsync(byte pid, int maxLength, CancellationToken cancellationToken)
	{
		var raw = await ExchangeAsync($"09{pid:X2}", cancellationToken).ConfigureAwait(false);
		if (IsAdapterFailure(raw))
		{
			return null;
		}

		// A VIN is 17 characters and never fits one CAN frame: the answer is ISO-TP multi-frame.
		var assembled = ObdResponseParser.AssembleMultiFrame(raw) ?? raw;
		return ExtractAsciiPayload(ReadHexBytes(assembled), pid, maxLength);
	}

	async Task<byte[]?> QuerySupportBitmapAsync(byte mode, byte basePid, CancellationToken cancellationToken)
	{
		var raw = await ExchangeAsync($"{mode:X2}{basePid:X2}", cancellationToken).ConfigureAwait(false);
		var response = ObdResponseParser.Parse(raw, mode, basePid);

		// Anything other than four clean payload bytes means this range is simply not answered, and
		// null is what tells the scan to stop instead of looping for ever.
		return response.Kind == ObdResponseKind.Data && response.Data.Length >= 4
			? response.Data[..4]
			: null;
	}

	DtcRecord CreateRecord(string code, DtcKind kind)
	{
		var normalized = code.Trim().ToUpperInvariant();
		var system = normalized.Length == 0
			? DtcSystem.Powertrain
			: normalized[0] switch
			{
				'C' => DtcSystem.Chassis,
				'B' => DtcSystem.Body,
				'U' => DtcSystem.Network,
				_ => DtcSystem.Powertrain,
			};

		// The SECOND digit says who owns the meaning: 1 and 2 are manufacturer specific, so only
		// Renault knows what "P1234" is and no generic catalog may invent text for it.
		var manufacturerSpecific = normalized.Length > 1 && normalized[1] is '1' or '2';

		// Without a catalog we print the code itself rather than making something up.
		var description = DtcCatalog?.Describe(normalized) ?? normalized;
		return new DtcRecord(normalized, kind, description, system, manufacturerSpecific);
	}

	/// <summary>
	/// Appends the terminator, and strips any CR or LF the caller may already have put in.
	/// </summary>
	/// <remarks>
	/// This guarantees the invariant the hardware cares about: exactly one CR, at the end, and never
	/// an LF anywhere - CRLF makes the adapter go silent.
	/// The framing happens HERE and not in the transport: per the
	/// <see cref="IObdTransport.SendAsync"/> contract the transport writes the string verbatim, so
	/// what this method produces is literally what goes on the wire.
	/// </remarks>
	static string Frame(string command)
	{
		var sanitized = command
			.Replace("\r", string.Empty, StringComparison.Ordinal)
			.Replace("\n", string.Empty, StringComparison.Ordinal)
			.Trim();

		return sanitized + CommandTerminator;
	}

	/// <summary>
	/// Works out which mode and PID an answer should be matched against.
	/// </summary>
	/// <remarks>
	/// An AT command is adapter housekeeping and has no mode at all; an OBD request is "MM" (03, 04)
	/// or "MMPP" (0105, 0902).
	/// </remarks>
	static (byte Mode, byte? Pid) DescribeRequest(string command)
	{
		var text = string.Concat(command.Where(static c => !char.IsWhiteSpace(c)));
		if (text.Length < 2 || text.StartsWith("AT", StringComparison.OrdinalIgnoreCase))
		{
			return (0, null);
		}

		if (!TryParseHexByte(text.AsSpan(0, 2), out var mode))
		{
			return (0, null);
		}

		if (text.Length >= 4 && TryParseHexByte(text.AsSpan(2, 2), out var pid))
		{
			return (mode, pid);
		}

		return (mode, (byte?)null);
	}

	static bool TryParseHexByte(ReadOnlySpan<char> text, out byte value) =>
		byte.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);

	/// <summary>Everything after the first occurrence of the positive mode echo.</summary>
	static byte[] StripEcho(byte[] bytes, byte responseMode)
	{
		var index = Array.IndexOf(bytes, responseMode);
		return index < 0 ? [] : bytes[(index + 1)..];
	}

	/// <summary>
	/// Pulls the hex bytes out of adapter text, token by token.
	/// </summary>
	/// <remarks>
	/// Token based on purpose. A multi-frame answer starts with a length header such as "014" and
	/// numbers its lines "0:", "1:", "2:"; treating the text as one long hex string would shift every
	/// byte after such a token by half a byte. An odd-length or non-hex token is therefore dropped,
	/// which also makes words like "NO", "DATA" or "SEARCHING" fall out for free.
	/// </remarks>
	static byte[] ReadHexBytes(string? text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return [];
		}

		var bytes = new List<byte>(text.Length / 2);
		foreach (var token in text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
		{
			if (token.Length % 2 != 0 || !IsHex(token))
			{
				continue;
			}

			for (var i = 0; i < token.Length; i += 2)
			{
				bytes.Add((byte)((Uri.FromHex(token[i]) << 4) | Uri.FromHex(token[i + 1])));
			}
		}

		return [.. bytes];
	}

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

	/// <summary>
	/// Reads the ASCII text of a mode 09 answer, e.g. the VIN out of "49 02 01 56 46 31 ...".
	/// </summary>
	/// <remarks>
	/// The byte after the "49 &lt;pid&gt;" echo is the NUMBER OF DATA ITEMS (01), not text, and some
	/// ECUs pad the front with 00. Taking only printable ASCII skips both without hardcoding an
	/// offset, and stops at the first padding byte that follows the text.
	/// </remarks>
	static string? ExtractAsciiPayload(byte[] bytes, byte pid, int maxLength)
	{
		var start = -1;
		for (var i = 0; i + 1 < bytes.Length; i++)
		{
			if (bytes[i] == vehicleInfoResponseMode && bytes[i + 1] == pid)
			{
				start = i + 2;
				break;
			}
		}

		if (start < 0)
		{
			return null;
		}

		var text = new StringBuilder(maxLength);
		for (var i = start; i < bytes.Length && text.Length < maxLength; i++)
		{
			var value = bytes[i];
			if (value is >= 0x20 and <= 0x7E)
			{
				text.Append((char)value);
			}
			else if (text.Length > 0)
			{
				break;
			}
		}

		var result = text.ToString().Trim();
		return result.Length == 0 ? null : result;
	}

	/// <summary>
	/// Parses an ATRV answer: "12.4V", "12.4" or " 12.4V " all mean the same thing.
	/// </summary>
	/// <remarks>
	/// Line by line, because the echo may still be on ("ATRV" then "12.4V"), and deliberately strict:
	/// anything that is not a plausible voltage returns null instead of a number the UI would show.
	/// </remarks>
	static double? ParseVoltage(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return null;
		}

		var lines = raw.Split(
			['\r', '\n'],
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		foreach (var line in lines)
		{
			var candidate = line.Trim();
			if (candidate.EndsWith('V') || candidate.EndsWith('v'))
			{
				candidate = candidate[..^1].TrimEnd();
			}

			if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out var volts)
				&& volts is >= 0d and <= 100d)
			{
				return volts;
			}
		}

		return null;
	}

	static bool IsAdapterFailure(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return true;
		}

		foreach (var marker in adapterFailureMarkers)
		{
			if (raw.Contains(marker, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	static string DescribeFailure(ObdResponse response) => response.Kind switch
	{
		ObdResponseKind.NoResponse => "No response from the vehicle (UNABLE TO CONNECT / CAN ERROR).",
		ObdResponseKind.BusError => "The adapter reported a bus error.",
		ObdResponseKind.Error => "The adapter rejected the command.",
		ObdResponseKind.Searching => "The adapter is still searching for a protocol.",
		ObdResponseKind.Prompt => "The adapter returned nothing but a prompt.",
		_ => $"Unexpected adapter answer: {response.RawText.Trim()}",
	};

	void Dispose(bool disposing)
	{
		// Marked dead FIRST and exactly once: a caller that is about to start an exchange then
		// bounces off ObjectDisposedException at the door instead of ending up inside a gate that
		// is about to be destroyed.
		if (Interlocked.Exchange(ref disposeState, 1) != 0)
		{
			return;
		}

		if (!disposing)
		{
			return;
		}

		// Taking the gate is how we prove nobody is inside it. It is never released again - the
		// object is dead - and the semaphore is disposed while we still own it.
		if (gate.Wait(TimeSpan.Zero))
		{
			gate.Dispose();
			return;
		}

		// An exchange is still in flight. Disposing the semaphore now would make its finally throw
		// ObjectDisposedException and mask whatever really went wrong on the link, so the gate is
		// left to the GC instead: a SemaphoreSlim that was never asked for its AvailableWaitHandle
		// holds nothing unmanaged, so this leaks nothing a collection does not reclaim.
		Debug.WriteLine(
			"Elm327Connection: an exchange was still in flight at Dispose; "
			+ "the gate is left to the GC rather than disposed under its owner.");
	}

	/// <summary>
	/// A synchronous <see cref="IProgress{T}"/>.
	/// </summary>
	/// <remarks>
	/// <see cref="Progress{T}"/> posts every step to the captured SynchronizationContext, so the AT
	/// log would arrive out of order - or after the handshake has already finished. Marshalling to a
	/// UI thread is the app's job, not Core's.
	/// </remarks>
	sealed class ImmediateProgress(Action<InitializationStep> report) : IProgress<InitializationStep>
	{
		public void Report(InitializationStep value) => report(value);
	}
}
