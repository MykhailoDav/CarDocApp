using CarDoc.Core.Pids;

namespace CarDoc.Core.Tests.Pids;

/// <summary>
/// Structural tests for the standard PID table.
/// </summary>
/// <remarks>
/// Most of these are invariants rather than examples: a table of 44 hand-written entries is exactly
/// the kind of thing where a copy-paste slip (a duplicated PID, a ByteCount that does not match the
/// formula, a threshold pair the wrong way round) survives review and then shows the driver a wrong
/// number on a real car. Asserting the invariant once covers every entry, including the ones added
/// after this file was written.
/// </remarks>
public sealed class PidCatalogTests
{
	readonly PidCatalog catalog = new();

	// ---------------------------------------------------------------------------------------------
	// Table invariants.
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void Catalog_HasNoDuplicateModeAndPidPairs()
	{
		// A duplicate would make TryGet ambiguous and Resolve return the same parameter twice.
		var duplicates = catalog.All
			.GroupBy(static definition => (definition.Mode, definition.Pid))
			.Where(static group => group.Count() > 1)
			.Select(static group => $"{group.Key.Mode:X2}{group.Key.Pid:X2}")
			.ToList();

		duplicates.Should().BeEmpty();
	}

	[Fact]
	public void Catalog_ListsTheStandardParametersInAscendingPidOrder()
	{
		// The whole mode 01 table this app promises to decode, in the order every screen shows it.
		byte[] expected =
		[
			0x01, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B,
			0x0C, 0x0D, 0x0E, 0x0F, 0x10, 0x11, 0x12, 0x13, 0x1C, 0x1D,
			0x1F, 0x21, 0x22, 0x23, 0x2F, 0x31, 0x33, 0x42, 0x43, 0x44,
			0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E,
			0x51, 0x5A, 0x5C, 0x5E,
		];

		catalog.All.Select(static definition => definition.Pid).Should().Equal(expected);
	}

	[Fact]
	public void Catalog_ContainsOnlyLiveDataParameters()
	{
		// Mode 09 (VIN, calibration id) is read through IObdConnection, not through this table.
		catalog.All.Should().OnlyContain(static definition => definition.Mode == 0x01);
	}

	[Fact]
	public void EveryDefinition_DeclaresTheByteCountItsDecoderActuallyIndexes()
	{
		foreach (var definition in catalog.All)
		{
			definition.ByteCount.Should().BeGreaterThan(0, $"{definition.CommandHex} must read something");

			// Exactly ByteCount bytes must decode...
			var exact = new byte[definition.ByteCount];
			Action decodeExact = () => definition.Decode(exact);
			decodeExact.Should().NotThrow($"{definition.CommandHex} declares {definition.ByteCount} payload byte(s)");

			// ...and one byte fewer must not, otherwise ByteCount is a lie and a truncated frame
			// would decode into a plausible looking number.
			var truncated = new byte[definition.ByteCount - 1];
			Action decodeTruncated = () => definition.Decode(truncated);
			decodeTruncated.Should().Throw<ArgumentException>(
				$"{definition.CommandHex} must refuse a frame of {definition.ByteCount - 1} byte(s)");
		}
	}

	[Fact]
	public void EveryDefinition_HasLabelsAndAUsableGaugeRange()
	{
		foreach (var definition in catalog.All)
		{
			definition.Name.Should().NotBeNullOrWhiteSpace();
			definition.ShortName.Should().NotBeNullOrWhiteSpace();
			definition.Unit.Should().NotBeNullOrWhiteSpace();
			definition.Max.Should().BeGreaterThan(definition.Min, $"{definition.CommandHex} needs a gauge range");
		}
	}

	[Fact]
	public void EveryDefinition_DecodesItsFullScaleFrameInsideItsOwnGaugeRange()
	{
		// Min/Max are what the gauges scale to, so they have to agree with the formula. The tiny
		// padding absorbs binary rounding: 65535 * 0.079 is not bit-for-bit 5177.265 in a double.
		foreach (var definition in catalog.All)
		{
			var lowest = new byte[definition.ByteCount];
			var highest = new byte[definition.ByteCount];
			Array.Fill(highest, (byte)0xFF);

			var padding = (Math.Abs(definition.Max - definition.Min) * 1e-9) + 1e-9;
			var floor = definition.Min - padding;
			var ceiling = definition.Max + padding;

			definition.Decode(lowest).Should().BeInRange(floor, ceiling, $"{definition.CommandHex} at 0x00");
			definition.Decode(highest).Should().BeInRange(floor, ceiling, $"{definition.CommandHex} at 0xFF");
		}
	}

