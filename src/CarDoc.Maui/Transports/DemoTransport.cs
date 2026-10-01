using System.Diagnostics;
using System.Globalization;
using System.Text;
using CarDoc.Core.Obd;

namespace CarDoc.Transports;

/// <summary>
/// An <see cref="IObdTransport"/> that answers like the bench ELM327 without any hardware, so the
/// whole app - handshake, support scan, VIN, fault codes, live dashboard - runs in an emulator.
/// </summary>
/// <remarks>
/// This is NOT a mock hidden inside production code: it is a first-class second implementation of the
/// transport interface, picked by the user on the connection screen, and it goes through exactly the
/// same <see cref="Elm327Connection"/>, the same parser and the same decoders as the Bluetooth one.
/// Nothing is short-circuited - the values are encoded back into real ELM327 hex text and parsed
/// again, so a bug in the parser shows up in the demo instead of hiding behind it.
/// <para>
/// Everything it answers comes from a bench session with the reference car, a 2010 Renault Grand
/// Espace IV 2.0 dCi on protocol 8 (ISO 15765-4, CAN 11 bit, 250 kbps). Three of its habits are
/// reproduced ON PURPOSE because they are what the UI has to survive.
/// </para>
/// <para>
/// The car supports neither 2F (fuel level) nor 42 (module voltage) nor 5C (oil temperature), and
/// says so with "NO DATA". A dashboard that draws an empty tile for those is broken, and the demo is
/// where that gets noticed.
/// </para>
/// <para>
/// "01 40" answers "NO DATA": the second bitmap already reported that no further range exists, so a
/// correct scan never asks. A scan loop that asks anyway is buggy, and the demo lets it fail here
/// rather than on a customer's car.
/// </para>
/// <para>
/// A receive filter left over from an addressed exchange ("ATCRA 7E9") hides the engine ECU, which
/// answers from 7E8, and turns every following 01xx into an apparent NO DATA. The demo honours the
/// filter, so forgetting the bare "ATCRA" that clears it is reproducible on a desk.
/// </para>
/// <para>
/// The answers are printed WITHOUT CAN headers, exactly as the bench log recorded them, and each line
/// therefore carries no ISO-TP PCI byte either - except the multi-frame ones, where the PCI bytes ARE
/// the frame structure and the parser needs them. ATH1/ATH0 are accepted and acknowledged but do not
/// change the framing: header printing is a display setting of the adapter, the parser strips it
/// either way, and reproducing the recorded text verbatim is worth more here than a second format.
/// </para>
/// </remarks>
public sealed class DemoTransport : IObdTransport, IDisposable
{
	/// <summary>Label for the connection screen.</summary>
	public const string DefaultDescription = "Демо-режим (Renault Grand Espace IV 2.0 dCi)";

	/// <summary>The VIN the demo car reports. A genuine Renault WMI and a 2010 model year code.</summary>
	public const string DemoVin = "VF1JK0HB5AV512345";

	/// <summary>Mode 09 PID 04 calibration identifier: a Renault part number plus the ECU family.</summary>
	public const string DemoCalibrationId = "8200458571SID304";

	/// <summary>What a genuine ELM327 v1.5 prints after ATZ.</summary>
	const string adapterBanner = "ELM327 v1.5";

	const string okAnswer = "OK";

	/// <summary>The bus is alive but nothing answered - the correct reply for an unsupported PID.</summary>
	const string noDataAnswer = "NO DATA";

	/// <summary>How an ELM327 says it did not understand an AT command.</summary>
	const string unknownCommandAnswer = "?";

	/// <summary>ATDPN on the bench car: 'A' means "found automatically", '8' is the protocol.</summary>
	const string protocolNumberAnswer = "A8";

	const string protocolNameAnswer = "ISO 15765-4 (CAN 11/250)";

	/// <summary>
	/// The adapter separates lines with a BARE CR once ATL0 is in force, just like its commands.
	/// </summary>
	const string lineSeparator = "\r";

