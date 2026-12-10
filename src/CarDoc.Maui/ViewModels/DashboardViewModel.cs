using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CarDoc.Core.Obd;
using CarDoc.Core.Oem;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// The main dashboard: four large gauges, a flow of smaller tiles and an honest refresh readout.
/// </summary>
/// <remarks>
/// The screen is COMPOSED from what the car answered, never from a fixed list. After the handshake
/// <see cref="IObdSession.SupportedPids"/> holds the mode 01 bitmaps, and every gauge and tile is
/// built against that set; anything the car does not have is rendered with the words "недоступно на
/// цьому авто" and the reason, and is never drawn as an empty box. The bench Renault Grand Espace
/// IV, for example, has no 2F (fuel level), no 42 (module voltage), no 5C (oil temperature) and no
/// 5E (fuel rate), so those four appear in the excluded section rather than as four blank tiles.
/// Battery voltage is still on the dashboard, but it comes from the adapter's own ATRV rather than
/// from PID 42, and it says so.
/// <para>
/// Everything the session raises arrives on the polling loop's thread, so every collection and
/// property update in here is marshalled onto the main thread first. The subscriptions are taken in
/// <see cref="Activate"/> and dropped in <see cref="Deactivate"/>: the session is a process-wide
/// singleton and a handler left on it would keep this view model, its page and every control on it
/// alive for the rest of the app's life.
/// </para>
/// <para>
/// Polling deliberately does NOT stop when the page disappears. The link and the loop belong to the
/// session and to the Android foreground service, which is the whole reason a phone can sit locked
/// on a windscreen mount and still be logging.
/// </para>
/// </remarks>
public partial class DashboardViewModel : ObservableObject
{
	/// <summary>Standard live data; the mode whose support bitmaps the dashboard is built from.</summary>
	const byte liveDataMode = 0x01;

	/// <summary>Mass air flow, the parameter a fuel rate is derived from when 5E is missing.</summary>
	const byte mafPid = 0x10;

	/// <summary>Measured engine fuel rate. Absent on the bench car, hence the derived tile.</summary>
	const byte fuelRatePid = 0x5E;

	/// <summary>
	/// Diesel / direct injection fuel rail pressure.
	/// </summary>
	/// <remarks>
	/// Used as the fuel type hint for the derived consumption figure: a car that answers 0123 runs
	/// common rail direct injection, which on everything this app will meet means a diesel. PID 51
	/// (fuel type) would be the proper answer, but the bench Espace does not support it either.
	/// </remarks>
	const byte dieselRailPressurePid = 0x23;

	const string notReadYet = "—";

	const string unavailableReason = "недоступно на цьому авто";

	const string notInBitmaps = "немає в бітових картах 01xx цього авто";

	const string refusedByEcu = "ЕБК відповів «не підтримується»";

	const string waitingForLink = "очікування зв'язку з авто";

	/// <summary>Which parameter goes on which dial, in reading order, top left to bottom right.</summary>
	static readonly byte[] gaugePids = [0x0C, 0x0D, 0x05, 0x04];

	/// <summary>
	/// The parameters a driver expects under the dials, in the order they are worth reading.
	/// </summary>
	/// <remarks>
	/// A wish list, not a promise: each entry becomes a live tile when the car supports it and an
	/// explicit "недоступно" entry when it does not. Any further PID the car DOES support is
	/// appended after these, so the screen never hides something the car offers.
	/// </remarks>
	static readonly byte[] tileWishlist =
	[
		0x0F, 0x0B, 0x11, 0x10, 0x23, 0x2F, 0x5C, 0x5E, 0x42, 0x01, 0x21,
	];

	/// <summary>Selectable delays between polling cycles, in milliseconds. 200 ms is the default.</summary>
	static readonly int[] pollIntervalChoicesMs = [0, 100, 200, 500, 1000];

	/// <summary>How often the adapter is asked for its supply voltage while the dashboard is open.</summary>
	static readonly TimeSpan batteryVoltagePeriod = TimeSpan.FromSeconds(5);

	static readonly TimeSpan batteryVoltageTimeout = TimeSpan.FromSeconds(3);

	/// <summary>
	/// How often the manufacturer dials are re-read. Each read is an addressed sequence that holds
	/// the adapter for about 0.9 s, so the mode 01 dials slow down by roughly a fifth while it runs.
	/// </summary>
	static readonly TimeSpan oemGaugePeriod = TimeSpan.FromSeconds(5);

	readonly IObdSession session;
	readonly IPidCatalog pidCatalog;
	readonly ILiveDataPoller poller;
	readonly IOemParameterProvider oemParameters;
	readonly IUdsClient uds;

	/// <summary>The manufacturer dials and the catalog entries they are read from, in the same order.</summary>
	readonly List<(OemPidDefinition Definition, GaugeViewModel Gauge)> oemGauges = [];

	/// <summary>Which car <see cref="oemGauges"/> was built for: VIN and make, joined.</summary>
	string? oemGaugesBuiltFor;

