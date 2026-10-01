namespace CarDoc.Core.Pids;

/// <summary>
/// One decoded support bitmap: which parameters of a 32 PID wide range the car answers to, and
/// whether a further range exists after it.
/// </summary>
/// <param name="BasePid">The range this bitmap describes: 0x00 for "01 00", 0x20 for "01 20" and so on.</param>
/// <param name="SupportedPids">
/// The supported parameters in ascending order. The range pointer (<paramref name="BasePid"/> + 0x20)
/// is NOT listed here - see <paramref name="HasNextRange"/>.
/// </param>
/// <param name="HasNextRange">
/// True when the car also answers the NEXT bitmap request. This is the last bit of the last byte,
/// which is a pointer to the following range rather than a measurable parameter.
/// </param>
/// <remarks>
/// Records compare lists by reference, so two ranges are equal only when they share the same
/// <paramref name="SupportedPids"/> instance; compare the list contents explicitly in tests.
/// </remarks>
public sealed record SupportedPidRange(byte BasePid, IReadOnlyList<byte> SupportedPids, bool HasNextRange);

/// <summary>
/// Decodes the "PIDs supported" bitmaps (01 00, 01 20, 01 40 ... and their mode 09 twins) and walks
/// them range by range.
/// </summary>
/// <remarks>
/// This class decides what the whole app is allowed to display, so the bit arithmetic is spelled out
/// rather than packed into a clever expression.
/// <para>
/// Layout of an answer such as "41 00 98 3B 80 11": the payload is exactly four bytes = 32 bits, read
/// MOST significant bit first. Bit 7 of the first byte means <c>basePid + 1</c>, bit 0 of the fourth
/// byte means <c>basePid + 0x20</c>.
/// </para>
/// <para>
/// That last bit is special: <c>basePid + 0x20</c> is the request for the NEXT bitmap (0x20, 0x40,
/// 0x60 ...), not a value anything can measure. It is therefore reported through
/// <see cref="SupportedPidRange.HasNextRange"/> and deliberately left OUT of
/// <see cref="SupportedPidRange.SupportedPids"/>: no information is lost, the list stays a pure list
/// of readable parameters, and the same bit never means two different things in two places.
/// </para>
/// <para>
/// Worked example from the bench Renault Grand Espace IV, which answered "41 00 98 3B 80 11":
/// 0x98 = 1001 1000 -> 01, 04, 05; 0x3B = 0011 1011 -> 0B, 0C, 0D, 0F, 10; 0x80 = 1000 0000 -> 11;
/// 0x11 = 0001 0001 -> 1C plus the range pointer. Note that PID 0x1F is NOT supported by that car:
/// it would need bit 1 of the last byte, i.e. 0x13 instead of 0x11.
/// Its second answer, "41 20 A0 01 80 00", yields 21, 23, 30, 31 with the range pointer clear, which
/// is what stops the scan.
/// </para>
/// </remarks>
public static class SupportedPidMap
{
	/// <summary>A support bitmap is always exactly four bytes, i.e. 32 parameters.</summary>
	public const int BitmaskLength = 4;

	/// <summary>How many parameters one bitmap covers; also the offset of the range pointer bit.</summary>
	public const int RangeSize = 0x20;

	/// <summary>
	/// Highest base a bitmap may describe. Above it <c>basePid + 0x1F</c> would wrap around inside a
	/// byte and the decoder would silently claim support for a parameter of the FIRST range.
	/// </summary>
	public const byte MaxBasePid = 0xFF - RangeSize + 1;

	// The ranges a scan may visit, in order: 01 00, 01 20 ... 01 C0. Standard OBD-II stops here, and
	// a fixed list is also what guarantees the walk terminates on an adapter that keeps saying
	// "there is more" forever.
	static readonly byte[] rangeBases = [0x00, 0x20, 0x40, 0x60, 0x80, 0xA0, 0xC0];

	/// <summary>The bitmap requests a full scan walks, in order.</summary>
	public static IReadOnlyList<byte> RangeBases => rangeBases;

