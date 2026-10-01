using CarDoc.Core.Obd;
using CarDoc.Core.Tests.Fakes;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Tests.Obd;

/// <summary>
/// The handshake is pure, ordered data precisely so that it can be tested without hardware: these
/// tests are the only place where the AT order learned on the bench is actually pinned down.
/// </summary>
public class Elm327InitializerTests
{
	/// <summary>The handshake an unknown car gets, written out as literals on purpose.</summary>
	/// <remarks>
	/// Deliberately NOT taken from a constant of the production class: a test that reuses the very
	/// constant it is checking would happily accept a typo in that constant.
	/// ATDPN is LAST here and that is the whole point: ATSP0 only ARMS automatic detection, the
	/// search itself happens on the first OBD request, so an ATDPN asked before 0100 answers "A0"
	/// and the detected protocol is never learned.
	/// </remarks>
	static readonly string[] baselineForUnknownCar =
	[
		"ATZ", "ATE0", "ATL0", "ATS0", "ATH1", "ATSP0", "ATRV", "0100", "ATDPN",
	];

	/// <summary>The same handshake as it actually goes out on the wire: every command CR terminated.</summary>
	/// <remarks>
	/// The CALLER owns the terminator - see IObdTransport.SendAsync - so the handshake, like the live
	/// session, hands the transport a string that is already finished. Written out by hand for the
	/// same reason as the list above.
	/// </remarks>
	static readonly string[] baselineOnTheWire =
	[
		"ATZ\r", "ATE0\r", "ATL0\r", "ATS0\r", "ATH1\r", "ATSP0\r", "ATRV\r", "0100\r", "ATDPN\r",
	];

	[Fact]
	public void BuildInitializationSequence_ForAnUnknownCar_HasTheBaselineOrder()
	{
		var sequence = Elm327Initializer.BuildInitializationSequence(null);

		sequence.Should().Equal(baselineForUnknownCar);
	}

	[Fact]
	public void BuildInitializationSequence_ForAnUnknownCar_AutoDetectsAndForcesNothing()
	{
		var sequence = Elm327Initializer.BuildInitializationSequence(null);

		sequence.Should().Contain("ATSP0");
		sequence.Where(command => command.StartsWith("ATSP", StringComparison.Ordinal))
			.Should().Equal(["ATSP0"]);
	}

	[Fact]
	public void BuildInitializationSequence_WithASavedProtocol_ForcesAtspnAndNeverAutoDetects()
	{
		// ATSP0 is what costs several seconds of "SEARCHING..." on every single start, so a car we
		// already know must never see it again.
		var sequence = Elm327Initializer.BuildInitializationSequence(EspaceProfile());

		sequence.Should().Contain("ATSP8");
		sequence.Should().NotContain("ATSP0");
	}

	[Fact]
	public void BuildInitializationSequence_WithASavedProtocol_HasTheForcedOrder()
	{
		var sequence = Elm327Initializer.BuildInitializationSequence(EspaceProfile());

		// ATSPn TELLS the adapter the protocol, so ATDPN has a real digit to report straight away
		// and stays next to the command it confirms - no search has to happen first.
		sequence.Should().Equal(["ATZ", "ATE0", "ATL0", "ATS0", "ATH1", "ATSP8", "ATDPN", "ATRV", "0100"]);
	}

	[Fact]
	public void BuildInitializationSequence_ForAnUnknownCar_AsksAtdpnAfterTheFirstObdRequest()
	{
		// THE regression test of this file. ATSP0 only ARMS automatic detection; the search itself
		// happens on the FIRST OBD REQUEST, which is 0100. ATDPN asked before that answers "A0" -
		// automatic, nothing determined yet - the detected protocol is never captured, the profile
		// stores nothing, and every later connect pays the multi-second SEARCHING... cost again.
		var sequence = Elm327Initializer.BuildInitializationSequence(null).ToList();

		sequence.IndexOf("ATDPN").Should().BeGreaterThan(sequence.IndexOf("0100"));
		sequence[^1].Should().Be("ATDPN");
	}

