using CarDoc.Core.Pids;

namespace CarDoc.Core.Tests.Pids;

/// <summary>
/// Bit-level tests for the support bitmap decoder. This component decides what the whole app is
/// allowed to display, so every fixture here is either a frame recorded from the bench car or a
/// hand-computed bit pattern, never a value copied back out of the implementation.
/// </summary>
public sealed class SupportedPidMapTests
{
	// The two frames the bench Renault Grand Espace IV 2010 2.0 dCi actually answered.
	static readonly byte[] espaceRange00 = [0x98, 0x3B, 0x80, 0x11];
	static readonly byte[] espaceRange20 = [0xA0, 0x01, 0x80, 0x00];

	[Fact]
	public void Decode_EspaceFirstRange_ReturnsTheParametersTheCarReallySupports()
	{
		var range = SupportedPidMap.Decode(espaceRange00, 0x00);

		// Hand computed from "41 00 98 3B 80 11", MSB of the first byte = PID 0x01:
		//   0x98 = 1001 1000 -> 01, 04, 05
		//   0x3B = 0011 1011 -> 0B, 0C, 0D, 0F, 10
		//   0x80 = 1000 0000 -> 11
		//   0x11 = 0001 0001 -> 1C (bit 4) and the range pointer 0x20 (bit 0)
		// Note there is NO 0x1F here: that would need bit 1 of the last byte, i.e. 0x13 not 0x11.
		// The Espace simply does not report "run time since engine start".
		byte[] expected = [0x01, 0x04, 0x05, 0x0B, 0x0C, 0x0D, 0x0F, 0x10, 0x11, 0x1C];

		range.BasePid.Should().Be(0x00);
		range.SupportedPids.Should().Equal(expected);
		range.HasNextRange.Should().BeTrue();
	}

	[Fact]
	public void Decode_EspaceSecondRange_ReportsNoFurtherRangeSoTheScanTerminates()
	{
		var range = SupportedPidMap.Decode(espaceRange20, 0x20);

		//   0xA0 = 1010 0000 -> 21, 23
		//   0x01 = 0000 0001 -> 30
		//   0x80 = 1000 0000 -> 31
		//   0x00 -> nothing, and the range pointer 0x40 is clear: this is where the walk ends.
		byte[] expected = [0x21, 0x23, 0x30, 0x31];

		range.BasePid.Should().Be(0x20);
		range.SupportedPids.Should().Equal(expected);
		range.HasNextRange.Should().BeFalse();
	}

	[Fact]
	public void Decode_DoesNotReportParametersTheEspaceLacks()
	{
		// Regression guard for parameters this car is known NOT to have: fuel level, module voltage,
		// oil temperature, and run time since engine start. A decoder that is off by one bit tends to
		// "gain" exactly these, and the dashboard then polls them forever for NO DATA.
		var first = SupportedPidMap.Decode(espaceRange00, 0x00);
		var second = SupportedPidMap.Decode(espaceRange20, 0x20);
		var all = first.SupportedPids.Concat(second.SupportedPids).ToArray();

		all.Should().NotContain((byte)0x2F);
		all.Should().NotContain((byte)0x42);
		all.Should().NotContain((byte)0x5C);
		all.Should().NotContain((byte)0x1F);
	}

	[Theory]
	// byteIndex, the single byte value, the PID that bit must mean for basePid 0x00.
	[InlineData(0, 0x80, 0x01)]
	[InlineData(0, 0x40, 0x02)]
	[InlineData(0, 0x01, 0x08)]
	[InlineData(1, 0x80, 0x09)]
	[InlineData(1, 0x01, 0x10)]
	[InlineData(2, 0x80, 0x11)]
	[InlineData(2, 0x01, 0x18)]
	[InlineData(3, 0x80, 0x19)]
	[InlineData(3, 0x10, 0x1C)]
	[InlineData(3, 0x02, 0x1F)]
	public void Decode_MapsEachBitToItsPid(int byteIndex, int byteValue, int expectedPid)
	{
		byte[] bitmask = [0x00, 0x00, 0x00, 0x00];
		bitmask[byteIndex] = (byte)byteValue;

		var range = SupportedPidMap.Decode(bitmask, 0x00);

		range.SupportedPids.Should().Equal([(byte)expectedPid]);
		range.HasNextRange.Should().BeFalse();
	}

	[Fact]
	public void Decode_LeastSignificantBitOfTheLastByte_IsTheRangePointerAndNotAParameter()
	{
		// The bit that stands for basePid + 0x20 is the "a further range exists" flag. It is
		// reported through HasNextRange and deliberately kept out of SupportedPids, so the list
		// never contains a bitmap request masquerading as a measurable parameter.
		var range = SupportedPidMap.Decode([0x00, 0x00, 0x00, 0x01], 0x00);

		range.SupportedPids.Should().BeEmpty();
		range.HasNextRange.Should().BeTrue();
	}

