using CarDoc.Core.Obd;

namespace CarDoc.Core.Tests.Obd;

/// <summary>
/// A "7F service code" answer is the most misread frame in OBD-II diagnostics.
/// </summary>
/// <remarks>
/// It looks like a failure and is treated as one by most scanners, but it is the exact opposite of
/// silence: an ECU received the frame, understood it and refused it. That is proof the address is
/// populated, which is what the OEM ECU probe is looking for. These tests pin down that three
/// different refusals stay three different results, and that none of them collapses into the
/// "NO DATA" outcome, where nobody answered at all.
/// </remarks>
public sealed class NegativeResponseTests
{
	[Fact]
	public void Parse_ServiceNotSupported_CarriesItsServiceAndCode()
	{
		var negative = NegativeResponse.Parse([0x7F, 0x21, 0x11]);

		negative.Service.Should().Be(0x21);
		negative.Code.Should().Be(0x11);
		negative.KnownCode.Should().Be(NegativeResponseCode.ServiceNotSupported);
	}

	[Fact]
	public void Parse_RequestOutOfRange_CarriesItsServiceAndCode()
	{
		var negative = NegativeResponse.Parse([0x7F, 0x22, 0x31]);

		negative.Service.Should().Be(0x22);
		negative.Code.Should().Be(0x31);
		negative.KnownCode.Should().Be(NegativeResponseCode.RequestOutOfRange);
	}

	[Fact]
	public void Parse_SubFunctionNotSupported_CarriesItsServiceAndCode()
	{
		var negative = NegativeResponse.Parse([0x7F, 0x22, 0x12]);

		negative.Service.Should().Be(0x22);
		negative.Code.Should().Be(0x12);
		negative.KnownCode.Should().Be(NegativeResponseCode.SubFunctionNotSupported);
	}

	[Fact]
	public void ThreeRefusals_AreThreeDistinctResults()
	{
		var serviceNotSupported = NegativeResponse.Parse([0x7F, 0x21, 0x11]);
		var outOfRange = NegativeResponse.Parse([0x7F, 0x22, 0x31]);
		var subFunction = NegativeResponse.Parse([0x7F, 0x22, 0x12]);

		serviceNotSupported.Should().NotBe(outOfRange);
		serviceNotSupported.Should().NotBe(subFunction);
		outOfRange.Should().NotBe(subFunction);
	}

	[Fact]
	public void ThreeRefusals_HaveThreeDifferentDescriptions()
	{
		var descriptions = new[]
		{
			NegativeResponse.Parse([0x7F, 0x21, 0x11]).Description,
			NegativeResponse.Parse([0x7F, 0x22, 0x31]).Description,
			NegativeResponse.Parse([0x7F, 0x22, 0x12]).Description,
		};

		descriptions.Should().OnlyHaveUniqueItems();
		descriptions.Should().AllSatisfy(static description => description.Should().NotBeNullOrWhiteSpace());
	}

	[Theory]
	[InlineData(0x11, NegativeResponseCode.ServiceNotSupported)]
	[InlineData(0x12, NegativeResponseCode.SubFunctionNotSupported)]
	[InlineData(0x13, NegativeResponseCode.IncorrectMessageLengthOrInvalidFormat)]
	[InlineData(0x22, NegativeResponseCode.ConditionsNotCorrect)]
	[InlineData(0x31, NegativeResponseCode.RequestOutOfRange)]
	[InlineData(0x33, NegativeResponseCode.SecurityAccessDenied)]
	[InlineData(0x78, NegativeResponseCode.RequestCorrectlyReceivedResponsePending)]
	public void Parse_KnownCodes_MapToTheirNamedValue(byte code, NegativeResponseCode expected)
	{
		var negative = NegativeResponse.Parse([0x7F, 0x22, code]);

		negative.KnownCode.Should().Be(expected);
		negative.Description.Should().NotBe(NegativeResponse.Describe(0x00));
	}

	[Fact]
	public void Parse_ResponsePending_IsFlaggedSoTheCallerKeepsReading()
	{
		// 0x78 means "the answer is still coming": the exchange has not failed, it is not finished.
		var pending = NegativeResponse.Parse([0x7F, 0x22, 0x78]);

		pending.IsResponsePending.Should().BeTrue();
	}