	readonly Dictionary<string, GaugeViewModel> gaugesByCommand = new(StringComparer.Ordinal);
	readonly Dictionary<string, ParameterTileViewModel> tilesByCommand = new(StringComparer.Ordinal);

	/// <summary>The supported set the current layout was built from; rebuilt only when it changes.</summary>
	string layoutSignature = string.Empty;

	bool isActive;

	/// <summary>0 while no ATRV read is in flight, 1 while one is. Touched with Interlocked only.</summary>
	int voltageReadGate;

	long nextVoltageReadAtMs;

	ParameterTileViewModel? voltageTile;

	ParameterTileViewModel? derivedFuelTile;

	/// <summary>Air / fuel ratio used by the derived consumption figure; diesel or petrol.</summary>
	double derivedFuelAirFuelRatio = FuelChemistry.PetrolAirFuelRatio;

	double derivedFuelDensity = FuelChemistry.PetrolDensityGramsPerLitre;

	/// <param name="session">The process-wide link to the adapter. The only way to the car.</param>
	/// <param name="pidCatalog">Turns PID numbers from the bitmaps into decodable definitions.</param>
	/// <param name="poller">
	/// The same singleton loop the session drives. Injected because the poll INTERVAL is a dashboard
	/// setting and <see cref="IObdSession"/> deliberately does not expose one.
	/// </param>
	/// <param name="oemParameters">The catalog entries marked for a dial, e.g. the Lancer X CVT oil.</param>
	/// <param name="uds">Reads those entries: they live outside mode 01, at their own module's address.</param>
	public DashboardViewModel(
		IObdSession session,
		IPidCatalog pidCatalog,
		ILiveDataPoller poller,
		IOemParameterProvider oemParameters,
		IUdsClient uds)
	{
		ArgumentNullException.ThrowIfNull(session);
		ArgumentNullException.ThrowIfNull(pidCatalog);
		ArgumentNullException.ThrowIfNull(poller);
		ArgumentNullException.ThrowIfNull(oemParameters);
		ArgumentNullException.ThrowIfNull(uds);

		this.session = session;
		this.pidCatalog = pidCatalog;
		this.poller = poller;
		this.oemParameters = oemParameters;
		this.uds = uds;

		PollIntervalLabels = [.. pollIntervalChoicesMs.Select(DescribeInterval)];

		// Start from whatever the loop is really doing rather than from a wish, so the picker never
		// lies about the cadence on a session that is already running.
		SelectedPollIntervalIndex = NearestIntervalIndex(poller.Interval);

		RefreshRateText = "0.0";
		ConnectionStateText = Describe(session.State);
		StatusDetailText = session.StatusMessage;
		CycleSummaryText = string.Empty;
		ExcludedSummaryText = string.Empty;
	}

	/// <summary>The four dials, always present and always in the same order.</summary>
	public ObservableCollection<GaugeViewModel> Gauges { get; } = [];

	/// <summary>Dials from the manufacturer catalog, under the four; empty on a car that has none.</summary>
	public ObservableCollection<GaugeViewModel> OemGauges { get; } = [];

	[ObservableProperty]
	public partial bool HasOemGauges { get; set; }

	/// <summary>Engine speed, PID 0C - the top-left dial.</summary>
	/// <remarks>
	/// The four dials are bound BY NAME rather than through an ItemsSource, because each one has a
	/// fixed place in the 2x2 grid and a templated list cannot express "this cell, that parameter".
	/// Each is null until the supported-PID map has been read, and a binding to a null source simply
	/// renders nothing - which is the behaviour we want while the car has not answered yet.
	/// Lookup goes through <see cref="gaugesByCommand"/> so the key is the same CommandHex the
	/// polling loop uses, and the dial can never end up pointing at a different PID than it labels.
	/// </remarks>
	public GaugeViewModel? RpmGauge => FindGauge(0x0C);

	/// <summary>Vehicle speed, PID 0D.</summary>
	public GaugeViewModel? SpeedGauge => FindGauge(0x0D);

	/// <summary>Engine coolant temperature, PID 05.</summary>
	public GaugeViewModel? CoolantGauge => FindGauge(0x05);

	/// <summary>Calculated engine load, PID 04.</summary>
	public GaugeViewModel? LoadGauge => FindGauge(0x04);

	GaugeViewModel? FindGauge(byte pid) =>
		gaugesByCommand.TryGetValue($"{liveDataMode:X2}{pid:X2}", out var gauge) ? gauge : null;

	/// <summary>Tells XAML the four named dials now point at freshly built gauges.</summary>
	void NotifyNamedGaugesChanged()
	{
		OnPropertyChanged(nameof(RpmGauge));
		OnPropertyChanged(nameof(SpeedGauge));
		OnPropertyChanged(nameof(CoolantGauge));
		OnPropertyChanged(nameof(LoadGauge));
	}

	/// <summary>The smaller readouts, one per parameter this car actually has.</summary>
	public ObservableCollection<ParameterTileViewModel> Tiles { get; } = [];

