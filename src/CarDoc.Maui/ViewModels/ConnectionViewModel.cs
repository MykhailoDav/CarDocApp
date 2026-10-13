using CarDoc.Core.Obd;
using CarDoc.Core.Services;
using CarDoc.Core.Vehicles;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Globalization;

namespace CarDoc.ViewModels;

/// <summary>
/// One line of the live AT log, already formatted for a monospaced column.
/// </summary>
/// <remarks>
/// A prepared line rather than the raw <see cref="InitializationStep"/>: the adapter answer arrives
/// with CRs, a '>' prompt and sometimes a command echo in it, and a view is the wrong place to clean
/// that up. <see cref="Success"/> survives as a flag because the template colours a failed step
/// Critical, and WHERE a handshake died is the single most useful thing on this screen.
/// </remarks>
/// <param name="Line">The step as "command -&gt; response".</param>
/// <param name="DurationText">Round trip in milliseconds, or blank for a marker line.</param>
/// <param name="Success">False for a step the adapter rejected or never answered.</param>
public sealed record AtLogEntry(string Line, string DurationText, bool Success)
{
	/// <summary>Formats a handshake step as one log line.</summary>
	public static AtLogEntry FromStep(InitializationStep step)
	{
		ArgumentNullException.ThrowIfNull(step);

		var response = Flatten(step.Response);
		var milliseconds = step.Duration.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
		return new AtLogEntry($"{step.Command} -> {response}", $"{milliseconds} мс", step.Success);
	}

	/// <summary>A separator the log shows when a second handshake starts on the same page.</summary>
	public static AtLogEntry Marker(string text) => new(text, string.Empty, true);

	/// <summary>
	/// Collapses an adapter answer onto one line.
	/// </summary>
	/// <remarks>
	/// The transport strips the prompt, but a multi-line answer still carries CRs, and ATE0 has not
	/// run yet during ATZ so the first answers may still echo the command back.
	/// </remarks>
	static string Flatten(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return "(немає відповіді)";
		}

		var parts = raw.Split(
			['\r', '\n', '>'],
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		return parts.Length == 0 ? "(немає відповіді)" : string.Join(" / ", parts);
	}
}

/// <summary>
/// The connection screen: transport choice, adapter picker, live AT log and handshake summary.
/// </summary>
/// <remarks>
/// It owns no link and no socket. Everything it knows comes from <see cref="IObdSession"/>, which is
/// a process-wide singleton that outlives this page, plus the two bond-list members of the Bluetooth
/// transport - see the constructor for why that one exception exists.
/// Every session event arrives on a worker thread (the connect task, the reconnect loop, the read
/// loop), so nothing touches an <see cref="ObservableCollection{T}"/> or an observable property
/// without going through <see cref="RunOnUi"/> first. That is the crash this screen would otherwise
/// have on every single connect.
/// </remarks>
public partial class ConnectionViewModel : ObservableObject
{
	/// <summary>
	/// How many AT lines the log keeps.
	/// </summary>
	/// <remarks>
	/// A bounded reconnect sequence appends nine steps per attempt and the page may stay open for a
	/// whole drive, so the list is trimmed from the front rather than grown for ever.
	/// </remarks>
	const int maxLogEntries = 200;

	readonly IObdSession session;
	readonly IPermissionService permissions;

	/// <summary>The bond list owner. Only its device-list members are ever touched here.</summary>
	readonly ClassicBluetoothTransport bluetooth;

	/// <summary>
	/// The steps of the handshake currently on screen, used to derive the result panel.
	/// </summary>
	/// <remarks>
	/// <see cref="IObdSession"/> publishes steps as they happen but keeps no
	/// <see cref="InitializationResult"/> for a screen to read afterwards, so battery voltage, the
	/// average round trip and "was the protocol forced from the profile" are reconstructed from the
	/// very same steps the log shows. Cleared whenever a new handshake starts, so a reconnect never
	/// averages two runs together.
	/// </remarks>
	readonly List<InitializationStep> handshakeSteps = [];

	bool subscribed;

