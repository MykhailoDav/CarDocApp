using System.Collections.ObjectModel;
using System.Globalization;
using CarDoc.Core.Models;
using CarDoc.Core.Obd;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;
using CarDoc.Core.Vin;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// One line of the identity screen: what it is, what it says, and WHERE IT CAME FROM.
/// </summary>
/// <remarks>
/// The source is not decoration. "2.0 l" worked out from the VIN on the phone and "2.0 l" answered
/// by the NHTSA database deserve different amounts of trust, and a screen that prints them
/// identically quietly invites the user to believe a guess.
/// </remarks>
/// <param name="Label">Ukrainian caption, e.g. "Марка".</param>
/// <param name="Value">Already formatted for display; never null and never empty.</param>
/// <param name="Source">Ukrainian name of where this particular value came from.</param>
/// <param name="IsMono">
/// True for identifiers and numbers, which are drawn with the monospaced face so that digits line
/// up in a column instead of jittering as values change.
/// </param>
public sealed record VehicleFact(string Label, string Value, string Source, bool IsMono)
{
	/// <summary>The inverse of <see cref="IsMono"/>: XAML has no negation without a converter.</summary>
	public bool IsText => !IsMono;
}

/// <summary>One control unit that answered on the bus, e.g. "7E8" - the engine ECU.</summary>
/// <param name="Header">The CAN response header, uppercased.</param>
/// <param name="Description">What that address normally is, in Ukrainian.</param>
public sealed record EcuRow(string Header, string Description);

/// <summary>
/// The vehicle identity screen: VIN, what the VIN decodes to, what a lookup added on top, and the
/// plumbing (protocol, adapter, calibration id, responding ECUs).
/// </summary>
/// <remarks>
/// Two rules shape everything here.
/// First, a car that will not report a VIN is a perfectly diagnosable car: the screen says so in
/// one sentence and still shows the protocol, the adapter and whatever else is known, because a
/// blank screen reads as a broken app.
/// Second, there is no network error state. The composite info provider falls back to the offline
/// decode on its own, so "no internet" simply shows up as a different SOURCE next to each value.
/// </remarks>
public partial class VehicleViewModel : ObservableObject
{
	/// <summary>Read over the bus, in this very session.</summary>
	const string sourceCar = "з автомобіля";

	/// <summary>Worked out on the phone from the VIN alone. Needs no network whatsoever.</summary>
	const string sourceOffline = "офлайн-розбір VIN";

	/// <summary>A fresh answer from the NHTSA vPIC service.</summary>
	const string sourceOnline = "NHTSA, онлайн";

	/// <summary>An earlier online answer replayed from local storage.</summary>
	const string sourceCache = "кеш пристрою";

	/// <summary>What we remembered about this car from previous sessions.</summary>
	const string sourceProfile = "збережений профіль";

	/// <summary>
	/// NHTSA answers in English. Matched by substring and first match wins, so the order matters:
	/// the longer, more specific needle has to come before the one it contains.
	/// </summary>
	static readonly (string Needle, string Text)[] fuelTypeNames =
	[
		("diesel", "дизель"),
		("gasoline", "бензин"),
		("petrol", "бензин"),
		("electric", "електричний"),
		("hybrid", "гібрид"),
		("lpg", "газ (LPG)"),
		("cng", "газ (CNG)"),
		("ethanol", "етанол"),
	];

	static readonly (string Needle, string Text)[] bodyClassNames =
	[
		("minivan", "мінівен"),
		("mpv", "мінівен"),
		("wagon", "універсал"),
		("hatchback", "хетчбек"),
		("liftback", "ліфтбек"),
		("sedan", "седан"),
		("saloon", "седан"),
		("sport utility", "позашляховик"),
		("suv", "позашляховик"),
		("pickup", "пікап"),
		("coupe", "купе"),
		("convertible", "кабріолет"),
		("van", "фургон"),
	];

