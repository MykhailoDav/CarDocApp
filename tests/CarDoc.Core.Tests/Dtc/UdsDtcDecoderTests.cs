using CarDoc.Core.Dtc;

namespace CarDoc.Core.Tests.Dtc;

/// <summary>
/// Decoding of UDS service 0x19 subfunction 0x02 (reportDTCByStatusMask) answers.
/// </summary>
/// <remarks>
/// This is the path that reads the faults standard OBD-II cannot see: ABS, airbag, body and
/// network modules answer service 0x19, not mode 03.
/// </remarks>
public class UdsDtcDecoderTests
{
	// 59 02 <availability mask> then 4 bytes per code: 3 DTC bytes + 1 status byte.
	[Fact]
	public void DecodeUds_RealShapedAnswer_ReturnsEveryCodeWithItsFailureTypeAndStatus()
	{
		byte[] payload =
		[
			0x59, 0x02, 0xFF,
			0x41, 0x30, 0x17, 0x2F,   // C0130, failure type 0x17, status 0x2F
			0xC1, 0x00, 0x00, 0x08,   // U0100, no failure type, confirmed
		];

		var codes = DtcDecoder.DecodeUds(payload, "7E1");

		codes.Should().HaveCount(2);

		codes[0].Code.Should().Be("C0130");
		codes[0].FailureType.Should().Be(0x17);
		codes[0].FullCode.Should().Be("C0130-17");
		codes[0].EcuHeader.Should().Be("7E1");
		codes[0].TestFailedNow.Should().BeTrue();

		codes[1].Code.Should().Be("U0100");
		codes[1].FailureType.Should().Be(0x00);
		codes[1].FullCode.Should().Be("U0100");
		codes[1].Confirmed.Should().BeTrue();
		codes[1].TestFailedNow.Should().BeFalse();
	}

	[Fact]
	public void DecodeUds_PayloadWithoutTheServiceEcho_IsStillDecoded()
	{
		// Some adapters hand back the payload with 59 02 already stripped.
		byte[] payload = [0x41, 0x30, 0x17, 0x2F];

		DtcDecoder.DecodeUds(payload, "7E1").Should().ContainSingle()
			.Which.FullCode.Should().Be("C0130-17");
	}

	[Fact]
	public void DecodeUds_AllZeroGroup_IsPaddingAndIsSkipped()
	{
		byte[] payload = [0x59, 0x02, 0xFF, 0x41, 0x30, 0x17, 0x2F, 0x00, 0x00, 0x00, 0x00];

		DtcDecoder.DecodeUds(payload, "7E1").Should().ContainSingle();
	}

	[Fact]
	public void DecodeUds_TruncatedTrailingGroup_IsIgnoredRatherThanThrowing()
	{
		// A clipped frame must never take down a diagnostic session.
		byte[] payload = [0x59, 0x02, 0xFF, 0x41, 0x30, 0x17, 0x2F, 0x81, 0x30];

		DtcDecoder.DecodeUds(payload, "7E1").Should().ContainSingle()
			.Which.Code.Should().Be("C0130");
	}

	[Fact]
	public void DecodeUds_EmptyOrNullPayload_ReturnsNothing()
	{
		DtcDecoder.DecodeUds([], "7E1").Should().BeEmpty();
		DtcDecoder.DecodeUds(null!, "7E1").Should().BeEmpty();
		DtcDecoder.DecodeUds([0x59, 0x02, 0xFF], "7E1").Should().BeEmpty();
	}

	[Theory]
	[InlineData(0x01, true, false)]    // test failed now
	[InlineData(0x08, false, true)]    // confirmed
	[InlineData(0x09, true, true)]     // both
	[InlineData(0x00, false, false)]   // neither
	public void StatusBits_AreReadIndependently(byte status, bool failedNow, bool confirmed)
	{
		var dtc = new UdsDtc("C0130", 0x17, status, "7E1");

		dtc.TestFailedNow.Should().Be(failedNow);
		dtc.Confirmed.Should().Be(confirmed);
	}

	[Fact]
	public void DecodeUds_UsesTheSameBitLayoutAsObdForTheFirstTwoBytes()
	{
		// 0x01 0x33 is P0133 in mode 03; UDS must not invent a different mapping.
		byte[] payload = [0x01, 0x33, 0x00, 0x08];

		DtcDecoder.DecodeUds(payload, "7E0").Should().ContainSingle()
			.Which.Code.Should().Be("P0133");
	}

	// KWP2000 0x18 answer with the 58 echo already stripped: a count, then 2 DTC bytes + 1 status each.
	[Fact]
	public void DecodeKwp_MitsubishiSrsAnswer_ReturnsTheBodyCode()
	{
		byte[] payload = [0x02, 0xA2, 0x3D, 0x60, 0x00, 0x00, 0x00];

		var codes = DtcDecoder.DecodeKwp(payload, "7B0");

		codes.Should().ContainSingle();
		codes[0].Code.Should().Be("B223D");
		codes[0].FullCode.Should().Be("B223D");
		codes[0].EcuHeader.Should().Be("7B0");
	}

	// The Lancer X answers: P0443 E0 (MIL on), B223D 60 (present), U0151 20 (stored, gone now).
	// KWP's storage state lives in bits 6-5; UdsDtc speaks ISO 14229, so it is translated.
	[Theory]
	[InlineData(0xE0, true, true)]
	[InlineData(0x60, true, true)]
	[InlineData(0x20, false, true)]
	[InlineData(0x40, false, false)]
	public void DecodeKwp_TranslatesTheStatusToIso14229(byte kwpStatus, bool failingNow, bool confirmed)
	{
		var dtc = DtcDecoder.DecodeKwp([0x01, 0xC1, 0x51, kwpStatus], "620").Single();

		dtc.TestFailedNow.Should().Be(failingNow);
		dtc.Confirmed.Should().Be(confirmed);
	}

	[Fact]
	public void DecodeKwp_NoCodes_ReturnsEmpty()
	{
		DtcDecoder.DecodeKwp([0x00], "7B0").Should().BeEmpty();
	}
}
