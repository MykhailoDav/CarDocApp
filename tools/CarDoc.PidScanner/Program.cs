using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Text;
using CarDoc.Core.Obd;
using CarDoc.Core.Oem;
using CarDoc.Core.Vehicles;

namespace CarDoc.PidScanner;

/// <summary>
/// Hunts for undocumented manufacturer parameters on a live car: it asks every module in turn for
/// every identifier in a window and writes down what came back.
/// </summary>
/// <remarks>
/// Doing this by hand in a terminal takes hours. The tool also earns its keep a second way: it is a
/// plain console application that references CarDoc.Core directly, so the day Core picks up a MAUI
/// or Android dependency, this project stops building and the layering violation is caught at once.
/// <para>
/// Everything protocol related is Core's: the AT handshake comes from
/// <see cref="Elm327Initializer"/> through <see cref="Elm327Connection"/>, the ECU probe from
/// <see cref="UdsClient"/>, the frame parsing from <see cref="ObdResponseParser"/>. The only thing
/// this project owns is the desktop transport and the command line.
/// </para>
/// </remarks>
static class Program
{
	const int exitSuccess = 0;
	const int exitBadArguments = 1;
	const int exitPortUnavailable = 2;
	const int exitInitializationFailed = 3;

	/// <summary>Not in the original four: an unexpected failure mid scan is none of the other three.</summary>
	const int exitScanFailed = 4;

	/// <summary>A BARE ATCRA - no argument - is what CLEARS the receive filter again.</summary>
	const string clearReceiveFilterCommand = "ATCRA";

	/// <summary>
	/// The default FUNCTIONAL request header for 11 bit CAN: "all ECUs, answer this".
	/// </summary>
	/// <remarks>
	/// ATCRA is only half of the cleanup. ATSH sets the TRANSMIT header and is just as sticky, so a
	/// tool that swept 7E1 and exited leaves the adapter still addressing the gearbox: the next
	/// session's 0100 then goes to one module physically instead of to the whole bus.
	/// 7DF is the narrowest fix that works. ATD ("set all to defaults") would also do it, but it
	/// would undo ATE0/ATL0/ATS0/ATH1 as well and hand the next user an echoing adapter; ATZ would
	/// additionally reboot the firmware and throw away the protocol that was just detected, buying
	/// another multi-second SEARCHING... on the next connect. Restoring exactly the one setting we
	/// changed costs one round trip and breaks nothing else.
	/// </remarks>
	const string functionalHeader11Bit = "7DF";

	/// <summary>The same, for 29 bit CAN, where the functional request address is 18DB33F1.</summary>
	const string functionalHeader29Bit = "18DB33F1";

	/// <summary>A positive answer echoes the service raised by 0x40: 0x22 comes back as 0x62.</summary>
	const byte positiveResponseOffset = 0x40;

	/// <summary>First byte of a refusal, "7F &lt;service&gt; &lt;code&gt;".</summary>
	const byte negativeResponseMarker = 0x7F;

	/// <summary>Measured on the bench adapter; used only for the "this will take about" estimate.</summary>
	const double typicalRoundTripMilliseconds = 56d;

	const int progressEveryRequests = 8;

	/// <summary>A redirected stderr gets whole lines, so it gets them far less often.</summary>
	const int progressEveryRequestsWhenRedirected = 256;

	const int progressLineWidth = 96;

	/// <summary>The adapter may already be dead during the cleanup; do not wait ten seconds for it.</summary>
	static readonly TimeSpan restoreAdapterDefaultsTimeout = TimeSpan.FromSeconds(3);

	/// <summary>
	/// The header ATSH was last pointed at, or null while the tool never touched it.
	/// </summary>
	/// <remarks>
	/// Remembered only so the cleanup knows whether it has anything to undo, and which functional
	/// address to undo it to: an 11 bit sweep goes back to 7DF, a 29 bit one to 18DB33F1.
	/// </remarks>
	static string? transmitHeaderSetByThisRun;

	/// <summary>F1 90 is the UDS VIN identifier: every real module either answers it or refuses it.</summary>
	static readonly byte[] vinIdentifier = [0xF1, 0x90];