	/// <summary>
	/// Stops two permission dialogs being requested at once.
	/// </summary>
	/// <remarks>
	/// Deliberately NOT a "prompt only once" flag. This view model is a container singleton, so a
	/// once-per-lifetime flag means once per app RUN: if the prompt was missed or dismissed the
	/// first time, the user could never get it back and had to grant the permission by hand in
	/// system settings. Android itself already stops asking after a permanent refusal, which is the
	/// correct place for that decision to live.
	/// </remarks>
	bool permissionRequestInFlight;

	/// <param name="session">The one owner of the link. The only way this screen reaches hardware.</param>
	/// <param name="permissions">
	/// Asked directly so the "grant permission" button can re-prompt without opening a socket, and
	/// so the device list can be read after a SILENT check - opening this page must never pop a
	/// system dialog by itself.
	/// </param>
	/// <param name="bluetooth">
	/// The paired-device source. A view model normally never sees a transport, and this one does not
	/// use it as one: it calls <see cref="ClassicBluetoothTransport.GetPairedDevicesAsync"/> and
	/// reads <see cref="ClassicBluetoothTransport.LastPairedDeviceStatus"/>, never the socket, never
	/// SendAsync, never Connect. The bond list has no other owner in the tree - the transport is the
	/// class that catches the SecurityException behind it - and a picker that cannot tell "nothing
	/// is paired" from "you refused the permission" gives the user the wrong advice every time.
	/// </param>
	public ConnectionViewModel(
		IObdSession session,
		IPermissionService permissions,
		ClassicBluetoothTransport bluetooth)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(permissions);
		ArgumentNullException.ThrowIfNull(bluetooth);

		this.session = session;
		this.permissions = permissions;
		this.bluetooth = bluetooth;

