using CarDoc.Core.Vehicles;

namespace CarDoc.Core.Tests.Vehicles;

/// <summary>
/// Pins the protocol table down. On the bench Renault Grand Espace IV 2010 2.0 dCi this is not
/// cosmetic: the car is protocol 8 (CAN 11 bit, 250 kbps) and forcing protocol 6 (500 kbps) on it
/// answers NO DATA to every single request, which costs a whole diagnostic session before anyone
/// realises the bus was alive all along. Swapping the two descriptions - or the two enum values -
/// must therefore break a test, not a workshop appointment.
/// </summary>
public sealed class ObdProtocolTests
{
	// ---------------------------------------------------------------------------------------------
	// The 250 vs 500 kbps distinction, which is the whole reason this file exists
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void TryParseDpn_OnTheBenchCarsAnswer_YieldsCan11Bit250()
	{
		// "A8" is what the Espace's adapter really prints for ATDPN: A = detected automatically,
		// 8 = ISO 15765-4 CAN 11 bit at 250 kbps.
		ObdProtocolExtensions.TryParseDpn("A8", out var protocol).Should().BeTrue();

		protocol.Should().Be(ObdProtocol.Iso15765Can11Bit250);
		((int)protocol).Should().Be(8);
	}

	[Fact]
	public void Protocol8_HumanName_SaysElevenBitAnd250AndNever500()
	{
		var name = ObdProtocol.Iso15765Can11Bit250.ToHumanName();

		name.Should().Contain("250");
		name.Should().Contain("11");
		name.Should().NotContain("500");
	}

	[Fact]
	public void Protocol6_HumanName_Says500AndNever250()
	{
		// The neighbouring value. If someone ever swaps the two strings, exactly one of these two
		// tests would still pass, which is why both directions are asserted.
		var name = ObdProtocol.Iso15765Can11Bit500.ToHumanName();

		name.Should().Contain("500");
		name.Should().NotContain("250");
	}

	[Fact]
	public void Protocol6And8_AreNotTheSameProtocol()
	{
		ObdProtocol.Iso15765Can11Bit500.Should().NotBe(ObdProtocol.Iso15765Can11Bit250);
		ObdProtocol.Iso15765Can11Bit500.ToElmDigit().Should().Be('6');
		ObdProtocol.Iso15765Can11Bit250.ToElmDigit().Should().Be('8');
		ObdProtocol.Iso15765Can11Bit250.ToSetProtocolCommand().Should().Be("ATSP8");
	}

	// ---------------------------------------------------------------------------------------------
	// TryParseDpn
	// ---------------------------------------------------------------------------------------------

	[Theory]
	// A bare digit: the adapter prints this when the protocol was FORCED with ATSPn.
	[InlineData("8", ObdProtocol.Iso15765Can11Bit250)]
	[InlineData("6", ObdProtocol.Iso15765Can11Bit500)]
	[InlineData("0", ObdProtocol.Auto)]
	// The leading "A" flag means "determined automatically" and is not part of the digit.
	[InlineData("A8", ObdProtocol.Iso15765Can11Bit250)]
	// The phone locale never touches this, but a lower case answer from a clone adapter might.
	[InlineData("a8", ObdProtocol.Iso15765Can11Bit250)]
	// Surrounding whitespace is adapter chatter, not data.
	[InlineData(" A8 ", ObdProtocol.Iso15765Can11Bit250)]
	// The trap: a FORCED protocol 10 answers with a bare "A", which is a digit, not the flag.
	[InlineData("A", ObdProtocol.J1939Can29Bit250)]
	// ...and the same protocol 10 detected automatically answers "AA": flag + digit.
	[InlineData("AA", ObdProtocol.J1939Can29Bit250)]
	// The real answer is preceded by the command echo and the line break, which must be tolerated.
	[InlineData("ATDPN\rA8\r\r>", ObdProtocol.Iso15765Can11Bit250)]
	[InlineData("C", ObdProtocol.User2Can)]
	public void TryParseDpn_ValidAnswers_Parse(string raw, ObdProtocol expected)
	{
		ObdProtocolExtensions.TryParseDpn(raw, out var protocol).Should().BeTrue();

		protocol.Should().Be(expected);
	}

	[Theory]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData(null)]
	// Not a hex digit at all.
	[InlineData("Z")]
	[InlineData("AZ")]
	// Hex, but past the last ELM327 protocol (C = 12), so it cannot be a protocol digit.
	[InlineData("D")]
	[InlineData("F")]
	[InlineData("AF")]
	// More than a flag plus a digit.
	[InlineData("A88")]
	[InlineData("NO DATA")]
	public void TryParseDpn_UnusableAnswers_ReturnFalseWithoutThrowing(string? raw)
	{
		var act = () => ObdProtocolExtensions.TryParseDpn(raw!, out _);

		act.Should().NotThrow();

		ObdProtocolExtensions.TryParseDpn(raw!, out var protocol).Should().BeFalse();

		// A failed parse must leave the caller with Auto and never with a half-parsed guess: the
		// handshake decides "keep the digit from the profile" on exactly this out value.
		protocol.Should().Be(ObdProtocol.Auto);
	}

	// ---------------------------------------------------------------------------------------------
	// Whole-table invariants, so a future enum value cannot quietly arrive without a description
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void EveryProtocol_RoundTripsThroughItsElmDigit()
	{
		foreach (var protocol in AllProtocols())
		{
			var digit = protocol.ToElmDigit();

			ObdProtocolExtensions.TryParseDpn(digit.ToString(), out var parsed)
				.Should().BeTrue($"'{digit}' is the ATSP digit of {protocol}");
			parsed.Should().Be(protocol);

			// The command the handshake sends must carry the very same digit.
			protocol.ToSetProtocolCommand().Should().Be($"ATSP{digit}");
		}
	}

	[Fact]
	public void EveryProtocol_HasItsOwnNonEmptyHumanName()
	{
		var names = new List<string>();
		foreach (var protocol in AllProtocols())
		{
			var name = protocol.ToHumanName();

			name.Should().NotBeNullOrWhiteSpace();

			// The switch has a fallback arm for unmapped values. A real enum member hitting it means
			// someone added a protocol and forgot the label, which would show up in the UI.
			name.Should().NotStartWith("Unknown protocol", $"{protocol} needs a description of its own");
			names.Add(name);
		}

		// Two protocols sharing a label is the 250/500 mix-up in another disguise.
		names.Should().OnlyHaveUniqueItems();
	}

	static IEnumerable<ObdProtocol> AllProtocols() => Enum.GetValues<ObdProtocol>();
}