	[Fact]
	public void EveryDefinition_OrdersItsThresholdsCriticalOutsideWarning()
	{
		// Critical must sit further from normal than warning, or Evaluate would report Critical for a
		// value the driver was never warned about first.
		foreach (var definition in catalog.All)
		{
			if (definition is { CriticalLow: { } criticalLow, WarningLow: { } warningLow })
			{
				criticalLow.Should().BeLessThanOrEqualTo(warningLow, $"{definition.CommandHex} low thresholds");
			}

			if (definition is { CriticalHigh: { } criticalHigh, WarningHigh: { } warningHigh })
			{
				criticalHigh.Should().BeGreaterThanOrEqualTo(warningHigh, $"{definition.CommandHex} high thresholds");
			}
		}
	}

	[Fact]
	public void DashboardCandidates_AreRpmSpeedCoolantAndLoad()
	{
		// Four tiles is what fits on a phone screen while driving, and these four are the ones a
		// driver can act on. Everything else is opt-in from the parameter picker.
		byte[] expected = [0x04, 0x05, 0x0C, 0x0D];

		catalog.All
			.Where(static definition => definition.IsDashboardCandidate)
			.Select(static definition => definition.Pid)
			.Should()
			.Equal(expected);
	}

	// ---------------------------------------------------------------------------------------------
	// TryGet
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void TryGet_ForAKnownPid_ReturnsTheDefinition()
	{
		var found = catalog.TryGet(0x01, 0x0C, out var definition);

		found.Should().BeTrue();
		definition!.CommandHex.Should().Be("010C");
		definition.ByteCount.Should().Be(2);
		definition.Unit.Should().Be("об/хв");
	}

	[Fact]
	public void TryGet_ForAPidTheCatalogDoesNotKnow_ReturnsFalse()
	{
		// 0xFE has no standard meaning; the catalog must say so rather than guess.
		var found = catalog.TryGet(0x01, 0xFE, out var definition);

		found.Should().BeFalse();
		(definition is null).Should().BeTrue();
	}

	[Fact]
	public void TryGet_DistinguishesModes()
	{
		// The key is mode AND pid: mode 09 PID 02 (VIN) must not resolve to mode 01 PID 02.
		catalog.TryGet(0x09, 0x02, out _).Should().BeFalse();
	}

	[Fact]
	public void TryGet_CoolantDefinition_DecodesTheBenchFrame()
	{
		// End to end through the catalog: "41 05 6A" -> payload [0x6A] -> 106 - 40 = 66 °C.
		catalog.TryGet(0x01, 0x05, out var coolant).Should().BeTrue();
		byte[] payload = [0x6A];

		coolant!.Decode(payload).Should().BeApproximately(66d, 0.001d);
		coolant.CommandHex.Should().Be("0105");
	}

	[Fact]
	public void TryGet_RpmDefinition_DecodesTheBenchFrame()
	{
		// "41 0C 1A F8" -> payload [0x1A, 0xF8] -> (256 * 26 + 248) / 4 = 1726 rpm.
		catalog.TryGet(0x01, 0x0C, out var rpm).Should().BeTrue();
		byte[] payload = [0x1A, 0xF8];

		rpm!.Decode(payload).Should().BeApproximately(1726d, 0.001d);
	}