	[Theory]
	[InlineData(0x11)]
	[InlineData(0x12)]
	[InlineData(0x31)]
	public void Parse_OtherCodes_AreNotResponsePending(byte code)
	{
		NegativeResponse.Parse([0x7F, 0x22, code]).IsResponsePending.Should().BeFalse();
	}

	[Fact]
	public void Parse_UnknownCode_StillDescribesItself()
	{
		var negative = NegativeResponse.Parse([0x7F, 0x22, 0x99]);

		negative.Code.Should().Be(0x99);
		negative.Description.Should().Contain("Unknown");
		// An unnamed code simply falls outside the enum instead of being forced into it.
		Enum.IsDefined(negative.KnownCode).Should().BeFalse();
	}

	[Fact]
	public void Parse_PositiveFrame_Throws()
	{
		var act = () => NegativeResponse.Parse([0x41, 0x05, 0x6A]);

		act.Should().Throw<ArgumentException>();
	}

	[Fact]
	public void TryParse_PositiveFrame_ReturnsFalse()
	{
		var parsed = NegativeResponse.TryParse([0x41, 0x05, 0x6A], out var negative);

		parsed.Should().BeFalse();
		negative.Should().BeNull();
	}

	[Fact]
	public void TryParse_TruncatedRefusal_ReturnsFalse()
	{
		// "7F 22" without a reason byte is not a usable refusal.
		NegativeResponse.TryParse([0x7F, 0x22], out var negative).Should().BeFalse();
		negative.Should().BeNull();
	}

	[Fact]
	public void TryParse_NothingAtAll_ReturnsFalse()
	{
		NegativeResponse.TryParse(null, out _).Should().BeFalse();
		NegativeResponse.TryParse(Array.Empty<byte>(), out _).Should().BeFalse();
	}

	[Fact]
	public void ParsedThroughTheResponseParser_ThreeRefusals_StayThreeDistinctOutcomes()
	{
		var serviceNotSupported = ObdResponseParser.Parse("7F 21 11\r\r>", 0x21);
		var outOfRange = ObdResponseParser.Parse("7F 22 31\r\r>", 0x22);
		var subFunction = ObdResponseParser.Parse("7F 22 12\r\r>", 0x22);

		serviceNotSupported.Negative!.Service.Should().Be(0x21);
		serviceNotSupported.Negative.Code.Should().Be(0x11);
		outOfRange.Negative!.Service.Should().Be(0x22);
		outOfRange.Negative.Code.Should().Be(0x31);
		subFunction.Negative!.Service.Should().Be(0x22);
		subFunction.Negative.Code.Should().Be(0x12);

		serviceNotSupported.Negative.Should().NotBe(outOfRange.Negative);
		serviceNotSupported.Negative.Should().NotBe(subFunction.Negative);
		outOfRange.Negative.Should().NotBe(subFunction.Negative);
	}

	[Theory]
	[InlineData("7F 21 11")]
	[InlineData("7F 22 31")]
	[InlineData("7F 22 12")]
	public void ParsedThroughTheResponseParser_ARefusalIsNeverTheNoDataOutcome(string raw)
	{
		var refused = ObdResponseParser.Parse(raw + "\r\r>", 0x22);
		var silent = ObdResponseParser.Parse("NO DATA\r\r>", 0x22);

		// The whole point: an ECU that answers 7F exists, an ECU that yields NO DATA does not.
		refused.Kind.Should().Be(ObdResponseKind.Unsupported);
		silent.Kind.Should().Be(ObdResponseKind.NoData);
		refused.Kind.Should().NotBe(silent.Kind);
		refused.Should().NotBe(silent);
		refused.IsNegative.Should().BeTrue();
		silent.IsNegative.Should().BeFalse();
		refused.EcuResponded.Should().BeTrue();
		silent.EcuResponded.Should().BeFalse();
	}

	[Fact]
	public void ParsedThroughTheResponseParser_ARefusalIsNeverSuccess()
	{
		var refused = ObdResponseParser.Parse("7F 22 31\r\r>", 0x22);

		refused.IsSuccess.Should().BeFalse();
		refused.Data.Should().BeEmpty();
	}

	[Fact]
	public void Describe_UnknownCode_NamesTheRawValue()
	{
		NegativeResponse.Describe(0x99).Should().Contain("0x99");
	}
}
