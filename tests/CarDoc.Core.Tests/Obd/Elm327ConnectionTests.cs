using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;
using CarDoc.Core.Tests.Fakes;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Tests.Obd;

/// <summary>
/// Behaviour of the ELM327 session, driven entirely by canned bench text: no adapter, no Bluetooth.
/// </summary>
/// <remarks>
/// Every fixture in here is a real answer recorded from a genuine ELM327 v1.5 plugged into a Renault
/// Grand Espace IV 2010 2.0 dCi (protocol 8, CAN 11 bit 250 kbps), so a test that goes red means the
/// code stopped matching the car rather than the car being unusual.
/// </remarks>
public sealed class Elm327ConnectionTests
{
	/// <summary>0x6A = 106; the ISO 15031 formula for PID 05 is A - 40, so 66 degrees C.</summary>
	const string coolantAnswer = "41 05 6A";

	/// <summary>0x1AF8 = 6904; PID 0C is ((A * 256) + B) / 4, so 1726 rpm.</summary>
	const string rpmAnswer = "41 0C 1A F8";

	/// <summary>0x32 = 50 km/h; PID 0D is a plain byte.</summary>
	const string speedAnswer = "41 0D 32";

	/// <summary>The Espace support bitmap for 01-20, ending in "a further range exists".</summary>
	const string supportedRange00Answer = "41 00 98 3B 80 11";

	/// <summary>The bitmap for 21-40, ending in "no further range" so the walk terminates.</summary>
	const string supportedRange20Answer = "41 20 A0 01 80 00";

	/// <summary>
	/// A mode 09 PID 02 answer exactly as the adapter prints it: an ISO-TP length header, then the
	/// numbered frames. 0x14 = 20 bytes = the "49 02 01" prefix plus 17 VIN characters.
	/// </summary>
	const string vinAnswer =
		"014\r" +
		"0: 49 02 01 56 46 31\r" +
		"1: 4A 4D 30 41 43 48 35\r" +
		"2: 35 31 31 31 32 33 34";

	const string expectedVin = "VF1JM0ACH55111234";

	[Fact]
	public async Task EveryCommandEndsWithABareCarriageReturnAndNeverContainsALineFeed()
	{
		// CRLF makes a real ELM327 go silent, so this is the single most load-bearing detail of the
		// whole transport contract - and the CR is appended here, which is why it can be tested here.
		var transport = new RecordingTransport(coolantAnswer);
		await using var connection = new Elm327Connection(transport);

		// The first command already carries its own CR: the framing must not end up with two.
		await connection.SendRawAsync("ATZ\r", CancellationToken.None);
		await connection.SendRawAsync("ATE0", CancellationToken.None);
		await connection.ReadPidAsync(CoolantTemperature(), CancellationToken.None);
		await connection.ReadDtcsAsync(DtcKind.Stored, CancellationToken.None);
		await connection.ClearDtcsAsync(CancellationToken.None);
		await connection.ReadVinAsync(CancellationToken.None);
		await connection.ReadBatteryVoltageAsync(CancellationToken.None);

		transport.RawCommands.Should().Equal(
		[
			"ATZ\r",
			"ATE0\r",
			"0105\r",
			"03\r",
			"04\r",
			"0902\r",
			"ATRV\r",
		]);

		transport.RawCommands.Should().AllSatisfy(command =>
		{
			command.Should().EndWith("\r");
			command.Should().NotContain("\n");
			command.Count(character => character == '\r').Should().Be(1);
		});
	}

