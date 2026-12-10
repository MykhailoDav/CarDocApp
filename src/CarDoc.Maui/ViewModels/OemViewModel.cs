using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Input;
using CarDoc.Core.Obd;
using CarDoc.Core.Oem;
using CarDoc.Core.Vehicles;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// How one address answered the ECU probe. FOUR outcomes, never collapsed into "error".
/// </summary>
/// <remarks>
/// <see cref="Refused"/> is a SUCCESSFUL probe: a module that answers "7F 22 31" exists, it simply
/// does not know that identifier. Reporting it as silence would hide a whole control unit from the
/// user, which is the opposite of what a scan is for. <see cref="LinkError"/> is kept apart from
/// <see cref="Silent"/> for the same reason in the other direction - if the adapter dropped the
/// link half way through, "nothing at 7E5" is a claim we have no evidence for.
/// </remarks>
public enum EcuScanOutcome
{
	/// <summary>A positive answer with a payload: the module is there and it talks.</summary>
	Answered,

	/// <summary>A 7F refusal: the module EXISTS, the service or the identifier is wrong.</summary>
	Refused,

	/// <summary>NO DATA: the bus is alive and nothing lives at this address.</summary>
	Silent,

	/// <summary>The request never reached the bus. This says nothing about the address.</summary>
	LinkError,
}

/// <summary>One line of the ECU scan report. Immutable: rows are replaced, never edited.</summary>
/// <param name="Module">What the module is, e.g. "Подушки (SRS)", or "Блок 7A3" when nobody knows.</param>
/// <param name="Outcome">See <see cref="EcuScanOutcome"/>.</param>
/// <param name="OutcomeText">The Ukrainian label for <paramref name="Outcome"/>.</param>
/// <param name="Detail">Who was asked, who answered and with what - the evidence behind the row.</param>
public sealed record EcuScanRow(string Module, EcuScanOutcome Outcome, string OutcomeText, string Detail)
{
	public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>One manufacturer-specific parameter as the OEM screen shows it.</summary>
/// <remarks>
/// A row is mutable where a value is and nowhere else: the address, the request and the name come
/// from the catalog and never change, while the reading is replaced on every refresh.
/// </remarks>
public sealed partial class OemParameterRow : ObservableObject
{
	public OemParameterRow(OemPidDefinition definition)
	{
		ArgumentNullException.ThrowIfNull(definition);

		Definition = definition;
		Address = $"{definition.EcuHeader.ToUpperInvariant()} · {OemViewModel.FormatRequest(definition.Service, definition.PidHex)}";
		Value = OemViewModel.NoValue;
	}

	/// <summary>The catalog entry this row renders. Kept so a refresh needs no lookup.</summary>
	public OemPidDefinition Definition { get; }

	/// <summary>"7E1 · 22 F1 90" - who was asked, and what for.</summary>
	public string Address { get; }

	public string Name => Definition.Name;

	public string Unit => Definition.Unit;

	/// <summary>The decoded reading, or an em dash while nothing has been read.</summary>
	[ObservableProperty]
	public partial string Value { get; set; }

	/// <summary>Why there is no reading, in Ukrainian. Null when the last read succeeded.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasError))]
	public partial string? Error { get; set; }

	public bool HasError => !string.IsNullOrEmpty(Error);
}

/// <summary>
/// The OEM screen: manufacturer-specific parameters, and the ECU probe that finds the modules they
/// could live in.
/// </summary>
/// <remarks>
/// The catalog is empty today, so this screen is mostly an empty state - which is the honest thing
/// for it to be. Not one OEM PID is hardcoded in C#: they are discovered on a live car with
/// CarDoc.PidScanner and written into oem-parameters.json, and the screen says exactly that rather
/// than pretending there is data to fetch.
/// <para>
/// Nothing here touches a transport. Every exchange goes through <see cref="IUdsClient"/>, which
/// owns the ATSH / flow control / bare ATCRA framing and runs the whole addressed sequence inside
/// one exclusive region, so a concurrent dashboard poll cannot be answered by the wrong module and
/// no stale receive filter is left behind to make the engine ECU look dead.
/// </para>
/// <para>
/// Deliberately no ConfigureAwait(false) in this class. Commands are invoked from the UI thread, so
/// every continuation resumes there and the collections below are only ever touched on it. The one
/// place where that is not true is the session's StateChanged event, which arrives on a worker
/// thread - and that one is marshalled explicitly.
/// </para>
/// </remarks>
public sealed partial class OemViewModel : ObservableObject
{
	/// <summary>What a reading shows before anything has been read. An em dash, never "0".</summary>
	internal const string NoValue = "—";

