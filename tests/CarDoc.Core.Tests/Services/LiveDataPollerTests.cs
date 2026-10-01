using System.Collections.Concurrent;
using System.Diagnostics;
using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Tests.Services;

/// <summary>
/// Behaviour of the live polling loop, driven with a fake connection instead of an adapter.
/// </summary>
/// <remarks>
/// Every test drives time with a 1 ms interval and TaskCompletionSource signalling, never with long
/// sleeps, and never asserts on a measured duration: a loaded CI machine is allowed to be slow, it is
/// just not allowed to reorder, drop or overlap readings.
/// </remarks>
public sealed class LiveDataPollerTests
{
	/// <summary>Upper bound for every wait. Reaching it fails the test instead of hanging it.</summary>
	static readonly TimeSpan testTimeout = TimeSpan.FromSeconds(10);

	/// <summary>Many cycles' worth of grace, used to prove that nothing arrives any more.</summary>
	static readonly TimeSpan settleDelay = TimeSpan.FromMilliseconds(50);

	static readonly TimeSpan fastInterval = TimeSpan.FromMilliseconds(1);

	static readonly PidDefinition coolant = Pid(0x05, "Температура охолоджувальної рідини", "°C");
	static readonly PidDefinition rpm = Pid(0x0C, "Оберти двигуна", "об/хв");
	static readonly PidDefinition speed = Pid(0x0D, "Швидкість", "км/год");

	[Fact]
	public void TheConnectionIsRequired()
	{
		Action act = () => _ = new LiveDataPoller(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public void TheDefaultIntervalIsTwoHundredMilliseconds()
	{
		using var poller = new LiveDataPoller(new FakeObdConnection());

		poller.Interval.Should().Be(TimeSpan.FromMilliseconds(200));
		poller.IsRunning.Should().BeFalse();
		poller.Subscriptions.Should().BeEmpty();
	}

	[Fact]
	public void ANegativeIntervalIsRejected()
	{
		using var poller = new LiveDataPoller(new FakeObdConnection());

		Action act = () => poller.Interval = TimeSpan.FromMilliseconds(-1);

		act.Should().Throw<ArgumentOutOfRangeException>();
	}

	[Fact]
	public async Task StopAsyncOnAPollerThatNeverRanIsSafe()
	{
		using var poller = new LiveDataPoller(new FakeObdConnection());

		await poller.StopAsync();

		poller.IsRunning.Should().BeFalse();
		poller.RefreshRateHz.Should().Be(0d);
	}

	[Fact]
	public async Task PidsArePolledInARepeatingRoundRobinCycle()
	{
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm, speed], CancellationToken.None);
		await collector.WaitForAsync(9).WaitAsync(testTimeout);
		await poller.StopAsync();

		byte[] expected = [0x05, 0x0C, 0x0D, 0x05, 0x0C, 0x0D, 0x05, 0x0C, 0x0D];
		var observed = collector.Snapshot.Take(9).Select(static reading => reading.Definition.Pid).ToArray();

		observed.Should().Equal(expected);
		poller.IsRunning.Should().BeFalse();
	}

