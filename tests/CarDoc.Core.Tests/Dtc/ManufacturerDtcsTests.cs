using CarDoc.Core.Dtc;

namespace CarDoc.Core.Tests.Dtc;

public class ManufacturerDtcsTests
{
	[Theory]
	[InlineData("Mitsubishi")]
	[InlineData(" MITSUBISHI ")]
	public void DescribesAMitsubishiCodeForAMitsubishi(string make)
	{
		ManufacturerDtcs.TryDescribe(make, "b223d", out var description).Should().BeTrue();
		description.Should().Contain("класифікації пасажира");
	}

	[Theory]
	[InlineData("Ford")]
	[InlineData(null)]
	public void KeepsAMakesMeaningFromEveryOtherCar(string? make)
	{
		// B223D is manufacturer specific: on another make it means something else entirely.
		ManufacturerDtcs.TryDescribe(make, "B223D", out _).Should().BeFalse();
	}
}