	// ---------------------------------------------------------------------------------------------
	// Resolve
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void Resolve_MapsTheBenchCarsFirstBitmapToDefinitions()
	{
		// The Espace answers 0100 with "41 00 98 3B 80 11". Hand derived, MSB first, four bytes of
		// eight bits each starting at PID 0x01:
		//   0x98 = 1001 1000 -> 0x01, 0x04, 0x05
		//   0x3B = 0011 1011 -> 0x0B, 0x0C, 0x0D, 0x0F, 0x10
		//   0x80 = 1000 0000 -> 0x11
		//   0x11 = 0001 0001 -> 0x1C, plus bit 0 which is only the "0x20 range follows" pointer.
		// 0x1F would need bit 1 of the last byte, i.e. the byte would have to be 0x13 - this car
		// does NOT report run time since engine start, so it must not appear here.
		byte[] supported = [0x01, 0x04, 0x05, 0x0B, 0x0C, 0x0D, 0x0F, 0x10, 0x11, 0x1C];
		byte[] expected = [0x01, 0x04, 0x05, 0x0B, 0x0C, 0x0D, 0x0F, 0x10, 0x11, 0x1C];

		catalog.Resolve(supported).Select(static definition => definition.Pid).Should().Equal(expected);
	}

	[Fact]
	public void Resolve_SilentlySkipsPidsTheCatalogHasNoFormulaFor()
	{
		// The Espace answers 0120 with "41 20 A0 01 80 00" -> 21, 23, 30, 31. PID 30 (warm-ups since
		// codes were cleared) is not in the catalog, so it is dropped instead of breaking the scan.
		byte[] supported = [0x21, 0x23, 0x30, 0x31];
		byte[] expected = [0x21, 0x23, 0x31];

		catalog.Resolve(supported).Select(static definition => definition.Pid).Should().Equal(expected);
	}

	[Fact]
	public void Resolve_KeepsCatalogOrderWhateverOrderTheCarReportedIn()
	{
		// The dashboard order must be stable, so it comes from the catalog, not from the bitmap walk.
		byte[] supported = [0x0D, 0x05, 0x0C, 0x04];
		byte[] expected = [0x04, 0x05, 0x0C, 0x0D];

		catalog.Resolve(supported).Select(static definition => definition.Pid).Should().Equal(expected);
	}

	[Fact]
	public void Resolve_ReportsEachPidOnceEvenWhenTheCarRepeatsIt()
	{
		byte[] supported = [0x05, 0x05, 0x0C, 0x05];
		byte[] expected = [0x05, 0x0C];

		catalog.Resolve(supported).Select(static definition => definition.Pid).Should().Equal(expected);
	}

	[Fact]
	public void Resolve_OnAnEmptyListOfSupportedPids_ReturnsNothing()
	{
		// A car that answered 0100 with NO DATA leaves us with nothing to poll, which is a valid
		// state and must not throw.
		catalog.Resolve([]).Should().BeEmpty();
	}

	[Fact]
	public void Resolve_OnNull_Throws()
	{
		Action act = () => catalog.Resolve(null!);

		act.Should().Throw<ArgumentNullException>();
	}

	// ---------------------------------------------------------------------------------------------
	// ForCategory
	// ---------------------------------------------------------------------------------------------

	[Fact]
	public void ForCategory_PartitionsTheCatalogWithNothingLostAndNothingDuplicated()
	{
		var partitioned = Enum.GetValues<PidCategory>()
			.SelectMany(category => catalog.ForCategory(category))
			.ToList();

		partitioned.Should().HaveCount(catalog.All.Count);
		partitioned.Select(static definition => definition.CommandHex)
			.Should()
			.BeEquivalentTo(catalog.All.Select(static definition => definition.CommandHex));
	}

	[Fact]
	public void ForCategory_ReturnsOnlyThatCategory()
	{
		foreach (var category in Enum.GetValues<PidCategory>())
		{
			// Asserted item by item on purpose: PidCategory.Transmission is legitimately empty
			// (mode 01 has no gearbox parameters) and OnlyContain treats an empty collection as a
			// failure, which would contradict ForCategory_Transmission_IsEmpty... below.
			foreach (var definition in catalog.ForCategory(category))
			{
				definition.Category.Should().Be(category);
			}
		}
	}

	[Fact]
	public void ForCategory_Temperatures_HoldsTheFourTemperatureParameters()
	{
		// Coolant, intake air, ambient air and oil - the four A-40 parameters.
		byte[] expected = [0x05, 0x0F, 0x46, 0x5C];

		catalog.ForCategory(PidCategory.Temperatures)
			.Select(static definition => definition.Pid)
			.Should()
			.Equal(expected);
	}