	[Fact]
	public void Decode_WhenEveryBitIsSet_ReturnsThirtyOneParametersPlusTheRangePointer()
	{
		var range = SupportedPidMap.Decode([0xFF, 0xFF, 0xFF, 0xFF], 0x00);

		var expected = Enumerable.Range(0x01, 31).Select(static value => (byte)value).ToArray();

		range.SupportedPids.Should().Equal(expected);
		range.SupportedPids.Should().HaveCount(31);
		range.HasNextRange.Should().BeTrue();
	}

	[Fact]
	public void Decode_WhenNoBitIsSet_ReturnsNothingAndStopsTheWalk()
	{
		var range = SupportedPidMap.Decode([0x00, 0x00, 0x00, 0x00], 0x00);

		range.SupportedPids.Should().BeEmpty();
		range.HasNextRange.Should().BeFalse();
	}

	[Theory]
	[InlineData(0x00, 0x01)]
	[InlineData(0x20, 0x21)]
	[InlineData(0x40, 0x41)]
	[InlineData(0xC0, 0xC1)]
	public void Decode_OffsetsEveryPidFromTheBase(int basePid, int expectedFirstPid)
	{
		var range = SupportedPidMap.Decode([0x80, 0x00, 0x00, 0x00], (byte)basePid);

		range.BasePid.Should().Be((byte)basePid);
		range.SupportedPids.Should().Equal([(byte)expectedFirstPid]);
	}

	[Fact]
	public void Decode_IsModeAgnostic_SoMode09UsesTheSameArithmetic()
	{
		// Mode 09 answers "49 00 <mask>" with exactly the same bitmap layout as mode 01. Decode
		// only ever sees the mask and the base, which is why one decoder serves both services.
		// 0x55 = 0101 0101 -> 02 (VIN), 04 (calibration id), 06 (calibration verification), 08.
		var range = SupportedPidMap.Decode([0x55, 0x00, 0x00, 0x00], 0x00);

		range.SupportedPids.Should().Equal([(byte)0x02, (byte)0x04, (byte)0x06, (byte)0x08]);
		range.HasNextRange.Should().BeFalse();
	}

	[Fact]
	public void Decode_DoesNotMutateTheCallersBuffer()
	{
		byte[] bitmask = [0x98, 0x3B, 0x80, 0x11];

		SupportedPidMap.Decode(bitmask, 0x00);

		bitmask.Should().Equal(espaceRange00);
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(3)]
	[InlineData(5)]
	public void Decode_WhenTheMaskIsNotFourBytes_Throws(int length)
	{
		var act = () => SupportedPidMap.Decode(new byte[length], 0x00);

		var exception = act.Should().Throw<ArgumentException>().Which;
		exception.ParamName.Should().Be("bitmask");
		exception.Message.Should().Contain("4 bytes");
	}

	[Fact]
	public void Decode_WhenTheMaskIsNull_Throws()
	{
		var act = () => SupportedPidMap.Decode(null!, 0x00);

		act.Should().Throw<ArgumentNullException>();
	}

	[Fact]
	public void Decode_WhenTheBaseWouldOverflowAPid_Throws()
	{
		// basePid 0xF0 would make PID number 0xF0 + 0x1F wrap around to 0x0F and silently claim
		// support for a parameter in the first range.
		var act = () => SupportedPidMap.Decode([0xFF, 0xFF, 0xFF, 0xFF], 0xF0);

		act.Should().Throw<ArgumentOutOfRangeException>();
	}

	[Fact]
	public async Task ScanAsync_OnTheEspace_AsksForTwoRangesAndStops()
	{
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			requested.Add(basePid);
			return Task.FromResult<byte[]?>(basePid switch
			{
				0x00 => espaceRange00,
				0x20 => espaceRange20,
				_ => null,
			});
		}