	/// <summary>startDiagnosticSession; the only service the probe uses.</summary>
	/// <remarks>
	/// 10 92 is the Mitsubishi extended session, which every module of theirs opens before it is
	/// read (github.com/edgarsenrarocha/MPS-Android). Not 22 F1 90 or 21 01: on the Lancer X a
	/// module stays SILENT on an identifier it does not have - the CVT answers 21 03 but not 21 01.
	/// A UDS module refuses 10 92 with 7F 10 12, and a refusal counts as "somebody is home" too.
	/// </remarks>
	const byte probeService = 0x10;

	static readonly byte[] probeIdentifier = [0x92];

	/// <summary>Hands a module back to its default session after the probe.</summary>
	static readonly byte[] defaultSession = [0x81];

	/// <summary>
	/// 700..7F7 without 7E8..7EF: makers put body modules (Mitsubishi SRS, ABS) outside the OBD
	/// range, and the engine's own answer address is never used as a request. Nor is 7DF: that is
	/// the broadcast address, and 10 92 sent there would switch every module's session at once.
	/// Nor is 784 (Mitsubishi ABS/ASC): on the Lancer X a single frame there, whatever it carries,
	/// leaves the whole car deaf to diagnostics until the ignition is cycled.
	/// The modules with a known answer address (Mitsubishi 6E0 SRS and friends) go first.
	/// </summary>
	static readonly IReadOnlyList<string> wideScanHeaders =
		[.. UdsClient.KnownResponseHeaders.Keys.Order(StringComparer.Ordinal)
			.Concat(Enumerable.Range(0x700, 0xF8)
				.Where(static address => address is not (0x7DF or 0x784) and (< 0x7E8 or > 0x7EF))
				.Select(static address => address.ToString("X3", CultureInfo.InvariantCulture)))
			.Distinct(StringComparer.OrdinalIgnoreCase)];

	readonly IObdSession session;
	readonly IOemParameterProvider oemParameters;
	readonly IUdsClient uds;
	readonly IVehicleProfileStore profileStore;

	bool subscribed;

	public OemViewModel(
		IObdSession session,
		IOemParameterProvider oemParameters,
		IUdsClient uds,
		IVehicleProfileStore profileStore)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(oemParameters);
		ArgumentNullException.ThrowIfNull(uds);
		ArgumentNullException.ThrowIfNull(profileStore);

		this.session = session;
		this.oemParameters = oemParameters;
		this.uds = uds;
		this.profileStore = profileStore;

		Status = DescribeReadiness(session.State);
		ScanProgress = string.Empty;
	}

	/// <summary>The catalog entries that apply to the car we are connected to.</summary>
	public ObservableCollection<OemParameterRow> Parameters { get; } = [];

	/// <summary>One row per probed address, appended live so a long scan is visibly alive.</summary>
	public ObservableCollection<EcuScanRow> ScanResults { get; } = [];

	/// <summary>Subtitle under the header: readiness, the scan's verdict, or why nothing happened.</summary>
	[ObservableProperty]
	public partial string Status { get; set; }

	[ObservableProperty]
	public partial bool HasParameters { get; set; }

	[ObservableProperty]
	public partial bool HasScanResults { get; set; }

	[ObservableProperty]
	public partial bool IsScanning { get; set; }

	/// <summary>"7E3 · 4 / 8" while a scan runs; empty otherwise.</summary>
	[ObservableProperty]
	public partial string ScanProgress { get; set; }

	/// <summary>"22 F1 90" - the service byte followed by the identifier bytes, spaced.</summary>
	/// <remarks>
	/// <see cref="ObdResponseParser.ParseHexBytes"/> does the scraping, so a catalog entry may write
	/// its identifier as "F190" or as "F1 90" and both come out looking the same on screen.
	/// </remarks>
	internal static string FormatRequest(byte service, string? pidHex)
	{
		var identifier = ObdResponseParser.ParseHexBytes(pidHex ?? string.Empty);
		var text = string.Join(' ', identifier.Select(static value => value.ToString("X2", CultureInfo.InvariantCulture)));
		return string.IsNullOrEmpty(text)
			? service.ToString("X2", CultureInfo.InvariantCulture)
			: $"{service:X2} {text}";
	}

