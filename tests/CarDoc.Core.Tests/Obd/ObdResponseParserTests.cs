using System.Text;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;

namespace CarDoc.Core.Tests.Obd;

/// <summary>
/// Everything the raw ELM327 text parser has to survive. Every fixture in this file is either a
/// verbatim bench recording from the Renault Grand Espace IV 2010 2.0 dCi or the documented output
/// shape of the corresponding AT setting.
/// </summary>
public sealed class ObdResponseParserTests
{
	// 01 05 is the coolant temperature. The bench car answers 0x6A, i.e. 106 - 40 = 66 degrees C.
	const string coolantAnswer = "41 05 6A";

	// The same answer with ATS0 (spaces off), which is what a fast polling loop actually runs with.
	const string coolantAnswerUnspaced = "41056A";

	// ATH1: "7E8" is the engine ECU and "03" is the ISO-TP single frame PCI byte, not data.
	const string coolantAnswerWithHeader = "7E8 03 41 05 6A";

	// ATH1 + ATS0: three header nibbles glued to a byte aligned payload, so the digit count is odd.
	const string coolantAnswerWithHeaderUnspaced = "7E80341056A";

	// The real mode 09 PID 02 answer: an ISO-TP first frame plus two consecutive frames.
	const string vinAnswerCanForm =
		"7E8 10 14 49 02 01 57 46 30\r" +
		"7E8 21 41 5A 5A 5A 5A 5A 5A\r" +
		"7E8 22 5A 5A 5A 5A 5A 5A 5A\r\r>";

	// The same answer as the adapter prints it when it does the reassembly itself.
	const string vinAnswerElmLineForm =
		"0: 49 02 01 57 46 30\r" +
		"1: 41 5A 5A 5A 5A 5A 5A\r" +
		"2: 5A 5A 5A 5A 5A 5A 5A\r\r>";

	/// <summary>The 20 payload bytes of the VIN answer, mode echo included, as one hex string.</summary>
	static string ExpectedVinPayloadHex => "490201574630" + "41" + string.Concat(Enumerable.Repeat("5A", 13));

	/// <summary>The VIN those bytes spell out: "WF0A" plus thirteen Z characters.</summary>
	static string ExpectedVin => "WF0A" + new string('Z', 13);