	/// <summary>Parameters the dashboard wanted but this car does not offer, each with its reason.</summary>
	public ObservableCollection<ParameterTileViewModel> ExcludedTiles { get; } = [];

	/// <summary>Labels for the poll interval picker; the index maps into the millisecond table.</summary>
	public string[] PollIntervalLabels { get; }

	[ObservableProperty]
	public partial string ConnectionStateText { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasStatusDetail))]
	public partial string? StatusDetailText { get; set; }

	/// <summary>Whether there is a detail line worth showing. XAML cannot test a string itself.</summary>
	public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetailText);

	/// <summary>The MEASURED full-cycle rate, not the configured one. An ELM327 is slow; say so.</summary>
	[ObservableProperty]
	public partial string RefreshRateText { get; set; }

	[ObservableProperty]
	public partial string CycleSummaryText { get; set; }

	[ObservableProperty]
	public partial string ExcludedSummaryText { get; set; }

	[ObservableProperty]
	public partial bool HasExcludedTiles { get; set; }

	[ObservableProperty]
	public partial bool HasTiles { get; set; }

	/// <summary>Index into <see cref="PollIntervalLabels"/>. Writing it retunes the running loop.</summary>
	[ObservableProperty]
	public partial int SelectedPollIntervalIndex { get; set; }

	/// <summary>
	/// Subscribes, seeds the screen from the session's snapshot and makes sure the loop is running.
	/// </summary>
	/// <remarks>
	/// Seeding matters: at ~56 ms per request a dozen parameters take the better part of a second to
	/// come round, and a dashboard that showed nothing for that long on every navigation would look
	/// broken. <see cref="IObdSession.LatestReadings"/> is exactly the snapshot that avoids it.
	/// </remarks>
	public void Activate()
	{
		if (isActive)
		{
			return;
		}

		isActive = true;
		session.StateChanged += OnSessionStateChanged;
		session.ReadingReceived += OnReadingReceived;
		poller.PidDropped += OnPidDropped;

		ApplySessionState();
		RebuildLayout(force: true);
		SeedFromSnapshot();

		// Explicit discard: the page must be on screen before the adapter is talked to, and
		// EnsurePollingAsync reports its own failures through StatusDetailText rather than throwing.
		_ = EnsurePollingAsync();

		// Unlike mode 01, these reads are the dashboard's own: they stop when it is not on screen.
		_ = ReadOemGaugesCommand.ExecuteAsync(null);
	}

	/// <summary>
	/// Drops every subscription. Polling is left running on purpose - it belongs to the session.
	/// </summary>
	public void Deactivate()
	{
		if (!isActive)
		{
			return;
		}

		isActive = false;
		session.StateChanged -= OnSessionStateChanged;
		session.ReadingReceived -= OnReadingReceived;
		poller.PidDropped -= OnPidDropped;

		ReadOemGaugesCommand.Cancel();
	}

	/// <summary>
	/// Reads the manufacturer dials every <see cref="oemGaugePeriod"/> while the dashboard is open.
	/// </summary>
	/// <remarks>
	/// Started from <see cref="Activate"/> on the main thread and never ConfigureAwait(false), so every
	/// continuation, and with it every collection and dial update, stays on that thread. A command
	/// rather than a hand-held token source, so <see cref="Deactivate"/> can cancel it the way the
	/// other screens cancel theirs.
	/// </remarks>
	[RelayCommand]
	async Task ReadOemGaugesAsync(CancellationToken cancellationToken)
	{
		try
		{
			using var timer = new PeriodicTimer(oemGaugePeriod);
			do
			{
				if (session.State != ObdSessionState.Connected)
				{
					continue;
				}

				// The car is only known after the handshake, and a reconnect may bring a different one.
				var profile = session.Profile;
				var car = $"{profile?.Vin}|{profile?.Make}";
				if (car != oemGaugesBuiltFor)
				{
					await BuildOemGaugesAsync(profile?.Vin, profile?.Make, cancellationToken);
					oemGaugesBuiltFor = car;
				}

				foreach (var (definition, gauge) in oemGauges)
				{
					await ReadOemGaugeAsync(definition, gauge, cancellationToken);
				}
			}
			while (await timer.WaitForNextTickAsync(cancellationToken));
		}
		catch (OperationCanceledException)
		{
			// The dashboard was left; the next Activate starts a fresh loop.
		}
		catch (Exception exception)
		{
			// The dials stop moving, which is visible; taking the dashboard down with them is not needed.
			Debug.WriteLine($"DashboardViewModel: the manufacturer dials stopped: {exception.Message}");
		}
	}

	async Task BuildOemGaugesAsync(string? vin, string? make, CancellationToken cancellationToken)
	{
		var definitions = await oemParameters.GetForVehicleAsync(vin, make, cancellationToken);

		oemGauges.Clear();
		OemGauges.Clear();
		foreach (var definition in definitions)
		{
			if (definition is not { Dashboard: true, Decoder: { } decode })
			{
				continue;
			}

			// GaugeViewModel scales and colours a dial from a PidDefinition, so the catalog entry is
			// dressed as one. Pid 0: it is not an OBD-II PID, and nothing looks this dial up by it.
			var gauge = new GaugeViewModel(new PidDefinition
			{
				Mode = definition.Service,
				Pid = 0,
				Name = definition.Name,
				ShortName = definition.ShortName ?? definition.Name,
				Unit = definition.Unit,
				ByteCount = definition.ByteCount,
				Decode = decode,
				Min = definition.Min,
				Max = definition.Max,
				WarningHigh = definition.WarningHigh,
				CriticalHigh = definition.CriticalHigh,
				Category = definition.Category,
			});

			oemGauges.Add((definition, gauge));
			OemGauges.Add(gauge);
		}

		HasOemGauges = OemGauges.Count > 0;
	}

	async Task ReadOemGaugeAsync(OemPidDefinition definition, GaugeViewModel gauge, CancellationToken cancellationToken)
	{
		try
		{
			var result = await uds.ReadByIdentifierAsync(
				definition.EcuHeader,
				definition.Service,
				ObdResponseParser.ParseHexBytes(definition.PidHex),
				cancellationToken);

			if (result.IsSuccess)
			{
				gauge.Show(definition.Decoder!(result.Data));
				return;
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			// A short payload or a dropped link: the same as no answer, handled below.
			Debug.WriteLine($"DashboardViewModel: reading {definition.Id} failed: {exception.Message}");
		}

		// One missed read keeps the last needle; only a dial that never had one says why it is empty.
		if (!gauge.HasValue)
		{
			gauge.MarkUnavailable("блок не відповідає на запит");
		}
	}

	/// <summary>Human wording for a session state, in the language the screen is written in.</summary>
	static string Describe(ObdSessionState state) => state switch
	{
		ObdSessionState.Disconnected => "Немає зв'язку з адаптером",
		ObdSessionState.Connecting => "Підключення до адаптера…",
		ObdSessionState.Initialising => "Ініціалізація ELM327…",
		ObdSessionState.Connected => "На зв'язку з авто",
		ObdSessionState.Reconnecting => "Відновлення зв'язку…",
		ObdSessionState.Failed => "Збій з'єднання",
		ObdSessionState.PermissionDenied => "Немає дозволу на Bluetooth",
		_ => "Невідомий стан",
	};

	static string DescribeInterval(int milliseconds) =>
		milliseconds == 0
			? "якнайшвидше"
			: string.Create(CultureInfo.InvariantCulture, $"{milliseconds} мс");

	/// <summary>The option closest to an interval the loop already has, so the picker tells the truth.</summary>
	static int NearestIntervalIndex(TimeSpan interval)
	{
		var target = interval.TotalMilliseconds;
		var best = 0;
		for (var index = 1; index < pollIntervalChoicesMs.Length; index++)
		{
			if (Math.Abs(pollIntervalChoicesMs[index] - target) < Math.Abs(pollIntervalChoicesMs[best] - target))
			{
				best = index;
			}
		}

		return best;
	}

	partial void OnSelectedPollIntervalIndexChanged(int value)
	{
		if (value < 0 || value >= pollIntervalChoicesMs.Length)
		{
			return;
		}

		// The loop reads Interval between cycles, so this takes effect on the next one without
		// restarting anything - and without ever asking the adapter for more than it can answer.
		poller.Interval = TimeSpan.FromMilliseconds(pollIntervalChoicesMs[value]);
		UpdateRateReadout();
	}

	bool CanReload() => session.State == ObdSessionState.Connected;

	/// <summary>Rebuilds the screen from the car's current support set and restarts the loop.</summary>
	[RelayCommand(CanExecute = nameof(CanReload))]
	async Task ReloadAsync()
	{
		RebuildLayout(force: true);
		SeedFromSnapshot();
		await EnsurePollingAsync().ConfigureAwait(true);
	}

	async Task EnsurePollingAsync()
	{
		if (session.State != ObdSessionState.Connected)
		{
			return;
		}

		var pids = PolledDefinitions();
		if (pids.Count == 0)
		{
			return;
		}

		try
		{
			// CancellationToken.None, not a page token: the token bounds THIS call only, and the
			// loop it starts has to outlive the page that asked for it.
			await session.StartPollingAsync(pids, CancellationToken.None).ConfigureAwait(true);
		}
		catch (ObjectDisposedException)
		{
			// Must come FIRST: ObjectDisposedException derives from InvalidOperationException, so
			// the broader clause below would swallow it and the narrower one would be unreachable.
			// The app is shutting down; nothing left to poll and nothing worth reporting.
		}
		catch (InvalidOperationException ex)
		{
			// The link went away between the state check and the call - a normal race in a car.
			StatusDetailText = ex.Message;
		}

		UpdateRateReadout();
	}

	/// <summary>Exactly what the loop should ask for: the live dials plus the live tiles, deduplicated.</summary>
	IReadOnlyList<PidDefinition> PolledDefinitions()
	{
		var seen = new HashSet<string>(StringComparer.Ordinal);
		var pids = new List<PidDefinition>();

		foreach (var gauge in Gauges.Where(static gauge => gauge.IsLive))
		{
			if (seen.Add(gauge.Definition.CommandHex))
			{
				pids.Add(gauge.Definition);
			}
		}

		foreach (var tile in Tiles.Where(static tile => tile.IsPolled))
		{
			if (seen.Add(tile.Definition.CommandHex))
			{
				pids.Add(tile.Definition);
			}
		}

		return pids;
	}

	void OnSessionStateChanged(object? sender, ObdSessionState state) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			if (!isActive)
			{
				return;
			}

			ApplySessionState();

			// A fresh handshake brings a fresh set of bitmaps, so the screen is recomposed from it.
			RebuildLayout(force: false);
			SeedFromSnapshot();

			if (state == ObdSessionState.Connected)
			{
				// Explicit discard: a state change is not a place to block, and the method reports
				// its own failures.
				_ = EnsurePollingAsync();
			}
		});

	void OnReadingReceived(object? sender, PidReading reading) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			if (isActive)
			{
				ApplyReading(reading);
			}
		});

	void OnPidDropped(object? sender, PidDefinition definition) =>
		MainThread.BeginInvokeOnMainThread(() =>
		{
			if (isActive)
			{
				Exclude(definition, refusedByEcu);
			}
		});

	void ApplySessionState()
	{
		ConnectionStateText = Describe(session.State);
		StatusDetailText = session.StatusMessage;
		ReloadCommand.NotifyCanExecuteChanged();
		UpdateRateReadout();
	}

	/// <summary>
	/// Builds the dials, the tiles and the excluded list from the car's own mode 01 bitmaps.
	/// </summary>
	/// <param name="force">Rebuild even when the supported set has not changed.</param>
	void RebuildLayout(bool force)
	{
		var supportedPids = session.SupportedPids;
		var signature = string.Join(',', supportedPids.Select(static pid => pid.ToString("X2", CultureInfo.InvariantCulture)));
		if (!force && string.Equals(signature, layoutSignature, StringComparison.Ordinal))
		{
			return;
		}

		layoutSignature = signature;

		// Empty until the handshake has read the bitmaps. That is "we do not know yet", which is a
		// different statement from "this car does not have it" and is worded differently below.
		var supported = new HashSet<byte>(supportedPids);
		var known = supported.Count > 0;

		gaugesByCommand.Clear();
		tilesByCommand.Clear();
		Gauges.Clear();
		Tiles.Clear();
		ExcludedTiles.Clear();
		voltageTile = null;
		derivedFuelTile = null;

		foreach (var pid in gaugePids)
		{
			if (!pidCatalog.TryGet(liveDataMode, pid, out var definition))
			{
				continue;
			}

			var gauge = new GaugeViewModel(definition);
			if (!known)
			{
				gauge.MarkUnavailable(waitingForLink);
			}
			else if (!supported.Contains(pid))
			{
				gauge.MarkUnavailable($"{unavailableReason} ({notInBitmaps})");
			}

			Gauges.Add(gauge);
			gaugesByCommand[definition.CommandHex] = gauge;
		}

		// The named dials resolve through gaugesByCommand, so they only change when it does.
		NotifyNamedGaugesChanged();

		BuildAdapterVoltageTile();

		var placed = new HashSet<byte>(gaugePids);
		foreach (var pid in tileWishlist)
		{
			placed.Add(pid);
			AddWishlistTile(pid, supported, known);
		}

		// Anything else the car offered and we can decode. The rule is "compose from what the car
		// supports", so a parameter outside the wish list is still worth a tile.
		foreach (var definition in pidCatalog.Resolve(supportedPids))
		{
			if (!placed.Add(definition.Pid))
			{
				continue;
			}

			AddLiveTile(new ParameterTileViewModel(definition, definition.ShortName, note: null));
		}

		BuildDerivedFuelTile(supported, known);

		HasTiles = Tiles.Count > 0;
		UpdateExcludedSummary();
	}

	void AddWishlistTile(byte pid, HashSet<byte> supported, bool known)
	{
		if (!pidCatalog.TryGet(liveDataMode, pid, out var definition))
		{
			return;
		}

		if (supported.Contains(pid))
		{
			AddLiveTile(new ParameterTileViewModel(definition, definition.ShortName, note: null));
			return;
		}

		// Never a blank box: either we do not know yet, or this car genuinely does not have it.
		var tile = new ParameterTileViewModel(definition, definition.ShortName, note: null);
		tile.MarkUnavailable(
			known ? unavailableReason : waitingForLink,
			string.Create(CultureInfo.InvariantCulture, $"PID {definition.Pid:X2} · {(known ? notInBitmaps : waitingForLink)}"));
		ExcludedTiles.Add(tile);
	}

	void AddLiveTile(ParameterTileViewModel tile)
	{
		Tiles.Add(tile);
		tilesByCommand[tile.Definition.CommandHex] = tile;
	}

	/// <summary>
	/// Battery voltage, measured by the ADAPTER on its own supply pin.
	/// </summary>
	/// <remarks>
	/// ATRV, never PID 42: the bench Espace does not support 0142 at all, yet the voltage is one of
	/// the few numbers worth glancing at before a cold start. The thresholds still come from the
	/// catalog's 0142 definition, so the healthy band is written down in exactly one place.
	/// </remarks>
	void BuildAdapterVoltageTile()
	{
		if (!pidCatalog.TryGet(liveDataMode, 0x42, out var definition))
		{
			return;
		}

		voltageTile = new ParameterTileViewModel(definition, "Напруга (адаптер)", "з ATRV адаптера, не PID 42")
		{
			IsPolled = false,
		};

		AddLiveTile(voltageTile);

		// The voltage tile is keyed by its own caption, not by 0142: the catalog definition is
		// borrowed for its unit and thresholds only, and 0142 itself may well be excluded below.
		tilesByCommand.Remove(definition.CommandHex);
		nextVoltageReadAtMs = 0L;
	}

	/// <summary>
	/// Instantaneous consumption: measured when the car has 5E, otherwise derived from MAF.
	/// </summary>
	/// <remarks>
	/// A derived number and a measured one are not the same thing, so the derived tile is labelled
	/// as calculated and carries the assumption it was calculated under. On a diesel running lean -
	/// which is most of the time - a stoichiometric estimate is an upper bound, not a measurement.
	/// </remarks>
	void BuildDerivedFuelTile(HashSet<byte> supported, bool known)
	{
		if (!known || supported.Contains(fuelRatePid) || !supported.Contains(mafPid))
		{
			return;
		}

		if (!pidCatalog.TryGet(liveDataMode, fuelRatePid, out var definition))
		{
			return;
		}

		var diesel = supported.Contains(dieselRailPressurePid);
		derivedFuelAirFuelRatio = diesel ? FuelChemistry.DieselAirFuelRatio : FuelChemistry.PetrolAirFuelRatio;
		derivedFuelDensity = diesel ? FuelChemistry.DieselDensityGramsPerLitre : FuelChemistry.PetrolDensityGramsPerLitre;

		derivedFuelTile = new ParameterTileViewModel(
			definition,
			"Витрата (розрах.)",
			diesel
				? "розрахунок із MAF, стехіометрія дизеля — не виміряне значення"
				: "розрахунок із MAF, стехіометрія бензину — не виміряне значення")
		{
			IsPolled = false,
		};

		AddLiveTile(derivedFuelTile);
		tilesByCommand.Remove(definition.CommandHex);
	}

	/// <summary>Fills the screen from the session's live snapshot so it is never blank on appearing.</summary>
	void SeedFromSnapshot()
	{
		foreach (var reading in session.LatestReadings.Values)
		{
			ApplyReading(reading);
		}

		foreach (var definition in session.UnsupportedPids)
		{
			Exclude(definition, refusedByEcu);
		}

		UpdateRateReadout();
	}

	void ApplyReading(PidReading reading)
	{
		var key = reading.Definition.CommandHex;

		if (gaugesByCommand.TryGetValue(key, out var gauge))
		{
			gauge.Apply(reading);
		}

		if (tilesByCommand.TryGetValue(key, out var tile))
		{
			tile.Apply(reading);
		}

		if (derivedFuelTile is not null && reading.Definition.Pid == mafPid && reading.Definition.Mode == liveDataMode)
		{
			ApplyDerivedFuel(reading);
		}

		if (!reading.IsSupported)
		{
			Exclude(reading.Definition, refusedByEcu);
		}

		UpdateRateReadout();
		MaybeReadAdapterVoltage();
	}

	/// <summary>
	/// Litres per hour from grams of air per second, through the stoichiometric ratio and density.
	/// </summary>
	void ApplyDerivedFuel(PidReading reading)
	{
		if (derivedFuelTile is null)
		{
			return;
		}

		if (reading.Value is not { } massAirFlow)
		{
			return;
		}

		var fuelGramsPerSecond = massAirFlow / derivedFuelAirFuelRatio;
		derivedFuelTile.SetValue(fuelGramsPerSecond * 3600d / derivedFuelDensity);
	}

	/// <summary>Moves a parameter out of the live flow once the car has refused it for good.</summary>
	void Exclude(PidDefinition definition, string note)
	{
		var key = definition.CommandHex;
		if (!tilesByCommand.TryGetValue(key, out var tile))
		{
			// It may be a dial rather than a tile; a dial keeps its slot and says so in place.
			if (gaugesByCommand.TryGetValue(key, out var gauge))
			{
				gauge.MarkUnavailable($"{unavailableReason} ({note})");
			}

			return;
		}

		tilesByCommand.Remove(key);
		Tiles.Remove(tile);
		tile.MarkUnavailable(
			unavailableReason,
			string.Create(CultureInfo.InvariantCulture, $"PID {definition.Pid:X2} · {note}"));
		ExcludedTiles.Add(tile);

		HasTiles = Tiles.Count > 0;
		UpdateExcludedSummary();
	}

	void UpdateExcludedSummary()
	{
		HasExcludedTiles = ExcludedTiles.Count > 0;
		ExcludedSummaryText = HasExcludedTiles
			? string.Create(
				CultureInfo.InvariantCulture,
				$"Виключено {ExcludedTiles.Count}: {string.Join(", ", ExcludedTiles.Select(static tile => tile.Definition.Pid.ToString("X2", CultureInfo.InvariantCulture)))}")
			: string.Empty;
	}

	/// <summary>
	/// Publishes the MEASURED cycle rate and what it is made of.
	/// </summary>
	/// <remarks>
	/// Not the configured interval and not a wish: the ELM327 needs roughly 56 ms per request, so a
	/// dozen parameters simply cannot refresh faster than two or three times a second, and the
	/// number on screen is there to say so rather than to flatter the app.
	/// </remarks>
	void UpdateRateReadout()
	{
		var hz = session.RefreshRateHz;
		RefreshRateText = hz.ToString("0.0", CultureInfo.InvariantCulture);

		var polled = poller.Subscriptions.Count;
		if (polled == 0)
		{
			CycleSummaryText = "опитування зупинено";
			return;
		}

		CycleSummaryText = hz > 0d
			? string.Create(CultureInfo.InvariantCulture, $"{polled} PID у циклі · ≈{polled / hz:0.00} с/цикл")
			: string.Create(CultureInfo.InvariantCulture, $"{polled} PID у циклі");
	}

	/// <summary>Asks the adapter for its supply voltage, at most once every few seconds.</summary>
	/// <remarks>
	/// Rate limited on purpose. ATRV is one more round trip on a half-duplex link, so asking on
	/// every reading would measurably slow the dials down to show a number that moves once a minute.
	/// </remarks>
	void MaybeReadAdapterVoltage()
	{
		if (voltageTile is null || session.State != ObdSessionState.Connected)
		{
			return;
		}

		if (Environment.TickCount64 < nextVoltageReadAtMs)
		{
			return;
		}

		if (Interlocked.CompareExchange(ref voltageReadGate, 1, 0) != 0)
		{
			return;
		}

		// Explicit discard: this rides alongside the polling loop and reports through the tile.
		_ = ReadAdapterVoltageAsync();
	}

	async Task ReadAdapterVoltageAsync()
	{
		try
		{
			var connection = session.Connection;
			if (connection is null || !connection.IsConnected)
			{
				return;
			}

			// The connection serialises every exchange behind its own gate, so this cannot interleave
			// with a PID read; the timeout is here so a dead adapter cannot pin the gate either.
			using var deadline = new CancellationTokenSource(batteryVoltageTimeout);
			var volts = await connection.ReadBatteryVoltageAsync(deadline.Token).ConfigureAwait(false);

			MainThread.BeginInvokeOnMainThread(() =>
			{
				if (voltageTile is null)
				{
					return;
				}

				if (volts is { } value)
				{
					voltageTile.SetValue(value);
				}
			});
		}
		catch (OperationCanceledException)
		{
			// The adapter did not answer in time. The tile keeps its last honest number.
		}
		catch (Exception ex)
		{
			Debug.WriteLine($"CarDoc: ATRV read failed: {ex.Message}");
		}
		finally
		{
			nextVoltageReadAtMs = Environment.TickCount64 + (long)batteryVoltagePeriod.TotalMilliseconds;
			Interlocked.Exchange(ref voltageReadGate, 0);
		}
	}
}

