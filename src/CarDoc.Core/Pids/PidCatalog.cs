using System.Diagnostics.CodeAnalysis;

namespace CarDoc.Core.Pids;

/// <summary>
/// The built-in table of standard OBD-II mode 01 parameters: Ukrainian labels, gauge ranges, alarm
/// thresholds and the decoding formula for each one.
/// </summary>
/// <remarks>
/// The catalog says what this app CAN decode, never what a particular car supports. Support is a
/// runtime answer that comes from the 0100 / 0120 / 0140 bitmaps and is fed back in through
/// <see cref="Resolve"/>. The bench Renault Grand Espace IV, for instance, supports neither 2F (fuel
/// level) nor 42 (module voltage) nor 5C (oil temperature), yet all three stay in the table because
/// the next car might.
/// Thresholds live here and nowhere else. A view, a converter or a style that hardcodes "105 °C" is
/// a bug: the same number would then have to be changed in several places and the diesel redline
/// differs from the petrol one anyway.
/// The table is static and immutable, so one instance serves the whole app; <see cref="Shared"/>
/// exists for code that is not wired through dependency injection, such as the console PID scanner.
/// </remarks>
public sealed class PidCatalog : IPidCatalog
{
	static readonly IReadOnlyList<PidDefinition> definitions = Build();

	readonly Dictionary<int, PidDefinition> byKey =
		definitions.ToDictionary(static definition => Key(definition.Mode, definition.Pid));

	/// <summary>A ready-made instance. The table is immutable, so sharing it is safe and free.</summary>
	public static PidCatalog Shared { get; } = new();

	public IReadOnlyList<PidDefinition> All => definitions;

	public bool TryGet(byte mode, byte pid, [MaybeNullWhen(false)] out PidDefinition definition) =>
		byKey.TryGetValue(Key(mode, pid), out definition);

	public IReadOnlyList<PidDefinition> ForCategory(PidCategory category) =>
		[.. definitions.Where(definition => definition.Category == category)];

	public IReadOnlyList<PidDefinition> Resolve(IEnumerable<byte> supportedPids)
	{
		if (supportedPids is null)
		{
			throw new ArgumentNullException(nameof(supportedPids));
		}

		// A HashSet because the car may report the same PID twice across two bitmap ranges, and
		// because the result has to stay in catalog order rather than in the order the car listed.
		var supported = new HashSet<byte>(supportedPids);
		return [.. definitions.Where(definition => definition.Mode == 0x01 && supported.Contains(definition.Pid))];
	}

	// Mode and PID together identify a parameter: mode 01 and mode 09 both use small PID numbers,
	// so the mode has to be part of the key.
	static int Key(byte mode, byte pid) => (mode << 8) | pid;