	/// <summary>
	/// Subscribes to the session and kicks the first load. Driven by the page's Appearing.
	/// </summary>
	/// <remarks>
	/// The session is a process-wide singleton and this view model is transient, so a handler left
	/// behind here would pin every OEM page ever visited for the life of the app. That is what
	/// <see cref="Disappearing"/> is for, and why the subscription is not made in the constructor.
	/// </remarks>
	[RelayCommand]
	void Appearing()
	{
		if (!subscribed)
		{
			session.StateChanged += OnSessionStateChanged;
			subscribed = true;
		}

		Status = DescribeReadiness(session.State);
		ScanEcusCommand.NotifyCanExecuteChanged();

		// Fire and forget on purpose: appearing must not wait on a catalog lookup or on the car,
		// and RefreshAsync reports everything it does through Status.
		_ = RefreshCommand.ExecuteAsync(null);
	}

	/// <summary>Drops the session subscription. Driven by the page's Disappearing.</summary>
	[RelayCommand]
	void Disappearing()
	{
		if (!subscribed)
		{
			return;
		}

		session.StateChanged -= OnSessionStateChanged;
		subscribed = false;
	}

	/// <summary>Reloads the catalog rows for this car and, when connected, their values.</summary>
	[RelayCommand]
	async Task RefreshAsync(CancellationToken cancellationToken)
	{
		var profile = session.Profile;

		IReadOnlyList<OemPidDefinition> definitions;
		try
		{
			definitions = await oemParameters.GetForVehicleAsync(profile?.Vin, profile?.Make, cancellationToken);
		}
		catch (OperationCanceledException)
		{
			return;
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"OemViewModel: reading the OEM catalog failed: {exception.Message}");
			Status = "Каталог параметрів виробника не вдалося прочитати.";
			return;
		}

		Parameters.Clear();

		// A parameter with a dial lives on the dashboard, where it is re-read every few seconds.
		foreach (var definition in definitions.Where(static definition => !definition.Dashboard))
		{
			Parameters.Add(new OemParameterRow(definition));
		}

		HasParameters = Parameters.Count > 0;
		Status = DescribeReadiness(session.State);

		if (!HasParameters || session.State != ObdSessionState.Connected)
		{
			return;
		}