/// <summary>
/// Constants behind the derived consumption figure.
/// </summary>
/// <remarks>
/// Stoichiometric air / fuel ratios and fuel densities at 15 °C. They are an approximation by
/// nature: a real engine runs lean or rich around these numbers, and a diesel runs far lean of them
/// at anything below full load. That is precisely why a value computed from them is labelled as
/// calculated on screen instead of being passed off as a measurement.
/// </remarks>
static class FuelChemistry
{
	public const double DieselAirFuelRatio = 14.5d;

	public const double DieselDensityGramsPerLitre = 832d;

	public const double PetrolAirFuelRatio = 14.7d;

	public const double PetrolDensityGramsPerLitre = 745d;
}

/// <summary>One dial on the dashboard, scaled and coloured by its own parameter definition.</summary>
public partial class GaugeViewModel : ObservableObject
{
	public GaugeViewModel(PidDefinition definition)
	{
		ArgumentNullException.ThrowIfNull(definition);

		Definition = definition;
		Min = definition.Min;
		Max = DialMaximum(definition);
		Value = definition.Min;
	}

	public PidDefinition Definition { get; }

	public string Caption => Definition.ShortName;

	public string Unit => Definition.Unit;

	public double Min { get; }

	/// <summary>
	/// The top of the DIAL, which is not the top of the PID's range.
	/// </summary>
	/// <remarks>
	/// PID 0C can encode 16383.75 rpm and no engine will ever see a tenth of that; a dial scaled to
	/// the encoding would park the needle in the first sliver of the arc all day. The scale is
	/// therefore derived from the parameter's own alarm levels - a little above the redline - and
	/// clamped to what the PID can actually report.
	/// </remarks>
	public double Max { get; }

