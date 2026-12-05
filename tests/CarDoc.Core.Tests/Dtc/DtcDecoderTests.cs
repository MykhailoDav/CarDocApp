using CarDoc.Core.Dtc;
using CarDoc.Core.Models;

namespace CarDoc.Core.Tests.Dtc;

/// <summary>
/// Bit-level tests for <see cref="DtcDecoder"/>. Every fixture here is built from raw bytes on
/// purpose: this is the one place in the app where a wrong shift silently invents faults.
/// </summary>
public sealed class DtcDecoderTests
{
	[Theory]
	// The two mandatory bench fixtures.
	[InlineData(0x01, 0x33, "P0133")]
	[InlineData(0x41, 0x42, "C0142")]
	// The other two letters: 10 -> B, 11 -> U.
	[InlineData(0x81, 0x30, "B0130")]
	[InlineData(0xC1, 0x00, "U0100")]
	// Bits 5-4 are the first digit, so the same low byte moves the code between the 0/1/2/3 ranges.
	[InlineData(0x13, 0x01, "P1301")]
	[InlineData(0x21, 0x00, "P2100")]
	[InlineData(0x71, 0x23, "C3123")]
	[InlineData(0xB0, 0xA5, "B30A5")]
	// The last twelve bits are printed as hexadecimal nibbles, letters included (P242F is real).
	[InlineData(0x0F, 0xFF, "P0FFF")]
	[InlineData(0xFF, 0xFF, "U3FFF")]
	[InlineData(0x24, 0x2F, "P242F")]
	public void Decode_LaysOutLetterFirstDigitAndThreeNibbles(int high, int low, string expected) =>
		DtcDecoder.Decode((byte)high, (byte)low).Should().Be(expected);

	[Fact]
	public void Decode_ZeroPair_IsFaithfullyRenderedAndOnlySkippedByDecodeMany()
	{
		// Decode() only knows about the bit layout, so it has to answer "P0000" here. Recognising
		// the pair as an empty slot needs the surrounding list, which is DecodeMany's job.
		DtcDecoder.Decode(0x00, 0x00).Should().Be("P0000");
		DtcDecoder.DecodeMany([0x00, 0x00]).Should().BeEmpty();
	}

	[Fact]
	public void DecodeMany_ReturnsEveryCodeInOrder()
	{
		// Three codes in one payload: P0133, C0142, U0100.
		byte[] payload = [0x01, 0x33, 0x41, 0x42, 0xC1, 0x00];

		DtcDecoder.DecodeMany(payload).Should().Equal(["P0133", "C0142", "U0100"]);
	}

	[Fact]
	public void DecodeMany_RealMode03Answer_DecodesBothStoredCodes()
	{
		// A complete CAN answer to the request "03" reads, byte for byte:
		//     43 02 01 33 04 20
		//     43    - positive response to mode 03 (0x03 + 0x40)
		//     02    - two codes follow; ISO 15765 adds this count byte, K-line protocols do not
		//     01 33 - P0133
		//     04 20 - P0420
		// The connection strips the service echo and the count byte, so the decoder is handed the
		// code pairs only - which is exactly the fixture below.
		byte[] fullFrame = [0x43, 0x02, 0x01, 0x33, 0x04, 0x20];
		byte[] payload = [.. fullFrame[2..]];

		DtcDecoder.DecodeMany(payload).Should().Equal(["P0133", "P0420"]);
	}

	[Fact]
	public void DecodeMany_TrailingPadding_YieldsOnlyTheRealCodes()
	{
		// One stored code in a frame padded out with empty slots: a scanner that renders the
		// padding would report three faults on a perfectly healthy car.
		byte[] payload = [0x01, 0x33, 0x00, 0x00, 0x00, 0x00];

		DtcDecoder.DecodeMany(payload).Should().Equal(["P0133"]);
	}