		try
		{
			await ReadValuesAsync(cancellationToken);
		}
		catch (OperationCanceledException)
		{
			// Navigating away mid refresh is not a failure and needs no message.
		}
	}

	/// <summary>Stops <see cref="ScanEcusCommand"/>.</summary>
	/// <remarks>
	/// Spelled out instead of IncludeCancelCommand: the XAML source generator cannot see what another
	/// generator emits, and would fall back to a reflection binding (MAUIG2045).
	/// </remarks>
	public ICommand ScanEcusCancelCommand => scanEcusCancelCommand ??= ScanEcusCommand.CreateCancelCommand();

	ICommand? scanEcusCancelCommand;

	/// <summary>
	/// Walks 700..7F7, asks each address for 10 92 and reports the ones that answered.
	/// </summary>
	/// <remarks>
	/// One address at a time, because the adapter is half-duplex. This loop calls
	/// <see cref="IUdsClient.ReadByIdentifierAsync"/> per header rather than
	/// <see cref="IUdsClient.ProbeEcusAsync"/> for two reasons: the probe helper collapses "NO DATA"
	/// and "the link died" into a single <c>Responded == false</c>, and it returns only once all
	/// eight addresses have been tried, which with timeouts is far too long to stare at a screen
	/// that shows nothing. Going header by header keeps the fourth outcome and puts a row on screen
	/// as each one lands.
	/// </remarks>
	[RelayCommand(CanExecute = nameof(CanScanEcus))]
	async Task ScanEcusAsync(CancellationToken cancellationToken)
	{
		IsScanning = true;
		ScanResults.Clear();
		HasScanResults = false;

		var responding = new List<string>();
		var headers = wideScanHeaders;
		var completed = false;

		try
		{
			for (var index = 0; index < headers.Count; index++)
			{
				var header = headers[index];
				ScanProgress = $"{header} · {index + 1} / {headers.Count}";

				// Lancer X: every scan so far left the whole car deaf to diagnostics, engine running,
				// until the ignition was cycled. Asking the engine before each probe stops the scan
				// right after the address that did it, and names it.
				if (!await EngineAnswersAsync(cancellationToken))
				{
					await ReportSilencedAsync(index == 0 ? null : headers[index - 1], cancellationToken);
					return;
				}

				var result = await uds.ReadByIdentifierAsync(header, probeService, probeIdentifier, cancellationToken);

				// A module left in session 92 ignores OBD-II (7E0 would fail the check above).
				if (result.IsSuccess)
				{
					await uds.ReadByIdentifierAsync(header, probeService, defaultSession, cancellationToken);
				}

				// 244 addresses: a row per silent one would bury the few modules that exist.
				if (result.Kind != UdsResultKind.NoData)
				{
					ScanResults.Add(Describe(session.Profile?.Make, header, result));
					HasScanResults = true;
				}

				if (result.EcuResponded)
				{
					responding.Add(header);
				}
			}

			completed = true;
		}
		catch (OperationCanceledException)
		{
			Status = "Сканування зупинено. Знайдене вище лишається на екрані.";
		}
		catch (Exception exception)
		{
			Android.Util.Log.Warn("CarDoc", $"OEM scan failed: {exception}");
			Status = "Сканування перервалося через помилку зв'язку.";
		}
		finally
		{
			IsScanning = false;
			ScanProgress = string.Empty;
		}

		if (!completed)
		{
			return;
		}

		Status = responding.Count == 0
			? "Жодна адреса не відповіла. Перевірте, чи працює двигун."
			: $"Відповіли: {string.Join(", ", responding)}.";

		await PersistRespondingEcusAsync(responding, cancellationToken);
	}

	/// <summary>01 00 straight to 7E0: every CAN engine ECU answers it.</summary>
	async Task<bool> EngineAnswersAsync(CancellationToken cancellationToken) =>
		(await uds.ReadByIdentifierAsync("7E0", 0x01, [0x00], cancellationToken)).IsSuccess;

	/// <summary>Stops the scan once the car has gone silent and says what to do about it.</summary>
	async Task ReportSilencedAsync(string? culprit, CancellationToken cancellationToken)
	{
		if (culprit is null)
		{
			Status = "Двигун не відповідає. Заведіть двигун і спробуйте ще раз.";
			return;
		}

		// If 10 81 brings the car back, the culprit took session 92 on an answer id we cannot hear.
		await uds.ReadByIdentifierAsync(culprit, probeService, defaultSession, cancellationToken);
		var recovered = await EngineAnswersAsync(cancellationToken);

		Android.Util.Log.Warn("CarDoc", $"OEM scan: the car went silent after {culprit}; 10 81 there {(recovered ? "brought it back" : "did not help")}");
		Status = recovered
			? $"Після запиту на {culprit} машина замовкла, але 10 81 її повернуло. Сканування зупинено."
			: $"Після запиту на {culprit} машина перестала відповідати. Сканування зупинено — вимкніть і ввімкніть запалювання.";
	}

	/// <summary>Reads every catalog row's current value, one addressed sequence at a time.</summary>
	async Task ReadValuesAsync(CancellationToken cancellationToken)
	{
		foreach (var row in Parameters)
		{
			cancellationToken.ThrowIfCancellationRequested();

			UdsResult result;
			try
			{
				result = await uds.ReadByIdentifierAsync(
					row.Definition.EcuHeader,
					row.Definition.Service,
					ObdResponseParser.ParseHexBytes(row.Definition.PidHex),
					cancellationToken);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception exception)
			{
				row.Value = NoValue;
				row.Error = exception.Message;
				continue;
			}

			Apply(row, result);
		}
	}

	/// <summary>Turns one UDS answer into a reading, or into the reason there is none.</summary>
	static void Apply(OemParameterRow row, UdsResult result)
	{
		switch (result.Kind)
		{
			case UdsResultKind.Data when row.Definition.Decoder is { } decoder:
				try
				{
					// The decoder compiled from the catalog already applies the byte window, the
					// formula, the scale and the offset, so it takes the WHOLE stripped payload.
					row.Value = decoder(result.Data).ToString("0.##", CultureInfo.InvariantCulture);
					row.Error = null;
				}
				catch (ArgumentException exception)
				{
					// A short payload means the catalog entry disagrees with the car, which is an
					// ordinary outcome for an unverified, reverse engineered definition.
					row.Value = NoValue;
					row.Error = exception.Message;
				}

				break;

			case UdsResultKind.Data:
				// No compiled decoder, so show the bytes rather than nothing: somebody staring at
				// raw hex is how the next catalog entry gets written in the first place.
				row.Value = Convert.ToHexString(result.Data);
				row.Error = null;
				break;

			case UdsResultKind.NegativeResponse:
				row.Value = NoValue;
				row.Error = $"Блок відмовив: {result.Negative?.Description ?? "7F"}";
				break;

			case UdsResultKind.NoData:
				row.Value = NoValue;
				row.Error = "Блок не відповів на цей ідентифікатор.";
				break;

			default:
				row.Value = NoValue;
				row.Error = "Помилка зв'язку з адаптером.";
				break;
		}
	}

	/// <summary>
	/// Remembers the addresses that answered, so a later scan or OEM read can skip the dead ones.
	/// </summary>
	/// <remarks>
	/// What is stored is the REQUEST header (7E0..7E7) and not the address the module answers from
	/// (7E8..7EF): the request header is what an ATSH is sent to and what an
	/// <see cref="OemPidDefinition.EcuHeader"/> carries, so it is the form a later lookup can use
	/// without converting anything.
	/// <para>
	/// A scan that found nothing never overwrites a list that has something in it. The overwhelmingly
	/// likely explanation for eight silent addresses is a car with the ignition off, and forgetting a
	/// gearbox module because the user scanned in a car park is a worse bug than a slightly stale
	/// list - which is also why the scan button carries the "engine running" warning.
	/// </para>
	/// </remarks>
	async Task PersistRespondingEcusAsync(IReadOnlyList<string> responding, CancellationToken cancellationToken)
	{
		if (responding.Count == 0)
		{
			return;
		}

		if (session.Profile is not { } profile)
		{
			Status += " Авто ще не впізнане, тому список блоків не збережено.";
			return;
		}

		try
		{
			// The session hands out its live profile object, so replacing the list here also updates
			// what the rest of the app sees, without waiting for the next connection.
			profile.RespondingEcus = [.. responding];
			await profileStore.SaveAsync(profile, cancellationToken);
		}
		catch (OperationCanceledException)
		{
			// The scan's own outcome is already on screen; a cancelled save needs no second message.
		}
		catch (Exception exception)
		{
			Debug.WriteLine($"OemViewModel: saving the responding ECUs failed: {exception.Message}");
			Status += " Список блоків не вдалося зберегти.";
		}
	}

	bool CanScanEcus() => session.State == ObdSessionState.Connected;

	/// <summary>
	/// Session events arrive on the polling loop's thread, so everything they touch is marshalled.
	/// </summary>
	void OnSessionStateChanged(object? sender, ObdSessionState state) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			ScanEcusCommand.NotifyCanExecuteChanged();

			// A scan writes its own progress and verdict into Status; do not talk over it.
			if (!IsScanning)
			{
				Status = DescribeReadiness(state);
			}
		});

	static string DescribeReadiness(ObdSessionState state) => state switch
	{
		ObdSessionState.Connected => "Підключено. Можна сканувати блоки.",
		ObdSessionState.Connecting or ObdSessionState.Initialising => "Триває підключення…",
		ObdSessionState.Reconnecting => "Зв'язок відновлюється…",
		ObdSessionState.PermissionDenied => "Немає дозволу на Bluetooth.",
		ObdSessionState.Failed => "Підключення не вдалося.",
		_ => "Підключіться до авто, щоб сканувати блоки.",
	};

	/// <summary>Builds one report row: the module's name, then the addresses as the evidence.</summary>
	static EcuScanRow Describe(string? make, string header, UdsResult result)
	{
		header = header.ToUpperInvariant();
		var module = EcuNames.Describe(make, header) ?? $"Блок {header}";
		var request = $"{header} · {FormatRequest(probeService, "92")}";
		var raw = Summarise(result.RawText);

		// Headers are on (ATH1), so an answer starts with the id it came from: 504 for a 620 request.
		var answeredFrom = raw.Length >= 3 ? $"{header} → {raw[..3]}" : header;

		return result.Kind switch
		{
			UdsResultKind.Data => new EcuScanRow(
				module,
				EcuScanOutcome.Answered,
				"На зв'язку",
				answeredFrom),

			UdsResultKind.NegativeResponse => new EcuScanRow(
				module,
				EcuScanOutcome.Refused,
				"Блок є, відмовив (7F)",
				$"{answeredFrom}. Модуль існує, але не знає цього сервісу: {result.Negative?.Description ?? raw}"),

			UdsResultKind.NoData => new EcuScanRow(
				module,
				EcuScanOutcome.Silent,
				"Тиша (NO DATA)",
				$"{request}. За цією адресою блока немає."),

			_ => new EcuScanRow(
				module,
				EcuScanOutcome.LinkError,
				"Помилка зв'язку",
				$"{request}. Запит не дійшов до шини: {raw}"),
		};
	}

	/// <summary>Collapses the adapter's multi-line answer onto one line for a list row.</summary>
	static string Summarise(string? rawText)
	{
		if (string.IsNullOrWhiteSpace(rawText))
		{
			return string.Empty;
		}

		var parts = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		return string.Join(" | ", parts.Where(static part => part != ">"));
	}
}