	[Fact]
	public void BuildInitializationSequence_WithASavedProtocol_MayAskAtdpnBeforeTheProbe()
	{
		// The forced path is deliberately NOT bound by the rule above: ATSP8 already determined the
		// number, so ATDPN is a confirmation and answering it costs no search.
		var sequence = Elm327Initializer.BuildInitializationSequence(EspaceProfile()).ToList();

		sequence.IndexOf("ATDPN").Should().BeLessThan(sequence.IndexOf("0100"));
	}

	[Fact]
	public void BuildInitializationSequence_AlwaysStartsWithTheReset()
	{
		// ATZ wipes echo, linefeeds, headers, ATSH, ATCRA and the protocol, so anything set before
		// it is thrown away - it can only ever be the first command.
		Elm327Initializer.BuildInitializationSequence(null)[0].Should().Be("ATZ");
		Elm327Initializer.BuildInitializationSequence(EspaceProfile())[0].Should().Be("ATZ");
	}

	[Fact]
	public void BuildInitializationSequence_AlwaysAsksForTheProtocolDigitAndTheVoltage()
	{
		// ATDPN is asked even for a known car: it confirms that the forced digit really took.
		Elm327Initializer.BuildInitializationSequence(EspaceProfile()).Should().Contain("ATDPN");
		Elm327Initializer.BuildInitializationSequence(null).Should().Contain("ATDPN");
		Elm327Initializer.BuildInitializationSequence(null).Should().Contain("ATRV");
	}

	[Fact]
	public void BuildInitializationSequence_TurnsHeadersOnAfterTheResetAndBeforeTalkingToTheCar()
	{
		var sequence = Elm327Initializer.BuildInitializationSequence(null).ToList();

		// ATZ would wipe ATH1 again, and without ATH1 a multi-ECU answer cannot be told apart.
		sequence.IndexOf("ATH1").Should().BeGreaterThan(sequence.IndexOf("ATZ"));
		sequence.IndexOf("ATH1").Should().BeLessThan(sequence.IndexOf("0100"));
		// And detection has to be armed before anything asks what it found.
		sequence.IndexOf("ATSP0").Should().BeLessThan(sequence.IndexOf("ATDPN"));
	}

	[Fact]
	public void BuildInitializationSequence_WithAProfileThatHasNoProtocolYet_FallsBackToAutoDetection()
	{
		var profile = EspaceProfile();
		profile.Protocol = ObdProtocol.Auto;

		var sequence = Elm327Initializer.BuildInitializationSequence(profile);

		sequence.Should().Contain("ATSP0");
	}

	[Theory]
	[InlineData(ObdProtocol.Iso15765Can11Bit500, "ATSP6")]
	[InlineData(ObdProtocol.Iso15765Can11Bit250, "ATSP8")]
	[InlineData(ObdProtocol.Iso9141, "ATSP3")]
	[InlineData(ObdProtocol.J1939Can29Bit250, "ATSPA")]
	public void BuildInitializationSequence_UsesTheElmDigitOfTheStoredProtocol(ObdProtocol protocol, string expected)
	{
		var profile = EspaceProfile();
		profile.Protocol = protocol;

		Elm327Initializer.BuildInitializationSequence(profile).Should().Contain(expected);
	}

	[Fact]
	public void BuildAddressedSequence_AddressesTheEcuFirstAndClearsTheFilterLast()
	{
		var sequence = Elm327Initializer.BuildAddressedSequence("7E1", ["22 F1 90"]);

		sequence[0].Should().Be("ATSH 7E1");
		sequence[^1].Should().Be("ATCRA");
		sequence.Should().Equal(["ATSH 7E1", "22 F1 90", "ATCRA"]);
	}

	[Fact]
	public void BuildAddressedSequence_StillClearsTheFilterWhenTheCallerSetOneItself()
	{
		var sequence = Elm327Initializer.BuildAddressedSequence("7E1", ["ATCRA 7E9", "22 F1 90"]);

		// This is the case that MUST be undone: "ATCRA 7E9" keeps filtering out the engine ECU on
		// 7E8, and every later 01xx request then looks like NO DATA on a perfectly alive bus.
		sequence[^1].Should().Be("ATCRA");
		sequence.Should().Equal(["ATSH 7E1", "ATCRA 7E9", "22 F1 90", "ATCRA"]);
	}

