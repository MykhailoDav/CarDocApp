using System.Diagnostics;
using System.Globalization;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Obd;

/// <summary>
/// Builds - and optionally runs - the ELM327 handshake as a plain ordered list of AT commands.
/// </summary>
/// <remarks>
/// The builder is deliberately transport free. The ORDER of the handshake is the part that is easy to
/// get wrong and expensive to debug on a car, so it is expressed as pure data that a unit test can
/// assert on without hardware, without Bluetooth and without timing.
/// Two orderings here are not negotiable:
/// ATZ comes FIRST, because it resets everything - echo, linefeeds, headers, ATSH, ATCRA and the
/// selected protocol - so any setting applied before it is silently thrown away;
/// a receive filter is ALWAYS cleared with a bare ATCRA at the end of an addressed exchange, because
/// a leftover "ATCRA 7E9" hides the engine ECU (which answers from 7E8) and turns every following
/// 01xx request into an apparent NO DATA even though the bus is perfectly alive.
/// A third ordering joined them after the ATDPN bug: on an auto-detecting handshake ATDPN comes
/// AFTER the first OBD request, never before it - see <see cref="BuildInitializationSequence"/>.
/// </remarks>
public static class Elm327Initializer
{
	/// <summary>Reset. Must be first: it wipes echo, linefeeds, headers, ATSH, ATCRA and the protocol.</summary>
	const string reset = "ATZ";

	/// <summary>Echo off, so an answer no longer starts with a copy of the request.</summary>
	const string echoOff = "ATE0";

	/// <summary>Linefeeds off: the adapter then separates lines with a bare CR, like its commands.</summary>
	const string linefeedsOff = "ATL0";

	/// <summary>Spaces off, which roughly halves the bytes that have to travel over SPP.</summary>
	const string spacesOff = "ATS0";

	/// <summary>Headers on. Multi-frame and multi-ECU answers are unreadable without them.</summary>
	const string headersOn = "ATH1";

	/// <summary>
	/// ARMS automatic protocol detection. It does NOT search - the first OBD request does.
	/// </summary>
	/// <remarks>
	/// This is the command that costs the SEARCHING... wait, but it does not pay for it itself: an
	/// ELM327 answers ATSP0 with a plain "OK" in a millisecond and only then, on the next OBD
	/// request, walks the protocols until one answers. That is why the multi-second delay of a cold
	/// connection is billed to 0100 and not to ATSP0.
	/// </remarks>
	const string autoProtocol = "ATSP0";

	/// <summary>
	/// "Describe protocol by number": the digit we persist into the vehicle profile.
	/// </summary>
	/// <remarks>
	/// It reports what the adapter currently KNOWS, so on an auto-detecting handshake it is only
	/// worth asking once a search has actually run - i.e. after the first OBD request. Before that
	/// it answers "A0" and tells us nothing. See <see cref="BuildInitializationSequence"/>.
	/// </remarks>
	const string describeProtocolNumber = "ATDPN";

	/// <summary>Battery voltage measured by the ADAPTER itself, not read from an ECU.</summary>
	const string readVoltage = "ATRV";

	/// <summary>Mode 01 support bitmap. The cheapest possible proof that an ECU is actually talking.</summary>
	const string supportedPidsProbe = "0100";

	/// <summary>A BARE ATCRA - no argument - is what CLEARS the receive filter again.</summary>
	const string clearReceiveFilter = "ATCRA";

	/// <summary>
	/// ATZ reboots the adapter. It answers its banner before the prompt, but the firmware needs a
	/// short moment afterwards before it reliably accepts the next command, so we do not race it.
	/// </summary>
	static readonly TimeSpan resetSettleDelay = TimeSpan.FromMilliseconds(250);