	public double? WarningThreshold => Definition.WarningHigh;

	public double? CriticalThreshold => Definition.CriticalHigh;

	[ObservableProperty]
	public partial double Value { get; set; }

	[ObservableProperty]
	public partial bool HasValue { get; set; }

	/// <summary>Null while the dial is live; otherwise the reason there is no needle to watch.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsLive))]
	[NotifyPropertyChangedFor(nameof(IsUnavailable))]
	public partial string? StateText { get; set; }

	public bool IsLive => StateText is null;

	public bool IsUnavailable => StateText is not null;

	public void Apply(PidReading reading)
	{
		ArgumentNullException.ThrowIfNull(reading);

		if (!reading.IsSupported)
		{
			StateText = "недоступно на цьому авто (ЕБК відповів «не підтримується»)";
			HasValue = false;
			return;
		}

		if (reading.Value is not { } value)
		{
			// A dropped frame is not a reason to blank a dial; the last good number stays put.
			return;
		}

		Show(value);
	}

	/// <summary>Puts a reading on the dial, clearing any earlier reason it had none.</summary>
	public void Show(double value)
	{
		StateText = null;
		Value = value;
		HasValue = true;
	}

	public void MarkUnavailable(string reason)
	{
		StateText = reason;
		HasValue = false;
	}

