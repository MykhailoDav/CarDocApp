using System.Collections.ObjectModel;
using System.Globalization;
using CarDoc.Core.Dtc;
using CarDoc.Core.Models;
using CarDoc.Core.Oem;
using CarDoc.Core.Obd;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// One trouble code as the list shows it.
/// </summary>
/// <param name="Code">Canonical form, e.g. "P0133". Drawn with the monospaced face.</param>
/// <param name="Description">Ukrainian text from <see cref="IDtcCatalog"/>, or its honest fallback.</param>
/// <param name="SystemName">
/// Двигун / Шасі / Кузов / Мережа, from the first letter of the code. A row from the extended scan
/// names the module that holds the code instead ("Подушки (SRS)"), since the letter already says the system.
/// </param>
/// <param name="IsManufacturerSpecific">
/// True when only the manufacturer knows what the code means. It is shown, not hidden: a generic
/// dictionary that invents a description for "P1234" is worse than no description at all.
/// </param>
/// <param name="IsCritical">
/// Confirmed and permanent codes are critical; a pending code has been seen once and is not yet
/// confirmed, so it is a warning.
/// </param>
public sealed record DtcRow(
	string Code,
	string Description,
	string SystemName,
	bool IsManufacturerSpecific,
	bool IsCritical)
{
	/// <summary>
	/// The code alone. A UDS code from the extended scan carries its failure type ("B1234-1C"), and
	/// the backend must only ever see the five-character code.
	/// </summary>
	public string BareCode => Code.Split([' ', '-'], 2)[0];
}

/// <summary>
/// The fault code screen: mode 03 (confirmed), mode 07 (pending) and mode 0A (permanent), plus the
/// one destructive action in the whole app - mode 04.
/// </summary>
/// <remarks>
/// Two things this screen refuses to do.
/// It never renders an empty list as an error or as a void: no faults is GOOD NEWS and is stated in
/// words, in the accent colour.
/// And it never clears anything without an explicit confirmation that spells out what is lost -
/// freeze frame, readiness monitors, and the drive cycle the car will need before it can pass an
/// inspection. Clearing a code does not repair anything, and the dialog says exactly that.
/// </remarks>
public partial class DtcViewModel : ObservableObject
{
	/// <summary>Shown in place of a count while nothing has been read.</summary>
	const string unknownCount = "—";

	readonly IObdSession session;
	readonly IObdConnection connection;
	readonly IDtcCatalog catalog;
	readonly IUdsClient uds;
	readonly INavigationService navigation;

	/// <summary>
	/// Whether every module has been read on the current link. The tab reads them by itself once per
	/// connection; pull-to-refresh, clearing codes and a new link read them again.
	/// </summary>
	bool extendedReadOnThisLink;

	/// <summary>True from the first line of <see cref="RefreshAsync"/> to its last. See <see cref="ReloadAsync"/>.</summary>
	bool refreshInProgress;

	/// <param name="session">The one live session; read only - this view model never opens a link.</param>
	/// <param name="connection">The session's current connection: modes 03, 07, 0A and 04 live here.</param>
	/// <param name="catalog">Offline description table. It is the only source of the Ukrainian text.</param>
	public DtcViewModel(
		IObdSession session,
		IObdConnection connection,
		IDtcCatalog catalog,
		IUdsClient uds,
		INavigationService navigation)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(connection);
		ArgumentNullException.ThrowIfNull(catalog);
		ArgumentNullException.ThrowIfNull(uds);
		ArgumentNullException.ThrowIfNull(navigation);

		this.session = session;
		this.connection = connection;
		this.catalog = catalog;
		this.uds = uds;
		this.navigation = navigation;