	/// <summary>The engine ECU. A receive filter set to anything else hides it.</summary>
	const string engineEcuHeader = "7E8";

	/// <summary>
	/// Mode 01 support bitmap, range 00-1F, recorded from the bench car.
	/// </summary>
	/// <remarks>
	/// 98 3B 80 11 decodes to 01, 04, 05, 0B, 0C, 0D, 0F, 10, 11, 1C plus the pointer to the next
	/// range. Note what is NOT in it: 1F (run time) would need bit 1 of the last byte, i.e. 0x13.
	/// </remarks>
	const string supportedPids00Answer = "41 00 98 3B 80 11";

	/// <summary>
	/// Mode 01 support bitmap, range 20-3F, recorded from the bench car.
	/// </summary>
	/// <remarks>
	/// A0 01 80 00 decodes to 21, 23, 30, 31 with the range pointer CLEAR: there is no 01 40, and
	/// that is what stops a correct scan.
	/// </remarks>
	const string supportedPids20Answer = "41 20 A0 01 80 00";

	/// <summary>
	/// Mode 09 support bitmap: PIDs 01, 02, 03 and 04, i.e. the VIN and the calibration id with their
	/// message counts. The range pointer is clear.
	/// </summary>
	const string supportedVehicleInfoAnswer = "49 00 F0 00 00 00";

	/// <summary>Mode 04 carries no payload: the bare 44 echo IS the acknowledgement.</summary>
	const string clearAcknowledgedAnswer = "44";

	/// <summary>Measured round trip of the bench adapter over Bluetooth SPP.</summary>
	const int requestLatencyMilliseconds = 56;

	/// <summary>Spread around it, so the dashboard's refresh-rate readout is not suspiciously exact.</summary>
	const int requestLatencyJitterMilliseconds = 4;

	/// <summary>ATZ reboots the adapter's firmware; it really is this much slower than a PID read.</summary>
	const int resetLatencyMilliseconds = 500;

	/// <summary>Opening an RFCOMM channel to a paired SPP device is not instant either.</summary>
	const int connectLatencyMilliseconds = 350;

	/// <summary>
	/// Stored trouble codes as their raw two-byte pairs: P0401 (EGR flow insufficient) and P0299
	/// (turbocharger underboost). Both are classics on a 2.0 dCi with a sooted EGR valve.
	/// </summary>
	static readonly byte[] storedDtcBytes = [0x04, 0x01, 0x02, 0x99];

	/// <summary>Pending code: P0471, exhaust pressure sensor range. Seen once, not yet confirmed.</summary>
	static readonly byte[] pendingDtcBytes = [0x04, 0x71];

	/// <summary>
	/// AT commands a genuine ELM327 v1.5 accepts with a plain "OK", matched by prefix after "AT".
	/// </summary>
	/// <remarks>
	/// Prefixes rather than whole commands because most of them take an argument: ATE0/ATE1,
	/// ATSP0..ATSPC, ATSH 7E0, ATST 64. Anything not listed gets "?" - the same answer the real
	/// adapter gives - so a typo in a command sequence is just as visible in the demo as on hardware.
	/// </remarks>
	static readonly string[] acknowledgedAtPrefixes =
	[
		"AL", "AR", "AT", "BD", "BI", "CAF", "CEA", "CF", "CM", "CP", "CRA", "CS", "CV", "D", "E",
		"FCSD", "FCSH", "FCSM", "FE", "H", "IB", "IFR", "KW", "L", "M", "NL", "PC", "PP", "R", "S",
		"SD", "SH", "SP", "ST", "TA", "TP", "V", "WM",
	];

	/// <summary>
	/// One request in flight, ever.
	/// </summary>
	/// <remarks>
	/// The real adapter is half-duplex and two overlapping requests corrupt its receive buffer. The
	/// demo enforces the same discipline so that a concurrency bug behaves identically in the
	/// emulator and on the car - a demo that quietly tolerated parallel requests would hide exactly
	/// the class of bug it is cheapest to find without hardware.
	/// </remarks>
	readonly SemaphoreSlim gate = new(1, 1);