	static readonly (string Needle, string Text)[] transmissionNames =
	[
		("automated manual", "роботизована"),
		("dual-clutch", "роботизована (DCT)"),
		("dct", "роботизована (DCT)"),
		("cvt", "варіатор"),
		("continuously variable", "варіатор"),
		("automatic", "автоматична"),
		("manual", "механічна"),
	];

	static readonly (string Needle, string Text)[] driveTypeNames =
	[
		("all-wheel", "повний"),
		("awd", "повний"),
		("4wd", "повний (4WD)"),
		("4x4", "повний (4x4)"),
		("front-wheel", "передній"),
		("fwd", "передній"),
		("rear-wheel", "задній"),
		("rwd", "задній"),
		("4x2", "на одну вісь"),
	];

	readonly IObdSession session;
	readonly IVehicleIdentityService identityService;
	readonly IObdConnection connection;

	/// <param name="session">The one live session; read only - this view model never opens a link.</param>
	/// <param name="identityService">Reads the VIN, decodes it and looks the details up. It owns the HTTP call, not us.</param>
	/// <param name="connection">The session's current connection, for mode 09 PID 04 (calibration id).</param>
	public VehicleViewModel(
		IObdSession session,
		IVehicleIdentityService identityService,
		IObdConnection connection)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(identityService);
		ArgumentNullException.ThrowIfNull(connection);

		this.session = session;
		this.identityService = identityService;
		this.connection = connection;