		// The real adapter is the default: the demo exists for a bench and a lecture room, not for
		// the car the app is actually used in.
		TransportKind = ObdTransportKind.Bluetooth;
		State = session.State;
		StateCaption = CaptionFor(State);
		StatusMessage = AdviceFor(State);
		StatusDetail = session.StatusMessage ?? string.Empty;
		DeviceListMessage = string.Empty;
		PermissionHint = string.Empty;
		ProtocolName = string.Empty;
		AdapterFirmware = string.Empty;
		BatteryVoltageText = string.Empty;
		AverageResponseText = string.Empty;
		SlowestStepText = string.Empty;
	}

	/// <summary>Paired Bluetooth Classic devices, OBD candidates first. The bench adapter is "OBDII".</summary>
	public ObservableCollection<BluetoothDeviceInfo> Devices { get; } = [];

	/// <summary>The live AT log, oldest first. The view keeps the last line in view.</summary>
	public ObservableCollection<AtLogEntry> Log { get; } = [];

	/// <summary>Where the session is. Mirrored here so the view binds to one thing only.</summary>
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
	[NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
	public partial ObdSessionState State { get; set; }

	/// <summary>Which pipe the user picked. Bound to the segmented control.</summary>
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
	public partial ObdTransportKind TransportKind { get; set; }

	/// <summary>The adapter the next connect will open. Its MAC is the identity, not its name.</summary>
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
	public partial BluetoothDeviceInfo? SelectedDevice { get; set; }

	/// <summary>Short Ukrainian name of the current state, e.g. "Підключено".</summary>
	[ObservableProperty]
	public partial string StateCaption { get; set; }

	/// <summary>What the user should do next, in Ukrainian.</summary>
	[ObservableProperty]
	public partial string StatusMessage { get; set; }

	/// <summary>
	/// The session's own message, kept verbatim.
	/// </summary>
	/// <remarks>
	/// English and technical on purpose - it is the failure reason the handshake produced, and
	/// translating it would mean re-writing it. It sits under the Ukrainian advice as detail.
	/// </remarks>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasStatusDetail))]
	public partial string StatusDetail { get; set; }

	/// <summary>Why the bond list looks the way it does, in Ukrainian.</summary>
	[ObservableProperty]
	public partial string DeviceListMessage { get; set; }

	/// <summary>Extra advice after a refused permission request.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPermissionHint))]
	public partial string PermissionHint { get; set; }

	/// <summary>True once a permission dialog has been refused, so the settings shortcut is offered.</summary>
	[ObservableProperty]
	public partial bool CanOpenSettings { get; set; }

	/// <summary>True while the paired list is being read.</summary>
	[ObservableProperty]
	public partial bool IsRefreshingDevices { get; set; }

	/// <summary>True once a handshake summary is worth showing.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsResultVisible))]
	public partial bool HasResult { get; set; }

	/// <summary>The protocol in human form, never the bare ELM digit.</summary>
	[ObservableProperty]
	public partial string ProtocolName { get; set; }

	/// <summary>True when ATSPn was forced from the stored profile and no search ran.</summary>
	[ObservableProperty]
	public partial bool ProtocolTakenFromProfile { get; set; }

	/// <summary>The ATZ banner, e.g. "ELM327 v1.5".</summary>
	[ObservableProperty]
	public partial string AdapterFirmware { get; set; }

	/// <summary>Battery voltage as the ADAPTER measured it (ATRV), not PID 42 - this car has no 42.</summary>
	[ObservableProperty]
	public partial string BatteryVoltageText { get; set; }

	/// <summary>Mean round trip over the handshake. The bench adapter needs roughly 56 ms.</summary>
	[ObservableProperty]
	public partial string AverageResponseText { get; set; }

	/// <summary>The slowest step, which on a cold auto-detecting start is 0100 with the search in it.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasSlowestStep))]
	public partial string SlowestStepText { get; set; }

	public bool HasSlowestStep => !string.IsNullOrWhiteSpace(SlowestStepText);

	public bool IsConnected => State == ObdSessionState.Connected;

	/// <summary>True while a connect or a reconnect is in flight; the connect button is disabled then.</summary>
	public bool IsBusy => State is ObdSessionState.Connecting
		or ObdSessionState.Initialising
		or ObdSessionState.Reconnecting;

	public bool IsFailed => State == ObdSessionState.Failed;

	/// <summary>Not a failure: it needs a "grant permission" action, never a plain retry.</summary>
	public bool IsPermissionDenied => State == ObdSessionState.PermissionDenied;

	public bool IsIdle => State == ObdSessionState.Disconnected;

	public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);

	public bool HasPermissionHint => !string.IsNullOrWhiteSpace(PermissionHint);

	public bool IsDemoSelected => TransportKind == ObdTransportKind.Demo;

	public bool IsRealAdapterSelected => TransportKind == ObdTransportKind.Bluetooth;

	public bool IsDeviceSectionVisible => IsRealAdapterSelected && !IsConnected && !IsPermissionDenied;

	public bool IsDemoInfoVisible => IsDemoSelected && !IsConnected;

	public bool IsResultVisible => HasResult && (IsConnected || State == ObdSessionState.Reconnecting);

	public bool HasDevices => Devices.Count > 0;

	public bool ShowDeviceEmptyState => Devices.Count == 0;

	public bool IsConnectVisible => !IsConnected && State != ObdSessionState.Reconnecting;

	public bool IsDisconnectVisible => IsConnected || State == ObdSessionState.Reconnecting;

	/// <summary>
	/// Subscribes to the session and reads the bond list. Called from the page's OnAppearing.
	/// </summary>
	/// <remarks>
	/// The session is a singleton, so a handler left attached here would keep this view model - and
	/// through it the page - alive for the rest of the process, and every revisit would add another
	/// one. <see cref="Deactivate"/> is therefore not optional.
	/// </remarks>
	public void Activate()
	{
		if (subscribed)
		{
			return;
		}

		session.StateChanged += OnSessionStateChanged;
		session.InitializationProgress += OnInitializationProgress;
		subscribed = true;

		ApplyState(session.State);
		CheckForCrashReport();

		// Ask BEFORE reading the device list, so the list is populated on the first appearance
		// rather than showing "no permission" until the user finds the prompt themselves.
		// Fire and forget: OnAppearing must not block on a system dialog. The discard is explicit
		// because CS4014 is an error here, and the continuation refreshes the list itself.
		_ = AskThenRefreshAsync();

	}

	/// <summary>Requests the permission if needed, then reads the paired devices either way.</summary>
	/// <remarks>
	/// Sequential on purpose: refreshing first would read an empty list and paint "no permission"
	/// one frame before the dialog the user is about to answer.
	/// </remarks>
	async Task AskThenRefreshAsync()
	{
		try
		{
			await EnsureBluetoothPermissionAsync().ConfigureAwait(true);
		}
		catch (Exception exception)
		{
			// A permission dialog that fails is not worth losing the screen over; the device list
			// below will state the problem in its own words.
			PermissionHint = $"Не вдалося запитати дозвіл: {exception.Message}";
		}

		await RefreshDevicesCommand.ExecuteAsync(null).ConfigureAwait(true);
	}

	/// <summary>Detaches every session handler. Called from the page's OnDisappearing.</summary>
	public void Deactivate()
	{
		if (!subscribed)
		{
			return;
		}

		session.StateChanged -= OnSessionStateChanged;
		session.InitializationProgress -= OnInitializationProgress;
		subscribed = false;
	}

	/// <summary>Picks Demo or the real adapter. Bound to the two halves of the segmented control.</summary>
	/// <remarks>
	/// Choosing the real adapter is the moment the system permission dialog belongs: the user has
	/// just said, explicitly, that they want to talk to hardware. Asking on page-appear instead
	/// would be a prompt nobody asked for and the fastest route to a permanent "don't ask again";
	/// asking only after a failed connect means the first attempt always fails for no visible
	/// reason, which is what used to send people hunting through system settings by hand.
	/// Asked at most once per screen visit, so repeatedly tapping the segment cannot nag.
	/// </remarks>
	[RelayCommand]
	async Task SelectTransportAsync(ObdTransportKind kind)
	{
		TransportKind = kind;
		await EnsureBluetoothPermissionAsync().ConfigureAwait(true);
	}

	/// <summary>
	/// Asks for the Nearby devices permission if the real adapter is selected and it is missing.
	/// </summary>
	/// <remarks>
	/// Called when the connection screen appears AND when the adapter segment is tapped, and the
	/// first of those is what actually matters: Bluetooth is the default selection, so a user who
	/// opens this screen and goes straight to the device list never taps the segment at all. With
	/// the prompt hanging off the tap alone, the dialog simply never appeared and the only way to
	/// grant the permission was by hand in system settings.
	/// Asking here is not an unprompted dialog: this screen exists for one purpose, which is to
	/// open a Bluetooth adapter, so the request is as contextual as it can be.
	/// Demo mode never asks - the replay has no radio behind it, and on a device without a
	/// Bluetooth stack a prompt the user cannot satisfy would block the one path that does work.
	/// </remarks>
	async Task<bool> EnsureBluetoothPermissionAsync()
	{
		if (TransportKind != ObdTransportKind.Bluetooth || permissionRequestInFlight)
		{
			return false;
		}

		// Check silently first: a request against an already granted permission still costs a
		// round trip to the activity, and this runs on every appearance of the screen.
		if (await permissions.HasBluetoothPermissionsAsync().ConfigureAwait(true))
		{
			PermissionHint = string.Empty;
			CanOpenSettings = false;
			return true;
		}

		permissionRequestInFlight = true;
		try
		{
			var granted = await permissions.EnsureBluetoothPermissionsAsync().ConfigureAwait(true);
			if (granted)
			{
				PermissionHint = string.Empty;
				CanOpenSettings = false;
				return true;
			}

			// Either refused just now or refused permanently earlier, in which case Android
			// returned without showing anything. Both end at the same place for the user.
			PermissionHint =
				"Потрібен дозвіл «Пристрої поруч», щоб побачити спарений адаптер. Якщо діалог не "
				+ "зʼявився, Android уже запамʼятав відмову — увімкніть дозвіл у налаштуваннях додатка.";
			CanOpenSettings = true;
			return false;
		}
		finally
		{
			permissionRequestInFlight = false;
		}
	}

	/// <summary>Empties the live log without touching the link.</summary>
	[RelayCommand]
	void ClearLog()
	{
		Log.Clear();
		NotifyLogDerived();
	}

	/// <summary>True once the log has a line; the clear button hangs off it.</summary>
	public bool HasLog => Log.Count > 0;

	/// <summary>True while the log is empty, so the placeholder can explain what will appear.</summary>
	public bool IsLogEmpty => Log.Count == 0;

	/// <summary>
	/// Reads the paired devices, or explains why the list is empty.
	/// </summary>
	/// <remarks>
	/// The permission is CHECKED and never requested: this runs when the page appears, and a screen
	/// that raises a system dialog on its own is the fastest way to a permanent denial. In demo mode
	/// it does not even check - the replay has no radio behind it.
	/// </remarks>
	[RelayCommand]
	async Task RefreshDevicesAsync()
	{
		if (TransportKind != ObdTransportKind.Bluetooth)
		{
			ReplaceDevices([], string.Empty);
			return;
		}

		IsRefreshingDevices = true;
		try
		{
			// ConfigureAwait(true) everywhere in this class, which is the opposite of the service
			// layer: the continuation writes to observable collections and must stay on the UI
			// thread that started the command.
			if (!await permissions.HasBluetoothPermissionsAsync().ConfigureAwait(true))
			{
				ReplaceDevices([], DescribeDeviceList(BluetoothDeviceListStatus.PermissionDenied));
				return;
			}

			var paired = await bluetooth.GetPairedDevicesAsync().ConfigureAwait(true);

			// The status is the typed half of "empty list plus a reason" and is only meaningful
			// once the list has been read, so it is taken straight after the call.
			ReplaceDevices(paired, DescribeDeviceList(bluetooth.LastPairedDeviceStatus));
		}
		catch (Exception exception)
		{
			// The transport already turns a missing permission into an empty list, so anything that
			// still escapes is unexpected - and taking the screen down over a device list is worse
			// than showing the message.
			ReplaceDevices([], $"Не вдалося прочитати список пристроїв: {exception.Message}");
		}
		finally
		{
			IsRefreshingDevices = false;
		}
	}

	/// <summary>Opens the link and runs the handshake; the log fills while this runs.</summary>
	[RelayCommand(CanExecute = nameof(CanConnect))]
	async Task ConnectAsync(CancellationToken cancellationToken)
	{
		// A fresh attempt gets a fresh log and a fresh summary: two handshakes in one list is how a
		// demo ends up showing the previous car's protocol.
		ClearLog();
		handshakeSteps.Clear();
		HasResult = false;
		PermissionHint = string.Empty;
		CanOpenSettings = false;

		// Null in demo mode, and null for Bluetooth means "let the factory keep its selection" -
		// which is why nothing is overwritten with a blank address here.
		var address = TransportKind == ObdTransportKind.Bluetooth ? SelectedDevice?.Address : null;

		try
		{
			await session.ConnectAsync(TransportKind, address, cancellationToken).ConfigureAwait(true);
		}
		catch (OperationCanceledException)
		{
			StatusMessage = "Спробу підключення скасовано.";
		}
		catch (Exception exception)
		{
			StatusMessage = "Не вдалося підключитись.";
			StatusDetail = exception.Message;
		}

		// The session raises StateChanged for the outcome, but a connect that threw before any
		// transition would otherwise leave the screen describing the previous state.
		ApplyState(session.State);
	}

	bool CanConnect() =>
		State is ObdSessionState.Disconnected or ObdSessionState.Failed or ObdSessionState.PermissionDenied
		&& (TransportKind == ObdTransportKind.Demo || SelectedDevice is not null);

	/// <summary>Closes the link. Never throws, so there is nothing to catch around it.</summary>
	[RelayCommand(CanExecute = nameof(CanDisconnect))]
	async Task DisconnectAsync()
	{
		await session.DisconnectAsync().ConfigureAwait(true);
		ApplyState(session.State);
	}

	bool CanDisconnect() => State is ObdSessionState.Connected or ObdSessionState.Reconnecting;

	/// <summary>
	/// Asks for the Bluetooth permission again, which is the only useful answer to PermissionDenied.
	/// </summary>
	/// <remarks>
	/// Never in demo mode. The replay has no radio behind it, and on an emulator without a Bluetooth
	/// stack a prompt the user cannot satisfy would block the one path that does work.
	/// </remarks>
	[RelayCommand]
	async Task GrantPermissionAsync()
	{
		if (TransportKind != ObdTransportKind.Bluetooth)
		{
			return;
		}

		if (!await EnsureBluetoothPermissionAsync().ConfigureAwait(true))
		{
			return;
		}

		// The session stays in PermissionDenied until the next connect, but the screen must move on
		// straight away: this mirror is view state, and the session overwrites it on its next event.
		if (State == ObdSessionState.PermissionDenied)
		{
			ApplyState(ObdSessionState.Disconnected);
			StatusMessage = "Дозвіл надано. Оберіть адаптер і натисніть «Підключитись».";
		}

		await RefreshDevicesAsync().ConfigureAwait(true);
	}

	/// <summary>Opens this app's page in the Android settings, after a permanent refusal.</summary>
	[RelayCommand]
	void OpenSystemSettings()
	{
		try
		{
			AppInfo.Current.ShowSettingsUI();
		}
		catch (Exception exception)
		{
			// Nothing here is worth a crash: the user can still reach the settings by hand.
			PermissionHint = $"Не вдалося відкрити налаштування: {exception.Message}";
		}
	}

	/// <summary>Runs <paramref name="action"/> on the UI thread, inline when already there.</summary>
	/// <remarks>
	/// Session events arrive on the connect task, on the reconnect loop and on the transport's read
	/// loop. Touching an ObservableCollection from any of them throws on Android, so every handler
	/// in this class goes through here. Inline when already on the main thread keeps the ordering of
	/// a command's own updates intact instead of pushing them behind the next frame.
	/// </remarks>
	static void RunOnUi(Action action)
	{
		if (MainThread.IsMainThread)
		{
			action();
		}
		else
		{
			MainThread.BeginInvokeOnMainThread(action);
		}
	}

	static string CaptionFor(ObdSessionState state) => state switch
	{
		ObdSessionState.Connecting => "Підключення…",
		ObdSessionState.Initialising => "Ініціалізація адаптера…",
		ObdSessionState.Connected => "Підключено",
		ObdSessionState.Reconnecting => "Відновлення звʼязку…",
		ObdSessionState.Failed => "Помилка підключення",
		ObdSessionState.PermissionDenied => "Потрібен дозвіл",
		_ => "Немає підключення",
	};

	static string AdviceFor(ObdSessionState state) => state switch
	{
		ObdSessionState.Connecting => "Відкриваємо канал до адаптера.",
		ObdSessionState.Initialising => "Виконуємо послідовність AT-команд: ATZ … 0100.",
		ObdSessionState.Connected => "Адаптер відповідає, автомобіль на звʼязку.",
		ObdSessionState.Reconnecting => "Звʼязок обірвався, повторюємо спробу.",
		ObdSessionState.Failed => "Перевірте запалювання та спарення адаптера, потім спробуйте ще раз.",
		ObdSessionState.PermissionDenied => "CarDoc не має дозволу на Bluetooth.",
		_ => "Оберіть джерело даних і натисніть «Підключитись».",
	};

	static string DescribeDeviceList(BluetoothDeviceListStatus status) => status switch
	{
		BluetoothDeviceListStatus.NoAdapter => "У цьому пристрої немає Bluetooth.",
		BluetoothDeviceListStatus.AdapterDisabled => "Bluetooth вимкнено. Увімкніть його в налаштуваннях Android.",
		BluetoothDeviceListStatus.PermissionDenied =>
			"Немає дозволу на Bluetooth, тому список спарених пристроїв недоступний.",
		BluetoothDeviceListStatus.Ok => "Жодного спареного пристрою не знайдено.",
		_ => "Список ще не прочитано.",
	};

	/// <summary>True when the handshake forced ATSPn from a stored profile instead of arming ATSP0.</summary>
	static bool WasProtocolForced(IEnumerable<InitializationStep> steps) => steps.Any(step =>
		step.Command.StartsWith("ATSP", StringComparison.OrdinalIgnoreCase)
		&& !step.Command.Equals("ATSP0", StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// Pulls the volts out of an ATRV answer such as "12.4V".
	/// </summary>
	/// <remarks>
	/// The adapter always uses a dot as the decimal separator whatever locale the phone is in, hence
	/// the invariant culture. The answer may still carry a command echo, so the first real number
	/// wins. This is the ONLY source of battery voltage on this car: PID 42 is not supported.
	/// </remarks>
	static double? ParseVoltage(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return null;
		}

		var tokens = raw.Split(
			[' ', '\t', '\r', '\n', '>'],
			StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

		foreach (var token in tokens)
		{
			var candidate = token.TrimEnd('V', 'v');
			if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out var volts)
				&& volts > 0d)
			{
				return volts;
			}
		}

		return null;
	}

	void OnSessionStateChanged(object? sender, ObdSessionState state) => RunOnUi(() => ApplyState(state));

	void OnInitializationProgress(object? sender, InitializationStep step) => RunOnUi(() => AppendStep(step));

	/// <summary>Mirrors a session state onto the screen and refreshes what depends on it.</summary>
	void ApplyState(ObdSessionState state)
	{
		if (state is ObdSessionState.Connecting or ObdSessionState.Reconnecting)
		{
			// A new handshake is starting: the old steps must not feed the next summary.
			handshakeSteps.Clear();
			HasResult = false;
			if (Log.Count > 0)
			{
				// A reconnect appends to the same log rather than wiping it: the steps that led up
				// to the drop are exactly what a bug report needs. The marker keeps the runs apart.
				Log.Add(AtLogEntry.Marker("— нова спроба —"));
				NotifyLogDerived();
			}
		}

		State = state;
		StateCaption = CaptionFor(state);
		StatusMessage = AdviceFor(state);
		StatusDetail = session.StatusMessage ?? string.Empty;
		NotifyStateDerived();

		if (state == ObdSessionState.Connected)
		{
			BuildResultSummary();
		}
	}

	/// <summary>Appends one AT step to the live log and keeps it bounded.</summary>
	void AppendStep(InitializationStep step)
	{
		handshakeSteps.Add(step);
		Log.Add(AtLogEntry.FromStep(step));
		while (Log.Count > maxLogEntries)
		{
			Log.RemoveAt(0);
		}

		NotifyLogDerived();
	}

	void NotifyLogDerived()
	{
		OnPropertyChanged(nameof(HasLog));
		OnPropertyChanged(nameof(IsLogEmpty));
	}

	/// <summary>
	/// Fills the result panel from the steps the log already collected.
	/// </summary>
	/// <remarks>
	/// The protocol and the ATZ banner come from the session, which is authoritative; the rest is
	/// derived from the steps, because the session exposes no InitializationResult. A page opened
	/// on an already connected session therefore shows the protocol and the firmware but no
	/// timings - it never saw the handshake - which is honest and beats inventing numbers.
	/// </remarks>
	void BuildResultSummary()
	{
		ProtocolName = session.Protocol.ToHumanName();
		AdapterFirmware = session.AdapterIdentifier ?? "невідомо";

		if (handshakeSteps.Count == 0)
		{
			ProtocolTakenFromProfile = false;
			BatteryVoltageText = "—";
			AverageResponseText = "—";
			SlowestStepText = string.Empty;
			HasResult = true;
			return;
		}

		ProtocolTakenFromProfile = WasProtocolForced(handshakeSteps);

		var voltageStep = handshakeSteps.LastOrDefault(step =>
			step.Command.Equals("ATRV", StringComparison.OrdinalIgnoreCase));
		var volts = ParseVoltage(voltageStep?.Response);
		BatteryVoltageText = volts is null
			? "—"
			: $"{volts.Value.ToString("F1", CultureInfo.InvariantCulture)} В";

		var average = handshakeSteps.Average(step => step.Duration.TotalMilliseconds);
		AverageResponseText = $"{average.ToString("F0", CultureInfo.InvariantCulture)} мс";

		// Worth its own line: on a cold auto-detecting start the whole SEARCHING... wait is billed
		// to 0100, and an average alone makes that look like a slow adapter.
		var slowest = handshakeSteps.MaxBy(step => step.Duration.TotalMilliseconds);
		SlowestStepText = slowest is null
			? string.Empty
			: $"{slowest.Command} — {slowest.Duration.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} мс";

		HasResult = true;
	}

	/// <summary>Swaps the device list and the sentence that explains it, keeping a valid selection.</summary>
	void ReplaceDevices(IReadOnlyList<BluetoothDeviceInfo> devices, string message)
	{
		Devices.Clear();
		foreach (var device in devices)
		{
			Devices.Add(device);
		}

		DeviceListMessage = devices.Count == 0 ? message : string.Empty;

		// The ADDRESS is the identity: a refresh hands out new records for the same adapters, so a
		// reference comparison would silently drop the user's choice on every refresh.
		var keep = SelectedDevice is null
			? null
			: devices.FirstOrDefault(device =>
				string.Equals(device.Address, SelectedDevice.Address, StringComparison.OrdinalIgnoreCase));

		// One obvious candidate and nothing chosen yet: choose it. The bench phone is also paired
		// with a headset and a watch, so this only fires when exactly one device looks like an
		// adapter - guessing between two of them would connect to the wrong one.
		var candidates = devices.Where(device => device.IsObdCandidate).ToList();
		BluetoothDeviceInfo? onlyCandidate = candidates.Count == 1 ? candidates[0] : null;
		SelectedDevice = keep ?? onlyCandidate;

		OnPropertyChanged(nameof(HasDevices));
		OnPropertyChanged(nameof(ShowDeviceEmptyState));
	}

	partial void OnStateChanged(ObdSessionState value) => NotifyStateDerived();

	partial void OnTransportKindChanged(ObdTransportKind value)
	{
		OnPropertyChanged(nameof(IsDemoSelected));
		OnPropertyChanged(nameof(IsRealAdapterSelected));
		OnPropertyChanged(nameof(IsDeviceSectionVisible));
		OnPropertyChanged(nameof(IsDemoInfoVisible));

		// Switching to the real adapter should show the bond list immediately; switching to the demo
		// clears it. Neither prompts for a permission - see RefreshDevicesAsync.
		// Only once the page is live: the constructor sets this property too, and a container that
		// resolves a view model must not start a binder call to the Bluetooth service while doing
		// it. Activate() does the first read. The discard is explicit because CS4014 is an error.
		if (subscribed)
		{
			_ = RefreshDevicesCommand.ExecuteAsync(null);
		}
	}

	/// <summary>
	/// Raises the computed properties that hang off <see cref="State"/>.
	/// </summary>
	/// <remarks>
	/// Ten [NotifyPropertyChangedFor] attributes on one property is unreadable, and every one of
	/// these really does change whenever the state does - including the two that decide which of the
	/// connect and disconnect buttons is on screen.
	/// </remarks>
	void NotifyStateDerived()
	{
		OnPropertyChanged(nameof(IsConnected));
		OnPropertyChanged(nameof(IsBusy));
		OnPropertyChanged(nameof(IsFailed));
		OnPropertyChanged(nameof(IsPermissionDenied));
		OnPropertyChanged(nameof(IsIdle));
		OnPropertyChanged(nameof(IsDeviceSectionVisible));
		OnPropertyChanged(nameof(IsDemoInfoVisible));
		OnPropertyChanged(nameof(IsResultVisible));
		OnPropertyChanged(nameof(IsConnectVisible));
		OnPropertyChanged(nameof(IsDisconnectVisible));
	}
	/// <summary>True when a previous run died and left a trace behind.</summary>
	[ObservableProperty]
	public partial bool HasCrashReport { get; set; }

	/// <summary>First lines of that trace, enough to recognise the failure at a glance.</summary>
	[ObservableProperty]
	public partial string CrashReportPreview { get; set; } = string.Empty;

	/// <summary>
	/// Looks for a crash left by a previous run. Called when the screen appears.
	/// </summary>
	/// <remarks>
	/// The connection screen is where this belongs: it is the first thing opened after a restart,
	/// and a crash almost always happened while talking to the adapter.
	/// </remarks>
	public void CheckForCrashReport()
	{
		if (!CrashLog.Exists)
		{
			HasCrashReport = false;
			CrashReportPreview = string.Empty;
			return;
		}

		var text = CrashLog.Read();
		if (string.IsNullOrWhiteSpace(text))
		{
			HasCrashReport = false;
			return;
		}

		// A stack trace is long and a card is small; the exception line is what identifies it.
		var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
		CrashReportPreview = string.Join('\n', lines.Take(8)).Trim();
		HasCrashReport = true;
	}

	/// <summary>Hands the whole file to the share sheet, so it can be sent from the car.</summary>
	[RelayCommand]
	async Task ShareCrashReportAsync()
	{
		try
		{
			await Share.Default.RequestAsync(new ShareFileRequest
			{
				Title = "Журнал збою CarDoc",
				File = new ShareFile(CrashLog.Path),
			}).ConfigureAwait(true);
		}
		catch (Exception exception)
		{
			// Sharing is a convenience; failing at it must not cost the user the connection screen.
			CrashReportPreview = $"Не вдалося поділитися файлом: {exception.Message}";
		}
	}

	/// <summary>Drops the file once it has been read or sent.</summary>
	[RelayCommand]
	void DismissCrashReport()
	{
		CrashLog.Clear();
		HasCrashReport = false;
		CrashReportPreview = string.Empty;
	}

}
