using CarDoc.Core.Oem;

namespace CarDoc.Core.Tests.Oem;

public class EcuNamesTests
{
	[Theory]
	[InlineData("Renault", "7E0", "Двигун")]
	[InlineData(null, "7e1", "Коробка передач")]
	public void NamesTheObdModulesOnEveryMake(string? make, string header, string expected) =>
		EcuNames.Describe(make, header).Should().Be(expected);

	[Theory]
	[InlineData(" Mitsubishi ", "6E0", "Подушки (SRS)")]
	[InlineData("MITSUBISHI", "620", "ETACS (кузов)")]
	public void NamesAMitsubishiBodyModuleOnAMitsubishi(string make, string header, string expected) =>
		EcuNames.Describe(make, header).Should().Be(expected);

	[Theory]
	[InlineData("Ford", "6E0")]
	[InlineData(null, "620")]
	[InlineData("Mitsubishi", "7E5")]
	public void LeavesAnAddressItKnowsNothingAboutUnnamed(string? make, string header) =>
		EcuNames.Describe(make, header).Should().BeNull();
}