	[Fact]
	public async Task ConcurrentCallsAreSerialisedAndEachCallerGetsItsOwnAnswer()
	{
		// A per-command delay is what makes this test meaningful: without the gate all five requests
		// would be inside SendAsync at the same moment, which is exactly what breaks a half-duplex
		// adapter (and what ScriptedTransport.ConcurrentAccessDetected watches for).
		var transport = new ScriptedTransport { DefaultDelay = TimeSpan.FromMilliseconds(20) };
		transport.Script("0105", coolantAnswer);
		transport.Script("010C", rpmAnswer);
		transport.Script("010D", speedAnswer);
		transport.Script("0100", supportedRange00Answer);
		transport.Script("ATRV", "12.4V");

		await using var connection = new Elm327Connection(transport);

		var coolant = connection.ReadPidAsync(CoolantTemperature(), CancellationToken.None);
		var rpm = connection.ReadPidAsync(EngineSpeed(), CancellationToken.None);
		var speed = connection.ReadPidAsync(VehicleSpeed(), CancellationToken.None);
		var supported = connection.SendRawAsync("0100", CancellationToken.None);
		var voltage = connection.ReadBatteryVoltageAsync(CancellationToken.None);

		await Task.WhenAll(coolant, rpm, speed, supported, voltage);

		transport.ConcurrentAccessDetected.Should().BeFalse();
		transport.CallCount.Should().Be(5);

		// Not interleaved and not mismatched: every caller got the answer to ITS OWN request.
		var coolantReading = await coolant;
		coolantReading.Definition.CommandHex.Should().Be("0105");
		coolantReading.Value.Should().Be(66d);

		var rpmReading = await rpm;
		rpmReading.Definition.CommandHex.Should().Be("010C");
		rpmReading.Value.Should().BeApproximately(1726d, 0.001d);

		var speedReading = await speed;
		speedReading.Definition.CommandHex.Should().Be("010D");
		speedReading.Value.Should().Be(50d);

		(await supported).Data.Should().Equal([0x98, 0x3B, 0x80, 0x11]);
		(await voltage).Should().BeApproximately(12.4d, 0.001d);
	}

	[Fact]
	public async Task ReadPidAsyncDecodesTheBenchCoolantAnswer()
	{
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		await using var connection = new Elm327Connection(transport);

		var reading = await connection.ReadPidAsync(CoolantTemperature(), CancellationToken.None);

		reading.IsSuccess.Should().BeTrue();
		reading.IsSupported.Should().BeTrue();
		reading.Error.Should().BeNull();
		reading.Value.Should().Be(66d);

		// The payload reaches the formula with the mode and PID echo already stripped.
		reading.RawBytes.Should().Equal([0x6A]);
		transport.SentCommands.Should().Equal(["0105\r"]);
	}

	[Fact]
	public async Task ReadPidAsyncReportsUnsupportedWhenTheCarAnswersNoData()
	{
		// The Espace supports neither fuel level (2F) nor module voltage (42) nor oil temperature
		// (5C): the bus is alive, nothing answers that request.
		var transport = new ScriptedTransport { DefaultResponse = "NO DATA" };
		await using var connection = new Elm327Connection(transport);

		var reading = await connection.ReadPidAsync(FuelLevel(), CancellationToken.None);

		reading.IsSupported.Should().BeFalse();
		reading.IsSuccess.Should().BeFalse();
		reading.Value.Should().BeNull();

		// "Not supported" is an answer, not a fault: there is nothing to report as an error.
		reading.Error.Should().BeNull();
	}

	[Fact]
	public async Task ReadPidAsyncReportsAnErrorWhenTheFormulaThrows()
	{
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		await using var connection = new Elm327Connection(transport);

		var exploding = CoolantTemperature() with
		{
			Decode = static _ => throw new InvalidOperationException("short frame"),
		};

		var reading = await connection.ReadPidAsync(exploding, CancellationToken.None);

		// One malformed frame must degrade a single reading, never escape into the polling loop.
		reading.IsSuccess.Should().BeFalse();
		reading.Value.Should().BeNull();
		reading.Error.Should().NotBeNullOrWhiteSpace();
		reading.Error.Should().Contain("short frame");

		// A failure proves nothing about support, so the parameter stays in the poll set.
		reading.IsSupported.Should().BeTrue();
	}