	/// <summary>
	/// Turns the four payload bytes of a bitmap answer into the list of parameters they stand for.
	/// </summary>
	/// <param name="bitmask">
	/// The payload with the mode and PID echo already stripped: for "41 00 98 3B 80 11" this is
	/// [0x98, 0x3B, 0x80, 0x11].
	/// </param>
	/// <param name="basePid">The range these bits describe: 0x00, 0x20, 0x40 ...</param>
	/// <remarks>
	/// Mode agnostic on purpose: it only ever sees the mask and the base, so the very same code
	/// decodes mode 01 live data and mode 09 vehicle information.
	/// </remarks>
	/// <exception cref="ArgumentNullException"><paramref name="bitmask"/> is null.</exception>
	/// <exception cref="ArgumentException"><paramref name="bitmask"/> is not exactly four bytes.</exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// <paramref name="basePid"/> is so high that the parameter numbers would overflow a byte.
	/// </exception>
	public static SupportedPidRange Decode(byte[] bitmask, byte basePid)
	{
		if (bitmask is null)
		{
			throw new ArgumentNullException(nameof(bitmask));
		}

		if (bitmask.Length != BitmaskLength)
		{
			throw new ArgumentException(
				$"A supported-PID bitmask must be exactly {BitmaskLength} bytes (32 bits), but {bitmask.Length} were given.",
				nameof(bitmask));
		}

		if (basePid > MaxBasePid)
		{
			throw new ArgumentOutOfRangeException(
				nameof(basePid),
				basePid,
				$"A bitmap base must not exceed 0x{MaxBasePid:X2}, otherwise the PID numbers it describes overflow a byte.");
		}

		List<byte> supported = [];
		var hasNextRange = false;

		for (var byteIndex = 0; byteIndex < BitmaskLength; byteIndex++)
		{
			var value = bitmask[byteIndex];

			for (var bitIndex = 0; bitIndex < 8; bitIndex++)
			{
				// Bits are read MSB first, so bit 7 of byte 0 is the first parameter after the base.
				if ((value & (0x80 >> bitIndex)) == 0)
				{
					continue;
				}

				var offset = (byteIndex * 8) + bitIndex + 1;
				if (offset == RangeSize)
				{
					// basePid + 0x20 is the next bitmap request, not a parameter: it drives the walk.
					hasNextRange = true;
					continue;
				}

				supported.Add((byte)(basePid + offset));
			}
		}

		return new SupportedPidRange(basePid, supported, hasNextRange);
	}

	/// <summary>
	/// Walks the bitmaps of one mode and returns every supported parameter, in ascending order.
	/// </summary>
	/// <param name="queryAsync">
	/// Asks the car for one bitmap: it gets a base (0x00, 0x20 ...) and returns the four payload
	/// bytes, or null when the request failed or the car answered NO DATA.
	/// </param>
	/// <param name="cancellationToken">Forwarded to every request and checked between ranges.</param>
	/// <remarks>
	/// The walk stops as soon as a range says there is no next one, a request comes back empty or a
	/// frame is malformed. All three are normal on a real car, so none of them fails the scan: what
	/// was already collected is still true and is returned. Only cancellation propagates.
	/// Requests are strictly sequential - the ELM327 is half-duplex and two overlapping requests
	/// corrupt its receive buffer.
	/// </remarks>
	/// <exception cref="ArgumentNullException"><paramref name="queryAsync"/> is null.</exception>
	public static async Task<IReadOnlyList<byte>> ScanAsync(
		Func<byte, CancellationToken, Task<byte[]?>> queryAsync,
		CancellationToken cancellationToken)
	{
		if (queryAsync is null)
		{
			throw new ArgumentNullException(nameof(queryAsync));
		}

		List<byte> supported = [];

		foreach (var basePid in rangeBases)
		{
			cancellationToken.ThrowIfCancellationRequested();

			var bitmask = await queryAsync(basePid, cancellationToken).ConfigureAwait(false);
			if (bitmask is not { Length: BitmaskLength })
			{
				// NO DATA or a truncated frame: keep what the earlier ranges already proved.
				break;
			}

			var range = Decode(bitmask, basePid);
			supported.AddRange(range.SupportedPids);

			if (!range.HasNextRange)
			{
				break;
			}
		}

		return supported;
	}
}