	/// <summary>
	/// The ordered AT sequence for a car we either know (forced protocol) or do not (auto detection).
	/// </summary>
	/// <param name="profile">
	/// The stored profile, or null for a car we have never talked to. A profile whose protocol is
	/// still <see cref="ObdProtocol.Auto"/> counts as unknown.
	/// </param>
	/// <remarks>
	/// The two cases differ in ATSP0 versus ATSPn, and - this is the part that is easy to "tidy"
	/// back into a bug - in WHERE ATDPN sits. ATDPN is asked in both cases: for an unknown car it is
	/// the answer we persist, for a known car it confirms that the forced digit really took.
	/// <para>
	/// DO NOT MOVE ATDPN BACK IN FRONT OF 0100 ON THE AUTO-DETECTING PATH. ATSP0 only ARMS
	/// automatic detection; the search itself happens on the FIRST OBD REQUEST, which here is 0100.
	/// An ATDPN issued before that request therefore answers "A0" - 'A' for automatic, '0' for
	/// "nothing determined yet" - which <see cref="ObdProtocolExtensions.TryParseDpn"/> resolves to
	/// <see cref="ObdProtocol.Auto"/>. <see cref="RunAsync"/> then records a FAILED step, the
	/// profile stores no protocol, and every later connection pays the multi-second SEARCHING...
	/// cost all over again - silently, because the handshake still "succeeds". Asked after 0100 the
	/// same adapter answers "A8" on the bench Espace, and that digit is the whole point of storing a
	/// profile at all.
	/// </para>
	/// <para>
	/// The forced path has no such constraint: ATSPn tells the adapter the answer, so ATDPN is
	/// decided the moment the command is accepted and stays where it reads best - right next to the
	/// ATSPn it is confirming, and early enough that a stale stored digit is caught before we spend
	/// a request on the car.
	/// </para>
	/// </remarks>
	public static IReadOnlyList<string> BuildInitializationSequence(VehicleProfile? profile)
	{
		if (profile is { Protocol: not ObdProtocol.Auto })
		{
			// KNOWN car: the digit is forced, ATDPN merely confirms it.
			return
			[
				reset,
				echoOff,
				linefeedsOff,
				spacesOff,
				headersOn,
				profile.Protocol.ToSetProtocolCommand(),
				describeProtocolNumber,
				readVoltage,
				supportedPidsProbe,
			];
		}

		// UNKNOWN car: arm detection, then MAKE the adapter search by asking the car something, and
		// only then ask what it found. ATDPN is last for that reason and no other.
		return
		[
			reset,
			echoOff,
			linefeedsOff,
			spacesOff,
			headersOn,
			autoProtocol,
			readVoltage,
			supportedPidsProbe,
			describeProtocolNumber,
		];
	}

	/// <summary>
	/// Wraps manufacturer specific commands with ECU addressing and always restores the filter.
	/// </summary>
	/// <param name="ecuHeader">The ECU to talk to, e.g. "7E1". Case and spacing are normalised.</param>
	/// <param name="commands">The commands to run while that ECU is addressed.</param>
	/// <remarks>
	/// The trailing BARE ATCRA is the whole point of this helper. Forgetting it is the bug that makes
	/// every subsequent 01xx request look like NO DATA: an "ATCRA 7E9" set while probing the gearbox
	/// keeps filtering out the engine ECU on 7E8 long after the OEM screen is closed. It is therefore
	/// appended unconditionally - including when the caller already set a filter of its own, which is
	/// exactly the case that needs undoing.
	/// </remarks>
	public static IReadOnlyList<string> BuildAddressedSequence(string ecuHeader, IEnumerable<string> commands)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(ecuHeader);
		if (commands is null)
		{
			throw new ArgumentNullException(nameof(commands));
		}

		List<string> sequence = [$"ATSH {NormalizeHeader(ecuHeader)}"];
		foreach (var command in commands)
		{
			var sanitized = command is null ? string.Empty : Sanitize(command);
			if (sanitized.Length > 0)
			{
				sequence.Add(sanitized);
			}
		}