	static async Task<int> Main(string[] args)
	{
		var parsed = ScanOptions.Parse(args);
		if (parsed.HelpRequested)
		{
			Console.Error.WriteLine(ScanOptions.UsageText);
			return exitSuccess;
		}

		if (parsed.Options is not { } options)
		{
			Console.Error.WriteLine($"CarDoc.PidScanner: {parsed.Error}");
			Console.Error.WriteLine();
			Console.Error.WriteLine(ScanOptions.UsageText);
			return exitBadArguments;
		}

		using var cancellation = new CancellationTokenSource();
		Console.CancelKeyPress += (_, eventArgs) => OnCancelKeyPress(cancellation, eventArgs);

		using var transport = new SerialObdTransport(options.PortName, options.BaudRate);
		try
		{
			Console.Error.WriteLine($"Opening {transport.Description} ...");
			await transport.ConnectAsync(cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			Console.Error.WriteLine("Cancelled before the port was open.");
			return exitSuccess;
		}
		catch (Exception exception)
		{
			ReportPortFailure(options.PortName, exception);
			return exitPortUnavailable;
		}

		await using var connection = new Elm327Connection(transport);
		connection.InitializationProgress += (_, step) => ReportInitializationStep(step);

		try
		{
			InitializationResult initialization;
			try
			{
				// Core's handshake, not one written here: ATZ first (it resets echo, headers, ATSH,
				// ATCRA and the protocol), then everything else in the order that took bench time to
				// learn. Reusing it is the whole point - a second copy of that sequence would drift.
				initialization = await connection.InitializeAsync(profile: null, cancellation.Token)
					.ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception exception)
			{
				Console.Error.WriteLine($"Handshake failed: {exception.Message}");
				return exitInitializationFailed;
			}

			if (!initialization.Success)
			{
				Console.Error.WriteLine($"Handshake failed: {initialization.FailureReason}");
				return exitInitializationFailed;
			}

			var voltage = initialization.BatteryVoltage is { } volts
				? $", {volts.ToString("0.0", CultureInfo.InvariantCulture)} V at the adapter"
				: string.Empty;
			Console.Error.WriteLine(
				$"Ready: {initialization.AdapterIdentifier ?? "(no banner)"}, protocol {initialization.Protocol.ToHumanName()}{voltage}.");

			return await RunScanAsync(connection, options, cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			Console.Error.WriteLine("Cancelled. Everything scanned so far is already in the CSV.");
			return exitSuccess;
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine($"Scan failed: {exception.Message}");
			return exitScanFailed;
		}
		finally
		{
			// ALWAYS, on every path - success, exception and Ctrl+C alike, and BOTH halves of it.
			// A leftover "ATCRA 7E9" hides the engine ECU (which answers from 7E8) and turns every
			// later standard 01xx request into an apparent NO DATA; a leftover "ATSH 7E1" is the
			// same bug from the other end, with the adapter still addressing the last swept module
			// instead of the whole bus. Both survive this process, in this tool, in the app and in
			// whatever the next person plugs in. Two round trips, and an evening of confusion saved.
			transport.ResponseTimeout = restoreAdapterDefaultsTimeout;
			await RestoreAdapterDefaultsAsync(connection).ConfigureAwait(false);
		}
	}

	/// <summary>Probes the modules, then sweeps the ones that answered.</summary>
	static async Task<int> RunScanAsync(IObdConnection connection, ScanOptions options, CancellationToken cancellationToken)
	{
		using var csv = CreateCsvWriter(options.OutputPath);
		csv?.WriteLine(ScanRow.CsvHeader);

		var responding = await ProbeEcusAsync(connection, options, csv, cancellationToken).ConfigureAwait(false);
		if (options.ProbeOnly)
		{
			Console.Error.WriteLine("--probe-only: stopping before the sweep.");
			return exitSuccess;
		}

		var targets = responding;
		if (targets.Count == 0)
		{
			if (!options.HeadersSpecified)
			{
				Console.Error.WriteLine(
					"No module answered the probe, so there is nothing to sweep. Ignition on? "
					+ "Try --headers to force addresses that ignore 22 F1 90.");
				return exitSuccess;
			}

			// A module can ignore 22 F1 90 and still answer service 21. A human who named addresses
			// explicitly meant them, so they are swept even though the probe found nothing.
			Console.Error.WriteLine("No module answered the probe; sweeping the addresses given on the command line anyway.");
			targets = options.Headers;
		}

		ReportPlan(options, targets);
		foreach (var header in targets)
		{
			await SweepHeaderAsync(connection, options, csv, header, cancellationToken).ConfigureAwait(false);
		}

		Console.Error.WriteLine($"Done. Rows written to {options.OutputPath}.");
		return exitSuccess;
	}

	/// <summary>
	/// Asks every address for the VIN identifier and records who is home.
	/// </summary>
	/// <remarks>
	/// A "7F" reply is a POSITIVE result: the module exists, understood the frame and refused this
	/// particular identifier. Only silence - "NO DATA" - means nobody lives at that address. Treating
	/// a refusal as a failure is how half a car's modules go undiscovered.
	/// The probe itself is Core's <see cref="UdsClient"/>, which already wraps each request in
	/// ATSH/ATCRA and restores the filter in its own finally block.
	/// </remarks>
	static async Task<IReadOnlyList<string>> ProbeEcusAsync(
		IObdConnection connection,
		ScanOptions options,
		TextWriter? csv,
		CancellationToken cancellationToken)
	{
		var uds = new UdsClient(connection);
		var responding = new List<string>();
		var table = new List<string>();

		Console.Error.WriteLine($"Probing {options.Headers.Count} address(es) with 22 F1 90 ...");
		foreach (var header in options.Headers)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var started = Stopwatch.GetTimestamp();
			var result = await uds
				.ReadByIdentifierAsync(header, ScanOptions.UdsService, vinIdentifier, cancellationToken)
				.ConfigureAwait(false);
			var elapsed = Stopwatch.GetElapsedTime(started);

			WriteRow(csv, ScanRow.FromResult(header, ScanOptions.UdsService, "F190", result, elapsed));
			if (result.EcuResponded)
			{
				responding.Add(header);
			}

			table.Add(FormatProbeRow(header, result, elapsed));
			await ThrottleAsync(options.RequestDelay, cancellationToken).ConfigureAwait(false);
		}

		Console.Error.WriteLine();
		Console.Error.WriteLine("  ECU   verdict     detail");
		foreach (var row in table)
		{
			Console.Error.WriteLine(row);
		}

		Console.Error.WriteLine();
		Console.Error.WriteLine(responding.Count == 0
			? "  No address answered."
			: $"  Responding: {string.Join(", ", responding)}");
		Console.Error.WriteLine();
		return responding;
	}

	/// <summary>Sweeps one module across every selected service and identifier.</summary>
	static async Task SweepHeaderAsync(
		IObdConnection connection,
		ScanOptions options,
		TextWriter? csv,
		string header,
		CancellationToken cancellationToken)
	{
		// ATSH stays in force until it is changed again or ATZ resets it, so the module is addressed
		// ONCE per sweep rather than once per identifier: at roughly 56 ms a round trip, a second
		// command per request would double the length of the scan and buy nothing.
		// The flip side of that stickiness is that it outlives the process, which is why the header
		// is remembered here and put back to the functional one in the cleanup path.
		transmitHeaderSetByThisRun = header;
		await SendHousekeepingAsync(connection, $"ATSH {header}", cancellationToken).ConfigureAwait(false);

		// Anything longer than seven bytes comes back as a multi-frame transfer, and the module only
		// keeps sending once we have given it a flow control frame. The exact ATFCSH/ATFCSD/ATFCSM
		// spelling belongs to Core's initializer, so it is asked for it instead of repeated here.
		foreach (var command in Elm327Initializer.BuildFlowControlSequence(header))
		{
			await SendHousekeepingAsync(connection, command, cancellationToken).ConfigureAwait(false);
		}

		foreach (var service in options.Services)
		{
			var (first, last) = options.RangeFor(service);
			var total = options.RequestCountFor(service);
			Console.Error.WriteLine(
				$"{header}: service {service:X2}, identifiers {ScanOptions.FormatIdentifier(service, first)}"
				+ $"-{ScanOptions.FormatIdentifier(service, last)} ({total} requests).");

			var counters = new ScanCounters();
			var done = 0;
			foreach (var identifier in options.IdentifiersFor(service))
			{
				cancellationToken.ThrowIfCancellationRequested();

				var (answer, elapsed) = await RequestAsync(connection, header, service, identifier, cancellationToken)
					.ConfigureAwait(false);
				WriteRow(csv, ScanRow.FromResult(header, service, identifier, answer, elapsed));
				counters.Count(answer.Kind);

				if (answer.Kind == UdsResultKind.Data)
				{
					// The whole reason the tool exists: something answered an identifier nobody
					// documented. Printed the moment it happens, so a scan can be watched.
					ClearProgressLine();
					Console.Error.WriteLine(
						$"  HIT  {header} {service:X2}{identifier} -> {Convert.ToHexString(answer.Data)}"
						+ $" ({answer.Data.Length} bytes)");
				}

				done++;
				ReportProgress(header, service, done, total, counters);
				await ThrottleAsync(options.RequestDelay, cancellationToken).ConfigureAwait(false);
			}

			ClearProgressLine();
			Console.Error.WriteLine(
				$"  {header} service {service:X2}: {counters.Data} answered, {counters.Refused} refused, "
				+ $"{counters.Silent} silent, {counters.Failed} failed.");
		}
	}

	/// <summary>One request, timed, with its answer classified. Never throws for a bad answer.</summary>
	static async Task<(UdsResult Answer, TimeSpan Elapsed)> RequestAsync(
		IObdConnection connection,
		string header,
		byte service,
		string identifier,
		CancellationToken cancellationToken)
	{
		var request = service.ToString("X2", CultureInfo.InvariantCulture) + identifier;
		var identifierBytes = Convert.FromHexString(identifier);
		var started = Stopwatch.GetTimestamp();
		try
		{
			var response = await connection.SendRawAsync(request, cancellationToken).ConfigureAwait(false);
			return (Classify(response.RawText, header, service, identifierBytes), Stopwatch.GetElapsedTime(started));
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception exception)
		{
			// One dead exchange - a dropped RFCOMM frame, an answer that arrived too late - is not
			// the end of a scan that may still have thousands of identifiers to go. It is recorded
			// as a transport error, which is honest: nothing was learned about this identifier.
			return (UdsResult.TransportError(header, exception.Message), Stopwatch.GetElapsedTime(started));
		}
	}

	/// <summary>
	/// Turns the adapter's text into one of the four outcomes that must never be collapsed into one.
	/// </summary>
	/// <remarks>
	/// Data: a positive answer (service + 0x40) echoing the identifier we asked for.
	/// NegativeResponse: "7F &lt;service&gt; &lt;code&gt;" - the module EXISTS and refused.
	/// NoData: the bus is alive and nobody answered this identifier.
	/// TransportError: the request never made it, so this identifier is still unknown.
	/// </remarks>
	static UdsResult Classify(string? rawText, string header, byte service, byte[] identifier)
	{
		var text = rawText ?? string.Empty;

		// Assemble a multi-frame answer FIRST: a first frame on its own starts with the PCI byte 0x10
		// and would otherwise look like the answer to a completely different request.
		var assembled = ObdResponseParser.AssembleMultiFrame(text);
		if (assembled is not null
			&& Interpret(ObdResponseParser.ParseHexBytes(assembled), header, service, identifier, text) is { } multiFrame)
		{
			return multiFrame;
		}

		foreach (var frame in ObdResponseParser.SplitFrames(text))
		{
			if (Interpret(StripSingleFramePci(frame), header, service, identifier, text) is { } single)
			{
				return single;
			}
		}

		return ObdResponseParser.IsNoData(text)
			? UdsResult.NoData(header, text)
			: UdsResult.TransportError(header, text);
	}

	/// <summary>Looks for our refusal or our positive echo inside one flat payload.</summary>
	static UdsResult? Interpret(byte[] bytes, string header, byte service, byte[] identifier, string rawText)
	{
		for (var index = 0; index < bytes.Length; index++)
		{
			if (bytes[index] == negativeResponseMarker
				&& index + 2 < bytes.Length
				&& bytes[index + 1] == service
				&& NegativeResponse.TryParse(bytes[index..], out var negative))
			{
				return UdsResult.FromNegative(negative, header, rawText);
			}

			// The identifier echo is what tells our answer apart from a stale one still in the
			// buffer, and for service 22 it is TWO bytes: 62 F1 90 ... , not 62 F1 ... .
			if (bytes[index] == (byte)(service + positiveResponseOffset) && Echoes(bytes, index + 1, identifier))
			{
				return UdsResult.FromData(bytes[(index + 1 + identifier.Length)..], header, rawText);
			}
		}

		return null;
	}

	static bool Echoes(byte[] bytes, int start, byte[] identifier)
	{
		if (start + identifier.Length > bytes.Length)
		{
			return false;
		}

		for (var index = 0; index < identifier.Length; index++)
		{
			if (bytes[start + index] != identifier[index])
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Drops the ISO-TP single frame PCI byte, which is a LENGTH and not data.
	/// </summary>
	/// <remarks>
	/// Only frames printed with their CAN header carry it (ATH1); taking exactly the declared number
	/// of bytes also throws away the 0x00 padding a CAN frame carries to its fixed length of eight.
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

	/// <summary>Sends an AT command whose answer only matters if the adapter rejected it.</summary>
	static async Task SendHousekeepingAsync(IObdConnection connection, string command, CancellationToken cancellationToken)
	{
		var response = await connection.SendRawAsync(command, cancellationToken).ConfigureAwait(false);
		if (response.RawText.Contains('?', StringComparison.Ordinal))
		{
			Console.Error.WriteLine($"  Warning: the adapter did not understand '{command}'.");
		}
	}

	/// <summary>
	/// Undoes the two sticky settings this tool changes: the receive FILTER and the transmit HEADER.
	/// </summary>
	/// <remarks>
	/// Called from a finally block, so it must never throw. Each command is sent on its own and a
	/// failure of one does not skip the other: the two settings are independent, and getting one of
	/// them back is strictly better than getting neither.
	/// </remarks>
	static async Task RestoreAdapterDefaultsAsync(IObdConnection connection)
	{
		// CancellationToken.None ON PURPOSE throughout: this has to go out even when the user
		// pressed Ctrl+C. Cancelling here is exactly the case that leaves the adapter misconfigured.
		await RestoreSettingAsync(
				connection,
				clearReceiveFilterCommand,
				"the receive filter",
				"Send a bare ATCRA")
			.ConfigureAwait(false);

		if (transmitHeaderSetByThisRun is not { } header)
		{
			// Never addressed a module - a --probe-only run, or a handshake that failed first - so
			// there is no transmit header to put back and no round trip to spend on it.
			return;
		}

		// An 11 bit sweep goes back to 7DF, a 29 bit one to 18DB33F1; the header the tool itself
		// sent decides which, because that is the addressing the adapter is currently in.
		var functional = header.Trim().Length > 3 ? functionalHeader29Bit : functionalHeader11Bit;
		var command = $"ATSH {functional}";
		await RestoreSettingAsync(connection, command, "the transmit header", $"Send '{command}'")
			.ConfigureAwait(false);
	}

	/// <summary>One cleanup command, with its failure reported instead of thrown.</summary>
	static async Task RestoreSettingAsync(
		IObdConnection connection,
		string command,
		string what,
		string advice)
	{
		try
		{
			await connection.SendRawAsync(command, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine(
				$"Warning: could not restore {what} ({exception.Message}). "
				+ $"{advice}, or power-cycle the adapter, before the next session.");
		}
	}

	static Task ThrottleAsync(TimeSpan delay, CancellationToken cancellationToken) =>
		delay > TimeSpan.Zero ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;

	static StreamWriter? CreateCsvWriter(string? path)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			return null;
		}

		// AutoFlush, because a scan that is interrupted - Ctrl+C, a dropped link, an adapter that
		// loses power when the engine cranks - must still leave behind every row it had found. The
		// cost is nothing next to 60 ms of waiting per row.
		return new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
		{
			AutoFlush = true,
		};
	}

	static void WriteRow(TextWriter? csv, ScanRow row) => csv?.WriteLine(row.ToCsvLine());

	static void ReportPlan(ScanOptions options, IReadOnlyList<string> targets)
	{
		var perModule = options.Services.Sum(options.RequestCountFor);
		var total = perModule * targets.Count;
		var estimate = TimeSpan.FromMilliseconds(
			total * (options.RequestDelay.TotalMilliseconds + typicalRoundTripMilliseconds));
		Console.Error.WriteLine(
			$"Sweeping {targets.Count} module(s) x {perModule} identifiers = {total} requests, "
			+ $"about {FormatDuration(estimate)}. Ctrl+C stops cleanly.");
		Console.Error.WriteLine();
	}

	static void ReportProgress(string header, byte service, int done, int total, ScanCounters counters)
	{
		var every = Console.IsErrorRedirected ? progressEveryRequestsWhenRedirected : progressEveryRequests;
		if (done % every != 0 && done != total)
		{
			return;
		}

		var line = $"  {header} service {service:X2}  {done}/{total}  data {counters.Data}"
			+ $"  refused {counters.Refused}  silent {counters.Silent}  failed {counters.Failed}";
		if (Console.IsErrorRedirected)
		{
			Console.Error.WriteLine(line);
			return;
		}

		// A carriage return, not a newline: on a terminal the counter rewrites itself in place
		// instead of scrolling a thousand lines past the hits that actually matter.
		Console.Error.Write($"\r{line.PadRight(progressLineWidth)}");
	}

	static void ClearProgressLine()
	{
		if (!Console.IsErrorRedirected)
		{
			Console.Error.Write($"\r{new string(' ', progressLineWidth)}\r");
		}
	}

	static void ReportInitializationStep(InitializationStep step)
	{
		var answer = step.Response is null ? "(nothing)" : AdapterText.Flatten(step.Response);
		Console.Error.WriteLine(
			$"  {(step.Success ? "ok  " : "FAIL")} {step.Command,-6} {step.Duration.TotalMilliseconds,6:F0} ms  {answer}");
	}

	static string FormatProbeRow(string header, UdsResult result, TimeSpan elapsed)
	{
		var detail = result.Kind switch
		{
			UdsResultKind.Data =>
				$"answered    {result.Data.Length} bytes: {Convert.ToHexString(result.Data)}",
			UdsResultKind.NegativeResponse when result.Negative is { } negative =>
				$"answered    refused 0x{negative.Code:X2} - {negative.Description}",
			UdsResultKind.NegativeResponse =>
				"answered    refused",
			UdsResultKind.NoData =>
				"silent      nothing lives at this address",
			_ =>
				$"failed      the request never reached the bus: {AdapterText.Flatten(result.RawText)}",
		};

		return $"  {header}   {detail}  [{elapsed.TotalMilliseconds:F0} ms]";
	}

	static string FormatDuration(TimeSpan duration) => duration.TotalMinutes >= 1d
		? $"{duration.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min"
		: $"{duration.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s";

	static void ReportPortFailure(string portName, Exception exception)
	{
		Console.Error.WriteLine($"Could not open {portName}: {exception.Message}");

		var ports = SerialPort.GetPortNames();
		if (ports.Length > 0)
		{
			Console.Error.WriteLine($"Serial devices on this machine: {string.Join(", ", ports)}");
		}

		Console.Error.WriteLine(
			"Pair the adapter first (macOS: System Settings > Bluetooth, device \"OBDII\", PIN 1234), "
			+ "then look for /dev/tty.OBDII-* . A busy port usually means another session is still open.");
	}

	static void OnCancelKeyPress(CancellationTokenSource cancellation, ConsoleCancelEventArgs eventArgs)
	{
		try
		{
			if (cancellation.IsCancellationRequested)
			{
				// Second Ctrl+C: leave Cancel false so the runtime really does kill us. Somebody
				// waiting on a wedged adapter must always have a way out.
				return;
			}

			// Cancel = true means "do NOT terminate here". The scan has to unwind through its finally
			// blocks, because that is where the bare ATCRA goes out; killing the process instead
			// leaves the filter set, and the next session reads NO DATA for every standard PID.
			eventArgs.Cancel = true;
			Console.Error.WriteLine();
			Console.Error.WriteLine("Ctrl+C: finishing the current request, then restoring the receive filter ...");
			cancellation.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// The scan already finished and tore the source down; there is nothing left to cancel.
		}
	}
}

/// <summary>
/// Turns adapter text into a single line.
/// </summary>
/// <remarks>
/// An ELM327 answer is a terminal session, not a protocol: it is full of CR, LF and spacing that
/// depend on the AT settings in force. A console message wants one line of it, and a CSV cell needs
/// one line of it - a stray CR there would split the row in two and shift every later column.
/// </remarks>
static class AdapterText
{
	public static string Flatten(string? text) =>
		string.Join(' ', (text ?? string.Empty).Split(
			[' ', '\t', '\r', '\n'],
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

/// <summary>Running tally of one sweep, for the progress line and the per-service summary.</summary>
sealed class ScanCounters
{
	/// <summary>Positive answers: the identifiers worth looking at.</summary>
	public int Data { get; private set; }

	/// <summary>7F refusals. Normal and expected - it is how a module says "I do not know that one".</summary>
	public int Refused { get; private set; }

	/// <summary>NO DATA: nobody answered at all.</summary>
	public int Silent { get; private set; }

	/// <summary>The request never reached the bus, so the identifier is still unknown.</summary>
	public int Failed { get; private set; }

	public void Count(UdsResultKind kind)
	{
		switch (kind)
		{
			case UdsResultKind.Data:
				Data++;
				break;

			case UdsResultKind.NegativeResponse:
				Refused++;
				break;

			case UdsResultKind.NoData:
				Silent++;
				break;

			default:
				Failed++;
				break;
		}
	}
}

/// <summary>
/// One request as it will appear in the CSV: one row per request, answered or not.
/// </summary>
/// <remarks>
/// The silent and refused rows are not noise to be filtered out - they are the evidence that an
/// identifier was actually tried, which is what stops the next person from sweeping it again.
/// </remarks>
sealed record ScanRow(
	string Header,
	byte Service,
	string Pid,
	UdsResultKind Kind,
	byte? NegativeCode,
	string? NegativeDescription,
	int ByteCount,
	string PayloadHex,
	double ResponseMilliseconds,
	string RawText)
{
	public static string CsvHeader =>
		"header,service,pid,kind,negativeCode,negativeDescription,byteCount,payloadHex,responseMs,rawResponse";

	public static ScanRow FromResult(string header, byte service, string pid, UdsResult result, TimeSpan elapsed) =>
		new(
			header,
			service,
			pid,
			result.Kind,
			result.Negative?.Code,
			result.Negative?.Description,
			result.Data.Length,
			Convert.ToHexString(result.Data),
			elapsed.TotalMilliseconds,
			result.RawText);

	public string ToCsvLine()
	{
		string[] fields =
		[
			Escape(Header),
			Escape(Service.ToString("X2", CultureInfo.InvariantCulture)),
			Escape(Pid),
			Escape(Kind.ToString()),
			Escape(NegativeCode is { } code ? code.ToString("X2", CultureInfo.InvariantCulture) : string.Empty),
			Escape(NegativeDescription),
			Escape(ByteCount.ToString(CultureInfo.InvariantCulture)),
			Escape(PayloadHex),
			Escape(ResponseMilliseconds.ToString("F1", CultureInfo.InvariantCulture)),
			Escape(RawText),
		];

		return string.Join(',', fields);
	}

	/// <summary>
	/// One CSV cell. Adapter text is full of CR and LF, which would otherwise break the row in two.
	/// </summary>
	static string Escape(string? value)
	{
		var text = AdapterText.Flatten(value);

		if (!text.Contains(',', StringComparison.Ordinal) && !text.Contains('"', StringComparison.Ordinal))
		{
			return text;
		}

		// RFC 4180: wrap the cell in quotes and double any quote inside it.
		var doubled = text.Replace("\"", "\"\"", StringComparison.Ordinal);
		return $"\"{doubled}\"";
	}
}