		// Partial properties cannot carry initialisers, so the defaults live here.
		DisplayName = "Автомобіль не визначено";
		LinkMessage = DescribeState(session.State);
		StatusMessage = string.Empty;
		VinSource = sourceCar;
		VinMessage = "VIN ще не зчитано.";
		VinNote = string.Empty;
		ProtocolName = DescribeProtocol(session.Protocol);
		AdapterName = session.AdapterIdentifier ?? "невідомий";
		ProfileNote = string.Empty;
		HasVinMessage = true;
		HasNoFacts = true;
		HasNoEcus = true;
		HasNoCalibrationId = true;
	}

	/// <summary>Rows of the "паспортні дані" card, each carrying its own source.</summary>
	public ObservableCollection<VehicleFact> Facts { get; } = [];

	/// <summary>The control units this car is known to answer from.</summary>
	public ObservableCollection<EcuRow> Ecus { get; } = [];

	[ObservableProperty]
	public partial bool IsRefreshing { get; set; }

	[ObservableProperty]
	public partial bool IsConnected { get; set; }

	/// <summary>State of the link, in one sentence, for the header card.</summary>
	[ObservableProperty]
	public partial string LinkMessage { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasStatus))]
	public partial string StatusMessage { get; set; }

	public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);

	[ObservableProperty]
	public partial string DisplayName { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(CopyVinCommand))]
	public partial string? Vin { get; set; }

	[ObservableProperty]
	public partial bool HasVin { get; set; }

	[ObservableProperty]
	public partial string VinSource { get; set; }

	/// <summary>Why there is no VIN on screen. Shown instead of the VIN, never next to it.</summary>
	[ObservableProperty]
	public partial string VinMessage { get; set; }

	[ObservableProperty]
	public partial bool HasVinMessage { get; set; }

	/// <summary>A caveat about the VIN itself, e.g. the European check digit.</summary>
	[ObservableProperty]
	public partial string VinNote { get; set; }

	[ObservableProperty]
	public partial bool HasVinNote { get; set; }

	[ObservableProperty]
	public partial string ProtocolName { get; set; }

	[ObservableProperty]
	public partial string AdapterName { get; set; }

	[ObservableProperty]
	public partial string? CalibrationId { get; set; }

	[ObservableProperty]
	public partial bool HasCalibrationId { get; set; }

	[ObservableProperty]
	public partial bool HasNoCalibrationId { get; set; }

	[ObservableProperty]
	public partial bool HasFacts { get; set; }

	[ObservableProperty]
	public partial bool HasNoFacts { get; set; }

	[ObservableProperty]
	public partial bool HasEcus { get; set; }

	[ObservableProperty]
	public partial bool HasNoEcus { get; set; }

	/// <summary>Set when the screen is showing the stored profile rather than a live read.</summary>
	[ObservableProperty]
	public partial string ProfileNote { get; set; }

	[ObservableProperty]
	public partial bool HasProfileNote { get; set; }

	/// <summary>
	/// Subscribes to the session and kicks off a read. Called from the page's OnAppearing.
	/// </summary>
	/// <remarks>
	/// The session is a SINGLETON, so a handler left behind here would keep this view model - and
	/// with it the page - alive for the rest of the process. <see cref="OnDisappearing"/> is the
	/// other half of that contract and is not optional.
	/// </remarks>
	public void OnAppearing()
	{
		session.StateChanged -= OnSessionStateChanged;
		session.StateChanged += OnSessionStateChanged;

		// Discarded on purpose: the command reports its own failures into StatusMessage and the
		// page must not block while the adapter is being read.
		_ = RefreshCommand.ExecuteAsync(null);
	}

	/// <summary>Unsubscribes and cancels a read in flight. Called from the page's OnDisappearing.</summary>
	public void OnDisappearing()
	{
		session.StateChanged -= OnSessionStateChanged;
		RefreshCommand.Cancel();
	}

	/// <summary>
	/// Re-reads the identity of the car: VIN, decode, lookup, calibration id.
	/// </summary>
	/// <remarks>
	/// A missing network is NOT handled here, on purpose: the composite info provider behind
	/// <see cref="IVehicleIdentityService"/> falls back to the offline decode by itself, so the
	/// only visible difference is the source badge next to each value.
	/// </remarks>
	[RelayCommand]
	async Task RefreshAsync(CancellationToken cancellationToken)
	{
		IsRefreshing = true;
		try
		{
			ApplyLinkState(session.State);

			if (session.State != ObdSessionState.Connected || !connection.IsConnected)
			{
				// Not an error: the stored profile is still worth showing, and a screen that goes
				// blank the moment the adapter is unplugged looks exactly like a crash.
				await MainThread.InvokeOnMainThreadAsync(ApplyStoredProfile);
				return;
			}

			StatusMessage = "Зчитування ідентифікації автомобіля...";
			var vehicle = await identityService.IdentifyAsync(cancellationToken);
			var calibrationId = await TryReadCalibrationIdAsync(cancellationToken);

			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				ApplyVehicle(vehicle, calibrationId, live: true);
				StatusMessage = string.Empty;
			});
		}
		catch (OperationCanceledException)
		{
			// The page was left, or a newer refresh took this one's place. Nothing to report.
		}
		catch (Exception ex)
		{
			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				StatusMessage = $"Не вдалося зчитати дані автомобіля: {ex.Message}";
			});
		}
		finally
		{
			MainThread.BeginInvokeOnMainThread(() => IsRefreshing = false);
		}
	}

	/// <summary>Puts the VIN on the clipboard - it is 17 characters nobody should retype by hand.</summary>
	[RelayCommand(CanExecute = nameof(CanCopyVin))]
	async Task CopyVinAsync()
	{
		var vin = Vin;
		if (string.IsNullOrWhiteSpace(vin))
		{
			return;
		}

		try
		{
			await Clipboard.Default.SetTextAsync(vin);
			StatusMessage = "VIN скопійовано в буфер обміну.";
		}
		catch (Exception ex)
		{
			StatusMessage = $"Не вдалося скопіювати VIN: {ex.Message}";
		}
	}

	bool CanCopyVin() => !string.IsNullOrWhiteSpace(Vin);

	/// <summary>
	/// Session events arrive on whatever thread caused the transition - the polling loop, a socket
	/// callback, the reconnect timer - so nothing below may touch a bound property directly.
	/// </summary>
	void OnSessionStateChanged(object? sender, ObdSessionState state) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			ApplyLinkState(state);
			if (state == ObdSessionState.Connected)
			{
				// Discarded on purpose: a state change is not a user action and must not block.
				_ = RefreshCommand.ExecuteAsync(null);
			}
		});

	void ApplyLinkState(ObdSessionState state)
	{
		IsConnected = state == ObdSessionState.Connected;
		LinkMessage = DescribeState(state);
		ProtocolName = DescribeProtocol(session.Protocol);
		AdapterName = session.AdapterIdentifier ?? "невідомий";
	}

	/// <summary>
	/// What we can show with no car on the other end: the profile of the last car we saw.
	/// </summary>
	void ApplyStoredProfile()
	{
		var profile = session.Profile;
		var vehicle = profile is null
			? null
			: new Vehicle { Vin = profile.Vin, Profile = profile };

		ApplyVehicle(vehicle, calibrationId: null, live: false);
	}

	/// <param name="vehicle">What was identified, or null when there is nothing at all.</param>
	/// <param name="calibrationId">Mode 09 PID 04, or null when the car does not report one.</param>
	/// <param name="live">
	/// True when this came off the bus just now, false when it is the remembered profile. It decides
	/// the source badge on the VIN, and a wrong badge here is exactly the lie this screen exists to
	/// avoid.
	/// </param>
	void ApplyVehicle(Vehicle? vehicle, string? calibrationId, bool live)
	{
		// Deliberately NOT falling back to session.Profile in the live path: a car that refuses to
		// report a VIN would otherwise be labelled with the PREVIOUS car's make and model.
		var profile = vehicle?.Profile;

		DisplayName = ResolveDisplayName(vehicle);

		Vin = vehicle?.Vin;
		HasVin = !string.IsNullOrWhiteSpace(Vin);
		VinSource = live ? sourceCar : sourceProfile;
		HasVinMessage = !HasVin;
		VinMessage = live
			? "Автомобіль не повідомляє VIN (режим 09, PID 02). Для частини авто це нормально — решта діагностики працює як завжди."
			: "VIN ще не зчитано. Підключіться до автомобіля, щоб зчитати його.";

		VinNote = DescribeVinNote(vehicle?.VinInfo);
		HasVinNote = VinNote.Length > 0;

		CalibrationId = string.IsNullOrWhiteSpace(calibrationId) ? null : calibrationId.Trim();
		HasCalibrationId = CalibrationId is not null;
		HasNoCalibrationId = !HasCalibrationId;

		ProfileNote = live ? string.Empty : DescribeProfileNote(profile);
		HasProfileNote = ProfileNote.Length > 0;

		BuildFacts(vehicle);
		BuildEcus(profile);
	}

	void BuildFacts(Vehicle? vehicle)
	{
		Facts.Clear();

		var details = vehicle?.Details;
		var vinInfo = vehicle?.VinInfo;
		var profile = vehicle?.Profile;
		var detailsSource = DescribeDetailsSource(details?.Source);

		// The fallback ORDER is the one CarDoc.Core.Models.Vehicle itself resolves these in, so the
		// badge can never end up describing a different value than the one printed next to it.
		AddFirstFact(
			"Марка",
			isMono: false,
			(details?.Make, detailsSource),
			(profile?.Make, sourceProfile),
			(vinInfo?.Manufacturer, sourceOffline));

		AddFirstFact(
			"Модель",
			isMono: false,
			(details?.Model, detailsSource),
			(profile?.Model, sourceProfile));

		// The model year is the one fact on this screen that is routinely an INFERENCE rather than
		// something the car said. The rule that position 10 of a VIN carries the model year comes
		// from the US regulation 49 CFR 565; ISO 3779, which applies everywhere else, leaves
		// positions 10-17 to the manufacturer. A European VIN may follow the convention or may use
		// that character as an internal series code, and nothing in the VIN distinguishes the two.
		// On top of that the code repeats every 30 years. Presenting the result as a plain fact is
		// how the bench Renault ended up labelled with a year its owner disagreed with, so the
		// label carries the caveat and the raw character the reading came from.
		AddFirstFact(
			vinInfo?.ModelYearIsInferred == true ? "Рік випуску (ймовірно)" : "Рік випуску",
			isMono: true,
			(FormatNumber(details?.ModelYear), detailsSource),
			(FormatNumber(profile?.ModelYear), sourceProfile),
			(FormatNumber(vinInfo?.ModelYear), sourceOffline));

		if (vinInfo is { ModelYearIsInferred: true, Vin.Length: 17 })
		{
			AddFirstFact(
				"Звідки рік",
				isMono: false,
				($"позиція 10 = «{vinInfo.Vin[9]}». Поза Північною Америкою виробник не зобовʼязаний "
					+ "кодувати тут рік, і код повторюється кожні 30 років — звіряйте з техпаспортом",
					sourceOffline));
		}

		AddFirstFact("Об'єм двигуна", isMono: true, (FormatDisplacement(details?.DisplacementL), detailsSource));
		AddFirstFact("Циліндри", isMono: true, (details?.EngineCylinders, detailsSource));
		AddFirstFact("Пальне", isMono: false, (Localize(details?.FuelTypePrimary, fuelTypeNames), detailsSource));
		AddFirstFact("Тип кузова", isMono: false, (Localize(details?.BodyClass, bodyClassNames), detailsSource));
		AddFirstFact("Трансмісія", isMono: false, (Localize(details?.TransmissionStyle, transmissionNames), detailsSource));
		AddFirstFact("Привід", isMono: false, (Localize(details?.DriveType, driveTypeNames), detailsSource));
		AddFirstFact("Країна збирання", isMono: false, (vinInfo?.Country, sourceOffline));
		AddFirstFact("Код WMI", isMono: true, (vinInfo?.Wmi, sourceOffline));
		AddFirstFact("Завод", isMono: true, (FormatPlant(vinInfo?.PlantCode), sourceOffline));
		AddFirstFact("Серійний номер", isMono: true, (vinInfo?.SerialNumber, sourceOffline));

		// An empty list is not an error either: the protocol, the adapter and the fault codes all
		// work without a single one of these fields.
		HasFacts = Facts.Count > 0;
		HasNoFacts = !HasFacts;
	}

	void BuildEcus(VehicleProfile? profile)
	{
		Ecus.Clear();

		if (profile is not null)
		{
			foreach (var header in profile.RespondingEcus)
			{
				if (string.IsNullOrWhiteSpace(header))
				{
					continue;
				}

				var normalized = header.Trim().ToUpperInvariant();
				Ecus.Add(new EcuRow(normalized, DescribeEcu(normalized)));
			}
		}

		HasEcus = Ecus.Count > 0;
		HasNoEcus = !HasEcus;
	}

	/// <summary>Adds the first candidate that has a value, together with ITS source.</summary>
	void AddFirstFact(string label, bool isMono, params (string? Value, string Source)[] candidates)
	{
		foreach (var (value, source) in candidates)
		{
			if (!string.IsNullOrWhiteSpace(value))
			{
				Facts.Add(new VehicleFact(label, value.Trim(), source, isMono));
				return;
			}
		}
	}

	async Task<string?> TryReadCalibrationIdAsync(CancellationToken cancellationToken)
	{
		try
		{
			return await connection.ReadCalibrationIdAsync(cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception)
		{
			// Mode 09 PID 04 is optional and plenty of ECUs simply ignore it. That is a missing
			// line on the screen, never a failed identification.
			return null;
		}
	}

	static string ResolveDisplayName(Vehicle? vehicle)
	{
		var name = vehicle?.DisplayName;

		// Vehicle.DisplayName falls back to an em dash when it knows neither a name nor a VIN.
		return string.IsNullOrWhiteSpace(name) || name == "—" ? "Автомобіль не визначено" : name;
	}

	static string DescribeState(ObdSessionState state) => state switch
	{
		ObdSessionState.Connecting => "Триває підключення до адаптера...",
		ObdSessionState.Initialising => "Триває ініціалізація ELM327...",
		ObdSessionState.Connected => "З'єднано з автомобілем.",
		ObdSessionState.Reconnecting => "Зв'язок перервався, триває повторне підключення...",
		ObdSessionState.Failed => "Немає зв'язку з автомобілем.",
		ObdSessionState.PermissionDenied => "Немає дозволу на Bluetooth — надайте його на екрані підключення.",
		_ => "Адаптер не підключено.",
	};

	/// <summary>The protocol in human form; "Auto" means the handshake has not settled yet.</summary>
	static string DescribeProtocol(ObdProtocol protocol) =>
		protocol == ObdProtocol.Auto ? "не визначено" : protocol.ToHumanName();

	static string DescribeDetailsSource(string? source) => source switch
	{
		VehicleDetailsSources.Nhtsa => sourceOnline,
		VehicleDetailsSources.Cache => sourceCache,
		VehicleDetailsSources.Offline => sourceOffline,
		_ => "довідник",
	};

	/// <summary>
	/// The honest caveats about the VIN itself.
	/// </summary>
	/// <remarks>
	/// The check digit one matters on this very car: European manufacturers, Renault included, do
	/// not use position 9, so a genuine VF1 VIN fails the ISO 3779 test every single time. Printing
	/// "invalid VIN" for it would be a lie the user cannot check.
	/// </remarks>
	static string DescribeVinNote(VinInfo? vinInfo)
	{
		if (vinInfo is null)
		{
			return string.Empty;
		}

		if (!vinInfo.IsValid)
		{
			return $"VIN не проходить перевірку структури: {vinInfo.ValidationError}";
		}

		return vinInfo.CheckDigitValid
			? string.Empty
			: "Контрольний розряд (позиція 9) не збігається. Для європейських авто, зокрема Renault, це нормально — вони його не використовують.";
	}

	static string DescribeProfileNote(VehicleProfile? profile)
	{
		if (profile is null)
		{
			return string.Empty;
		}

		if (profile.LastSeen == default)
		{
			return "Показано збережений профіль автомобіля.";
		}

		var seen = profile.LastSeen.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
		return $"Показано збережений профіль. Востаннє на зв'язку: {seen}.";
	}

	/// <summary>7E8 is the engine ECU and 7E9 the gearbox; the rest are numbered, not named.</summary>
	static string DescribeEcu(string header) => header switch
	{
		"7E8" => "двигун (ЕБК)",
		"7E9" => "трансмісія",
		"7EA" or "7EB" or "7EC" or "7ED" or "7EE" or "7EF" => "додатковий модуль",
		_ => "модуль на шині",
	};

	static string? FormatNumber(int? value) =>
		value?.ToString(CultureInfo.InvariantCulture);

	static string? FormatPlant(char? value) =>
		value?.ToString(CultureInfo.InvariantCulture);

	/// <summary>vPIC reports litres as text ("2", "1.9"), so it is normalised to one decimal.</summary>
	static string? FormatDisplacement(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}

		var text = value.Trim();
		return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var litres)
			? litres.ToString("0.0", CultureInfo.InvariantCulture) + " л"
			: text + " л";
	}

	/// <summary>
	/// Turns an English vPIC value into Ukrainian, and leaves anything unrecognised exactly as the
	/// service said it - a wrong translation would be worse than an English word.
	/// </summary>
	static string? Localize(string? value, (string Needle, string Text)[] table)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return null;
		}

		foreach (var (needle, text) in table)
		{
			if (value.Contains(needle, StringComparison.OrdinalIgnoreCase))
			{
				return text;
			}
		}

		return value.Trim();
	}
}