		// Partial properties cannot carry initialisers, so the defaults live here.
		LinkMessage = DescribeState(session.State);
		StatusMessage = string.Empty;
		StoredCountText = unknownCount;
		PendingCountText = unknownCount;
		PermanentCountText = unknownCount;
	}

	/// <summary>Mode 03: confirmed faults, the ones that light the MIL.</summary>
	public ObservableCollection<DtcRow> StoredCodes { get; } = [];

	/// <summary>Mode 07: seen once in the current or last drive cycle, not yet confirmed.</summary>
	public ObservableCollection<DtcRow> PendingCodes { get; } = [];

	/// <summary>Mode 0A: only the ECU itself may clear these - mode 04 cannot.</summary>
	public ObservableCollection<DtcRow> PermanentCodes { get; } = [];

	[ObservableProperty]
	public partial bool IsRefreshing { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(RequestClearCommand))]
	[NotifyCanExecuteChangedFor(nameof(ConfirmClearCommand))]
	public partial bool IsConnected { get; set; }

	/// <summary>State of the link, in one sentence, for the header card.</summary>
	[ObservableProperty]
	public partial string LinkMessage { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasStatus))]
	public partial string StatusMessage { get; set; }

	public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);

	[ObservableProperty]
	public partial bool HasStored { get; set; }

	/// <summary>True only after a successful read that came back empty. Never a guess.</summary>
	[ObservableProperty]
	public partial bool IsStoredClean { get; set; }

	[ObservableProperty]
	public partial string StoredCountText { get; set; }

	[ObservableProperty]
	public partial bool HasPending { get; set; }

	[ObservableProperty]
	public partial bool IsPendingClean { get; set; }

	[ObservableProperty]
	public partial string PendingCountText { get; set; }

	[ObservableProperty]
	public partial bool HasPermanent { get; set; }

	[ObservableProperty]
	public partial bool IsPermanentClean { get; set; }

	[ObservableProperty]
	public partial string PermanentCountText { get; set; }

	/// <summary>Drives the in-page confirmation panel that guards mode 04.</summary>
	[ObservableProperty]
	public partial bool IsClearConfirmationVisible { get; set; }

	/// <summary>
	/// Subscribes to the session and reads the three lists. Called from the page's OnAppearing.
	/// </summary>
	/// <remarks>
	/// The session is a SINGLETON: a handler left behind here would keep this view model, and the
	/// page with it, alive for the rest of the process. <see cref="OnDisappearing"/> is the other
	/// half of that contract and is not optional.
	/// </remarks>
	public void OnAppearing()
	{
		session.StateChanged -= OnSessionStateChanged;
		session.StateChanged += OnSessionStateChanged;

		// Discarded on purpose: the command reports its own failures into StatusMessage and the
		// page must not block while three round trips run on the bus.
		_ = RefreshCommand.ExecuteAsync(null);
	}

	/// <summary>Unsubscribes and cancels a read in flight. Called from the page's OnDisappearing.</summary>
	/// <remarks>The module sweep is cancelled too: it would otherwise hold the adapter under the dashboard.</remarks>
	public void OnDisappearing()
	{
		session.StateChanged -= OnSessionStateChanged;
		RefreshCommand.Cancel();
		ScanExtendedCommand.Cancel();
	}

	/// <summary>Pull-to-refresh: the three lists and every module, even if they were read on this link.</summary>
	[RelayCommand]
	Task ReloadAsync()
	{
		// RefreshView runs its command whenever IsRefreshing turns true, and RefreshAsync sets it
		// itself; without this every visit to the tab would count as a pull and re-read the modules.
		if (refreshInProgress)
		{
			return Task.CompletedTask;
		}

		extendedReadOnThisLink = false;
		return RefreshCommand.ExecuteAsync(null);
	}

	/// <summary>Re-reads all three lists, then every module if this link has not had them read yet.</summary>
	[RelayCommand]
	async Task RefreshAsync(CancellationToken cancellationToken)
	{
		refreshInProgress = true;
		IsRefreshing = true;
		try
		{
			ApplyLinkState(session.State);

			if (session.State != ObdSessionState.Connected || !connection.IsConnected)
			{
				// Nothing was read, so nothing may be claimed - least of all "no faults".
				await MainThread.InvokeOnMainThreadAsync(ResetSections);
				return;
			}

			StatusMessage = "Зчитування кодів несправностей...";

			// Sequentially and not in parallel: the adapter is HALF-DUPLEX, and three overlapping
			// requests would interleave on one RFCOMM channel and come back as nonsense.
			var stored = await ReadSectionAsync(DtcKind.Stored, cancellationToken);
			var pending = await ReadSectionAsync(DtcKind.Pending, cancellationToken);
			var permanent = await ReadSectionAsync(DtcKind.Permanent, cancellationToken);

			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				ApplySection(StoredCodes, stored);
				HasStored = stored.Count > 0;
				IsStoredClean = stored.Count == 0;
				StoredCountText = FormatCount(stored.Count);

				ApplySection(PendingCodes, pending);
				HasPending = pending.Count > 0;
				IsPendingClean = pending.Count == 0;
				PendingCountText = FormatCount(pending.Count);

				ApplySection(PermanentCodes, permanent);
				HasPermanent = permanent.Count > 0;
				IsPermanentClean = permanent.Count == 0;
				PermanentCountText = FormatCount(permanent.Count);

				StatusMessage = string.Empty;

				// After the standard lists, not with them: those three answers take a second, the
				// module sweep half a minute, and nobody should wait for the second to see the first.
				if (!extendedReadOnThisLink && !ScanExtendedCommand.IsRunning)
				{
					_ = ScanExtendedCommand.ExecuteAsync(null);
				}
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
				// The lists are emptied rather than left stale: a code that is no longer on screen
				// is a smaller lie than a code that is no longer in the car.
				ResetSections();
				StatusMessage = $"Не вдалося зчитати коди: {ex.Message}";
			});
		}
		finally
		{
			refreshInProgress = false;
			MainThread.BeginInvokeOnMainThread(() => IsRefreshing = false);
		}
	}

	/// <summary>Opens the confirmation panel. It does NOT clear anything.</summary>
	[RelayCommand(CanExecute = nameof(CanClear))]
	void RequestClear()
	{
		StatusMessage = string.Empty;
		IsClearConfirmationVisible = true;
	}

	/// <summary>Closes the confirmation panel without touching the car.</summary>
	[RelayCommand]
	void CancelClear() => IsClearConfirmationVisible = false;

	/// <summary>
	/// Mode 04, and only after the user has confirmed it.
	/// </summary>
	/// <remarks>
	/// Mode 04 erases the stored and pending codes, the freeze frame that went with them and every
	/// readiness monitor. It does not touch the permanent codes, which is why the lists are read
	/// again straight afterwards instead of being assumed empty.
	/// </remarks>
	[RelayCommand(CanExecute = nameof(CanClear))]
	async Task ConfirmClearAsync(CancellationToken cancellationToken)
	{
		IsClearConfirmationVisible = false;

		if (session.State != ObdSessionState.Connected || !connection.IsConnected)
		{
			StatusMessage = "Немає зв'язку з автомобілем — коди не скинуто.";
			return;
		}

		try
		{
			StatusMessage = "Скидання кодів (режим 04)...";
			var cleared = await connection.ClearDtcsAsync(cancellationToken);

			// The lists are re-read rather than cleared locally: permanent codes survive mode 04,
			// and a code whose cause is still present can reappear within the same drive cycle.
			// It runs BEFORE the verdict is printed, because a refresh writes its own progress text
			// and would otherwise wipe the one sentence the user is waiting for. The modules are
			// read again as well: mode 04 clears the engine, whose code is in that list too.
			extendedReadOnThisLink = false;
			await RefreshCommand.ExecuteAsync(null);

			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				StatusMessage = cleared
					? "Коди скинуто разом зі стоп-кадром і моніторами готовності. Якщо причина залишилася, код повернеться."
					: "ЕБК не підтвердив скидання. Частина авто приймає режим 04 лише при ввімкненому запаленні та заглушеному двигуні.";
			});
		}
		catch (OperationCanceledException)
		{
			// Nothing to report: either the page was left or the command was restarted.
		}
		catch (Exception ex)
		{
			await MainThread.InvokeOnMainThreadAsync(() =>
			{
				StatusMessage = $"Не вдалося скинути коди: {ex.Message}";
			});
		}
	}

	bool CanClear() => IsConnected;

	/// <summary>
	/// Opens the AI explanation screen, for <paramref name="code"/> when one was tapped and empty
	/// for manual entry otherwise. Works without a car: the explanation needs the backend, not the bus.
	/// </summary>
	[RelayCommand]
	async Task ExplainCodeAsync(string? code)
	{
		var parameters = string.IsNullOrWhiteSpace(code)
			? null
			: new Dictionary<string, object> { ["code"] = code };

		try
		{
			await navigation.GoToAsync(AppRoutes.Explain, parameters);
		}
		catch (Exception exception)
		{
			// A failed push leaves the user on a working list; it is not worth taking the app down.
			StatusMessage = $"Не вдалося відкрити AI-пояснення: {exception.Message}";
		}
	}

	/// <summary>
	/// Session events arrive on whatever thread caused the transition - the polling loop, a socket
	/// callback, the reconnect timer - so nothing below may touch a bound property directly.
	/// </summary>
	void OnSessionStateChanged(object? sender, ObdSessionState state) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			ApplyLinkState(state);
			if (state != ObdSessionState.Connected)
			{
				// A new link may be a different car, or the same one after the ignition was cycled.
				extendedReadOnThisLink = false;
			}
			else
			{
				// Discarded on purpose: a state change is not a user action and must not block.
				_ = RefreshCommand.ExecuteAsync(null);
			}
		});

	void ApplyLinkState(ObdSessionState state)
	{
		IsConnected = state == ObdSessionState.Connected;
		LinkMessage = DescribeState(state);
	}

	async Task<IReadOnlyList<DtcRow>> ReadSectionAsync(DtcKind kind, CancellationToken cancellationToken)
	{
		var records = await connection.ReadDtcsAsync(kind, cancellationToken);
		var rows = new List<DtcRow>(records.Count);
		foreach (var record in records)
		{
			rows.Add(CreateRow(record));
		}

		return rows;
	}

	/// <summary>
	/// Turns one record into a row, taking the description from the catalog rather than from the
	/// connection.
	/// </summary>
	/// <remarks>
	/// The "manufacturer specific" flag is taken from <see cref="DtcDecoder"/> and not from the
	/// record, because the catalog's own fallback text uses that same rule (first digit 1 or 3).
	/// Reading the flag from anywhere else would eventually put a "код виробника" badge next to a
	/// perfectly generic description, and the user cannot tell which of the two is lying.
	/// </remarks>
	DtcRow CreateRow(DtcRecord record)
	{
		var code = record.Code;
		var description = catalog.TryGetDescription(code, out var known) ? known : catalog.Describe(code);

		return new DtcRow(
			code,
			description,
			DescribeSystem(record.System),
			DtcDecoder.IsManufacturerSpecific(code),
			record.Kind != DtcKind.Pending);
	}

	/// <summary>Back to "nothing is known": no codes, and no claim that there are none.</summary>
	void ResetSections()
	{
		StoredCodes.Clear();
		PendingCodes.Clear();
		PermanentCodes.Clear();

		HasStored = false;
		HasPending = false;
		HasPermanent = false;

		IsStoredClean = false;
		IsPendingClean = false;
		IsPermanentClean = false;

		StoredCountText = unknownCount;
		PendingCountText = unknownCount;
		PermanentCountText = unknownCount;
	}

	static void ApplySection(ObservableCollection<DtcRow> target, IReadOnlyList<DtcRow> rows)
	{
		target.Clear();
		foreach (var row in rows)
		{
			target.Add(row);
		}
	}

	static string FormatCount(int count) => count.ToString(CultureInfo.InvariantCulture);

	static string DescribeSystem(DtcSystem system) => system switch
	{
		DtcSystem.Chassis => "Шасі",
		DtcSystem.Body => "Кузов",
		DtcSystem.Network => "Мережа",
		_ => "Двигун",
	};

	static string DescribeStatus(UdsDtc dtc) =>
		dtc.TestFailedNow ? "Активна зараз."
		: dtc.Confirmed ? "Збережена раніше, зараз не проявляється."
		: "Очікує підтвердження.";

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
	/// <summary>Codes read from modules that standard OBD-II cannot reach.</summary>
	public ObservableCollection<DtcRow> ExtendedCodes { get; } = [];

	[ObservableProperty]
	public partial bool HasExtended { get; set; }

	[ObservableProperty]
	public partial bool IsExtendedScanning { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasExtendedMessage))]
	public partial string ExtendedMessage { get; set; } = string.Empty;

	/// <summary>Same reason: XAML has no string-emptiness test of its own.</summary>
	public bool HasExtendedMessage => !string.IsNullOrEmpty(ExtendedMessage);

	/// <summary>
	/// Interrogates every module on the bus with UDS service 0x19 (KWP 0x18 on Mitsubishi), not just
	/// the emissions ones. Runs by itself after the standard lists, once per link.
	/// </summary>
	/// <remarks>
	/// This is the answer to the commonest complaint about an OBD-II app: the dashboard shows a
	/// warning lamp and the app reports no faults. Modes 03/07/0A are an EMISSIONS interface, so an
	/// ABS, airbag, body or steering module is under no obligation to answer them and generally
	/// does not. Those modules do answer service 0x19 when addressed directly, which is what this
	/// does for 7E0 through 7E7.
	/// Slow on purpose: each address is a separate addressed exchange and the adapter needs roughly
	/// 56 ms per request, so the UI says so rather than looking frozen.
	/// </remarks>
	[RelayCommand]
	async Task ScanExtendedAsync(CancellationToken cancellationToken)
	{
		if (!IsConnected)
		{
			ExtendedMessage = "Спершу підключіться до автомобіля.";
			return;
		}

		IsExtendedScanning = true;
		// The modules the OEM tab's scan found on this car (the SRS among them), and only those: on
		// the Lancer X the six silent addresses in 7E2..7E7 were half of a 67 s sweep. Until a scan
		// has been run, the OBD range is all there is to go on.
		var make = session.Profile?.Make;
		IReadOnlyList<string> headers = session.Profile?.RespondingEcus is { Count: > 0 } found ? [.. found] : extendedScanHeaders;
		ExtendedMessage = $"Опитую блоків: {headers.Count} (UDS 19 / KWP 18)…";
		try
		{
			ExtendedCodes.Clear();

			// 0xFF: every code the module holds, confirmed or not. A narrower mask would hide
			// exactly the intermittent faults a driver is usually chasing.
			var codes = await uds
				.ReadExtendedDtcsAsync(headers, 0xFF, cancellationToken)
				.ConfigureAwait(true);

			foreach (var dtc in codes)
			{
				var knownForMake = ManufacturerDtcs.TryDescribe(make, dtc.Code, out var makeDescription);

				// Red only for what is failing right now: a stored history code (U0151 left over from
				// a dropped bus) must not look like the fault that is lighting the lamp. The status is
				// spelled out as well, so the colour is never the only cue.
				ExtendedCodes.Add(new DtcRow(
					dtc.FullCode,
					$"{(knownForMake ? makeDescription : catalog.Describe(dtc.Code))}\n{DescribeStatus(dtc)}",
					EcuNames.Describe(make, dtc.EcuHeader) ?? $"Блок {dtc.EcuHeader}",
					DtcDecoder.IsManufacturerSpecific(dtc.Code) && !knownForMake,
					dtc.TestFailedNow));
			}

			HasExtended = ExtendedCodes.Count > 0;
			extendedReadOnThisLink = true;
			var modules = codes.Select(static dtc => dtc.EcuHeader).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			ExtendedMessage = HasExtended
				? $"Знайдено кодів: {ExtendedCodes.Count}, у блоках: {modules}."
				: "Жоден блок не повернув додаткових кодів. Якщо на панелі горить лампа, запустіть "
					+ "сканування блоків на вкладці OEM - її блок може жити поза 7E0…7E7.";
		}
		catch (OperationCanceledException)
		{
			ExtendedMessage = "Сканування скасовано.";
		}
		catch (Exception exception)
		{
			// A sweep that fails halfway must not take the screen down: the standard lists above it
			// are still valid and are what most users came for.
			ExtendedMessage = $"Сканування не завершилось: {exception.Message}";
		}
		finally
		{
			IsExtendedScanning = false;
		}
	}

	/// <summary>7E0..7E7 - the eleven-bit diagnostic request addresses used on this bus.</summary>
	static readonly string[] extendedScanHeaders =
		["7E0", "7E1", "7E2", "7E3", "7E4", "7E5", "7E6", "7E7"];

}