	/// <summary>Rounds a redline up to the next tidy scale mark, then clamps it to the PID's range.</summary>
	static double DialMaximum(PidDefinition definition)
	{
		var headroom = definition.CriticalHigh ?? definition.WarningHigh;
		if (headroom is not { } limit || limit <= definition.Min)
		{
			return definition.Max;
		}

		var target = definition.CriticalHigh is not null ? limit * 1.08d : limit * 1.25d;
		var step = Math.Pow(10d, Math.Floor(Math.Log10(target))) / 10d;
		var rounded = step > 0d ? Math.Ceiling(target / step) * step : target;
		return Math.Min(rounded, definition.Max);
	}
}

/// <summary>One small readout under the dials, live or explicitly unavailable.</summary>
public partial class ParameterTileViewModel : ObservableObject
{
	/// <summary>At most one decimal: enough resolution for every dashboard parameter, no noise.</summary>
	const string valueFormat = "0.#";

	const string notReadYet = "—";

	/// <param name="definition">Supplies the unit and, through Evaluate, the zone. Never a threshold here.</param>
	/// <param name="caption">Usually the definition's short name; overridden for derived tiles.</param>
	/// <param name="note">Small print, e.g. that the number was calculated rather than measured.</param>
	public ParameterTileViewModel(PidDefinition definition, string caption, string? note)
	{
		ArgumentNullException.ThrowIfNull(definition);
		ArgumentException.ThrowIfNullOrWhiteSpace(caption);

		Definition = definition;
		Caption = caption;
		Note = note;
		ValueText = notReadYet;
	}