	/// <summary>
	/// Guards the connected flag, exactly as <c>ClassicBluetoothTransport</c> guards its own.
	/// </summary>
	/// <remarks>
	/// The transition is decided under this lock and the event is raised OUTSIDE it, so a handler
	/// that calls back into the transport cannot dead-lock on it.
	/// </remarks>
	readonly Lock stateGate = new();

	readonly DemoVehicleSimulator simulator;

	/// <summary>Latency noise. Only ever touched inside <see cref="gate"/>, hence unguarded.</summary>
	readonly Random latencyJitter = new(DemoVehicleSimulator.DefaultRandomSeed);

	/// <summary>The active ATCRA filter, or null when there is none. ATZ clears it.</summary>
	string? receiveFilter;

	/// <summary>The last non-empty request, so that a bare CR repeats it like the real adapter.</summary>
	string lastRequest = string.Empty;

	/// <summary>True once mode 04 has wiped the fault memory. Reset by a new connection.</summary>
	bool faultMemoryCleared;

	/// <summary>
	/// Backing field for <see cref="IsConnected"/>.
	/// </summary>
	/// <remarks>
	/// Volatile, like the hardware transport's: the flag is read by callers on any thread while the
	/// connect and disconnect paths write it under <see cref="stateGate"/>, and a non-volatile field
	/// read outside a lock may legally be served from a register that predates the write.
	/// </remarks>
	volatile bool connected;

	bool disposed;

	public DemoTransport()
		: this(new DemoVehicleSimulator())
	{
	}

	/// <param name="simulator">The value source. Injectable so a demo screen can share one.</param>
	/// <param name="description">Overrides the connection screen label.</param>
	public DemoTransport(DemoVehicleSimulator simulator, string? description = null)
	{
		ArgumentNullException.ThrowIfNull(simulator);

		this.simulator = simulator;
		Description = description ?? DefaultDescription;
	}

	public bool IsConnected => connected;

	/// <inheritdoc />
	public string? Description { get; }

	/// <summary>The simulated car, exposed so a demo screen can show what it is doing.</summary>
	public DemoVehicleSimulator Simulator => simulator;

	public event EventHandler<bool>? ConnectionStateChanged;

	/// <inheritdoc />
	public async Task ConnectAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		if (IsConnected)
		{
			return;
		}

		// Pairing is already done in demo mode, but opening the RFCOMM channel takes a moment on a
		// real phone and the connection screen's progress should not flash past.
		await Task.Delay(connectLatencyMilliseconds, cancellationToken).ConfigureAwait(false);

		// Every demo session starts with a cold engine and an untouched fault memory, so a recorded
		// walkthrough is reproducible from the first frame.
		simulator.Restart();
		faultMemoryCleared = false;
		receiveFilter = null;
		lastRequest = string.Empty;