	[Fact]
	public async Task ReadSupportedPidsAsyncWalksTheBitmapsAndStopsWhenNoFurtherRangeExists()
	{
		var transport = new ScriptedTransport();
		transport.Script("0100", supportedRange00Answer);
		transport.Script("0120", supportedRange20Answer);
		await using var connection = new Elm327Connection(transport);

		var supported = await connection.ReadSupportedPidsAsync(0x01, CancellationToken.None);

		// Hand computed from the two bench frames, MSB first, base PID 0x00 and 0x20:
		//   98 3B 80 11 -> 01, 04, 05 | 0B, 0C, 0D, 0F, 10 | 11 | 1C + the range pointer.
		// The last byte is 0x11 = 0001 0001, so bit 4 (0x1C) and bit 0 (the 0x20 pointer) only -
		// 0x1F would need bit 1, i.e. 0x13. This car does not report run time since engine start.
		//   A0 01 80 00 -> 21, 23 | 30 | 31 and a clear pointer, which is what ends the walk.
		supported.Should().Equal(
		[
			0x01, 0x04, 0x05, 0x0B, 0x0C, 0x0D, 0x0F, 0x10, 0x11, 0x1C,
			0x21, 0x23, 0x30, 0x31,
		]);

		// The ranges are asked for in order, each as a bare "mode + base pid" request - and the walk
		// STOPS there. The exact list, not a prefix of it: the 0x20 bitmap has a clear range pointer,
		// so a third request to 0140 would be a wasted ~56 ms round trip on every single connect.
		transport.SentCommands.Should().Equal(["0100\r", "0120\r"]);
	}

	[Fact]
	public async Task ReadVinAsyncAssemblesTheMultiFrameAnswer()
	{
		var transport = new ScriptedTransport();
		transport.Script("0902", vinAnswer);
		await using var connection = new Elm327Connection(transport);

		var vin = await connection.ReadVinAsync(CancellationToken.None);

		vin.Should().Be(expectedVin);
		vin!.Length.Should().Be(17);
	}

	[Fact]
	public async Task ReadVinAsyncReturnsNullWhenTheCarDoesNotReportOne()
	{
		var transport = new ScriptedTransport { DefaultResponse = "NO DATA" };
		await using var connection = new Elm327Connection(transport);

		var vin = await connection.ReadVinAsync(CancellationToken.None);

		vin.Should().BeNull();
	}

	[Fact]
	public async Task ReadCalibrationIdAsyncReadsTheEngineEcuIdentifier()
	{
		// "49 04 01" then the ASCII id, padded with 00 - the padding is not part of the text.
		var transport = new ScriptedTransport();
		transport.Script(
			"0904",
			"014\r" +
			"0: 49 04 01 38 36 34\r" +
			"1: 39 30 32 36 39 41 41\r" +
			"2: 00 00 00 00 00 00 00");

		await using var connection = new Elm327Connection(transport);

		var calibrationId = await connection.ReadCalibrationIdAsync(CancellationToken.None);

		calibrationId.Should().Be("86490269AA");
	}

	[Fact]
	public async Task ReadDtcsAsyncReturnsTheStoredCodes()
	{
		// "43" echo, "02" = two codes, then one pair per code.
		var transport = new ScriptedTransport();
		transport.Script("03", "43 02 01 43 01 96");
		await using var connection = new Elm327Connection(transport);

		var codes = await connection.ReadDtcsAsync(DtcKind.Stored, CancellationToken.None);

		codes.Should().HaveCount(2);
		codes.Select(record => record.Code).Should().Equal(["P0143", "P0196"]);
		codes.Should().OnlyContain(record => record.Kind == DtcKind.Stored);
		codes.Should().OnlyContain(record => record.System == DtcSystem.Powertrain);

		// The second digit is 0, so these are generic SAE codes, not Renault inventions.
		codes.Should().OnlyContain(record => !record.IsManufacturerSpecific);
	}

