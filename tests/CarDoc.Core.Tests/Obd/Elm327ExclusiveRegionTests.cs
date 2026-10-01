using CarDoc.Core.Obd;
using CarDoc.Core.Oem;
using CarDoc.Core.Pids;
using CarDoc.Core.Tests.Fakes;

namespace CarDoc.Core.Tests.Obd;

/// <summary>
/// The half-duplex guarantee: an addressed sequence is ONE exchange as far as the adapter is
/// concerned, and disposal never destroys the gate under a request that is still in flight.
/// </summary>
/// <remarks>
/// These tests drive the real <see cref="UdsClient"/> over the real <see cref="Elm327Connection"/>
/// over a scripted transport, because the bug they pin down only exists where the three meet: the
/// client used to send "ATSH 7E1", the flow control triple, the request and the closing bare "ATCRA"
/// as six independent gated calls, so a concurrent poll could be served BETWEEN any two of them.
/// The consequences on the bench were a standard 01xx answered while the adapter was addressed to
/// another module, and - the nastier one - a 01xx read with 7E9's receive filter still in place,
/// which comes back "NO DATA" on a perfectly healthy bus.
/// </remarks>
public sealed class Elm327ExclusiveRegionTests
{
	/// <summary>0x6A = 106; PID 05 is A - 40, so 66 degrees C.</summary>
	const string coolantAnswer = "41 05 6A";

	/// <summary>A single frame positive answer to "22 F1 90", i.e. the VIN identifier.</summary>
	const string udsVinAnswer = "7E9 10 14 62 F1 90 56 46 31";

	/// <summary>Enough wire time per command that a broken gate really does interleave.</summary>
	static readonly TimeSpan commandDelay = TimeSpan.FromMilliseconds(20);

	/// <summary>Upper bound for every wait. Reaching it fails the test instead of hanging it.</summary>
	static readonly TimeSpan testTimeout = TimeSpan.FromSeconds(10);

	[Fact]
	public async Task AConcurrentPidReadCannotInterleaveIntoAnAddressedUdsSequence()
	{
		var transport = new ScriptedTransport { DefaultDelay = commandDelay };
		transport.Script("22F190", udsVinAnswer);
		transport.Script("0105", coolantAnswer);
		await transport.ConnectAsync(CancellationToken.None);

		await using var connection = new Elm327Connection(transport);
		var client = new UdsClient(connection);

		var uds = client.ReadByIdentifierAsync("7E1", 0x22, [0xF1, 0x90], CancellationToken.None);

		// Fired while the sequence is DEMONSTRABLY mid flight - the flow control triple has started,
		// the request itself has not gone out yet. This is the exact window the old code left open.
		await WaitUntilSentAsync(transport, "ATFCSM");
		var poll = connection.ReadPidAsync(CoolantTemperature(), CancellationToken.None);

		await Task.WhenAll(uds, poll).WaitAsync(testTimeout);

		var commands = Normalize(transport.SentCommands);
		var addressed = commands.IndexOf("ATSH7E1");
		var cleared = commands.LastIndexOf("ATCRA");
		var polled = commands.IndexOf("0105");

		addressed.Should().BeGreaterThanOrEqualTo(0);
		cleared.Should().BeGreaterThan(addressed);
		polled.Should().BeGreaterThanOrEqualTo(0);

		// The whole assertion in one line: the poll is either entirely before the sequence or
		// entirely after it, never inside. "After the closing ATCRA" is what it will be here,
		// because the sequence had already started when the poll asked for the gate.
		polled.Should().BeGreaterThan(cleared);

		// And the transport never saw two overlapping writes, which is what the hardware cannot
		// survive at all.
		transport.ConcurrentAccessDetected.Should().BeFalse();

		(await uds).EcuResponded.Should().BeTrue();
		(await poll).IsSuccess.Should().BeTrue();
	}