		SetConnected(true);
	}

	/// <inheritdoc />
	public Task DisconnectAsync(CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		SetConnected(false);

		// Deliberately not async: there is nothing to await, and an empty async method is a CS1998
		// error in this repository.
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public async Task<string> SendAsync(string command, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(command);
		ObjectDisposedException.ThrowIf(disposed, this);
		cancellationToken.ThrowIfCancellationRequested();

		if (!IsConnected)
		{
			throw new InvalidOperationException(
				"The demo transport is not connected. Call ConnectAsync before sending commands.");
		}

		await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var request = Normalize(command);

			// The delay is inside the gate on purpose: it is the wire time of THIS exchange, and
			// paying it outside would let the app appear to poll faster than the adapter can answer.
			await Task.Delay(LatencyFor(request), cancellationToken).ConfigureAwait(false);
			return Respond(request);
		}
		finally
		{
			// try/finally rather than a using-scope: an exception must still hand the gate back, or
			// the session dead-locks on the very next request.
			gate.Release();
		}
	}

	public void Dispose()
	{
		Dispose(disposing: true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	/// Strips the framing and normalises spacing and case.
	/// </summary>
	/// <remarks>
	/// The caller owns the terminator (see <see cref="IObdTransport.SendAsync"/>), so what arrives
	/// here ends in a bare CR. The adapter itself ignores spacing and case, so the demo must too:
	/// "01 0C", "010c" and "010C" are one and the same request.
	/// </remarks>
	static string Normalize(string command)
	{
		var text = new StringBuilder(command.Length);
		foreach (var character in command)
		{
			if (!char.IsWhiteSpace(character))
			{
				text.Append(char.ToUpperInvariant(character));
			}
		}

		return text.ToString();
	}

	/// <summary>Joins bytes the way the bench log prints them: two upper case nibbles, space separated.</summary>
	static string Hex(params byte[] bytes)
	{
		var text = new StringBuilder(bytes.Length * 3);
		foreach (var value in bytes)
		{
			if (text.Length > 0)
			{
				text.Append(' ');
			}

			text.Append(value.ToString("X2", CultureInfo.InvariantCulture));
		}

		return text.ToString();
	}

	/// <summary>Builds "41 05 6A": the positive mode echo, the PID echo and the payload.</summary>
	static string DataFrame(byte mode, byte pid, params byte[] payload)
	{
		var bytes = new byte[payload.Length + 2];
		bytes[0] = (byte)(mode + 0x40);
		bytes[1] = pid;
		payload.CopyTo(bytes, 2);
		return Hex(bytes);
	}

	/// <summary>Rounds and clamps a physical value into the single byte the standard gives it.</summary>
	static byte Saturate(double value) =>
		(byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0.0, 255.0);

	/// <summary>Inverse of A*100/255, the standard percentage byte.</summary>
	static byte PercentByte(double percent) => Saturate(percent * 255.0 / 100.0);

	/// <summary>Inverse of A-40, the standard one-byte temperature.</summary>
	static byte TemperatureByte(double celsius) => Saturate(celsius + 40.0);

	/// <summary>Inverse of 256A+B, the standard 16 bit word, most significant byte first.</summary>
	static byte[] WordBytes(double value)
	{
		var raw = (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0.0, 65535.0);
		return [(byte)(raw >> 8), (byte)(raw & 0xFF)];
	}

	/// <summary>
	/// Encodes a mode 09 answer as real ISO-TP frames.
	/// </summary>
	/// <remarks>
	/// A CAN frame carries eight bytes, one of which is the PCI byte, so a VIN (20 bytes with its
	/// echo) can only arrive as a FIRST FRAME - 0x1L LL, where the twelve low bits are the total
	/// length - followed by CONSECUTIVE FRAMES numbered 0x21, 0x22, ... The last frame is padded to
	/// the full eight bytes, exactly like a real ECU pads it, and the declared length is what tells
	/// the parser where the padding starts. Reproducing this instead of printing one long line is the
	/// point: it is the only way the demo exercises the multi-frame reassembly the real car needs.
	/// </remarks>
	static string IsoTpFrames(byte[] payload)
	{
		if (payload.Length <= 7)
		{
			return Hex(payload);
		}

		var lines = new List<string>();
		var first = new byte[8];
		first[0] = (byte)(0x10 | ((payload.Length >> 8) & 0x0F));
		first[1] = (byte)(payload.Length & 0xFF);
		Array.Copy(payload, 0, first, 2, 6);
		lines.Add(Hex(first));

		var offset = 6;
		var sequence = 1;
		while (offset < payload.Length)
		{
			var take = Math.Min(7, payload.Length - offset);
			var frame = new byte[8];

			// The sequence counter wraps at 0x2F back to 0x20; it is a counter, never data.
			frame[0] = (byte)(0x20 | (sequence & 0x0F));
			Array.Copy(payload, offset, frame, 1, take);
			lines.Add(Hex(frame));

			offset += take;
			sequence++;
		}

		return string.Join(lineSeparator, lines);
	}

	/// <summary>Builds "49 02 01 &lt;ascii&gt;": the mode 09 answer with its data item count.</summary>
	static byte[] VehicleInfoPayload(byte pid, string text)
	{
		var ascii = Encoding.ASCII.GetBytes(text);
		var payload = new byte[ascii.Length + 3];
		payload[0] = 0x49;
		payload[1] = pid;

		// The byte after the echo is the NUMBER OF DATA ITEMS, not text. One VIN, one calibration id.
		payload[2] = 0x01;
		ascii.CopyTo(payload, 3);
		return payload;
	}

	/// <summary>
	/// Builds a mode 03 / 07 / 0A answer: the positive echo, the CAN code count, then the code pairs.
	/// </summary>
	static string DtcFrame(byte mode, byte[] codeBytes)
	{
		var bytes = new byte[codeBytes.Length + 2];
		bytes[0] = (byte)(mode + 0x40);
		bytes[1] = (byte)(codeBytes.Length / 2);
		codeBytes.CopyTo(bytes, 2);
		return Hex(bytes);
	}

	static bool TryParseHexByte(string text, int offset, out byte value)
	{
		value = 0;
		return offset + 2 <= text.Length
			&& byte.TryParse(
				text.AsSpan(offset, 2),
				NumberStyles.HexNumber,
				CultureInfo.InvariantCulture,
				out value);
	}

	/// <summary>How long this particular exchange takes on the wire.</summary>
	TimeSpan LatencyFor(string request)
	{
		if (request.Equals("ATZ", StringComparison.Ordinal) || request.Equals("ATWS", StringComparison.Ordinal))
		{
			// A reset reboots the adapter's firmware, which is an order of magnitude slower.
			return TimeSpan.FromMilliseconds(resetLatencyMilliseconds);
		}

		var spread = latencyJitter.Next(-requestLatencyJitterMilliseconds, requestLatencyJitterMilliseconds + 1);
		return TimeSpan.FromMilliseconds(requestLatencyMilliseconds + spread);
	}

	/// <summary>Turns one normalised request into the text the adapter would print before the prompt.</summary>
	string Respond(string request)
	{
		if (request.Length == 0)
		{
			// A bare CR makes a real ELM327 REPEAT the previous command. Reproducing it is what makes
			// the "never append a second terminator" rule observable without hardware: a transport
			// that helpfully added its own CR would silently double every request.
			request = lastRequest;
			if (request.Length == 0)
			{
				return unknownCommandAnswer;
			}
		}

		lastRequest = request;

		return request.StartsWith("AT", StringComparison.Ordinal)
			? RespondToAt(request[2..])
			: RespondToObd(request);
	}

	/// <summary>Answers adapter housekeeping. <paramref name="command"/> has the "AT" already removed.</summary>
	string RespondToAt(string command)
	{
		switch (command)
		{
			case "Z":
			case "WS":
				// ATZ resets EVERYTHING - echo, linefeeds, headers, ATSH, ATCRA and the protocol - so
				// the stale receive filter has to go with it, exactly as on the bench.
				receiveFilter = null;
				return adapterBanner;

			case "I":
				return adapterBanner;

			case "@1":
				return "OBDII to RS232 Interpreter";

			case "DPN":
				return protocolNumberAnswer;

			case "DP":
				return protocolNameAnswer;

			case "RV":
				// Measured by the ADAPTER on its own supply pin, not read from an ECU - which is why
				// it works on this car even though PID 42 does not.
				return simulator.Sample().BatteryVolts.ToString("0.0", CultureInfo.InvariantCulture) + "V";

			default:
				break;
		}

		if (command.StartsWith("CRA", StringComparison.Ordinal))
		{
			// A BARE "ATCRA" clears the filter; "ATCRA 7E9" sets one. Getting this backwards is the
			// bug that makes every following 01xx look like NO DATA.
			var argument = command[3..];
			receiveFilter = argument.Length == 0 ? null : argument;
			return okAnswer;
		}

		foreach (var prefix in acknowledgedAtPrefixes)
		{
			if (command.StartsWith(prefix, StringComparison.Ordinal))
			{
				return okAnswer;
			}
		}

		return unknownCommandAnswer;
	}

	/// <summary>Answers an OBD request: mode 01 live data, 03/07/0A codes, 04 clear, 09 information.</summary>
	string RespondToObd(string request)
	{
		if (!TryParseHexByte(request, 0, out var mode))
		{
			return unknownCommandAnswer;
		}

		if (receiveFilter is not null
			&& !receiveFilter.Equals(engineEcuHeader, StringComparison.Ordinal))
		{
			// The engine ECU answers from 7E8; a filter pointed anywhere else simply drops its frames
			// and the adapter times out into "NO DATA" while the bus is perfectly alive.
			return noDataAnswer;
		}

		var hasPid = TryParseHexByte(request, 2, out var pid);
		return mode switch
		{
			0x01 when hasPid => RespondToLiveData(pid),
			0x03 => faultMemoryCleared ? DtcFrame(0x03, []) : DtcFrame(0x03, storedDtcBytes),
			0x04 => ClearFaultMemory(),
			0x07 => faultMemoryCleared ? DtcFrame(0x07, []) : DtcFrame(0x07, pendingDtcBytes),
			0x09 when hasPid => RespondToVehicleInfo(pid),

			// Permanent codes survive a mode 04 clear by definition - this car simply has none, and
			// an empty list is a perfectly good answer, not a failure.
			0x0A => DtcFrame(0x0A, []),

			// Freeze frame (02) and the on-board test modes (05, 06, 08) are not supported by the
			// bench car, and neither are the modes above 0A.
			_ => noDataAnswer,
		};
	}

	/// <summary>Mode 01. Everything the bench car supports, and "NO DATA" for everything it does not.</summary>
	string RespondToLiveData(byte pid)
	{
		switch (pid)
		{
			case 0x00:
				return supportedPids00Answer;

			case 0x20:
				return supportedPids20Answer;

			case 0x01:
				return MonitorStatusFrame();

			case 0x1C:
				// 6 = EOBD, which is what a European car answers.
				return DataFrame(0x01, 0x1C, 0x06);

			case 0x21:
				// Distance travelled with the MIL on. Meaningless once the memory has been cleared.
				return DataFrame(0x01, 0x21, WordBytes(faultMemoryCleared ? 0 : 137));

			default:
				break;
		}

		// Only the genuinely live parameters need the simulator; the static ones above are answered
		// without sampling it at all.
		var sample = simulator.Sample();
		return pid switch
		{
			0x04 => DataFrame(0x01, 0x04, PercentByte(sample.EngineLoadPercent)),
			0x05 => DataFrame(0x01, 0x05, TemperatureByte(sample.CoolantC)),
			0x0B => DataFrame(0x01, 0x0B, Saturate(sample.IntakeManifoldKpa)),

			// (256A+B)/4: the raw word is FOUR times the rpm. Forgetting the factor is the single
			// most common OBD bug, and encoding it here keeps the demo honest about it.
			0x0C => DataFrame(0x01, 0x0C, WordBytes(sample.Rpm * 4.0)),
			0x0D => DataFrame(0x01, 0x0D, Saturate(sample.SpeedKmh)),
			0x0F => DataFrame(0x01, 0x0F, TemperatureByte(sample.IntakeAirC)),
			0x10 => DataFrame(0x01, 0x10, WordBytes(sample.MafGramsPerSecond * 100.0)),
			0x11 => DataFrame(0x01, 0x11, PercentByte(sample.ThrottlePercent)),
			0x23 => DataFrame(0x01, 0x23, WordBytes(sample.FuelRailGaugeKpa / 10.0)),
			0x30 => DataFrame(0x01, 0x30, Saturate(sample.WarmUpsSinceCodesCleared)),
			0x31 => DataFrame(0x01, 0x31, WordBytes(sample.DistanceSinceCodesClearedKm)),

			// Everything else - 2F (fuel level), 42 (module voltage) and 5C (oil temperature) very
			// much included. The Espace does not have them, and a dashboard that renders an empty
			// tile for an unsupported parameter is exactly the bug this demo is meant to expose.
			_ => noDataAnswer,
		};
	}

	/// <summary>
	/// PID 01: the four byte monitor status bitfield, i.e. the MIL flag, the stored code count and
	/// the readiness matrix.
	/// </summary>
	/// <remarks>
	/// Byte A is the MIL in bit 7 plus the number of stored codes in bits 0-6, so the lamp and the
	/// count move together with the fault memory. After a clear the readiness monitors go back to
	/// "not complete", which is what a real ECU reports until the drive cycle has run again.
	/// </remarks>
	string MonitorStatusFrame() => faultMemoryCleared
		? DataFrame(0x01, 0x01, 0x00, 0x07, 0x00, 0x00)
		: DataFrame(0x01, 0x01, (byte)(0x80 | (storedDtcBytes.Length / 2)), 0x07, 0x65, 0x04);

	/// <summary>Mode 04: wipes the stored and pending codes, the MIL and the "since cleared" counters.</summary>
	string ClearFaultMemory()
	{
		faultMemoryCleared = true;
		simulator.ResetSinceClearedCounters();
		return clearAcknowledgedAnswer;
	}

	/// <summary>Mode 09: the support bitmap, the message counts, the VIN and the calibration id.</summary>
	static string RespondToVehicleInfo(byte pid) => pid switch
	{
		0x00 => supportedVehicleInfoAnswer,

		// PID 01 and 03 are the message COUNTS of the VIN and the calibration id: one each.
		0x01 => DataFrame(0x09, 0x01, 0x01),
		0x02 => IsoTpFrames(VehicleInfoPayload(0x02, DemoVin)),
		0x03 => DataFrame(0x09, 0x03, 0x01),
		0x04 => IsoTpFrames(VehicleInfoPayload(0x04, DemoCalibrationId)),
		_ => noDataAnswer,
	};

	/// <summary>
	/// Applies the transition under <see cref="stateGate"/> and returns what is left to announce.
	/// </summary>
	/// <returns>The new state when it really changed, or null when there was nothing to change.</returns>
	bool? ApplyConnectedState(bool value)
	{
		lock (stateGate)
		{
			if (connected == value)
			{
				return null;
			}

			connected = value;
			return value;
		}
	}

	/// <summary>
	/// Raises <see cref="ConnectionStateChanged"/> for a transition, once.
	/// </summary>
	/// <remarks>
	/// Call it with NEITHER <see cref="gate"/> NOR <see cref="stateGate"/> held. Handlers run
	/// synchronously on whatever thread noticed, and the session layer's handler starts a reconnect
	/// - which connects, which takes the gate. Announcing from inside the gate would dead-lock on a
	/// semaphore that is not re-entrant.
	/// </remarks>
	void Announce(bool? transition)
	{
		if (transition is { } value)
		{
			ConnectionStateChanged?.Invoke(this, value);
		}
	}

	/// <summary>Applies and announces in one step. Only for callers that hold no gate.</summary>
	void SetConnected(bool value) => Announce(ApplyConnectedState(value));

	void Dispose(bool disposing)
	{
		if (disposed)
		{
			return;
		}

		// Marked dead FIRST: a caller that is about to send bounces off ObjectDisposedException at
		// the door instead of ending up inside a gate that is about to be destroyed.
		disposed = true;
		if (!disposing)
		{
			return;
		}

		// The UI still deserves to be told the pipe is gone, exactly as a dropped socket would.
		SetConnected(false);

		// Taking the gate is how we prove nobody is inside it; it is never released again, because
		// the object is dead. Disposing a semaphore under a request that is still in flight makes
		// THAT request's finally throw ObjectDisposedException and hides whatever really happened.
		if (gate.Wait(TimeSpan.Zero))
		{
			gate.Dispose();
			return;
		}

		Debug.WriteLine(
			"DemoTransport: a request was still in flight at Dispose; "
			+ "the gate is left to the GC rather than disposed under its owner.");
	}
}