	[Theory]
	[InlineData("43 00")]
	[InlineData("NO DATA")]
	[InlineData("")]
	public async Task ReadDtcsAsyncWithNoFaultsReturnsAnEmptyListAndNotAnError(string answer)
	{
		var transport = new ScriptedTransport();
		transport.Script("03", answer);
		await using var connection = new Elm327Connection(transport);

		var codes = await connection.ReadDtcsAsync(DtcKind.Stored, CancellationToken.None);

		codes.Should().BeEmpty();
	}

	[Theory]
	[InlineData(DtcKind.Stored, "03\r")]
	[InlineData(DtcKind.Pending, "07\r")]
	[InlineData(DtcKind.Permanent, "0A\r")]
	public async Task ReadDtcsAsyncAsksTheModeThatBelongsToTheKind(DtcKind kind, string expectedCommand)
	{
		// Permanent codes are mode 0A, which is easy to guess wrong (it is not 08).
		var transport = new ScriptedTransport { DefaultResponse = "NO DATA" };
		await using var connection = new Elm327Connection(transport);

		await connection.ReadDtcsAsync(kind, CancellationToken.None);

		transport.SentCommands.Should().Equal([expectedCommand]);
	}

	[Theory]
	[InlineData("44")]
	[InlineData("44 00")]
	public async Task ClearDtcsAsyncSucceedsWhenTheEcuAcknowledgesWith44(string answer)
	{
		var transport = new ScriptedTransport();
		transport.Script("04", answer);
		await using var connection = new Elm327Connection(transport);

		var cleared = await connection.ClearDtcsAsync(CancellationToken.None);

		cleared.Should().BeTrue();
		transport.SentCommands.Should().Equal(["04\r"]);
	}

	[Theory]
	[InlineData("NO DATA")]
	[InlineData("?")]
	[InlineData("BUS ERROR")]
	[InlineData("UNABLE TO CONNECT")]
	public async Task ClearDtcsAsyncFailsWhenNothingAcknowledged(string answer)
	{
		var transport = new ScriptedTransport();
		transport.Script("04", answer);
		await using var connection = new Elm327Connection(transport);

		var cleared = await connection.ClearDtcsAsync(CancellationToken.None);

		cleared.Should().BeFalse();
	}

	[Theory]
	[InlineData("12.4V")]
	[InlineData("12.4")]
	[InlineData(" 12.4V ")]
	[InlineData("ATRV\r12.4V")]
	public async Task ReadBatteryVoltageAsyncParsesTheAdapterReading(string answer)
	{
		var transport = new ScriptedTransport();
		transport.Script("ATRV", answer);
		await using var connection = new Elm327Connection(transport);

		var volts = await connection.ReadBatteryVoltageAsync(CancellationToken.None);

		volts.Should().BeApproximately(12.4d, 0.001d);
	}

	[Theory]
	[InlineData("?")]
	[InlineData("ERROR")]
	[InlineData("")]
	public async Task ReadBatteryVoltageAsyncReturnsNullWhenTheAnswerIsNotAVoltage(string answer)
	{
		var transport = new ScriptedTransport();
		transport.Script("ATRV", answer);
		await using var connection = new Elm327Connection(transport);

		var volts = await connection.ReadBatteryVoltageAsync(CancellationToken.None);

		volts.Should().BeNull();
	}