	[Fact]
	public void ForCategory_Transmission_IsEmptyBecauseMode01HasNoGearboxParameters()
	{
		// Gearbox data on this car lives behind Renault's UDS identifiers on 7E1, i.e. in the OEM
		// catalog, not in the standard mode 01 table. An empty list here is the correct answer.
		catalog.ForCategory(PidCategory.Transmission).Should().BeEmpty();
	}

	// ---------------------------------------------------------------------------------------------
	// Evaluate: the thresholds the UI colours by.
	// ---------------------------------------------------------------------------------------------

	[Theory]
	[InlineData(-40d, ValueZone.Normal)]
	[InlineData(66d, ValueZone.Normal)]
	[InlineData(104.9d, ValueZone.Normal)]
	[InlineData(105d, ValueZone.Warning)]
	[InlineData(109.9d, ValueZone.Warning)]
	[InlineData(110d, ValueZone.Critical)]
	[InlineData(130d, ValueZone.Critical)]
	public void Coolant_Evaluate_UsesTheThresholdsFromTheDefinition(double value, ValueZone expected)
	{
		// 105 °C is where a healthy cooling system has stopped coping; 110 °C is where the head
		// gasket is at risk. The thresholds are inclusive, so 105 itself is already a warning.
		catalog.TryGet(0x01, 0x05, out var coolant).Should().BeTrue();

		coolant!.Evaluate(value).Should().Be(expected);
	}

	[Theory]
	[InlineData(10.5d, ValueZone.Critical)]
	[InlineData(11d, ValueZone.Critical)]
	[InlineData(11.7d, ValueZone.Warning)]
	[InlineData(11.8d, ValueZone.Warning)]
	[InlineData(12.6d, ValueZone.Normal)]
	[InlineData(14.4d, ValueZone.Normal)]
	[InlineData(15d, ValueZone.Warning)]
	[InlineData(15.6d, ValueZone.Critical)]
	public void ControlModuleVoltage_Evaluate_WarnsOnBothSides(double value, ValueZone expected)
	{
		// Too low means a flat battery or an alternator that is not charging; too high means the
		// regulator is cooking the battery. Both ends matter, unlike coolant temperature.
		catalog.TryGet(0x01, 0x42, out var voltage).Should().BeTrue();

		voltage!.Evaluate(value).Should().Be(expected);
	}

	[Theory]
	[InlineData(3000d, ValueZone.Normal)]
	[InlineData(4200d, ValueZone.Warning)]
	[InlineData(4600d, ValueZone.Critical)]
	public void Rpm_Evaluate_UsesTheDieselRedline(double value, ValueZone expected)
	{
		// Diesel thresholds: the bench 2.0 dCi redlines near 4600 rpm, far below a petrol engine.
		catalog.TryGet(0x01, 0x0C, out var rpm).Should().BeTrue();

		rpm!.Evaluate(value).Should().Be(expected);
	}

	[Fact]
	public void Speed_HasNoThresholds_BecauseDrivingFastIsNotAFault()
	{
		// Colouring the speed tile red would train the driver to ignore the colour everywhere else.
		catalog.TryGet(0x01, 0x0D, out var speed).Should().BeTrue();

		speed!.Evaluate(200d).Should().Be(ValueZone.Normal);
	}

	// ---------------------------------------------------------------------------------------------
	// The catalog is capability, not support.
	// ---------------------------------------------------------------------------------------------

	[Theory]
	[InlineData((byte)0x2F)]
	[InlineData((byte)0x42)]
	[InlineData((byte)0x5C)]
	public void Catalog_KeepsParametersTheBenchCarDoesNotSupport(byte pid)
	{
		// The Espace supports neither fuel level (2F) nor module voltage (42) nor oil temperature
		// (5C). They stay in the catalog anyway: the catalog says what CAN be decoded, and the
		// 0120/0140 bitmaps say what this particular car answers.
		catalog.TryGet(0x01, pid, out _).Should().BeTrue();
	}

	[Fact]
	public void Shared_IsTheSameTableAsAFreshInstance()
	{
		// The table is immutable, so the shared instance is a convenience and not a second source
		// of truth - code outside dependency injection (the console PID scanner) uses it.
		PidCatalog.Shared.All.Should().BeSameAs(catalog.All);
	}
}
