using System.Text;
using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Oem;
using CarDoc.Core.Pids;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Tests.Oem;

/// <summary>
/// The UDS layer exists to keep three outcomes apart that every naive implementation collapses into
/// one "error": a module that refused (7F - it EXISTS), an address nobody lives at (NO DATA) and a
/// dead link (the request never reached the bus). Most of these tests are about that distinction,
/// and the rest are about the receive filter, which silently kills the standard PID path when it is
/// left behind.
/// </summary>
public class UdsClientTests
{
	/// <summary>Headers on, single frame: "06" is the ISO-TP length, "62" echoes service 0x22.</summary>
	const string singleFrameAnswer = "7E9 06 62 F1 90 41 42 43";

	/// <summary>The same answer with ATH0: the adapter has stripped header and length itself.</summary>
	const string singleFrameAnswerWithoutHeaders = "62 F1 90 41 42 43";

	/// <summary>A refusal: service 0x22, code 0x31 "request out of range". The module is alive.</summary>
	const string negativeAnswer = "7E9 03 7F 22 31";

	/// <summary>A VIN reassembled by the adapter itself: a length line, then numbered data lines.</summary>
	const string formattedVinAnswer =
		"014\r0: 62 F1 90 56 46 31\r1: 43 52 4A 4C 30 48 35\r2: 36 30 30 30 30 30 30";

	/// <summary>The same VIN as raw ISO-TP frames: a first frame "10 14" and consecutive "21", "22".</summary>
	const string rawVinAnswer =
		"7E9 10 14 62 F1 90 56 46 31\r7E9 21 43 52 4A 4C 30 48 35\r7E9 22 36 30 30 30 30 30 30";

	static readonly byte[] vinIdentifier = [0xF1, 0x90];