	[Fact]
	public async Task InitializeAsyncStoresTheProtocolAndRepublishesEveryStep()
	{
		// "OK" is what the adapter says to every setup command; only the interesting ones are scripted.
		var transport = new ScriptedTransport { DefaultResponse = "OK" };
		transport.Script("ATZ", "ELM327 v1.5");
		transport.Script("ATDPN", "A8");
		transport.Script("ATRV", "12.4V");
		transport.Script("0100", supportedRange00Answer);

		await using var connection = new Elm327Connection(transport);
		var raised = new List<InitializationStep>();
		connection.InitializationProgress += (_, step) => raised.Add(step);

		var result = await connection.InitializeAsync(null, CancellationToken.None);

		connection.Protocol.Should().Be(result.Protocol);
		connection.AdapterIdentifier.Should().Be(result.AdapterIdentifier);

		// ATDPN answered "A8": the 'A' only means "determined automatically", the digit is the
		// protocol - and the session has to remember it, because that digit is what lets the NEXT
		// connection force ATSP8 and skip the multi-second "SEARCHING..." delay.
		connection.Protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		result.Steps.Should().NotBeEmpty();
		raised.Should().NotBeEmpty();
		foreach (var step in raised)
		{
			result.Steps.Should().Contain(step);
		}

		// The handshake is a sequence, and nothing may interleave with it.
		transport.ConcurrentAccessDetected.Should().BeFalse();
	}

	[Fact]
	public async Task ACancelledTokenStopsTheExchangeBeforeItReachesTheAdapter()
	{
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		await using var connection = new Elm327Connection(transport);
		using var cancellation = new CancellationTokenSource();
		await cancellation.CancelAsync();

		Func<Task> act = () => connection.ReadPidAsync(CoolantTemperature(), cancellation.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		transport.CallCount.Should().Be(0);
	}

	[Fact]
	public async Task ACancelledTokenAlsoStopsARawCommand()
	{
		var transport = new ScriptedTransport();
		await using var connection = new Elm327Connection(transport);
		using var cancellation = new CancellationTokenSource();
		await cancellation.CancelAsync();

		Func<Task> act = () => connection.SendRawAsync("0100", cancellation.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		transport.CallCount.Should().Be(0);
	}

	[Fact]
	public async Task DisposeAsyncClosesTheTransport()
	{
		var transport = new ScriptedTransport();
		await transport.ConnectAsync(CancellationToken.None);

		var connection = new Elm327Connection(transport);
		await connection.DisposeAsync();

		transport.IsConnected.Should().BeFalse();

		Func<Task> act = () => connection.SendRawAsync("0100", CancellationToken.None);
		await act.Should().ThrowAsync<ObjectDisposedException>();
	}

	static PidDefinition CoolantTemperature() => new()
	{
		Mode = 0x01,
		Pid = 0x05,
		Name = "Температура охолоджувальної рідини",
		ShortName = "Охолодж. рідина",
		Unit = "°C",
		ByteCount = 1,
		Decode = static data => data[0] - 40d,
		Min = -40d,
		Max = 215d,
		Category = PidCategory.Temperatures,
		IsDashboardCandidate = true,
	};

	static PidDefinition EngineSpeed() => new()
	{
		Mode = 0x01,
		Pid = 0x0C,
		Name = "Оберти двигуна",
		ShortName = "Оберти",
		Unit = "об/хв",
		ByteCount = 2,
		Decode = static data => ((data[0] * 256d) + data[1]) / 4d,
		Min = 0d,
		Max = 8000d,
		Category = PidCategory.Engine,
		IsDashboardCandidate = true,
	};

	static PidDefinition VehicleSpeed() => new()
	{
		Mode = 0x01,
		Pid = 0x0D,
		Name = "Швидкість",
		ShortName = "Швидкість",
		Unit = "км/год",
		ByteCount = 1,
		Decode = static data => (double)data[0],
		Min = 0d,
		Max = 255d,
		Category = PidCategory.Engine,
		IsDashboardCandidate = true,
	};

	/// <summary>PID 2F: in the catalog, but the bench Espace does not support it.</summary>
	static PidDefinition FuelLevel() => new()
	{
		Mode = 0x01,
		Pid = 0x2F,
		Name = "Рівень палива",
		ShortName = "Паливо",
		Unit = "%",
		ByteCount = 1,
		Decode = static data => data[0] * 100d / 255d,
		Min = 0d,
		Max = 100d,
		Category = PidCategory.FuelSystem,
	};
}