	[Fact]
	public void DecodeMany_EmptySlotsBetweenCodes_AreSkippedWithoutShiftingTheRest()
	{
		byte[] payload = [0x00, 0x00, 0x01, 0x33, 0x00, 0x00, 0x04, 0x20];

		DtcDecoder.DecodeMany(payload).Should().Equal(["P0133", "P0420"]);
	}

	[Fact]
	public void DecodeMany_OddLengthPayload_IgnoresTheLoneByteInsteadOfThrowing()
	{
		// A truncated frame must never take a diagnostic session down.
		byte[] payload = [0x01, 0x33, 0x04];

		Action act = () => _ = DtcDecoder.DecodeMany(payload);

		act.Should().NotThrow<IndexOutOfRangeException>();
		DtcDecoder.DecodeMany(payload).Should().Equal(["P0133"]);
	}

	[Fact]
	public void DecodeMany_EmptyOrMissingPayload_ReturnsNothing()
	{
		DtcDecoder.DecodeMany([]).Should().BeEmpty();
		DtcDecoder.DecodeMany([0x01]).Should().BeEmpty();
		DtcDecoder.DecodeMany(null!).Should().BeEmpty();
	}

	[Theory]
	[InlineData("P0133", DtcSystem.Powertrain)]
	[InlineData("C0142", DtcSystem.Chassis)]
	[InlineData("B0130", DtcSystem.Body)]
	[InlineData("U0100", DtcSystem.Network)]
	[InlineData("p0133", DtcSystem.Powertrain)]
	[InlineData(" c0142 ", DtcSystem.Chassis)]
	// Unreadable input falls back to powertrain instead of throwing while a list is rendered.
	[InlineData("", DtcSystem.Powertrain)]
	[InlineData("XYZ", DtcSystem.Powertrain)]
	public void SystemOf_ReadsTheFirstLetter(string code, DtcSystem expected) =>
		DtcDecoder.SystemOf(code).Should().Be(expected);

	[Fact]
	public void SystemOf_Null_DoesNotThrow()
	{
		Action act = () => _ = DtcDecoder.SystemOf(null!);

		act.Should().NotThrow();
		DtcDecoder.SystemOf(null!).Should().Be(DtcSystem.Powertrain);
	}

	[Theory]
	// Digit 0 and digit 2 are the SAE/ISO generic ranges.
	[InlineData("P0133", false)]
	[InlineData("P0420", false)]
	[InlineData("P2100", false)]
	[InlineData("U0100", false)]
	[InlineData("C0142", false)]
	// Digits 1 and 3 belong to the manufacturer.
	[InlineData("P1234", true)]
	[InlineData("P1301", true)]
	[InlineData("C3123", true)]
	[InlineData("B1000", true)]
	// SAE J2012: B2, C2 and U2 are the manufacturer's too; only P2 is generic.
	[InlineData("B223D", true)]
	[InlineData("C2100", true)]
	[InlineData("U2100", true)]
	// Garbage must answer, not throw.
	[InlineData("", false)]
	[InlineData("P", false)]
	public void IsManufacturerSpecific_LooksAtTheFirstDigit(string code, bool expected) =>
		DtcDecoder.IsManufacturerSpecific(code).Should().Be(expected);

	[Fact]
	public void IsManufacturerSpecific_Null_DoesNotThrow()
	{
		Action act = () => _ = DtcDecoder.IsManufacturerSpecific(null!);

		act.Should().NotThrow();
		DtcDecoder.IsManufacturerSpecific(null!).Should().BeFalse();
	}

	[Fact]
	public void DecodedCode_FeedsStraightBackIntoTheOtherHelpers()
	{
		var code = DtcDecoder.Decode(0x41, 0x42);

		code.Should().Be("C0142");
		DtcDecoder.SystemOf(code).Should().Be(DtcSystem.Chassis);
		DtcDecoder.IsManufacturerSpecific(code).Should().BeFalse();
	}
}