	[Fact]
	public void BuildAddressedSequence_WithoutAnyCommand_StillClearsTheFilter()
	{
		Elm327Initializer.BuildAddressedSequence("7E1", []).Should().Equal(["ATSH 7E1", "ATCRA"]);
	}

	[Fact]
	public void BuildAddressedSequence_KeepsSeveralCommandsInTheOrderTheyWereGiven()
	{
		var sequence = Elm327Initializer.BuildAddressedSequence("7E1", ["2101", "2102", "22F190"]);

		sequence.Should().Equal(["ATSH 7E1", "2101", "2102", "22F190", "ATCRA"]);
	}

	[Fact]
	public void BuildAddressedSequence_NormalizesTheHeader()
	{
		Elm327Initializer.BuildAddressedSequence(" 7e1 ", ["2101"])[0].Should().Be("ATSH 7E1");
	}

	[Theory]
	[InlineData("")]
	[InlineData("	")]
	public void BuildAddressedSequence_WithoutAHeader_Throws(string header)
	{
		Action act = () => Elm327Initializer.BuildAddressedSequence(header, ["2101"]);

		act.Should().Throw<ArgumentException>();
	}

	[Fact]
	public void BuildAddressedSequence_WithoutACommandList_Throws()
	{
		Action act = () => Elm327Initializer.BuildAddressedSequence("7E1", null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public void BuildFlowControlSequence_SetsUpIsoTpFlowControl()
	{
		// Needed for any answer longer than seven bytes: the ECU waits for a flow control frame
		// from us before it sends the consecutive frames.
		Elm327Initializer.BuildFlowControlSequence("7E0")
			.Should().Equal(["ATFCSH 7E0", "ATFCSD 30 00 00", "ATFCSM 1"]);
	}

	[Fact]
	public void BuildFlowControlSequence_NormalizesTheHeader()
	{
		Elm327Initializer.BuildFlowControlSequence("7e0")[0].Should().Be("ATFCSH 7E0");
	}

	[Fact]
	public void BuildFlowControlSequence_WithoutAHeader_Throws()
	{
		Action act = () => Elm327Initializer.BuildFlowControlSequence(" ");

		act.Should().Throw<ArgumentException>();
	}

	[Fact]
	public void NoBuiltCommandCarriesItsOwnLineEnding()
	{
		// The transport terminates a command with a BARE CR. A CR from the builder would split the
		// command into two frames, and a CRLF makes the adapter go silent altogether.
		List<string> everything =
		[
			.. Elm327Initializer.BuildInitializationSequence(null),
			.. Elm327Initializer.BuildInitializationSequence(EspaceProfile()),
			.. Elm327Initializer.BuildAddressedSequence("7E1", ["22 F1 90\r", "\n2101\r\n"]),
			.. Elm327Initializer.BuildFlowControlSequence("7E0"),
		];

		everything.Should().OnlyContain(command => !command.Contains('\r') && !command.Contains('\n'));
	}

	[Fact]
	public async Task RunAsync_OnTheBenchAdapter_CompletesTheWholeHandshake()
	{
		var transport = BenchAdapter();
		var recorder = new StepRecorder();

		var result = await Elm327Initializer.RunAsync(transport, null, recorder, CancellationToken.None);

		result.Success.Should().BeTrue();
		result.FailureReason.Should().BeNull();
		result.AdapterIdentifier.Should().Be("ELM327 v1.5");
		result.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		result.BatteryVoltage.Should().NotBeNull();
		result.BatteryVoltage!.Value.Should().BeApproximately(12.4d, 0.001d);
		result.ProtocolTakenFromProfile.Should().BeFalse();
		// The STEP log keeps the bare command, because that is what belongs on the AT log screen...
		result.Steps.Select(step => step.Command).Should().Equal(baselineForUnknownCar);
		recorder.Steps.Select(step => step.Command).Should().Equal(baselineForUnknownCar);

		// ...while the transport gets the terminated form, which is what the adapter actually needs.
		transport.SentCommands.Should().Equal(baselineOnTheWire);
	}

	[Fact]
	public async Task RunAsync_RecordsTheAnswerAndAMeasuredDurationForEveryStep()
	{
		var result = await Elm327Initializer.RunAsync(BenchAdapter(), null, null, CancellationToken.None);

		result.Steps.Should().HaveCount(9);
		result.Steps.Should().OnlyContain(step => step.Duration >= TimeSpan.Zero);
		result.Steps[0].Command.Should().Be("ATZ");
		result.Steps[0].Response.Should().Be("ELM327 v1.5");
		result.Steps[0].Success.Should().BeTrue();
		result.Steps[^2].Command.Should().Be("0100");
		result.Steps[^2].Response.Should().Be("41 00 98 3B 80 11");

		// ATDPN is the LAST step on the auto path, because only now has a search actually run.
		result.Steps[^1].Command.Should().Be("ATDPN");
		result.Steps[^1].Response.Should().Be("A8");
		result.Steps[^1].Success.Should().BeTrue();
	}

	[Fact]
	public async Task RunAsync_FindsTheBannerEvenWhileTheEchoIsStillOn()
	{
		// ATE0 has not run yet when ATZ answers - ATZ itself reset the echo setting - so the reply
		// normally repeats the command before the banner.
		var transport = BenchAdapter("ATZ", "ATZ\r\rELM327 v1.5\r");

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.AdapterIdentifier.Should().Be("ELM327 v1.5");
	}

	[Fact]
	public async Task RunAsync_WithASavedProfile_ForcesTheStoredProtocolAndSaysWhereItCameFrom()
	{
		// A forced protocol answers ATDPN without the leading 'A': that flag means "auto detected".
		var transport = BenchAdapter("ATDPN", "8");

		var result = await Elm327Initializer.RunAsync(transport, EspaceProfile(), null, CancellationToken.None);

		result.Success.Should().BeTrue();
		result.ProtocolTakenFromProfile.Should().BeTrue();
		result.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		// CR terminated, because that is what the transport is handed - the caller owns the CR.
		transport.SentCommands.Should().Contain("ATSP8\r");
		transport.SentCommands.Should().NotContain("ATSP0\r");
	}

	[Fact]
	public async Task RunAsync_WithoutAProfile_NeverClaimsTheProtocolCameFromOne()
	{
		var result = await Elm327Initializer.RunAsync(BenchAdapter(), null, null, CancellationToken.None);

		// "A8": the 'A' is the automatic-detection flag, only the digit is the protocol.
		result.ProtocolTakenFromProfile.Should().BeFalse();
		result.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
	}

	[Fact]
	public async Task RunAsync_WhenNothingAnswersTheProbe_FailsButKeepsTheWholeLog()
	{
		var transport = BenchAdapter("0100", "NO DATA");

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.Success.Should().BeFalse();
		result.FailureReason.Should().NotBeNull();
		result.FailureReason.Should().Contain("ECU");

		// The UI has to be able to show WHERE it died, so every step survives the failure.
		result.Steps.Select(step => step.Command).Should().Equal(baselineForUnknownCar);
		result.Steps.Single(step => step.Command == "0100").Success.Should().BeFalse();
		result.Steps[0].Success.Should().BeTrue();
		result.ProtocolTakenFromProfile.Should().BeFalse();
	}

	[Theory]
	[InlineData("UNABLE TO CONNECT")]
	[InlineData("SEARCHING...")]
	[InlineData("CAN ERROR")]
	[InlineData("?")]
	[InlineData("")]
	public async Task RunAsync_TreatsEveryUnusableProbeAnswerAsAFailure(string answer)
	{
		var transport = BenchAdapter("0100", answer);

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.Success.Should().BeFalse();
		result.FailureReason.Should().Contain("ECU");
	}

	[Fact]
	public async Task RunAsync_WhenTheAdapterStopsAnswering_FailsWithTheStepsRecordedSoFar()
	{
		var transport = BenchAdapter().ThrowOnCall(3);

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.Success.Should().BeFalse();
		result.FailureReason.Should().NotBeNull();
		result.Steps.Should().HaveCount(3);
		result.Steps[^1].Command.Should().Be("ATL0");
		result.Steps[^1].Success.Should().BeFalse();
		result.Steps[^1].Response.Should().BeNull();

		// Whatever was already learned survives the failure: the connection screen shows it.
		result.AdapterIdentifier.Should().Be("ELM327 v1.5");
	}

	[Theory]
	[InlineData("12.4V", 12.4d)]
	[InlineData("ATRV\r12.4V\r\r", 12.4d)]
	[InlineData("14.2", 14.2d)]
	[InlineData("11.9V", 11.9d)]
	public async Task RunAsync_ParsesTheAdapterVoltageThroughTheSurroundingNoise(string answer, double expected)
	{
		var transport = BenchAdapter("ATRV", answer);

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.BatteryVoltage.Should().NotBeNull();
		result.BatteryVoltage!.Value.Should().BeApproximately(expected, 0.001d);
	}

	[Fact]
	public async Task RunAsync_WhenTheAdapterWillNotReportAVoltage_StillSucceeds()
	{
		// ATRV is a convenience, not a precondition - only the 0100 probe decides the handshake.
		var transport = BenchAdapter("ATRV", "NO DATA");

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.Success.Should().BeTrue();
		result.BatteryVoltage.Should().BeNull();
	}

	[Fact]
	public async Task RunAsync_NeverOverlapsTwoRequests()
	{
		// The ELM327 is half-duplex; two overlapping requests corrupt its receive buffer.
		var transport = BenchAdapter();

		await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		transport.ConcurrentAccessDetected.Should().BeFalse();
		transport.CallCount.Should().Be(9);
	}

	[Fact]
	public async Task RunAsync_TerminatesEveryCommandWithExactlyOneBareCr()
	{
		// The regression this file exists to prevent. The CALLER owns the terminator (see
		// IObdTransport.SendAsync), and the handshake is a caller like any other - it used to send
		// the bare command and rely on the transport to finish it, which left a conforming transport
		// writing an unterminated ATZ that the adapter waits for forever.
		// RecordingTransport is deliberately verbatim: nothing here is trimmed or normalised, so the
		// assertion is about the exact bytes that would go out over Bluetooth SPP.
		var transport = new RecordingTransport("OK");

		await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		transport.RawCommands.Should().Equal(baselineOnTheWire);

		foreach (var command in transport.RawCommands)
		{
			command.Should().EndWith("\r");

			// Exactly one: a second, bare CR makes an ELM327 repeat the previous command, which
			// would silently double every step of the handshake.
			command.Count(character => character == '\r').Should().Be(1);

			// And never an LF: CRLF makes a genuine ELM327 go silent altogether.
			command.Should().NotContain("\n");
		}
	}

	[Fact]
	public async Task RunAsync_WithASavedProtocol_AlsoTerminatesTheForcedAtspn()
	{
		// The forced-protocol branch builds a different command (ATSP8 instead of ATSP0) and is the
		// one a returning user takes on every single connect, so it gets the same guarantee.
		var transport = new RecordingTransport("OK");

		await Elm327Initializer.RunAsync(transport, EspaceProfile(), null, CancellationToken.None);

		transport.RawCommands.Should().Contain("ATSP8\r");
		transport.RawCommands.Should()
			.OnlyContain(command => command.EndsWith('\r') && !command.Contains('\n'));
	}

	[Fact]
	public async Task RunAsync_OnAnAdapterThatOnlySearchesOnTheFirstRequest_CapturesTheProtocol()
	{
		// The defect this test exists for: ATSP0 ARMS automatic detection, it does not search. The
		// search happens on the first OBD request, so the adapter answers ATDPN with "A0" until
		// 0100 has been answered and with "A8" afterwards. With ATDPN before 0100 the handshake
		// parsed "A0" as ObdProtocol.Auto, recorded a FAILED step, stored no protocol - and the
		// next connect paid the multi-second SEARCHING... cost all over again, silently.
		var transport = new ArmThenSearchTransport();

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.Success.Should().BeTrue();
		result.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		result.ProtocolTakenFromProfile.Should().BeFalse();

		// The digit really came off the wire, and it came off it AFTER the probe.
		var steps = result.Steps.Select(step => step.Command).ToList();
		steps.IndexOf("ATDPN").Should().BeGreaterThan(steps.IndexOf("0100"));
		result.Steps.Single(step => step.Command == "ATDPN").Response.Should().Be("A8");
		result.Steps.Single(step => step.Command == "ATDPN").Success.Should().BeTrue();
	}

	[Fact]
	public async Task RunAsync_OnAnAdapterThatOnlySearchesOnTheFirstRequest_NeverAsksAtdpnTooEarly()
	{
		var transport = new ArmThenSearchTransport();

		await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		// Straight off the wire, terminators and all - this is the byte order the adapter saw.
		transport.SentCommands.Should().Equal(baselineOnTheWire);

		// And the adapter itself agrees that it had nothing to report before the probe: the fake
		// only flips to "A8" once a non-AT request has been answered.
		transport.CurrentProtocolNumberAnswer.Should().Be("A8");
	}

	[Fact]
	public async Task RunAsync_OnAnAdapterThatSearchedWithoutFindingAnything_StoresNoProtocol()
	{
		// A search that found nothing still answers "A0", and a digit invented from that would be a
		// lie that the next connect would force with ATSP0... which is no protocol at all.
		var transport = new ArmThenSearchTransport { BusIsSilent = true };

		var result = await Elm327Initializer.RunAsync(transport, null, null, CancellationToken.None);

		result.Success.Should().BeFalse();
		result.Protocol.Should().Be(ObdProtocol.Auto);
		result.Steps.Single(step => step.Command == "ATDPN").Response.Should().Be("A0");
		result.Steps.Single(step => step.Command == "ATDPN").Success.Should().BeFalse();
	}

	[Fact]
	public async Task RunAsync_WithASavedProtocolOnASearchingAdapter_ConfirmsTheForcedDigitWithoutAProbe()
	{
		// ATSP8 determines the number without any search, so the early ATDPN on the forced path is
		// answered with the bare digit - no 'A' flag, because nothing was auto detected.
		var transport = new ArmThenSearchTransport();

		var result = await Elm327Initializer.RunAsync(transport, EspaceProfile(), null, CancellationToken.None);

		result.Success.Should().BeTrue();
		result.ProtocolTakenFromProfile.Should().BeTrue();
		result.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		result.Steps.Single(step => step.Command == "ATDPN").Response.Should().Be("8");
		result.Steps.Single(step => step.Command == "ATDPN").Success.Should().BeTrue();
		transport.SentCommands.Should().NotContain("ATSP0\r");
	}

	[Fact]
	public async Task RunAsync_WithoutATransport_Throws()
	{
		Func<Task> act = () => Elm327Initializer.RunAsync(null!, null, null, CancellationToken.None);

		await act.Should().ThrowAsync<ArgumentNullException>();
	}

	/// <summary>The bench Espace, as recorded on the car: protocol 8, CAN 11 bit, 250 kbps.</summary>
	static VehicleProfile EspaceProfile() => new()
	{
		Vin = "VF1JK0HB543210987",
		Protocol = ObdProtocol.Iso15765Can11Bit250,
		Make = "Renault",
		Model = "Grand Espace IV",
		ModelYear = 2010,
	};

	/// <summary>
	/// The verbatim bench answers of the FNIRSI ELM327 v1.5 on the Espace, with one of them
	/// optionally replaced.
	/// </summary>
	/// <remarks>
	/// The replacement is applied while the script is being built, because
	/// <see cref="ScriptedTransport.Script"/> ENQUEUES an answer rather than overwriting it: calling
	/// it twice for the same command would hand out the original answer first.
	/// Everything the handshake does not ask about falls through to the transport default,
	/// "NO DATA", which is exactly what a clone adapter that ignores an AT command would say.
	/// </remarks>
	static ScriptedTransport BenchAdapter(string? changedCommand = null, string? changedResponse = null)
	{
		var answers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["ATZ"] = "ELM327 v1.5",
			["ATDPN"] = "A8",
			["ATRV"] = "12.4V",
			["0100"] = "41 00 98 3B 80 11",
		};

		if (changedCommand is not null)
		{
			answers[changedCommand] = changedResponse ?? string.Empty;
		}

		return new ScriptedTransport(answers);
	}

	/// <summary>
	/// Collects progress reports synchronously.
	/// </summary>
	/// <remarks>
	/// Progress&lt;T&gt; posts its callbacks to the captured synchronization context, so a test built
	/// on it would race the assertions it is about to make.
	/// </remarks>
	sealed class StepRecorder : IProgress<InitializationStep>
	{
		public List<InitializationStep> Steps { get; } = [];

		public void Report(InitializationStep value) => Steps.Add(value);
	}
}