	/// <summary>
	/// The table itself, in ascending PID order so that the dashboard, the parameter picker and
	/// <see cref="Resolve"/> all present parameters in the same, predictable sequence.
	/// </summary>
	static IReadOnlyList<PidDefinition> Build() =>
	[
		new()
		{
			// A bitfield, not a measurement: the catalog decodes the DTC count out of it because that
			// is the only honest number in the frame. See PidDecoders.MonitorStatusDtcCount.
			Mode = 0x01,
			Pid = 0x01,
			Name = "Кількість збережених помилок (статус моніторингу)",
			ShortName = "Помилки",
			Unit = "шт",
			ByteCount = 4,
			Decode = PidDecoders.MonitorStatusDtcCount,
			Min = 0d,
			Max = 127d,
			// Any stored code at all is worth telling the driver about.
			WarningHigh = 1d,
			Category = PidCategory.Other,
		},
		new()
		{
			// Raw standard status code, not a scaled value: 2 means closed loop on the O2 sensor.
			// ByteCount is 1, not 2: the standard frame carries a byte per fuel system, but a
			// single-bank ECU legitimately answers with only byte A, and this definition decodes
			// bank 1 - byte A - so one byte is genuinely all it needs. Declaring 2 would turn every
			// reading from such an ECU into a permanent failure.
			Mode = 0x01,
			Pid = 0x03,
			Name = "Статус паливної системи (банк 1)",
			ShortName = "Паливна система",
			Unit = "код",
			ByteCount = 1,
			Decode = PidDecoders.FuelSystemStatus,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x04,
			Name = "Розрахункове навантаження двигуна",
			ShortName = "Навантаження",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			WarningHigh = 85d,
			CriticalHigh = 95d,
			Category = PidCategory.Engine,
			IsDashboardCandidate = true,
		},
		new()
		{
			// The reference parameter of the whole app: "41 05 6A" -> 0x6A = 106 -> 106 - 40 = 66 °C.
			// 105 °C is where a healthy cooling system stops coping; 110 °C is where the head gasket
			// starts being at risk, which is why the split is warning/critical and not one threshold.
			Mode = 0x01,
			Pid = 0x05,
			Name = "Температура охолоджувальної рідини",
			ShortName = "Охолодж. рідина",
			Unit = "°C",
			ByteCount = 1,
			Decode = PidDecoders.TemperatureC,
			Min = -40d,
			Max = 215d,
			WarningHigh = 105d,
			CriticalHigh = 110d,
			Category = PidCategory.Temperatures,
			IsDashboardCandidate = true,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x06,
			Name = "Короткочасна паливна корекція, банк 1",
			ShortName = "STFT б1",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.FuelTrim,
			Min = -100d,
			Max = 99.21875d,
			// Beyond +/-10 % the ECU is working hard to hide something; beyond +/-25 % it has run out
			// of authority and a fault code is usually next.
			WarningLow = -10d,
			WarningHigh = 10d,
			CriticalLow = -25d,
			CriticalHigh = 25d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x07,
			Name = "Довготривала паливна корекція, банк 1",
			ShortName = "LTFT б1",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.FuelTrim,
			Min = -100d,
			Max = 99.21875d,
			WarningLow = -10d,
			WarningHigh = 10d,
			CriticalLow = -25d,
			CriticalHigh = 25d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x08,
			Name = "Короткочасна паливна корекція, банк 2",
			ShortName = "STFT б2",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.FuelTrim,
			Min = -100d,
			Max = 99.21875d,
			WarningLow = -10d,
			WarningHigh = 10d,
			CriticalLow = -25d,
			CriticalHigh = 25d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x09,
			Name = "Довготривала паливна корекція, банк 2",
			ShortName = "LTFT б2",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.FuelTrim,
			Min = -100d,
			Max = 99.21875d,
			WarningLow = -10d,
			WarningHigh = 10d,
			CriticalLow = -25d,
			CriticalHigh = 25d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x0A,
			Name = "Тиск палива",
			ShortName = "Тиск палива",
			Unit = "кПа",
			ByteCount = 1,
			Decode = PidDecoders.FuelPressureKpa,
			Min = 0d,
			Max = 765d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x0B,
			Name = "Абсолютний тиск у впускному колекторі",
			ShortName = "Тиск колектора",
			Unit = "кПа",
			ByteCount = 1,
			Decode = PidDecoders.PressureKpa,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.AirAndEmissions,
		},
		new()
		{
			// "41 0C 1A F8" -> (256*26 + 248)/4 = 1726 rpm. The thresholds are diesel ones: the bench
			// 2.0 dCi redlines around 4600, so 4200 is already "you are holding a gear too long".
			Mode = 0x01,
			Pid = 0x0C,
			Name = "Оберти двигуна",
			ShortName = "Оберти",
			Unit = "об/хв",
			ByteCount = 2,
			Decode = PidDecoders.Rpm,
			Min = 0d,
			Max = 16383.75d,
			WarningHigh = 4200d,
			CriticalHigh = 4600d,
			Category = PidCategory.Engine,
			IsDashboardCandidate = true,
		},
		new()
		{
			// No thresholds on purpose: driving fast is not a fault, and colouring the speed tile red
			// would train the driver to ignore the colour everywhere else.
			Mode = 0x01,
			Pid = 0x0D,
			Name = "Швидкість автомобіля",
			ShortName = "Швидкість",
			Unit = "км/год",
			ByteCount = 1,
			Decode = PidDecoders.SpeedKmh,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.Engine,
			IsDashboardCandidate = true,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x0E,
			Name = "Кут випередження запалювання",
			ShortName = "Випередження",
			Unit = "°",
			ByteCount = 1,
			Decode = PidDecoders.TimingAdvance,
			Min = -64d,
			Max = 63.5d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x0F,
			Name = "Температура повітря на впуску",
			ShortName = "Повітря впуск",
			Unit = "°C",
			ByteCount = 1,
			Decode = PidDecoders.TemperatureC,
			Min = -40d,
			Max = 215d,
			// A hot intake on a turbo diesel usually means the intercooler is not doing its job.
			WarningHigh = 70d,
			CriticalHigh = 90d,
			Category = PidCategory.Temperatures,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x10,
			Name = "Витрата повітря (MAF)",
			ShortName = "MAF",
			Unit = "г/с",
			ByteCount = 2,
			Decode = PidDecoders.MafGramsPerSecond,
			Min = 0d,
			Max = 655.35d,
			Category = PidCategory.AirAndEmissions,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x11,
			Name = "Положення дросельної заслінки",
			ShortName = "Дросель",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			// Raw standard status code, not a scaled value.
			Mode = 0x01,
			Pid = 0x12,
			Name = "Статус системи вторинного повітря",
			ShortName = "Вторинне повітря",
			Unit = "код",
			ByteCount = 1,
			Decode = PidDecoders.SecondaryAirStatus,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.AirAndEmissions,
		},
		new()
		{
			// A bitmask of sensor positions, reported as a raw number: see PidDecoders.
			Mode = 0x01,
			Pid = 0x13,
			Name = "Наявні кисневі давачі (2 банки)",
			ShortName = "O2 давачі",
			Unit = "маска",
			ByteCount = 1,
			Decode = PidDecoders.OxygenSensorsPresent,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.AirAndEmissions,
		},
		new()
		{
			// Raw standard code; European cars answer 6 (EOBD).
			Mode = 0x01,
			Pid = 0x1C,
			Name = "Стандарт OBD, якому відповідає авто",
			ShortName = "Стандарт OBD",
			Unit = "код",
			ByteCount = 1,
			Decode = PidDecoders.ObdStandard,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.Other,
		},
		new()
		{
			// The four-bank variant of PID 13. A car reports one or the other, never both.
			Mode = 0x01,
			Pid = 0x1D,
			Name = "Наявні кисневі давачі (4 банки)",
			ShortName = "O2 давачі (4б)",
			Unit = "маска",
			ByteCount = 1,
			Decode = PidDecoders.OxygenSensorsPresent,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.AirAndEmissions,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x1F,
			Name = "Час роботи двигуна після запуску",
			ShortName = "Час роботи",
			Unit = "с",
			ByteCount = 2,
			Decode = PidDecoders.Word,
			Min = 0d,
			Max = 65535d,
			Category = PidCategory.Engine,
		},
		new()
		{
			// Any distance at all here means the lamp is on right now, hence the threshold of 1 km.
			Mode = 0x01,
			Pid = 0x21,
			Name = "Пробіг з увімкненою лампою Check Engine",
			ShortName = "Пробіг з MIL",
			Unit = "км",
			ByteCount = 2,
			Decode = PidDecoders.Word,
			Min = 0d,
			Max = 65535d,
			WarningHigh = 1d,
			CriticalHigh = 1000d,
			Category = PidCategory.Other,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x22,
			Name = "Тиск у паливній рампі (відносно вакууму колектора)",
			ShortName = "Тиск рампи",
			Unit = "кПа",
			ByteCount = 2,
			Decode = PidDecoders.FuelRailPressureKpa,
			Min = 0d,
			Max = 5177.265d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			// The interesting one on a common rail diesel such as the bench 2.0 dCi.
			Mode = 0x01,
			Pid = 0x23,
			Name = "Тиск у паливній рампі (дизель / безпосередній впорск)",
			ShortName = "Тиск рампи (дизель)",
			Unit = "кПа",
			ByteCount = 2,
			Decode = PidDecoders.FuelRailGaugePressureKpa,
			Min = 0d,
			Max = 655350d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			// In the catalog even though the bench Espace does not support it - the catalog is
			// capability, the 0120 bitmap is support.
			Mode = 0x01,
			Pid = 0x2F,
			Name = "Рівень палива в баку",
			ShortName = "Рівень палива",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			WarningLow = 15d,
			CriticalLow = 5d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x31,
			Name = "Пробіг з моменту скидання помилок",
			ShortName = "Пробіг після скидання",
			Unit = "км",
			ByteCount = 2,
			Decode = PidDecoders.Word,
			Min = 0d,
			Max = 65535d,
			Category = PidCategory.Other,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x33,
			Name = "Абсолютний барометричний тиск",
			ShortName = "Барометр",
			Unit = "кПа",
			ByteCount = 1,
			Decode = PidDecoders.PressureKpa,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.AirAndEmissions,
		},
		new()
		{
			// Measured by the ECU, unlike ATRV which the adapter measures on its own supply pin.
			// Below 11.8 V the battery is flat or the alternator is not charging; above 15.0 V the
			// regulator is cooking the battery.
			Mode = 0x01,
			Pid = 0x42,
			Name = "Напруга блока керування",
			ShortName = "Напруга ЕБК",
			Unit = "В",
			ByteCount = 2,
			Decode = PidDecoders.ControlModuleVoltage,
			Min = 0d,
			Max = 65.535d,
			WarningLow = 11.8d,
			WarningHigh = 15d,
			CriticalLow = 11d,
			CriticalHigh = 15.5d,
			Category = PidCategory.Other,
		},
		new()
		{
			// Max is 25700 %, not 100 %: absolute load is normalised against naturally aspirated air
			// mass and a turbocharged engine exceeds that reference by design.
			Mode = 0x01,
			Pid = 0x43,
			Name = "Абсолютне значення навантаження",
			ShortName = "Абс. навантаження",
			Unit = "%",
			ByteCount = 2,
			Decode = PidDecoders.WordPercent,
			Min = 0d,
			Max = 25700d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x44,
			Name = "Задане співвідношення повітря/паливо (лямбда)",
			ShortName = "Лямбда",
			Unit = "λ",
			ByteCount = 2,
			Decode = PidDecoders.EquivalenceRatio,
			Min = 0d,
			// (256A+B)/32768 tops out at 65535/32768 = 1.999969482421875 with A = B = 0xFF. It can
			// never reach a round 2.0, so the gauge must not claim it can.
			Max = 1.999969482421875d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x45,
			Name = "Відносне положення дросельної заслінки",
			ShortName = "Дросель відн.",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x46,
			Name = "Температура навколишнього повітря",
			ShortName = "Зовнішнє повітря",
			Unit = "°C",
			ByteCount = 1,
			Decode = PidDecoders.TemperatureC,
			Min = -40d,
			Max = 215d,
			Category = PidCategory.Temperatures,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x47,
			Name = "Абсолютне положення дросельної заслінки B",
			ShortName = "Дросель B",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x48,
			Name = "Абсолютне положення дросельної заслінки C",
			ShortName = "Дросель C",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x49,
			Name = "Положення педалі акселератора D",
			ShortName = "Педаль D",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x4A,
			Name = "Положення педалі акселератора E",
			ShortName = "Педаль E",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x4B,
			Name = "Положення педалі акселератора F",
			ShortName = "Педаль F",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x4C,
			Name = "Задане положення приводу дросельної заслінки",
			ShortName = "Привід дроселя",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			// Minutes, not seconds. Any non-zero value means the lamp is on right now.
			Mode = 0x01,
			Pid = 0x4D,
			Name = "Час роботи з увімкненою лампою Check Engine",
			ShortName = "Час з MIL",
			Unit = "хв",
			ByteCount = 2,
			Decode = PidDecoders.Word,
			Min = 0d,
			Max = 65535d,
			WarningHigh = 1d,
			Category = PidCategory.Other,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x4E,
			Name = "Час з моменту скидання помилок",
			ShortName = "Час після скидання",
			Unit = "хв",
			ByteCount = 2,
			Decode = PidDecoders.Word,
			Min = 0d,
			Max = 65535d,
			Category = PidCategory.Other,
		},
		new()
		{
			// Raw standard code: 1 = petrol, 4 = diesel, and so on.
			Mode = 0x01,
			Pid = 0x51,
			Name = "Тип палива",
			ShortName = "Тип палива",
			Unit = "код",
			ByteCount = 1,
			Decode = PidDecoders.FuelType,
			Min = 0d,
			Max = 255d,
			Category = PidCategory.FuelSystem,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x5A,
			Name = "Відносне положення педалі акселератора",
			ShortName = "Педаль відн.",
			Unit = "%",
			ByteCount = 1,
			Decode = PidDecoders.Percent,
			Min = 0d,
			Max = 100d,
			Category = PidCategory.Engine,
		},
		new()
		{
			// Oil runs hotter than coolant, so its thresholds sit higher than PID 05's.
			Mode = 0x01,
			Pid = 0x5C,
			Name = "Температура моторної оливи",
			ShortName = "Олива",
			Unit = "°C",
			ByteCount = 1,
			Decode = PidDecoders.TemperatureC,
			Min = -40d,
			Max = 215d,
			WarningHigh = 125d,
			CriticalHigh = 140d,
			Category = PidCategory.Temperatures,
		},
		new()
		{
			Mode = 0x01,
			Pid = 0x5E,
			Name = "Витрата палива двигуном",
			ShortName = "Витрата палива",
			Unit = "л/год",
			ByteCount = 2,
			Decode = PidDecoders.FuelRateLitersPerHour,
			Min = 0d,
			Max = 3276.75d,
			Category = PidCategory.FuelSystem,
		},
	];
}