		sequence.Add(clearReceiveFilter);
		return sequence;
	}

	/// <summary>
	/// The ISO-TP flow control setup, needed for any answer longer than seven bytes.
	/// </summary>
	/// <param name="ecuHeader">The ECU whose multi-frame answers we are about to receive.</param>
	/// <remarks>
	/// A CAN frame carries eight bytes, one of which is the PCI byte, so anything longer arrives as a
	/// first frame plus consecutive frames - and the sender waits for a flow control frame from us
	/// before it sends them. ATFCSD 30 00 00 is "clear to send, no block limit, no separation time"
	/// and ATFCSM 1 tells the adapter to use our data instead of its own defaults.
	/// </remarks>
	public static IReadOnlyList<string> BuildFlowControlSequence(string ecuHeader)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(ecuHeader);

		return
		[
			$"ATFCSH {NormalizeHeader(ecuHeader)}",
			"ATFCSD 30 00 00",
			"ATFCSM 1",
		];
	}

	/// <summary>
	/// Runs <see cref="BuildInitializationSequence"/> over a transport and reports every step.
	/// </summary>
	/// <param name="transport">The byte pipe to the adapter; it must already be open.</param>
	/// <param name="profile">The stored profile, or null for an unknown car.</param>
	/// <param name="progress">Receives each step as it happens, so the UI can show the AT log live.</param>
	/// <param name="cancellationToken">Cancels between steps and inside the transport.</param>
	/// <remarks>
	/// Only the 0100 probe is fatal - and it is fatal at the END of the run, not on the spot: on the
	/// auto path ATDPN still follows it, and the AT log is worth more complete than truncated. A
	/// setup command that answers something unexpected is recorded as a failed STEP but does not
	/// abort the handshake, because plenty of clone adapters answer some AT commands with silence
	/// and still work; a car that will not answer 0100, on the other hand, cannot be diagnosed at
	/// all and the user deserves to be told so as soon as the sequence is done.
	/// </remarks>
	public static async Task<InitializationResult> RunAsync(
		IObdTransport transport,
		VehicleProfile? profile,
		IProgress<InitializationStep>? progress,
		CancellationToken cancellationToken)
	{
		if (transport is null)
		{
			throw new ArgumentNullException(nameof(transport));
		}

		var sequence = BuildInitializationSequence(profile);
		// The ternary keeps the null check and the read of the profile in one expression, which is
		// also what tells the compiler the profile cannot be null where we touch it.
		var protocol = profile is { Protocol: not ObdProtocol.Auto } ? profile.Protocol : ObdProtocol.Auto;
		var protocolTakenFromProfile = protocol != ObdProtocol.Auto;
		List<InitializationStep> steps = new(sequence.Count);
		string? adapterIdentifier = null;
		double? batteryVoltage = null;
		string? failureReason = null;

		foreach (var command in sequence)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var started = Stopwatch.GetTimestamp();
			string response;
			try
			{
				// Terminate() and not the bare command: the CALLER owns the CR (see
				// IObdTransport.SendAsync), and the handshake is a caller like any other. Sending
				// an unterminated command leaves the adapter waiting forever for the rest of it.
				response = await transport.SendAsync(Terminate(command), cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception exception)
			{
				// The log matters more than the exception type: the user needs to see WHERE the
				// handshake died, so the dead step is recorded before we give up.
				var broken = new InitializationStep(command, null, false, Stopwatch.GetElapsedTime(started));
				steps.Add(broken);
				progress?.Report(broken);
				return InitializationResult.Failed(
					$"The adapter stopped answering at '{command}': {exception.Message}",
					steps,
					protocol,
					adapterIdentifier);
			}

			var duration = Stopwatch.GetElapsedTime(started);
			bool success;
			switch (command)
			{
				case reset:
					adapterIdentifier = ExtractAdapterIdentifier(response);
					success = adapterIdentifier is not null;
					break;

				case describeProtocolNumber:
					// On the auto path this step runs AFTER 0100, so the search has already
					// happened and the adapter has a real digit to report. Asked any earlier it
					// answers "A0" and the detected protocol is never captured at all - which is
					// exactly the bug this ordering exists to prevent.
					if (ObdProtocolExtensions.TryParseDpn(response, out var detected) && detected != ObdProtocol.Auto)
					{
						// The adapter is the authority on what the car actually answered on, so a
						// stored digit that turns out to be wrong does not survive the handshake.
						protocol = detected;
						success = true;
					}
					else
					{
						// A car that will not describe its protocol is still usable when we forced
						// a digit from the profile; for an unknown car this really is a failed step.
						success = protocolTakenFromProfile;
					}

					break;

				case readVoltage:
					batteryVoltage = ParseVoltage(response);
					success = batteryVoltage.HasValue;
					break;

				case supportedPidsProbe:
					success = LooksLikeSupportedPidsAnswer(response);
					if (!success)
					{
						failureReason =
							$"No ECU answered the {supportedPidsProbe} probe (adapter said \"{Summarize(response)}\"). "
							+ "The adapter is alive but the car is not: wrong protocol, ignition off, "
							+ "or a receive filter still hiding the engine ECU.";
					}

					break;

				default:
					success = IsAccepted(response);
					break;
			}

			var step = new InitializationStep(command, response, success, duration);
			steps.Add(step);
			progress?.Report(step);

			if (command == reset)
			{
				await Task.Delay(resetSettleDelay, cancellationToken).ConfigureAwait(false);
			}
		}

		return failureReason is null
			? InitializationResult.Succeeded(protocol, adapterIdentifier, batteryVoltage, protocolTakenFromProfile, steps)
			: InitializationResult.Failed(failureReason, steps, protocol, adapterIdentifier);
	}

	/// <summary>Uppercases a CAN header and strips the spacing, so "7e1" and " 7E 1 " both work.</summary>
	static string NormalizeHeader(string ecuHeader) =>
		Sanitize(ecuHeader).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();

	/// <summary>
	/// Removes any CR or LF a caller may have put inside a command, and trims it.
	/// </summary>
	/// <remarks>
	/// The BUILDERS hand out bare commands: a CR in the middle of one would split it into two
	/// frames, and a CRLF makes the ELM327 go silent altogether - which is why no sequence this
	/// class builds ever contains a line ending. The terminating CR is added at the last possible
	/// moment, by <see cref="Terminate"/>, right before the command goes to the transport.
	/// </remarks>
	static string Sanitize(string command) =>
		command.Replace("\r", string.Empty, StringComparison.Ordinal)
			.Replace("\n", string.Empty, StringComparison.Ordinal)
			.Trim();

	/// <summary>
	/// Puts the single terminating CR on a command that is about to be written to the transport.
	/// </summary>
	/// <remarks>
	/// Per <see cref="IObdTransport.SendAsync"/> the transport writes what it is handed VERBATIM, so
	/// whoever calls it owns the terminator. Sanitizing first guarantees the hardware invariant even
	/// if a command ever arrives dirty: exactly ONE CR, at the very end, and never an LF anywhere.
	/// The constant is shared with <see cref="Elm327Connection"/> so the handshake and the live
	/// session cannot drift apart on the one detail a real ELM327 is unforgiving about.
	/// </remarks>
	static string Terminate(string command) => Sanitize(command) + Elm327Connection.CommandTerminator;

	/// <summary>
	/// Picks the ELM327 banner out of an ATZ answer, e.g. "ELM327 v1.5".
	/// </summary>
	/// <remarks>
	/// ATE0 has not run yet at this point - ATZ reset it - so the answer usually still starts with
	/// an echo of the command. The banner is therefore found by name, not by position.
	/// </remarks>
	static string? ExtractAdapterIdentifier(string raw)
	{
		foreach (var line in SplitLines(raw))
		{
			if (line.Contains("ELM", StringComparison.OrdinalIgnoreCase))
			{
				return line;
			}
		}

		return null;
	}

	/// <summary>
	/// Parses an ATRV answer such as "12.4V" into volts.
	/// </summary>
	/// <remarks>
	/// The adapter always uses a dot as the decimal separator no matter what locale the phone is in,
	/// hence the invariant culture. The answer may still carry the command echo, so every token is
	/// tried and the first real number wins.
	/// </remarks>
	static double? ParseVoltage(string raw)
	{
		foreach (var token in SplitTokens(raw))
		{
			var candidate = token.TrimEnd('V', 'v');
			if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out var volts)
				&& volts > 0d)
			{
				return volts;
			}
		}

		return null;
	}

	/// <summary>
	/// True when the text carries a positive answer to 0100.
	/// </summary>
	/// <remarks>
	/// Mode 01 answers positively with mode + 0x40, so a real reply contains 41 00 once the spacing,
	/// the CAN header and the line breaks are taken out - "41 00 98 3B 80 11" on the bench Espace.
	/// "NO DATA", "UNABLE TO CONNECT" and "SEARCHING..." never do, and that is exactly the difference
	/// between "the car is talking to us" and "we are shouting at a silent bus".
	/// </remarks>
	static bool LooksLikeSupportedPidsAnswer(string raw) =>
		string.Concat(raw.Where(Uri.IsHexDigit)).Contains("4100", StringComparison.Ordinal);

	/// <summary>
	/// Whether the adapter took a setup command at all.
	/// </summary>
	/// <remarks>
	/// "?" is how an ELM327 says it did not understand an AT command, and "ERROR" covers the
	/// "BUS INIT: ERROR" family. Anything else - even "NO DATA" - means the command was accepted.
	/// </remarks>
	static bool IsAccepted(string raw)
	{
		var text = raw.Trim();
		return text.Length > 0
			&& !text.Contains('?', StringComparison.Ordinal)
			&& !text.Contains("ERROR", StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>One line per physical line of the answer, prompt and empty lines removed.</summary>
	static string[] SplitLines(string raw) =>
		raw.Split(['\r', '\n', '>'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	/// <summary>Whitespace separated tokens, prompt removed.</summary>
	static string[] SplitTokens(string raw) =>
		raw.Split(
			[' ', '\t', '\r', '\n', '>'],
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	/// <summary>Collapses an adapter answer into one short line for a failure message.</summary>
	static string Summarize(string raw)
	{
		var text = string.Join(' ', SplitLines(raw));
		return text.Length <= 60 ? text : text[..60];
	}
}