	public PidDefinition Definition { get; }

	public string Caption { get; }

	public string Unit => Definition.Unit;

	/// <summary>
	/// False for a tile that is fed from somewhere other than the polling loop.
	/// </summary>
	/// <remarks>
	/// The adapter voltage comes from ATRV and the derived consumption rides on the MAF reading, so
	/// neither belongs in the set of PIDs the loop is told to request.
	/// </remarks>
	public bool IsPolled { get; init; } = true;

	[ObservableProperty]
	public partial string ValueText { get; set; }

	/// <summary>Straight from <c>PidDefinition.Evaluate</c>; the tile paints it and nothing more.</summary>
	[ObservableProperty]
	public partial ValueZone Zone { get; set; }

	[ObservableProperty]
	public partial bool IsAvailable { get; set; } = true;

	[ObservableProperty]
	public partial string? Reason { get; set; }

	[ObservableProperty]
	public partial string? Note { get; set; }

	public void Apply(PidReading reading)
	{
		ArgumentNullException.ThrowIfNull(reading);

		if (reading.Value is { } value)
		{
			SetValue(value);
		}

		// A failed read keeps the previous number: one lost frame on a half-duplex link says nothing
		// about the parameter, and a tile that blanked on every hiccup would be unreadable in a car.
	}

	public void SetValue(double value)
	{
		ValueText = value.ToString(valueFormat, CultureInfo.InvariantCulture);
		Zone = Definition.Evaluate(value);
		IsAvailable = true;
		Reason = null;
	}

	public void MarkUnavailable(string reason, string note)
	{
		IsAvailable = false;
		Reason = reason;
		Note = note;
		ValueText = notReadYet;
		Zone = ValueZone.Normal;
	}
}