		var supported = await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		// The second range says "no further range", so 0x40 must never be requested: on a real
		// adapter that is a wasted round trip per range, and on some ECUs an error frame.
		requested.Should().Equal([(byte)0x00, (byte)0x20]);
		supported.Should().Equal(
			[
				(byte)0x01, (byte)0x04, (byte)0x05, (byte)0x0B, (byte)0x0C, (byte)0x0D, (byte)0x0F,
				(byte)0x10, (byte)0x11, (byte)0x1C,
				(byte)0x21, (byte)0x23, (byte)0x30, (byte)0x31,
			]);
	}

	[Fact]
	public async Task ScanAsync_WhenTheFirstRangeHasNoContinuation_MakesExactlyOneRequest()
	{
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			requested.Add(basePid);
			return Task.FromResult<byte[]?>([0x80, 0x00, 0x00, 0x00]);
		}

		var supported = await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		requested.Should().Equal([(byte)0x00]);
		supported.Should().Equal([(byte)0x01]);
	}

	[Fact]
	public async Task ScanAsync_WhenARangeAnswersNoData_KeepsWhatItAlreadyHas()
	{
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			requested.Add(basePid);
			// The first range promises a second one, then the car stays silent: NO DATA maps to null.
			return Task.FromResult<byte[]?>(basePid == 0x00 ? [0x80, 0x00, 0x00, 0x01] : null);
		}

		var supported = await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		requested.Should().Equal([(byte)0x00, (byte)0x20]);
		supported.Should().Equal([(byte)0x01]);
	}

	[Fact]
	public async Task ScanAsync_WhenTheFirstRangeAnswersNoData_ReturnsEmpty()
	{
		Task<byte[]?> Query(byte basePid, CancellationToken token) => Task.FromResult<byte[]?>(null);

		var supported = await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		supported.Should().BeEmpty();
	}

	[Fact]
	public async Task ScanAsync_WhenAMaskIsMalformed_StopsInsteadOfThrowing()
	{
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			requested.Add(basePid);
			// A truncated frame is a bus/adapter glitch, not a reason to fail the whole scan.
			return Task.FromResult<byte[]?>(basePid == 0x00 ? [0x80, 0x00, 0x00, 0x01] : [0x01, 0x02, 0x03]);
		}

		var supported = await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		requested.Should().Equal([(byte)0x00, (byte)0x20]);
		supported.Should().Equal([(byte)0x01]);
	}

	[Fact]
	public async Task ScanAsync_NeverWalksPastTheLastRange()
	{
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			requested.Add(basePid);
			// A car (or a broken adapter) that always claims a further range must not loop forever.
			return Task.FromResult<byte[]?>([0x00, 0x00, 0x00, 0x01]);
		}

		var supported = await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		requested.Should().Equal([(byte)0x00, (byte)0x20, (byte)0x40, (byte)0x60, (byte)0x80, (byte)0xA0, (byte)0xC0]);
		supported.Should().BeEmpty();
	}

	[Fact]
	public async Task ScanAsync_AsksOneRangeAtATime()
	{
		// The adapter is half-duplex: the scan must be sequential, never a Task.WhenAll.
		var inFlight = 0;
		var overlapped = false;

		async Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			if (Interlocked.Increment(ref inFlight) > 1)
			{
				overlapped = true;
			}

			try
			{
				await Task.Yield();
				return [0x00, 0x00, 0x00, 0x01];
			}
			finally
			{
				Interlocked.Decrement(ref inFlight);
			}
		}

		await SupportedPidMap.ScanAsync(Query, CancellationToken.None);

		overlapped.Should().BeFalse();
	}

	[Fact]
	public async Task ScanAsync_ForwardsTheTokenToEveryRequest()
	{
		using var cts = new CancellationTokenSource();
		List<CancellationToken> seen = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			seen.Add(token);
			return Task.FromResult<byte[]?>(basePid == 0x00 ? [0x00, 0x00, 0x00, 0x01] : [0x00, 0x00, 0x00, 0x00]);
		}

		await SupportedPidMap.ScanAsync(Query, cts.Token);

		seen.Should().HaveCount(2);
		seen.Should().OnlyContain(token => token == cts.Token);
	}

	[Fact]
	public async Task ScanAsync_WhenCancelledMidScan_ObservesTheToken()
	{
		using var cts = new CancellationTokenSource();
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			token.ThrowIfCancellationRequested();
			requested.Add(basePid);

			// The user left the screen while the first range was in flight.
			cts.Cancel();
			return Task.FromResult<byte[]?>([0xFF, 0xFF, 0xFF, 0xFF]);
		}

		Func<Task> act = () => SupportedPidMap.ScanAsync(Query, cts.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		requested.Should().Equal([(byte)0x00]);
	}

	[Fact]
	public async Task ScanAsync_WhenAlreadyCancelled_AsksNothing()
	{
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();
		List<byte> requested = [];

		Task<byte[]?> Query(byte basePid, CancellationToken token)
		{
			requested.Add(basePid);
			return Task.FromResult<byte[]?>([0x00, 0x00, 0x00, 0x00]);
		}

		Func<Task> act = () => SupportedPidMap.ScanAsync(Query, cts.Token);

		await act.Should().ThrowAsync<OperationCanceledException>();
		requested.Should().BeEmpty();
	}

	[Fact]
	public async Task ScanAsync_WhenTheQueryIsNull_Throws()
	{
		Func<Task> act = () => SupportedPidMap.ScanAsync(null!, CancellationToken.None);

		await act.Should().ThrowAsync<ArgumentNullException>();
	}
}