	[Fact]
	public void Parse_SpacedAnswer_ReturnsThePayloadByte()
	{
		var response = ObdResponseParser.Parse(coolantAnswer, 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.IsSuccess.Should().BeTrue();
		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_SpacedAnswer_KeepsModeAndPidOfTheRequest()
	{
		var response = ObdResponseParser.Parse(coolantAnswer, 0x01, 0x05);

		response.Mode.Should().Be(0x01);
		response.Pid.Should().Be((byte)0x05);
	}

	[Fact]
	public void Parse_SpacedAnswer_KeepsTheRawTextUntouched()
	{
		const string raw = "41 05 6A\r\r>";

		var response = ObdResponseParser.Parse(raw, 0x01, 0x05);

		// The AT log on the connection screen shows exactly what the adapter said.
		response.RawText.Should().Be(raw);
	}

	[Fact]
	public void Parse_UnspacedAnswer_ReturnsTheSamePayload()
	{
		var response = ObdResponseParser.Parse(coolantAnswerUnspaced, 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_LowercaseHex_IsAccepted()
	{
		var response = ObdResponseParser.Parse("41 05 6a", 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_CoolantPayload_DecodesToSixtySixDegrees()
	{
		// The one chain that is otherwise only covered piecewise: raw adapter text -> parser ->
		// the REAL catalog decoder. Re-implementing "A - 40" in the test body would assert nothing,
		// because then a wrong formula in PidDecoders would still let this test pass.
		var response = ObdResponseParser.Parse(coolantAnswer, 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x6A]);

		var celsius = PidDecoders.TemperatureC(response.Data);

		celsius.Should().BeApproximately(66d, 0.001d);
	}

	[Fact]
	public void Parse_FirstSupportBitmap_ReturnsFourPayloadBytes()
	{
		var response = ObdResponseParser.Parse("41 00 98 3B 80 11", 0x01, 0x00);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x98, 0x3B, 0x80, 0x11]);
	}

	[Fact]
	public void Parse_SecondSupportBitmap_ReturnsFourPayloadBytes()
	{
		var response = ObdResponseParser.Parse("41 20 A0 01 80 00", 0x01, 0x20);

		response.Data.Should().Equal([0xA0, 0x01, 0x80, 0x00]);
	}

	[Fact]
	public void Parse_WithCanHeader_StripsHeaderAndPciByte()
	{
		var response = ObdResponseParser.Parse(coolantAnswerWithHeader, 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_WithCanHeader_ReportsTheAnsweringEcu()
	{
		var response = ObdResponseParser.Parse(coolantAnswerWithHeader, 0x01, 0x05);

		response.EcuHeader.Should().Be("7E8");
	}

	[Fact]
	public void Parse_WithCanHeaderAndNoSpaces_StripsHeaderAndPciByte()
	{
		var response = ObdResponseParser.Parse(coolantAnswerWithHeaderUnspaced, 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
		response.EcuHeader.Should().Be("7E8");
	}

	[Fact]
	public void Parse_PaddedCanFrame_IgnoresThePadding()
	{
		// A CAN frame is always eight bytes; the PCI says only three of them are data.
		var response = ObdResponseParser.Parse("7E8 03 41 05 6A 00 00 00", 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_TwoEcusAnswering_PicksTheEngineEcu()
	{
		// The gearbox answers from 7E9 and prints first; the engine ECU on 7E8 is the one we want.
		var response = ObdResponseParser.Parse("7E9 03 41 05 7B\r7E8 03 41 05 6A\r\r>", 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
		response.EcuHeader.Should().Be("7E8");
	}

	[Fact]
	public void Parse_TwoEcusAnswering_KeepsEveryFrame()
	{
		var response = ObdResponseParser.Parse("7E9 03 41 05 7B\r7E8 03 41 05 6A\r\r>", 0x01, 0x05);

		response.Frames.Should().HaveCount(2);
		response.Frames[0].Header.Should().Be("7E9");
		response.Frames[1].Header.Should().Be("7E8");
	}

	[Fact]
	public void Parse_WithoutTheEngineEcu_PicksTheLowestHeader()
	{
		var response = ObdResponseParser.Parse("7EA 03 41 05 7B\r7E9 03 41 05 50\r\r>", 0x01, 0x05);

		response.Data.Should().Equal([0x50]);
		response.EcuHeader.Should().Be("7E9");
	}

	[Fact]
	public void Parse_PromptAndCarriageReturns_AreStripped()
	{
		var response = ObdResponseParser.Parse("\r41 05 6A\r\r>", 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_WindowsLineBreaks_AreStripped()
	{
		var response = ObdResponseParser.Parse("\r\n41 05 6A\r\n\r\n>", 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_CommandEcho_IsDiscarded()
	{
		// With ATE1 the adapter repeats the request before answering it.
		var response = ObdResponseParser.Parse("0105\r41 05 6A\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x6A]);
		response.Frames.Should().HaveCount(1);
	}

	[Fact]
	public void Parse_SearchingThenAnswer_PrefersTheAnswer()
	{
		var response = ObdResponseParser.Parse("SEARCHING...\r41 05 6A\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_SearchingGluedToTheAnswer_PrefersTheAnswer()
	{
		var response = ObdResponseParser.Parse("SEARCHING...41 05 6A\r>", 0x01, 0x05);

		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_SearchingAlone_ReportsSearching()
	{
		var response = ObdResponseParser.Parse("SEARCHING...\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Searching);
		response.IsSuccess.Should().BeFalse();
	}

	[Fact]
	public void Parse_OnlyThePrompt_ReportsPrompt()
	{
		var response = ObdResponseParser.Parse(">", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Prompt);
		response.Data.Should().BeEmpty();
	}

	[Fact]
	public void Parse_EmptyText_ReportsPrompt()
	{
		var response = ObdResponseParser.Parse(string.Empty, 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Prompt);
	}

	[Fact]
	public void Parse_AdapterAcknowledgement_IsNotAnError()
	{
		// "OK" carries no payload, but nothing failed either - an AT command simply took effect.
		var response = ObdResponseParser.Parse("OK\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Prompt);
		response.IsSuccess.Should().BeFalse();
	}

	[Theory]
	[InlineData("NO DATA", ObdResponseKind.NoData)]
	[InlineData("UNABLE TO CONNECT", ObdResponseKind.NoResponse)]
	[InlineData("STOPPED", ObdResponseKind.NoResponse)]
	[InlineData("BUS INIT: ERROR", ObdResponseKind.BusError)]
	[InlineData("CAN ERROR", ObdResponseKind.BusError)]
	[InlineData("BUS ERROR", ObdResponseKind.BusError)]
	[InlineData("DATA ERROR", ObdResponseKind.BusError)]
	[InlineData("<DATA ERROR", ObdResponseKind.BusError)]
	[InlineData("BUS BUSY", ObdResponseKind.BusError)]
	[InlineData("BUFFER FULL", ObdResponseKind.BusError)]
	[InlineData("FB ERROR", ObdResponseKind.BusError)]
	[InlineData("LV RESET", ObdResponseKind.BusError)]
	[InlineData("?", ObdResponseKind.Error)]
	[InlineData("ERROR", ObdResponseKind.Error)]
	public void Parse_AdapterStatus_IsMappedToItsOwnKind(string raw, ObdResponseKind expected)
	{
		var response = ObdResponseParser.Parse(raw + "\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(expected);
		response.IsSuccess.Should().BeFalse();
		response.Data.Should().BeEmpty();
	}

	[Theory]
	[InlineData("NO DATA")]
	[InlineData("UNABLE TO CONNECT")]
	[InlineData("BUS INIT: ERROR")]
	[InlineData("BUFFER FULL")]
	[InlineData("LV RESET")]
	[InlineData("?")]
	[InlineData("\u0000\u0001 garbage ÿ")]
	[InlineData("   ")]
	public void Parse_UnusableText_NeverThrows(string raw)
	{
		var act = () => ObdResponseParser.Parse(raw, 0x01, 0x05);

		// Not just "no exception": unusable text must never be mistaken for a payload, or a tile
		// would render a number the car never sent.
		var response = act.Should().NotThrow().Subject;

		response.Kind.Should().NotBe(ObdResponseKind.Data);
		response.IsSuccess.Should().BeFalse();
		response.Data.Should().BeEmpty();
	}

	[Fact]
	public void Parse_GarbageBeforeTheUsefulAnswer_RecoversThePayload()
	{
		// SPP line noise on connect plus a stray echo, which is what the bench adapter really emits
		// when ATE0 has not taken yet or the socket was opened mid-transmission. The useful answer
		// is the LAST thing on the wire, so the parser must skip forward instead of giving up on
		// the first line it cannot read.
		const string noisyCoolantAnswer = "\u0000\u00ff??\rSEARCHING...\r0105\r41 05 6A\r\r>";

		var response = ObdResponseParser.Parse(noisyCoolantAnswer, 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.IsSuccess.Should().BeTrue();
		response.Data.Should().Equal([0x6A]);
		PidDecoders.TemperatureC(response.Data).Should().BeApproximately(66d, 0.001d);
	}

	[Fact]
	public void Parse_NoData_IsNeverSuccess()
	{
		var response = ObdResponseParser.Parse("NO DATA\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.NoData);
		response.IsSuccess.Should().BeFalse();
		response.EcuResponded.Should().BeFalse();
		response.Data.Should().BeEmpty();
	}

	[Fact]
	public void Parse_BusInitOkThenAnswer_PrefersTheAnswer()
	{
		// "BUS INIT: OK" is progress, not a failure: the payload follows on the next line.
		var response = ObdResponseParser.Parse("BUS INIT: OK\r41 05 6A\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x6A]);
	}

	[Fact]
	public void Parse_TruncatedFrame_IsNotSuccess()
	{
		// The echo is right but the data byte never arrived.
		var response = ObdResponseParser.Parse("41 05\r\r>", 0x01, 0x05);

		response.IsSuccess.Should().BeFalse();
		response.Kind.Should().NotBe(ObdResponseKind.Data);
	}

	[Fact]
	public void Parse_TruncatedFrame_IsNotReportedAsZero()
	{
		var response = ObdResponseParser.Parse("41 05\r\r>", 0x01, 0x05);

		response.Data.Should().BeEmpty();
		response.Kind.Should().Be(ObdResponseKind.Error);
		// A cut off frame is not the same thing as silence on the bus.
		response.Kind.Should().NotBe(ObdResponseKind.NoData);
	}

	[Fact]
	public void Parse_AnswerForAnotherPid_IsNotAReadingOfThePidWeAsked()
	{
		// 41 0C is engine RPM; we asked for 01 05.
		var response = ObdResponseParser.Parse("41 0C 1A F8\r\r>", 0x01, 0x05);

		response.IsSuccess.Should().BeFalse();
		response.Kind.Should().Be(ObdResponseKind.Error);
		response.Data.Should().BeEmpty();
	}

	[Fact]
	public void Parse_AnswerForAnotherMode_IsNotSuccess()
	{
		var response = ObdResponseParser.Parse(coolantAnswer, 0x09, 0x02);

		response.IsSuccess.Should().BeFalse();
		response.Kind.Should().NotBe(ObdResponseKind.Data);
	}

	[Fact]
	public void Parse_WithoutAnExpectedPid_OnlyStripsTheModeEcho()
	{
		// Modes 03, 04 and 0A take no PID, so nothing may be verified beyond the mode echo.
		var response = ObdResponseParser.Parse("41 0C 1A F8", 0x01);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.Data.Should().Equal([0x0C, 0x1A, 0xF8]);
		response.Pid.Should().BeNull();
	}

	[Fact]
	public void Parse_ModeFourAcknowledgement_IsSuccessWithoutPayload()
	{
		// Mode 04 (clear DTCs) answers with a bare "44".
		var response = ObdResponseParser.Parse("44\r\r>", 0x04);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.IsSuccess.Should().BeTrue();
		response.Data.Should().BeEmpty();
	}

	[Fact]
	public void Parse_NegativeResponse_IsReportedAsUnsupported()
	{
		var response = ObdResponseParser.Parse("7F 01 12\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Unsupported);
		response.IsNegative.Should().BeTrue();
		response.EcuResponded.Should().BeTrue();
	}

	[Fact]
	public void Parse_NegativeResponse_CarriesServiceAndCode()
	{
		var response = ObdResponseParser.Parse("7F 01 12\r\r>", 0x01, 0x05);

		response.Negative.Should().NotBeNull();
		response.Negative!.Service.Should().Be(0x01);
		response.Negative.Code.Should().Be(0x12);
	}

	[Fact]
	public void Parse_NegativeResponse_IsNotTheNoDataOutcome()
	{
		var refused = ObdResponseParser.Parse("7F 01 12\r\r>", 0x01, 0x05);
		var silent = ObdResponseParser.Parse("NO DATA\r\r>", 0x01, 0x05);

		refused.Kind.Should().NotBe(silent.Kind);
		refused.Should().NotBe(silent);
		refused.EcuResponded.Should().BeTrue();
		silent.EcuResponded.Should().BeFalse();
	}

	[Fact]
	public void Parse_NegativeResponseWithHeader_KeepsTheEcuHeader()
	{
		var response = ObdResponseParser.Parse("7E8 03 7F 01 12\r\r>", 0x01, 0x05);

		response.Kind.Should().Be(ObdResponseKind.Unsupported);
		response.EcuHeader.Should().Be("7E8");
		response.Negative!.Code.Should().Be(0x12);
	}

	[Theory]
	[InlineData("41 05 6A")]
	[InlineData("41056A")]
	[InlineData("41-05-6A")]
	[InlineData(">41 05 6A\r")]
	[InlineData("  41   05 6A  ")]
	public void ParseHexBytes_ScrapesHexWhateverTheSpacing(string raw)
	{
		ObdResponseParser.ParseHexBytes(raw).Should().Equal([0x41, 0x05, 0x6A]);
	}

	[Fact]
	public void ParseHexBytes_EmptyText_ReturnsNoBytes()
	{
		ObdResponseParser.ParseHexBytes(string.Empty).Should().BeEmpty();
	}

	[Fact]
	public void ParseHexBytes_TrailingNibble_IsDropped()
	{
		// Half a byte is not a byte; a cut off line loses its last nibble rather than inventing one.
		ObdResponseParser.ParseHexBytes("41 05 6").Should().Equal([0x41, 0x05]);
	}

	[Fact]
	public void ParseHexBytes_LowercaseHex_IsAccepted()
	{
		ObdResponseParser.ParseHexBytes("41 05 6a").Should().Equal([0x41, 0x05, 0x6A]);
	}

	[Fact]
	public void SplitFrames_SingleAnswer_ReturnsOneHeaderlessFrame()
	{
		var frames = ObdResponseParser.SplitFrames("41 05 6A\r\r>");

		frames.Should().HaveCount(1);
		frames[0].Header.Should().BeNull();
		frames[0].Bytes.Should().Equal([0x41, 0x05, 0x6A]);
	}

	[Fact]
	public void SplitFrames_TwoEcus_ReturnsOneFramePerLine()
	{
		var frames = ObdResponseParser.SplitFrames("7E8 03 41 05 6A\r7E9 03 41 05 7B\r\r>");

		frames.Should().HaveCount(2);
		frames[0].Header.Should().Be("7E8");
		frames[0].Bytes.Should().Equal([0x03, 0x41, 0x05, 0x6A]);
		frames[1].Header.Should().Be("7E9");
		frames[1].Bytes.Should().Equal([0x03, 0x41, 0x05, 0x7B]);
	}

	[Fact]
	public void SplitFrames_UnspacedHeaderForm_SplitsTheHeaderFromThePayload()
	{
		var frames = ObdResponseParser.SplitFrames(coolantAnswerWithHeaderUnspaced);

		frames.Should().HaveCount(1);
		frames[0].Header.Should().Be("7E8");
		frames[0].Bytes.Should().Equal([0x03, 0x41, 0x05, 0x6A]);
	}

	[Fact]
	public void SplitFrames_OnlyNoise_ReturnsNothing()
	{
		ObdResponseParser.SplitFrames("SEARCHING...\r\r>").Should().BeEmpty();
	}

	[Fact]
	public void SplitFrames_StatusText_IsNotAFrame()
	{
		// "NO DATA" must never be scraped into bytes just because it contains hex letters.
		ObdResponseParser.SplitFrames("NO DATA\r\r>").Should().BeEmpty();
	}

	[Fact]
	public void StripNoise_RemovesPromptSearchingAndBlankLines()
	{
		ObdResponseParser.StripNoise("SEARCHING...\r\r41 05 6A\r\r>").Should().Be("41 05 6A");
	}

	[Fact]
	public void StripNoise_KeepsEveryDataLine()
	{
		ObdResponseParser.StripNoise("7E8 03 41 05 6A\r7E9 03 41 05 7B\r\r>")
			.Should().Be("7E8 03 41 05 6A\n7E9 03 41 05 7B");
	}

	[Fact]
	public void StripNoise_RemovesTheAtCommandEcho()
	{
		// No adapter answer ever starts with "AT", so such a line can only be the echo.
		ObdResponseParser.StripNoise("ATZ\r\rELM327 v1.5\r\r>").Should().Be("ELM327 v1.5");
	}

	[Fact]
	public void StripNoise_EmptyText_ReturnsEmpty()
	{
		ObdResponseParser.StripNoise(string.Empty).Should().BeEmpty();
	}

	[Theory]
	[InlineData("NO DATA", true)]
	[InlineData("SEARCHING...\rNO DATA\r\r>", true)]
	[InlineData("no data", true)]
	[InlineData("41 05 6A", false)]
	[InlineData("UNABLE TO CONNECT", false)]
	[InlineData("", false)]
	public void IsNoData_RecognisesOnlyTheNoDataAnswer(string raw, bool expected)
	{
		ObdResponseParser.IsNoData(raw).Should().Be(expected);
	}

	[Fact]
	public void AssembleMultiFrame_IsoTpCanForm_ConcatenatesThePayloadsInOrder()
	{
		ObdResponseParser.AssembleMultiFrame(vinAnswerCanForm).Should().Be(ExpectedVinPayloadHex);
	}

	[Fact]
	public void AssembleMultiFrame_IsoTpCanForm_YieldsTheVin()
	{
		var assembled = ObdResponseParser.AssembleMultiFrame(vinAnswerCanForm);
		var bytes = ObdResponseParser.ParseHexBytes(assembled!);

		// 49 02 is the mode echo, 01 is the number of data items, then seventeen VIN characters.
		Encoding.ASCII.GetString(bytes[3..]).Should().Be(ExpectedVin);
	}

	[Fact]
	public void AssembleMultiFrame_ElmLineForm_ConcatenatesThePayloadsInOrder()
	{
		ObdResponseParser.AssembleMultiFrame(vinAnswerElmLineForm).Should().Be(ExpectedVinPayloadHex);
	}

	[Fact]
	public void AssembleMultiFrame_ElmLineFormWithLengthLine_HonoursTheDeclaredLength()
	{
		var raw = "014\r" + vinAnswerElmLineForm;

		ObdResponseParser.AssembleMultiFrame(raw).Should().Be(ExpectedVinPayloadHex);
	}

	[Fact]
	public void AssembleMultiFrame_TruncatesToTheDeclaredLength()
	{
		// The first frame declares 0x00E = 14 bytes, so the tail of the last frame is padding.
		var raw =
			"7E8 10 0E 49 02 01 57 46 30\r" +
			"7E8 21 41 5A 5A 5A 5A 5A 5A\r" +
			"7E8 22 5A 5A 5A 5A 5A 5A 5A\r\r>";

		var assembled = ObdResponseParser.AssembleMultiFrame(raw);

		assembled.Should().Be("490201574630" + "41" + string.Concat(Enumerable.Repeat("5A", 7)));
	}

	[Fact]
	public void AssembleMultiFrame_SingleFrameAnswer_ReturnsNull()
	{
		ObdResponseParser.AssembleMultiFrame(coolantAnswerWithHeader).Should().BeNull();
		ObdResponseParser.AssembleMultiFrame(coolantAnswer).Should().BeNull();
	}

	[Fact]
	public void AssembleMultiFrame_MissingConsecutiveFrame_ReturnsNull()
	{
		// Thirteen of the twenty declared bytes arrived: an incomplete assembly is a failed read,
		// never a short VIN.
		var raw =
			"7E8 10 14 49 02 01 57 46 30\r" +
			"7E8 21 41 5A 5A 5A 5A 5A 5A\r\r>";

		ObdResponseParser.AssembleMultiFrame(raw).Should().BeNull();
	}

	[Fact]
	public void AssembleMultiFrame_FramesFromAnotherEcu_AreIgnored()
	{
		var raw =
			"7E8 10 14 49 02 01 57 46 30\r" +
			"7E9 10 14 49 02 01 11 22 33\r" +
			"7E8 21 41 5A 5A 5A 5A 5A 5A\r" +
			"7E9 21 44 55 66 77 88 99 AA\r" +
			"7E8 22 5A 5A 5A 5A 5A 5A 5A\r\r>";

		ObdResponseParser.AssembleMultiFrame(raw).Should().Be(ExpectedVinPayloadHex);
	}

	[Fact]
	public void AssembleMultiFrame_Noise_ReturnsNull()
	{
		ObdResponseParser.AssembleMultiFrame("NO DATA\r\r>").Should().BeNull();
		ObdResponseParser.AssembleMultiFrame(string.Empty).Should().BeNull();
	}

	[Fact]
	public void Parse_MultiFrameVinAnswer_StripsTheModeAndPidEcho()
	{
		var response = ObdResponseParser.Parse(vinAnswerCanForm, 0x09, 0x02);

		response.Kind.Should().Be(ObdResponseKind.Data);
		response.EcuHeader.Should().Be("7E8");
		response.Data.Should().HaveCount(18);
		response.Data[0].Should().Be(0x01);
		Encoding.ASCII.GetString(response.Data[1..]).Should().Be(ExpectedVin);
	}

	[Fact]
	public void Parse_MultiFrameVinAnswerInElmLineForm_StripsTheModeAndPidEcho()
	{
		var response = ObdResponseParser.Parse(vinAnswerElmLineForm, 0x09, 0x02);

		response.Kind.Should().Be(ObdResponseKind.Data);
		Encoding.ASCII.GetString(response.Data[1..]).Should().Be(ExpectedVin);
	}
}