	[Fact]
	public async Task AReadThatThrowsDoesNotStopTheLoopOrSkipTheOtherPids()
	{
		var connection = new FakeObdConnection().ThrowOn(rpm.Pid);
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm, speed], CancellationToken.None);
		await collector.WaitForAsync(9).WaitAsync(testTimeout);
		await poller.StopAsync();

		var readings = collector.Snapshot;

		// The cycle is intact: the bad PID neither aborted it nor swallowed the one behind it.
		byte[] expected = [0x05, 0x0C, 0x0D, 0x05, 0x0C, 0x0D];
		readings.Take(6).Select(static reading => reading.Definition.Pid).ToArray().Should().Equal(expected);

		readings.Count(static reading => reading.Definition.Pid == 0x05 && reading.IsSuccess).Should().BeGreaterThan(1);
		readings.Count(static reading => reading.Definition.Pid == 0x0D && reading.IsSuccess).Should().BeGreaterThan(1);

		var failed = readings.First(static reading => reading.Definition.Pid == 0x0C);
		failed.IsSuccess.Should().BeFalse();
		failed.Value.Should().BeNull();
		failed.Error.Should().NotBeNull();
		failed.Error.Should().Contain("boom");
	}

	[Fact]
	public async Task AnUnsupportedPidIsSurfacedAndTheLoopKeepsRunning()
	{
		// "NO DATA" is not an exception: the connection answers with an unsupported reading and the
		// poller must pass it on untouched rather than treat it as a transport failure.
		var connection = new FakeObdConnection().UnsupportedOn(rpm.Pid);
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await collector.WaitForAsync(6).WaitAsync(testTimeout);
		await poller.StopAsync();

		var readings = collector.Snapshot;
		var unsupported = readings.First(static reading => reading.Definition.Pid == 0x0C);
		unsupported.IsSupported.Should().BeFalse();
		unsupported.Value.Should().BeNull();
		unsupported.Error.Should().BeNull();

		readings.Count(static reading => reading.Definition.Pid == 0x05 && reading.IsSuccess).Should().BeGreaterThan(1);
	}

	[Fact]
	public async Task APidTheCarKeepsRefusingLeavesTheRotation()
	{
		// The bench Espace refuses 2F, 42 and 5C for ever. Each of them costs a round trip of ~56 ms
		// in every cycle, so a dashboard that keeps asking roughly halves its own refresh rate for
		// values that will never arrive.
		var connection = new FakeObdConnection().UnsupportedOn(rpm.Pid);
		var collector = new ReadingCollector();
		var dropped = new ConcurrentQueue<PidDefinition>();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;
		poller.PidDropped += (_, pid) => dropped.Enqueue(pid);

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await WaitUntilAsync(() => poller.Subscriptions.Count == 1);
		await poller.StopAsync();

		// Asked exactly as often as the threshold allows and never again - this is the whole saving.
		connection.ReadPids.Count(pid => pid == rpm.Pid)
			.Should().Be(LiveDataPoller.UnsupportedReadsBeforeDrop);

		poller.Subscriptions.Should().ContainSingle().Which.Pid.Should().Be(coolant.Pid);

		// Dropped with a trace, never silently: the UI must be able to say "not available on this
		// car" rather than leaving a tile that looks like it is still waiting for a first value.
		poller.UnsupportedPids.Select(static pid => pid.Pid).Should().Equal(rpm.Pid);
		dropped.Should().ContainSingle().Which.Pid.Should().Be(rpm.Pid);

		var last = collector.Snapshot.Last(reading => reading.Definition.Pid == rpm.Pid);
		last.IsSupported.Should().BeFalse();
		last.Error.Should().BeNull();
	}

	[Theory]
	[InlineData(1)]
	[InlineData(LiveDataPoller.UnsupportedReadsBeforeDrop - 1)]
	public async Task ATransientRunOfNoDataDoesNotDropThePid(int refusals)
	{
		// One NO DATA is routinely a lost frame or a bus that answers late right after the handshake.
		// Dropping the parameter on the strength of that would hide a perfectly good tile for good.
		var connection = new FakeObdConnection().UnsupportedForFirst(rpm.Pid, refusals);
		var collector = new ReadingCollector();
		var dropped = new ConcurrentQueue<PidDefinition>();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;
		poller.PidDropped += (_, pid) => dropped.Enqueue(pid);

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await WaitUntilAsync(() => connection.ReadPids.Count(pid => pid == rpm.Pid) >= refusals + 3);
		await poller.StopAsync();

		poller.Subscriptions.Should().HaveCount(2);
		poller.UnsupportedPids.Should().BeEmpty();
		dropped.Should().BeEmpty();

		collector.Snapshot
			.Count(reading => reading.Definition.Pid == rpm.Pid && reading.IsSuccess)
			.Should().BeGreaterThan(1);
	}

	[Fact]
	public async Task APidThatAnsweredOnceIsNeverDroppedForGoingSilent()
	{
		// A parameter that produced a value and then stops answering is not unsupported - it is the
		// bus going quiet, which is what happens when the ignition is switched off with the adapter
		// still powered. Dropping those would empty the rotation and rob the session's watchdog of
		// the very silence it watches for, leaving a frozen dashboard that still claims to be live.
		var connection = new FakeObdConnection().AnswersOnlyFirst(rpm.Pid, 1);
		var collector = new ReadingCollector();
		var dropped = new ConcurrentQueue<PidDefinition>();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;
		poller.PidDropped += (_, pid) => dropped.Enqueue(pid);

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await WaitUntilAsync(() =>
			connection.ReadPids.Count(pid => pid == rpm.Pid) >= LiveDataPoller.UnsupportedReadsBeforeDrop + 3);
		await poller.StopAsync();

		poller.Subscriptions.Should().HaveCount(2);
		poller.UnsupportedPids.Should().BeEmpty();
		dropped.Should().BeEmpty();
	}

	[Fact]
	public async Task TheSurvivingPidsKeepTheirCadenceAfterADrop()
	{
		var connection = new FakeObdConnection().UnsupportedOn(rpm.Pid);
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm, speed], CancellationToken.None);
		await WaitUntilAsync(() => poller.Subscriptions.Count == 2);

		collector.Clear();
		await collector.WaitForAsync(8).WaitAsync(testTimeout);
		await poller.StopAsync();

		// The cycle already in flight when the drop happened may still finish it, so only the tail is
		// asserted: by then every cycle is built from the reduced set and is still strictly round robin.
		var tail = collector.Snapshot.Skip(2).Select(static reading => reading.Definition.Pid).ToArray();
		tail.Should().NotBeEmpty();
		tail.Should().NotContain(rpm.Pid);
		tail.Should().Contain(coolant.Pid).And.Contain(speed.Pid);

		// Still strictly round robin over what is left, which is what "the others keep their cadence"
		// means on a half-duplex adapter: two parameters, alternating, no repeats and no gaps.
		for (var index = 1; index < tail.Length; index++)
		{
			tail[index].Should().NotBe(tail[index - 1]);
		}
	}

	[Fact]
	public async Task SubscribingADroppedPidGivesItAnotherChance()
	{
		// An explicit Subscribe is the user asking for that parameter by name. The loop owes them a
		// fresh set of attempts rather than a silent refusal to even try.
		var connection = new FakeObdConnection().UnsupportedOn(rpm.Pid);
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await WaitUntilAsync(() => poller.UnsupportedPids.Count == 1);

		var before = connection.ReadPids.Count(pid => pid == rpm.Pid);
		poller.Subscribe(rpm);

		poller.UnsupportedPids.Should().BeEmpty();
		poller.Subscriptions.Should().HaveCount(2);

		await WaitUntilAsync(() => connection.ReadPids.Count(pid => pid == rpm.Pid) > before);
		await poller.StopAsync();
	}

	[Fact]
	public async Task StartingAgainForgetsWhatThePreviousCarRefused()
	{
		// The session restarts this loop after every reconnect, and a reconnect may well be a
		// different car. What the previous one refused proves nothing about this one.
		var connection = new FakeObdConnection().UnsupportedOn(rpm.Pid);
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await WaitUntilAsync(() => poller.UnsupportedPids.Count == 1);
		await poller.StopAsync();

		await poller.StartAsync([coolant, rpm], CancellationToken.None);

		poller.UnsupportedPids.Should().BeEmpty();
		poller.Subscriptions.Should().HaveCount(2);

		await poller.StopAsync();
	}

	[Fact]
	public async Task StopAsyncReallyStops()
	{
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await collector.WaitForAsync(4).WaitAsync(testTimeout);
		await poller.StopAsync();

		poller.IsRunning.Should().BeFalse();
		var afterStop = collector.Count;

		// Roughly fifty cycles' worth of silence. A single late reading here would be a bug.
		await Task.Delay(settleDelay);

		collector.Count.Should().Be(afterStop);
		poller.IsRunning.Should().BeFalse();
	}

	[Fact]
	public async Task SubscribeAndUnsubscribeTakeEffectWhileTheLoopIsRunning()
	{
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await collector.WaitForAsync(4).WaitAsync(testTimeout);

		poller.Subscribe(speed);
		poller.Subscribe(speed);
		poller.Subscriptions.Should().HaveCount(3);

		collector.Clear();
		await collector.WaitForAsync(9).WaitAsync(testTimeout);
		collector.Snapshot.Select(static reading => reading.Definition.Pid).Should().Contain((byte)0x0D);

		poller.Unsubscribe(coolant);
		poller.Subscriptions.Should().HaveCount(2);

		collector.Clear();
		await collector.WaitForAsync(12).WaitAsync(testTimeout);
		await poller.StopAsync();

		// The cycle already in flight when Unsubscribe was called may still finish it, so only the
		// tail is asserted - by then every cycle has been built from the new subscription set.
		var tail = collector.Snapshot.Skip(6).Select(static reading => reading.Definition.Pid).ToArray();
		tail.Should().NotBeEmpty();
		tail.Should().NotContain((byte)0x05);
	}

	[Fact]
	public async Task CancellingTheTokenPassedToStartAsyncStopsTheLoop()
	{
		using var cancellation = new CancellationTokenSource();
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant], cancellation.Token);
		await collector.WaitForAsync(3).WaitAsync(testTimeout);

		await cancellation.CancelAsync();
		await WaitUntilAsync(() => !poller.IsRunning);

		var afterCancel = collector.Count;
		await Task.Delay(settleDelay);

		collector.Count.Should().Be(afterCancel);
		poller.IsRunning.Should().BeFalse();

		await poller.StopAsync();
	}

	[Fact]
	public async Task RefreshRateIsZeroBeforeAnyReadingAndPositiveOnceReadingsFlow()
	{
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		poller.RefreshRateHz.Should().Be(0d);

		await poller.StartAsync([coolant, rpm], CancellationToken.None);
		await collector.WaitForAsync(6).WaitAsync(testTimeout);
		var rate = poller.RefreshRateHz;
		await poller.StopAsync();

		// Only the sign is asserted: the actual number depends on how busy the machine is.
		rate.Should().BeGreaterThan(0d);
	}

	[Fact]
	public async Task ReadingsAreNeverRaisedConcurrently()
	{
		// Zero interval is the worst case: nothing but the loop's own sequencing keeps the requests
		// apart, which is exactly the half-duplex rule this test defends.
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = TimeSpan.Zero };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant, rpm, speed], CancellationToken.None);
		await collector.WaitForAsync(12).WaitAsync(testTimeout);
		await poller.StopAsync();

		collector.ConcurrentRaiseDetected.Should().BeFalse();
		connection.ConcurrentReadDetected.Should().BeFalse();
	}

	[Fact]
	public async Task StartingAnAlreadyRunningPollerThrows()
	{
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant], CancellationToken.None);
		await collector.WaitForAsync(1).WaitAsync(testTimeout);

		Func<Task> act = () => poller.StartAsync([rpm, speed], CancellationToken.None);

		await act.Should().ThrowAsync<InvalidOperationException>();

		// The refused call must not have touched the running subscription set either.
		poller.Subscriptions.Should().HaveCount(1);
		poller.IsRunning.Should().BeTrue();

		await poller.StopAsync();
	}

	[Fact]
	public async Task ThePollerCanBeStartedAgainAfterStopAsync()
	{
		var connection = new FakeObdConnection();
		var collector = new ReadingCollector();
		using var poller = new LiveDataPoller(connection) { Interval = fastInterval };
		poller.ReadingReceived += collector.Handle;

		await poller.StartAsync([coolant], CancellationToken.None);
		await collector.WaitForAsync(2).WaitAsync(testTimeout);
		await poller.StopAsync();

		collector.Clear();

		await poller.StartAsync([rpm], CancellationToken.None);
		await collector.WaitForAsync(2).WaitAsync(testTimeout);
		await poller.StopAsync();

		collector.Snapshot.Should().OnlyContain(reading => reading.Definition.Pid == 0x0C);
	}

	static PidDefinition Pid(byte pid, string name, string unit) => new()
	{
		Mode = 0x01,
		Pid = pid,
		Name = name,
		ShortName = name,
		Unit = unit,
		ByteCount = 1,

		// Only byte A matters here; the real formulas are the catalog's business, not the poller's.
		Decode = static data => data.Length > 0 ? data[0] : 0d,
	};

	/// <summary>Polls a condition until it holds, so no test ever waits on a fixed duration.</summary>
	static async Task WaitUntilAsync(Func<bool> condition)
	{
		var elapsed = Stopwatch.StartNew();
		while (!condition())
		{
			if (elapsed.Elapsed > testTimeout)
			{
				throw new TimeoutException("The expected condition was not reached in time.");
			}

			await Task.Delay(TimeSpan.FromMilliseconds(1));
		}
	}

	/// <summary>
	/// An <see cref="IObdConnection"/> where only <see cref="ReadPidAsync"/> is meaningful.
	/// </summary>
	/// <remarks>
	/// It records the order of the reads, can be told to throw or to answer "unsupported" for one PID,
	/// and watches for overlapping calls: a poller that piled requests up would break a real half-duplex
	/// ELM327, so the fake proves the loop serialises instead of merely hoping it does.
	/// </remarks>
	sealed class FakeObdConnection : IObdConnection
	{
		readonly Lock gate = new();
		readonly List<byte> reads = [];
		readonly HashSet<byte> throwing = [];
		readonly HashSet<byte> unsupported = [];

		/// <summary>How many of the FIRST reads of a PID answer "unsupported" before it settles down.</summary>
		readonly Dictionary<byte, int> refusesFirst = [];

		/// <summary>How many of the first reads of a PID succeed before it goes silent for good.</summary>
		readonly Dictionary<byte, int> answersFirst = [];

		/// <summary>How often each PID has been read, so the two scripts above can be replayed.</summary>
		readonly Dictionary<byte, int> readCounts = [];

		int inFlight;

		public bool IsConnected => true;

		public ObdProtocol Protocol => ObdProtocol.Iso15765Can11Bit250;

		public string? AdapterIdentifier => "ELM327 v1.5";

		/// <summary>Set the moment a read starts while another one is still in flight.</summary>
		public bool ConcurrentReadDetected { get; private set; }

		/// <summary>Every PID that was read, in order.</summary>
		public IReadOnlyList<byte> ReadPids
		{
			get
			{
				lock (gate)
				{
					return [.. reads];
				}
			}
		}

		// The poller never listens to the handshake log; empty accessors keep the fake honest about it.
		public event EventHandler<InitializationStep>? InitializationProgress
		{
			add { }
			remove { }
		}

		/// <summary>Makes this PID throw, the way a dropped socket would.</summary>
		public FakeObdConnection ThrowOn(byte pid)
		{
			lock (gate)
			{
				throwing.Add(pid);
			}

			return this;
		}

		/// <summary>Makes this PID come back as "the car does not support it", i.e. NO DATA.</summary>
		public FakeObdConnection UnsupportedOn(byte pid)
		{
			lock (gate)
			{
				unsupported.Add(pid);
			}

			return this;
		}

		/// <summary>A transient: the first <paramref name="reads"/> answers are NO DATA, then values.</summary>
		public FakeObdConnection UnsupportedForFirst(byte pid, int reads)
		{
			lock (gate)
			{
				refusesFirst[pid] = reads;
			}

			return this;
		}

		/// <summary>A car that goes quiet: values for the first <paramref name="reads"/>, NO DATA after.</summary>
		public FakeObdConnection AnswersOnlyFirst(byte pid, int reads)
		{
			lock (gate)
			{
				answersFirst[pid] = reads;
			}

			return this;
		}

		public async Task<PidReading> ReadPidAsync(PidDefinition pid, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(pid);
			cancellationToken.ThrowIfCancellationRequested();

			if (Interlocked.Increment(ref inFlight) > 1)
			{
				ConcurrentReadDetected = true;
			}

			try
			{
				// A real adapter always costs at least one turn of the scheduler; yielding keeps the
				// fake from completing synchronously and hiding ordering bugs.
				await Task.Yield();

				bool shouldThrow;
				bool isUnsupported;
				lock (gate)
				{
					reads.Add(pid.Pid);
					var index = readCounts.TryGetValue(pid.Pid, out var seen) ? seen : 0;
					readCounts[pid.Pid] = index + 1;

					shouldThrow = throwing.Contains(pid.Pid);
					isUnsupported = unsupported.Contains(pid.Pid)
						|| (refusesFirst.TryGetValue(pid.Pid, out var refusals) && index < refusals)
						|| (answersFirst.TryGetValue(pid.Pid, out var answers) && index >= answers);
				}

				if (shouldThrow)
				{
					throw new IOException("boom");
				}

				if (isUnsupported)
				{
					return PidReading.Unsupported(pid);
				}

				// 0x6A is the bench answer of the Espace for 0105: 106 - 40 = 66 degrees C.
				return PidReading.Success(pid, pid.Decode([0x6A]), [0x6A], TimeSpan.FromMilliseconds(56));
			}
			finally
			{
				Interlocked.Decrement(ref inFlight);
			}
		}

		public Task<InitializationResult> InitializeAsync(VehicleProfile? profile, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<ObdResponse> SendRawAsync(string command, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<T> RunExclusiveAsync<T>(
			Func<IObdExchange, CancellationToken, Task<T>> body,
			CancellationToken cancellationToken) =>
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
	}

	/// <summary>
	/// Collects <see cref="ILiveDataPoller.ReadingReceived"/> and signals when enough have arrived.
	/// </summary>
	/// <remarks>
	/// Waiting on a TaskCompletionSource instead of sleeping is what keeps these tests fast on a fast
	/// machine and reliable on a slow one. Continuations are forced asynchronous so that resuming a test
	/// never runs on the polling loop's own thread, which would quietly serialise the two.
	/// </remarks>
	sealed class ReadingCollector
	{
		readonly Lock gate = new();
		readonly List<PidReading> readings = [];
		TaskCompletionSource<bool>? waiter;
		int target;
		int active;

		/// <summary>Set if two readings were ever raised at the same time.</summary>
		public bool ConcurrentRaiseDetected { get; private set; }

		public int Count
		{
			get
			{
				lock (gate)
				{
					return readings.Count;
				}
			}
		}

		public IReadOnlyList<PidReading> Snapshot
		{
			get
			{
				lock (gate)
				{
					return [.. readings];
				}
			}
		}

		public void Handle(object? sender, PidReading reading)
		{
			// The half-duplex rule reaches all the way up to the subscriber: readings are raised one at
			// a time or not at all.
			if (Interlocked.Increment(ref active) > 1)
			{
				ConcurrentRaiseDetected = true;
			}

			try
			{
				TaskCompletionSource<bool>? reached = null;
				lock (gate)
				{
					readings.Add(reading);
					if (waiter is not null && readings.Count >= target)
					{
						reached = waiter;
						waiter = null;
					}
				}

				reached?.TrySetResult(true);
			}
			finally
			{
				Interlocked.Decrement(ref active);
			}
		}

		/// <summary>Completes once <paramref name="count"/> readings have been collected.</summary>
		public Task WaitForAsync(int count)
		{
			lock (gate)
			{
				if (readings.Count >= count)
				{
					return Task.CompletedTask;
				}

				target = count;
				waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				return waiter.Task;
			}
		}

		/// <summary>Forgets everything collected so far, so the next assertion starts from a clean slate.</summary>
		public void Clear()
		{
			lock (gate)
			{
				readings.Clear();
				waiter = null;
				target = 0;
			}
		}
	}
}