	[Fact]
	public async Task ReadsAPositiveAnswerAndStripsBothEchoes()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.Data);
		result.IsSuccess.Should().BeTrue();
		result.EcuResponded.Should().BeTrue();
		result.Data.Should().Equal([0x41, 0x42, 0x43]);
		result.EcuHeader.Should().Be("7E1");
		result.RawText.Should().Be(singleFrameAnswer);
	}

	[Fact]
	public async Task ReadsAnAnswerThatArrivedWithHeadersTurnedOff()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswerWithoutHeaders);
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Data.Should().Equal([0x41, 0x42, 0x43]);
	}

	[Fact]
	public async Task ARefusalMeansTheModuleExists()
	{
		var connection = new FakeConnection().Script("22F190", negativeAnswer);
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.NegativeResponse);
		result.IsSuccess.Should().BeFalse();

		// This is the whole point: a refusal is a SUCCESSFUL probe, not silence and not an error.
		result.EcuResponded.Should().BeTrue();
		result.Negative.Should().NotBeNull();
		result.Negative!.Service.Should().Be(0x22);
		result.Negative.Code.Should().Be(0x31);
		result.Negative.KnownCode.Should().Be(NegativeResponseCode.RequestOutOfRange);
		result.Data.Should().BeEmpty();
	}

	[Fact]
	public async Task ARefusalOfTheLegacyService21IsReadTheSameWay()
	{
		var connection = new FakeConnection().Script("2101", "7F 21 11");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x21, [0x01], CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.NegativeResponse);
		result.Negative!.Service.Should().Be(0x21);
		result.Negative.KnownCode.Should().Be(NegativeResponseCode.ServiceNotSupported);
	}

	[Fact]
	public async Task UsesTheRefusalTheConnectionHadAlreadyParsed()
	{
		var negative = new NegativeResponse(0x22, 0x31, NegativeResponse.Describe(0x31));
		var connection = new FakeConnection()
			.ScriptResponse("22F190", ObdResponse.FromNegative(negative, 0x22, 0xF1, negativeAnswer));
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.NegativeResponse);
		result.Negative.Should().BeSameAs(negative);
	}

	[Fact]
	public async Task NoDataMeansThereIsNoModuleAtThatAddress()
	{
		var connection = new FakeConnection().Script("22F190", "NO DATA");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E3", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.NoData);
		result.EcuResponded.Should().BeFalse();
		result.Negative.Should().BeNull();
	}

	[Fact]
	public async Task AnAdapterComplaintIsATransportError()
	{
		var connection = new FakeConnection().Script("22F190", "?");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.TransportError);
		result.EcuResponded.Should().BeFalse();
	}

	[Fact]
	public async Task ABrokenLinkIsATransportErrorAndNeverANegativeResponse()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer).ThrowOn("22F190");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.TransportError);
		result.Negative.Should().BeNull();
		result.EcuResponded.Should().BeFalse();
	}

	[Fact]
	public async Task ClearsTheReceiveFilterWhenTheExchangeSucceeds()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		// A BARE ATCRA, and it has to be the last word: "ATCRA 7E9" left behind hides the engine
		// ECU on 7E8 and turns every later standard 01xx read into NO DATA.
		Normalize(connection.Sent[^1]).Should().Be("ATCRA");
	}

	[Fact]
	public async Task ClearsTheReceiveFilterEvenWhenTheExchangeBlowsUp()
	{
		var connection = new FakeConnection().ThrowOn("22F190");
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		connection.Sent.Should().NotBeEmpty();
		Normalize(connection.Sent[^1]).Should().Be("ATCRA");
	}

	[Fact]
	public async Task ClearsTheReceiveFilterEvenWhenTheCallerCancels()
	{
		// Cancelled MID sequence, right after the request went out: that is the moment a stale
		// "ATCRA 7E9" would survive, and the adapter would then hide the engine ECU on 7E8 from
		// every later standard read. Cancelling before the call is a different case - see below.
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);
		using var cancellation = new CancellationTokenSource();
		connection.OnCommand = command =>
		{
			if (string.Equals(Normalize(command), "22F190", StringComparison.Ordinal))
			{
				cancellation.Cancel();
			}
		};

		Func<Task> read = () => client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, cancellation.Token);

		await read.Should().ThrowAsync<OperationCanceledException>();

		// The cleanup runs on CancellationToken.None precisely so that it still happens here - and
		// it happens INSIDE the exclusive region, so nothing can be read through the stale filter.
		Normalize(connection.Sent[^1]).Should().Be("ATCRA");
	}

	[Fact]
	public async Task SendsNothingAtAllWhenTheCallerCancelsBeforeTheExchangeStarts()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);
		using var cancellation = new CancellationTokenSource();
		await cancellation.CancelAsync();

		Func<Task> read = () => client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, cancellation.Token);

		await read.Should().ThrowAsync<OperationCanceledException>();

		// No ATSH was ever sent, so there is no receive filter to restore: an exchange that never
		// entered the exclusive region left the adapter exactly as it found it. Sending a bare
		// ATCRA anyway would be one more command on a half-duplex link for no reason at all.
		connection.Sent.Should().BeEmpty();
	}

	[Fact]
	public async Task TheWholeAddressedSequenceRunsInOneExclusiveRegion()
	{
		// One region, not six gated calls: ATSH, the flow control triple, the request and the
		// closing bare ATCRA have to reach the adapter with nothing at all in between.
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		connection.ExclusiveRegions.Should().Be(1);
	}

	[Fact]
	public async Task AddressesTheModuleBeforeItAsks()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		var commands = connection.Sent.Select(Normalize).ToList();
		var requestIndex = commands.IndexOf("22F190");
		requestIndex.Should().BeGreaterThan(0);
		commands.Take(requestIndex).Should().Contain(command => command.Contains("7E1", StringComparison.Ordinal));
	}

	[Fact]
	public async Task SetsUpFlowControlSoALongAnswerCanArrive()
	{
		var connection = new FakeConnection().Script("22F190", formattedVinAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		// Anything longer than seven bytes needs a flow control frame sent back with OUR header.
		var commands = connection.Sent.Select(Normalize).ToList();
		commands.Should().Contain("ATFCSH7E1");
		commands.Should().Contain("ATFCSD300000");
		commands.Should().Contain("ATFCSM1");
	}

	[Fact]
	public async Task PointsTheAdapterBackAtTheBroadcastAddressAfterAnAddressedRead()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		// ATSH outlives the exchange: left on 7E1, every later 01xx poll goes to the gearbox alone
		// and the engine's PIDs all read NO DATA.
		var commands = connection.Sent.Select(Normalize).ToList();
		commands.Last(static command => command.StartsWith("ATSH", StringComparison.Ordinal)).Should().Be("ATSH7DF");
		commands.LastIndexOf("ATSH7DF").Should().BeGreaterThan(commands.IndexOf("22F190"));
		commands[^1].Should().Be("ATCRA");
	}

	[Fact]
	public async Task HandsFlowControlBackToTheAdapterAfterAnAddressedRead()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		// ATFCSM 1 left behind sends the flow control of every later multi-frame answer - a VIN
		// from the engine, say - to 7E1, and the engine never sends the rest.
		var commands = connection.Sent.Select(Normalize).ToList();
		commands.LastIndexOf("ATFCSM0").Should().BeGreaterThan(commands.IndexOf("22F190"));
	}

	[Fact]
	public async Task PointsTheAdapterBackAtTheBroadcastAddressEvenWhenTheCallerCancels()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);
		using var cancellation = new CancellationTokenSource();
		connection.OnCommand = command =>
		{
			if (string.Equals(Normalize(command), "22F190", StringComparison.Ordinal))
			{
				cancellation.Cancel();
			}
		};

		Func<Task> read = () => client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, cancellation.Token);

		await read.Should().ThrowAsync<OperationCanceledException>();

		var commands = connection.Sent.Select(Normalize).ToList();
		var request = commands.IndexOf("22F190");
		commands.Skip(request).Should().Contain("ATSH7DF").And.Contain("ATFCSM0");
		commands[^1].Should().Be("ATCRA");
	}

	[Fact]
	public async Task PointsA29BitReadBackAtThe29BitBroadcastAddress()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswerWithoutHeaders);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("DA10F1", 0x22, vinIdentifier, CancellationToken.None);

		var commands = connection.Sent.Select(Normalize).ToList();
		commands.Last(static command => command.StartsWith("ATSH", StringComparison.Ordinal)).Should().Be("ATSHDB33F1");
	}

	[Fact]
	public async Task FlowControlCanBeTurnedOffToSaveThreeRoundTrips()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection) { UseFlowControl = false };

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		connection.Sent.Select(Normalize).Should().NotContain(command => command.StartsWith("ATFC", StringComparison.Ordinal));
	}

	[Fact]
	public async Task ReassemblesAnAnswerTheAdapterSplitOverSeveralLines()
	{
		var connection = new FakeConnection().Script("22F190", formattedVinAnswer);
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.Data);
		result.Data.Should().HaveCount(17);
		Encoding.ASCII.GetString(result.Data).Should().Be("VF1CRJL0H56000000");
	}

	[Fact]
	public async Task ReadsFramesPrintedWithHeadersButNoSpaces()
	{
		// Verbatim from the Lancer X CVT through the FNIRSI adapter (ATH1 + ATS0): the header is
		// glued to the bytes, and "10 12" declares 18 bytes, two of them the "61 03" echo.
		var connection = new FakeConnection().Script(
			"2103",
			"7E91012610302021D7F\r7E921EA00000000F973\r7E9224D002C00000048");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x21, [0x03], CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.Data);
		result.Data.Should().Equal(0x02, 0x02, 0x1D, 0x7F, 0xEA, 0x00, 0x00, 0x00, 0x00, 0xF9, 0x73, 0x4D, 0x00, 0x2C, 0x00, 0x00);
	}

	[Fact]
	public async Task ReassemblesRawIsoTpFrames()
	{
		var connection = new FakeConnection().Script("22F190", rawVinAnswer);
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		// The "10 14" first frame declares 20 bytes; three of them are the service and identifier
		// echo, so exactly 17 are left - the length of a VIN.
		Encoding.ASCII.GetString(result.Data).Should().Be("VF1CRJL0H56000000");
	}

	[Fact]
	public async Task KeepsTheModuleItAskedWhenAnotherOneTalksAtTheSameTime()
	{
		// A module answers from an address 8 higher than the one it was asked on: ask 7E1, hear
		// 7E9. The engine ECU on 7E8 is answering something else and must not be mistaken for it.
		var connection = new FakeConnection().Script("22F190", "7E8 03 7F 22 31\r7E9 06 62 F1 90 41 42 43");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Kind.Should().Be(UdsResultKind.Data);
		result.Data.Should().Equal([0x41, 0x42, 0x43]);
	}

	[Fact]
	public async Task IgnoresTheAdapterEchoOfOurOwnRequest()
	{
		var connection = new FakeConnection().Script("22F190", "22F190\r62 F1 90 41 42 43");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Data.Should().Equal([0x41, 0x42, 0x43]);
	}

	[Fact]
	public async Task IgnoresTheSearchingNoiseOfAnAutoDetectingAdapter()
	{
		var connection = new FakeConnection().Script("22F190", "SEARCHING...\r" + singleFrameAnswer);
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		result.Data.Should().Equal([0x41, 0x42, 0x43]);
	}

	[Fact]
	public async Task ProbeReportsWhoAnsweredAndWhoRefused()
	{
		var connection = new FakeConnection()
			.Script("22F190", "7E8 06 62 F1 90 41 42 43")
			.Script("22F190", "7E9 03 7F 22 31")
			.Script("22F190", "NO DATA");
		var client = new UdsClient(connection);

		var results = await client.ProbeEcusAsync(["7E0", "7E1", "7E2"], CancellationToken.None);

		results.Should().HaveCount(3);

		results[0].Header.Should().Be("7E0");
		results[0].Responded.Should().BeTrue();
		results[0].AnsweredNegatively.Should().BeFalse();

		// 7E1 said no, which is proof that there is something there to say it.
		results[1].Header.Should().Be("7E1");
		results[1].Responded.Should().BeTrue();
		results[1].AnsweredNegatively.Should().BeTrue();

		results[2].Header.Should().Be("7E2");
		results[2].Responded.Should().BeFalse();
		results[2].AnsweredNegatively.Should().BeFalse();
	}

	[Fact]
	public async Task ProbesOneAddressAfterTheOtherAndClearsTheFilterBetweenThem()
	{
		var connection = new FakeConnection();
		var client = new UdsClient(connection);

		await client.ProbeEcusAsync(["7E0", "7E1"], CancellationToken.None);

		// The adapter is half-duplex, so the second request may only start after the first exchange
		// has been closed off with a bare ATCRA.
		var commands = connection.Sent.Select(Normalize).ToList();
		var firstRequest = commands.IndexOf("22F190");
		var secondRequest = commands.LastIndexOf("22F190");
		var clearBetween = commands.FindIndex(firstRequest, command => command == "ATCRA");

		secondRequest.Should().BeGreaterThan(firstRequest);
		clearBetween.Should().BeInRange(firstRequest, secondRequest);
	}

	[Fact]
	public async Task ProbeWalksTheEightStandardAddressesByDefault()
	{
		var connection = new FakeConnection();
		var client = new UdsClient(connection);

		var results = await client.ProbeEcusAsync(UdsClient.DefaultEcuHeaders, CancellationToken.None);

		results.Select(result => result.Header).Should().Equal(["7E0", "7E1", "7E2", "7E3", "7E4", "7E5", "7E6", "7E7"]);
		results.Should().OnlyContain(result => !result.Responded);
	}

	[Fact]
	public async Task RejectsARequestWithoutAHeader()
	{
		var client = new UdsClient(new FakeConnection());

		Func<Task> read = () => client.ReadByIdentifierAsync(" ", 0x22, vinIdentifier, CancellationToken.None);

		await read.Should().ThrowAsync<ArgumentException>();
	}

	[Fact]
	public async Task RejectsARequestWithoutIdentifierBytes()
	{
		var client = new UdsClient(new FakeConnection());

		Func<Task> read = () => client.ReadByIdentifierAsync("7E1", 0x22, [], CancellationToken.None);

		await read.Should().ThrowAsync<ArgumentException>();
	}

	[Fact]
	public async Task RejectsANullIdentifier()
	{
		var client = new UdsClient(new FakeConnection());

		Func<Task> read = () => client.ReadByIdentifierAsync("7E1", 0x22, null!, CancellationToken.None);

		await read.Should().ThrowAsync<ArgumentNullException>();
	}

	[Fact]
	public async Task RejectsANullListOfHeaders()
	{
		var client = new UdsClient(new FakeConnection());

		Func<Task> probe = () => client.ProbeEcusAsync(null!, CancellationToken.None);

		await probe.Should().ThrowAsync<ArgumentNullException>();
	}

	[Fact]
	public void RejectsANullConnection()
	{
		var act = () => new UdsClient(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public async Task FallsBackToKwpWhenAModuleRefusesUdsReadDtc()
	{
		// Mitsubishi modules of this era speak KWP2000: 19 02 is refused, 18 00 FF 00 answers.
		var connection = new FakeConnection()
			.Script("1902FF", "7F 19 11")
			.Script("1800FF00", "58 01 A2 3D 60");
		var client = new UdsClient(connection);

		var codes = await client.ReadExtendedDtcsAsync(["7B0"], 0xFF, CancellationToken.None);

		codes.Should().ContainSingle();
		codes[0].Code.Should().Be("B223D");
		codes[0].EcuHeader.Should().Be("7B0");
	}

	[Fact]
	public async Task AsksKwpWhenAModuleIgnoresUdsReadDtc()
	{
		// Silence on 19 02 is not proof of an empty address: a filter left behind once hid 7E0 and
		// 7E1 on the Lancer X that way, so KWP is asked as well.
		var connection = new FakeConnection().Script("1800FF00", "58 01 A2 3D 60");
		var client = new UdsClient(connection);

		var codes = await client.ReadExtendedDtcsAsync(["7B0"], 0xFF, CancellationToken.None);

		codes.Should().ContainSingle().Which.Code.Should().Be("B223D");
	}

	[Fact]
	public async Task ReadsKwpDtcsInsideTheMitsubishiDiagnosticSession()
	{
		// The Lancer X log: 7E0 refuses 19 02 with 7F 19 80 and 18 02 FF 00 with 7F 18 12 (bad
		// format). Mitsubishi tools open session 10 92, ask 18 00 FF 00 and hand back with 10 81.
		var connection = new FakeConnection()
			.Script("1902FF", "7E8037F1980")
			.Script("1802FF00", "7E8037F1812")
			.Script("1800FF00", "7E80558010443E0");
		var client = new UdsClient(connection);

		var codes = await client.ReadExtendedDtcsAsync(["7E0"], 0xFF, CancellationToken.None);

		codes.Should().ContainSingle().Which.Code.Should().Be("P0443");
		connection.Sent.Select(Normalize).Should().ContainInOrder("1092", "1800FF00", "1081");
	}

	[Fact]
	public async Task HearsEvery7xxAnswerOfAModuleOutsideTheObdRange()
	{
		// The adapter only listens to 7E8..7EF by default, and a Mitsubishi body module is not
		// known to answer on request + 8, so the filter opens to the whole 7xx range.
		var connection = new FakeConnection().Script("2101", "7F 21 11");
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7B0", 0x21, [0x01], CancellationToken.None);

		var commands = connection.Sent.Select(Normalize).ToList();
		commands.Should().ContainInOrder("ATCF700", "ATCM700", "2101");
		commands[^1].Should().Be("ATCRA");
	}

	[Fact]
	public async Task HearsAMitsubishiBodyModuleOnItsOwnAnswerAddress()
	{
		// Mitsubishi body modules answer far from their request id: the SRS is asked on 6E0 and
		// answers on 51C, which neither request + 8 nor the 7xx filter would let through.
		var connection = new FakeConnection().Script("1092", "51C025092");
		var client = new UdsClient(connection);

		var result = await client.ReadByIdentifierAsync("6E0", 0x10, [0x92], CancellationToken.None);

		result.IsSuccess.Should().BeTrue();
		connection.Sent.Select(Normalize).Should().ContainInOrder("ATSH6E0", "ATCRA51C", "1092");
		connection.Sent.Select(Normalize).Should().NotContain("ATCF700");
	}

	[Fact]
	public async Task LeavesTheDefaultFilterAloneInsideTheObdRange()
	{
		var connection = new FakeConnection().Script("22F190", singleFrameAnswer);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, vinIdentifier, CancellationToken.None);

		connection.Sent.Select(Normalize).Should().NotContain("ATCRA7E9");
	}

	static string Normalize(string command) =>
		string.Concat(command.Where(static character => !char.IsWhiteSpace(character))).ToUpperInvariant();

	/// <summary>
	/// An <see cref="IObdConnection"/> that replays canned adapter text and records every command.
	/// </summary>
	/// <remarks>
	/// Answers are queued per command and the last one is sticky, which is what lets a probe walk
	/// several addresses with the same "22F190" request and get a different answer at each.
	/// </remarks>
	sealed class FakeConnection : IObdConnection
	{
		readonly Dictionary<string, Queue<ObdResponse>> script = new(StringComparer.Ordinal);
		readonly List<string> sent = [];
		string? failOn;

		public bool IsConnected => true;

		public ObdProtocol Protocol => ObdProtocol.Iso15765Can11Bit250;

		public string? AdapterIdentifier => "ELM327 v1.5";

		/// <summary>What an unscripted command gets, exactly like a real adapter with nothing to say.</summary>
		public string DefaultResponse { get; set; } = "NO DATA";

		/// <summary>Every command as it was handed over, untouched, in order.</summary>
		public IReadOnlyList<string> Sent => sent;

		/// <summary>How many times an exclusive region was opened on this connection.</summary>
		public int ExclusiveRegions { get; private set; }

		/// <summary>Called with every command as it arrives, so a test can cancel mid sequence.</summary>
		public Action<string>? OnCommand { get; set; }

		/// <summary>Nothing here ever raises it; the accessors keep the compiler quiet about that.</summary>
		public event EventHandler<InitializationStep>? InitializationProgress
		{
			add { }
			remove { }
		}

		public FakeConnection Script(string command, string response) =>
			ScriptResponse(command, ToResponse(response));

		public FakeConnection ScriptResponse(string command, ObdResponse response)
		{
			var key = Normalize(command);
			if (!script.TryGetValue(key, out var queue))
			{
				queue = new Queue<ObdResponse>();
				script[key] = queue;
			}

			queue.Enqueue(response);
			return this;
		}

		/// <summary>Makes this command kill the link, to exercise the cleanup path.</summary>
		public FakeConnection ThrowOn(string command)
		{
			failOn = Normalize(command);
			return this;
		}

		public Task<ObdResponse> SendRawAsync(string command, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			sent.Add(command);
			OnCommand?.Invoke(command);

			var key = Normalize(command);
			if (string.Equals(key, failOn, StringComparison.Ordinal))
			{
				throw new IOException("The Bluetooth link dropped mid exchange.");
			}

			if (script.TryGetValue(key, out var queue) && queue.Count > 0)
			{
				return Task.FromResult(queue.Count == 1 ? queue.Peek() : queue.Dequeue());
			}

			return Task.FromResult(ToResponse(DefaultResponse));
		}

		/// <summary>
		/// Runs the body straight away, counting the region so a test can prove there was one.
		/// </summary>
		/// <remarks>
		/// The fake is single threaded, so there is no gate to take: what matters here is that the
		/// client ASKS for an exclusive region and sends the whole addressed sequence inside it.
		/// <see cref="Elm327ConnectionTests"/> is where the real serialisation is proven.
		/// </remarks>
		public Task<T> RunExclusiveAsync<T>(
			Func<IObdExchange, CancellationToken, Task<T>> body,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(body);
			cancellationToken.ThrowIfCancellationRequested();
			ExclusiveRegions++;
			return body(this, cancellationToken);
		}

		public Task<InitializationResult> InitializeAsync(VehicleProfile? profile, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<PidReading> ReadPidAsync(PidDefinition pid, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<IReadOnlyList<byte>> ReadSupportedPidsAsync(byte mode, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<IReadOnlyList<DtcRecord>> ReadDtcsAsync(DtcKind kind, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<bool> ClearDtcsAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<string?> ReadVinAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<string?> ReadCalibrationIdAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<double?> ReadBatteryVoltageAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		static ObdResponse ToResponse(string text)
		{
			if (text.Contains("NO DATA", StringComparison.OrdinalIgnoreCase))
			{
				return ObdResponse.NoData(0, null, text);
			}

			return text.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || text.Trim() == "?"
				? ObdResponse.Error(text)
				: ObdResponse.Status(ObdResponseKind.Data, text);
		}
	}
}