	[Fact]
	public async Task TheClosingClearFilterRunsInsideTheRegionEvenWhenTheRequestBlowsUp()
	{
		// Calls 1-4 are ATSH and the flow control triple, call 5 is the request itself. Killing the
		// link there is the case that matters: the receive filter is armed, the answer never comes,
		// and the bare ATCRA that restores the bus MUST still be the next thing on the wire - before
		// the waiting poll, not after it.
		var transport = new ScriptedTransport { DefaultDelay = commandDelay };
		transport.Script("0105", coolantAnswer);
		transport.ThrowOnCall(5, new IOException("The Bluetooth link dropped mid exchange."));
		await transport.ConnectAsync(CancellationToken.None);

		await using var connection = new Elm327Connection(transport);
		var client = new UdsClient(connection);

		var uds = client.ReadByIdentifierAsync("7E1", 0x22, [0xF1, 0x90], CancellationToken.None);
		await WaitUntilSentAsync(transport, "ATFCSM");
		var poll = connection.ReadPidAsync(CoolantTemperature(), CancellationToken.None);

		await Task.WhenAll(uds, poll).WaitAsync(testTimeout);

		var commands = Normalize(transport.SentCommands);
		var cleared = commands.LastIndexOf("ATCRA");
		var polled = commands.IndexOf("0105");

		cleared.Should().BeGreaterThanOrEqualTo(0);
		polled.Should().BeGreaterThan(cleared);
		transport.ConcurrentAccessDetected.Should().BeFalse();

		// A dead link is NOT "the ECU said no": nothing was learned about the module at 7E1.
		var result = await uds;
		result.Kind.Should().Be(UdsResultKind.TransportError);
		result.EcuResponded.Should().BeFalse();
	}

	[Fact]
	public async Task TheClientAsksForExactlyOneRegionPerAddressedRead()
	{
		var transport = new ScriptedTransport();
		transport.Script("22F190", udsVinAnswer);
		await transport.ConnectAsync(CancellationToken.None);

		await using var connection = new Elm327Connection(transport);
		var client = new UdsClient(connection);

		await client.ReadByIdentifierAsync("7E1", 0x22, [0xF1, 0x90], CancellationToken.None);

		// ATSH, the flow control triple, the request and the closing bare ATCRA: six commands, one
		// region. The count is asserted because it is the shape of the sequence the bench recorded.
		Normalize(transport.SentCommands).Should().Equal(
			"ATSH7E1", "ATFCSH7E1", "ATFCSD300000", "ATFCSM1", "22F190", "ATCRA");
	}

	[Fact]
	public async Task ABodyMayCallBackIntoTheConnectionWithoutDeadLocking()
	{
		// SemaphoreSlim is not re-entrant, so this is the one thing that would hang for ever if the
		// gate were taken again from inside the region instead of recognised as already held.
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		await transport.ConnectAsync(CancellationToken.None);

		await using var connection = new Elm327Connection(transport);

		var reading = await connection
			.RunExclusiveAsync(
				async (exchange, token) =>
				{
					await exchange.SendRawAsync("ATSH 7E1", token);

					// Straight back into the gated API, on the same call chain.
					var nested = await connection.ReadPidAsync(CoolantTemperature(), token);
					await connection.SendRawAsync("ATCRA", token);
					return nested;
				},
				CancellationToken.None)
			.WaitAsync(testTimeout);

		reading.IsSuccess.Should().BeTrue();
		Normalize(transport.SentCommands).Should().Equal("ATSH7E1", "0105", "ATCRA");
	}

	[Fact]
	public async Task ANestedRegionDoesNotDeadLockEither()
	{
		var transport = new ScriptedTransport();
		await transport.ConnectAsync(CancellationToken.None);

		await using var connection = new Elm327Connection(transport);

		var sent = await connection
			.RunExclusiveAsync(
				(outer, outerToken) => connection.RunExclusiveAsync(
					async (inner, innerToken) =>
					{
						await inner.SendRawAsync("ATRV", innerToken);
						return transport.CallCount;
					},
					outerToken),
				CancellationToken.None)
			.WaitAsync(testTimeout);

		sent.Should().Be(1);
	}

	[Fact]
	public async Task ABodyThatThrowsStillHandsTheGateBack()
	{
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		await transport.ConnectAsync(CancellationToken.None);

		await using var connection = new Elm327Connection(transport);

		Func<Task> act = () => connection.RunExclusiveAsync<int>(
			(_, _) => throw new IOException("The link dropped inside the region."),
			CancellationToken.None);

		await act.Should().ThrowAsync<IOException>();

		// The very next request is the one that pays for a gate that was not released.
		var reading = await connection
			.ReadPidAsync(CoolantTemperature(), CancellationToken.None)
			.WaitAsync(testTimeout);

		reading.IsSuccess.Should().BeTrue();
	}

	[Fact]
	public async Task DisposeDuringAnExchangeDoesNotDestroyTheGateUnderIt()
	{
		// Disposing the semaphore while a caller is inside it makes THAT caller's finally throw
		// ObjectDisposedException - from the finally, so it replaces whatever really happened on the
		// link with a bookkeeping error nobody can act on.
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		transport.WithDelay("0105", TimeSpan.FromMilliseconds(200));
		await transport.ConnectAsync(CancellationToken.None);

		var connection = new Elm327Connection(transport);
		var inFlight = connection.SendRawAsync("0105", CancellationToken.None);

		await WaitUntilSentAsync(transport, "0105");
		connection.Dispose();

		var response = await inFlight.WaitAsync(testTimeout);
		response.Kind.Should().Be(ObdResponseKind.Data);

		// Dispose still did its job for everything that comes afterwards.
		Func<Task> act = () => connection.SendRawAsync("0100", CancellationToken.None);
		await act.Should().ThrowAsync<ObjectDisposedException>();
	}

	[Fact]
	public async Task DisposeAsyncWaitsForTheExchangeBeforeClosingTheLink()
	{
		var transport = new ScriptedTransport();
		transport.Script("0105", coolantAnswer);
		transport.WithDelay("0105", TimeSpan.FromMilliseconds(200));
		await transport.ConnectAsync(CancellationToken.None);

		var connection = new Elm327Connection(transport);
		var inFlight = connection.SendRawAsync("0105", CancellationToken.None);

		await WaitUntilSentAsync(transport, "0105");
		await connection.DisposeAsync().AsTask().WaitAsync(testTimeout);

		// The answer arrived intact: the socket was not pulled out from under the read, and the
		// exchange's own finally found a live semaphore to release.
		var response = await inFlight.WaitAsync(testTimeout);
		response.Kind.Should().Be(ObdResponseKind.Data);
		transport.IsConnected.Should().BeFalse();
	}

	[Fact]
	public async Task DisposingTwiceIsSafe()
	{
		var transport = new ScriptedTransport();
		await transport.ConnectAsync(CancellationToken.None);

		var connection = new Elm327Connection(transport);
		await connection.DisposeAsync();
		await connection.DisposeAsync();
		connection.Dispose();

		transport.IsConnected.Should().BeFalse();
	}

	static List<string> Normalize(IEnumerable<string> commands) =>
	[
		.. commands.Select(static command =>
			string.Concat(command.Where(static character => !char.IsWhiteSpace(character))).ToUpperInvariant())
	];

	/// <summary>
	/// Waits until a command starting with <paramref name="prefix"/> has reached the transport.
	/// </summary>
	/// <remarks>
	/// A prefix rather than the whole command, because most of these carry an argument: the flow
	/// control setup goes out as "ATFCSM 1", the addressing as "ATSH 7E1".
	/// </remarks>
	static async Task WaitUntilSentAsync(ScriptedTransport transport, string prefix)
	{
		var deadline = DateTime.UtcNow + testTimeout;
		while (DateTime.UtcNow < deadline)
		{
			if (Normalize(transport.SentCommands).Exists(command => command.StartsWith(prefix, StringComparison.Ordinal)))
			{
				return;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(1));
		}

		throw new TimeoutException($"No command starting with '{prefix}' ever reached the transport.");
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
		Category = PidCategory.Engine,
		IsDashboardCandidate = true,
	};
}
