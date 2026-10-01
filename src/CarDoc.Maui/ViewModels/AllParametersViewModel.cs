using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CarDoc.Core.Obd;
using CarDoc.Core.Pids;
using CarDoc.Core.Services;
using CarDoc.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CarDoc.ViewModels;

/// <summary>
/// Whether the CAR supports a parameter, as opposed to whether this app can decode it.
/// </summary>
/// <remarks>
/// Three states and not a bool on purpose. "Not scanned yet" and "the car says no" look identical
/// on a blank tile, and the difference is the whole point of this screen: the bench Espace answers
/// NO DATA to 2F, 42, 5C and 5E, and a 0 in those rows would be an invented number.
/// </remarks>
public enum AllParametersAvailability
{
    /// <summary>The support bitmaps have not been read (or we are offline). Show nothing, promise nothing.</summary>
    Unknown,

    /// <summary>The car listed this PID in a mode 01 bitmap, or actually answered it.</summary>
    Supported,

    /// <summary>The bitmap left it out, or the poller dropped it after repeated refusals.</summary>
    Unsupported,
}

/// <summary>
/// "Everything the car can give": the whole decodable catalog, grouped by category, with the
/// car's own support map applied and a per-row switch into and out of the polling loop.
/// </summary>
/// <remarks>
/// The screen exists because the dashboard deliberately shows six tiles. This one shows all 44
/// catalog parameters, says for each of them whether THIS car has it, and lets the user pay for
/// extra live values with refresh rate - which is why the measured rate and the per-request cost
/// are on screen next to the toggles rather than buried in a settings page.
/// Every session event arrives on the poller's worker thread, so every handler here hops to the
/// main thread before it touches an observable property or the groups collection.
/// </remarks>
public partial class AllParametersViewModel : ObservableObject
{
    /// <summary>Mode 01. The only mode this catalog decodes and the only one with support bitmaps.</summary>
    const byte liveDataMode = 0x01;

    /// <summary>
    /// Measured on the bench: the FNIRSI ELM327 v1.5 turns one request around in about 56 ms.
    /// </summary>
    /// <remarks>
    /// Used ONLY to predict what a given selection will cost before the loop has measured itself.
    /// The number actually shown once polling runs is <see cref="IObdSession.RefreshRateHz"/>, which
    /// is measured; this constant never overrides it.
    /// </remarks>
    const double millisecondsPerRequest = 56d;

    /// <summary>The placeholder that stands where a value would be. Never a zero.</summary>
    const string noValue = "—";

    /// <summary>The VIN ObdSession stores for a car that does not report one.</summary>
    const string unknownVin = "UNKNOWN-VEHICLE";

    /// <summary>The order the groups appear in, and the only place that order is decided.</summary>
    static readonly PidCategory[] categoryOrder =
    [
        PidCategory.Engine,
        PidCategory.FuelSystem,
        PidCategory.AirAndEmissions,
        PidCategory.Temperatures,
        PidCategory.Transmission,
        PidCategory.Other,
    ];

    /// <summary>A bitmap walk is four requests plus the adapter's own latency; 20 s is generous.</summary>
    static readonly TimeSpan scanTimeout = TimeSpan.FromSeconds(20);

    /// <summary>One PID, one round trip. Anything past this is a dead link, not a slow ECU.</summary>
    static readonly TimeSpan singleReadTimeout = TimeSpan.FromSeconds(5);

    readonly IObdSession session;
    readonly IPidCatalog catalog;
    readonly IObdConnection connection;
    readonly ILiveDataPoller poller;
    readonly IShare share;
    readonly IFileSystem fileSystem;
    readonly TimeProvider clock;

    /// <summary>Every catalog row, in catalog order. The groups are views over this list.</summary>
    readonly List<AllParametersRowViewModel> rows = [];

    readonly Dictionary<string, AllParametersRowViewModel> rowsByCommand =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True between Appearing and Disappearing, i.e. while our handlers are attached.</summary>
    bool isActive;

    public AllParametersViewModel(
        IObdSession session,
        IPidCatalog catalog,
        IObdConnection connection,
        ILiveDataPoller poller,
        IShare? share = null,
        IFileSystem? fileSystem = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(poller);

        this.session = session;
        this.catalog = catalog;
        this.connection = connection;
        this.poller = poller;

        // Optional so the view model can be newed up in a test without a MAUI host; in the app the
        // container hands the real ones over (or these statics, which are the same objects).
        this.share = share ?? Share.Default;
        this.fileSystem = fileSystem ?? FileSystem.Current;
        this.clock = clock ?? TimeProvider.System;

        SearchText = string.Empty;
        StatusMessage = "Готово до сканування.";
        ConnectionText = "Немає підключення";
        RefreshRateText = noValue;
        CostText = string.Empty;
        SupportSummary = string.Empty;
    }

    /// <summary>The filtered, grouped rows bound to the CollectionView.</summary>
    public ObservableCollection<AllParametersGroup> Groups { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    public partial bool IsScanning { get; set; }

    /// <summary>0..1 for the progress bar shown while the support map is being read.</summary>
    [ObservableProperty]
    public partial double ScanProgress { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCsvCommand))]
    public partial bool IsExporting { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    public partial string ConnectionText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisconnected))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; }

    [ObservableProperty]
    public partial bool SupportedOnly { get; set; }

    /// <summary>Measured full-cycle rate, formatted, or an em dash when nothing is polled.</summary>
    [ObservableProperty]
    public partial string RefreshRateText { get; set; }

    /// <summary>What the current selection costs, in plain Ukrainian.</summary>
    [ObservableProperty]
    public partial string CostText { get; set; }

    [ObservableProperty]
    public partial string SupportSummary { get; set; }

    [ObservableProperty]
    public partial int PolledCount { get; set; }

    [ObservableProperty]
    public partial int VisibleCount { get; set; }

    /// <summary>Inverse of <see cref="IsConnected"/>, so the offline banner needs no converter.</summary>
    public bool IsDisconnected => !IsConnected;

    /// <summary>Attaches the session handlers and runs the entry scan. Called from OnAppearing.</summary>
    [RelayCommand]
    async Task AppearingAsync()
    {
        Activate();
        if (!IsScanning)
        {
            await RunScanAsync();
        }
    }

    /// <summary>Detaches every handler. Called from OnDisappearing.</summary>
    /// <remarks>
    /// Not optional: the session is a process-wide singleton, so a handler left behind would keep
    /// this view model - and the page holding it - alive for as long as the app runs, and would go
    /// on marshalling readings to a page nobody is looking at.
    /// </remarks>
    [RelayCommand]
    void Disappearing() => Deactivate();

    [RelayCommand(CanExecute = nameof(CanScan))]
    Task ScanAsync() => RunScanAsync();

    bool CanScan() => !IsScanning;

    [RelayCommand(CanExecute = nameof(CanExport))]
    async Task ExportCsvAsync()
    {
        IsExporting = true;
        try
        {
            var now = clock.GetLocalNow();
            var path = Path.Combine(fileSystem.CacheDirectory, BuildFileName(now));

            // Deliberately no ConfigureAwait(false) anywhere in this method: the command starts on
            // the UI thread and every line below writes an observable property, so the continuation
            // has to come back to it. Share.RequestAsync needs the main thread on Android as well.
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            await File.WriteAllTextAsync(path, BuildCsv(now), encoding);

            await share.RequestAsync(new ShareFileRequest
            {
                Title = "Параметри CarDoc",
                File = new ShareFile(path),
            });

            StatusMessage = $"Експортовано: {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Експорт не вдався: {ex.Message}";
        }
        finally
        {
            IsExporting = false;
        }
    }

    bool CanExport() => !IsExporting && rows.Count > 0;

    /// <summary>Adds or removes one parameter from the loop, through the session that owns it.</summary>
    /// <remarks>
    /// The poller has Subscribe/Unsubscribe, which would be cheaper, but the SESSION keeps the set
    /// it must restore after a reconnect. Going through StartPollingAsync therefore costs one loop
    /// restart and buys a selection that survives the adapter browning out at cranking.
    /// </remarks>
    internal async Task TogglePollingAsync(AllParametersRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (session.State != ObdSessionState.Connected)
        {
            StatusMessage = "Немає зв'язку з авто: опитування недоступне.";
            return;
        }

        var wanted = new List<PidDefinition>(poller.Subscriptions);
        var index = wanted.FindIndex(existing =>
            string.Equals(existing.CommandHex, row.CommandHex, StringComparison.OrdinalIgnoreCase));

        if (index >= 0)
        {
            wanted.RemoveAt(index);
        }
        else
        {
            wanted.Add(row.Definition);
        }

        try
        {
            if (wanted.Count == 0)
            {
                await session.StopPollingAsync();
            }
            else
            {
                await session.StartPollingAsync(wanted, CancellationToken.None);
            }

            StatusMessage = index >= 0
                ? $"{row.Definition.ShortName} прибрано з циклу."
                : $"{row.Definition.ShortName} додано в цикл.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Не вдалося змінити цикл опитування: {ex.Message}";
        }

        SyncPolledFlags();
        UpdateRates();
    }

    /// <summary>Reads one parameter once, for rows the user has not put into the loop.</summary>
    internal async Task ReadOnceAsync(AllParametersRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        if (session.State != ObdSessionState.Connected)
        {
            StatusMessage = "Немає зв'язку з авто: читання недоступне.";
            return;
        }

        row.IsReading = true;
        try
        {
            using var timeout = new CancellationTokenSource(singleReadTimeout);
            var reading = await connection.ReadPidAsync(row.Definition, timeout.Token);

            // Already on the UI thread: this call chain started from a command, not from the loop.
            ApplyReading(reading);
            StatusMessage = $"{row.Definition.ShortName}: зчитано.";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = $"{row.Definition.ShortName}: адаптер не відповів вчасно.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{row.Definition.ShortName}: {ex.Message}";
        }
        finally
        {
            row.IsReading = false;
        }
    }

    void Activate()
    {
        if (isActive)
        {
            return;
        }

        isActive = true;
        session.StateChanged += OnSessionStateChanged;
        session.ReadingReceived += OnReadingReceived;
        poller.PidDropped += OnPidDropped;

        EnsureRows();
        SyncSessionState();
        SeedFromSnapshot();
        SyncPolledFlags();
        UpdateRates();
        RebuildGroups();
    }

    void Deactivate()
    {
        if (!isActive)
        {
            return;
        }

        isActive = false;
        session.StateChanged -= OnSessionStateChanged;
        session.ReadingReceived -= OnReadingReceived;
        poller.PidDropped -= OnPidDropped;
    }

    async Task RunScanAsync()
    {
        IsScanning = true;
        ScanProgress = 0.1d;
        StatusMessage = "Читаємо карту підтримуваних параметрів…";

        try
        {
            EnsureRows();
            ScanProgress = 0.25d;

            // The session already walked the bitmaps during the handshake; re-walking them here is
            // still the honest thing to do, because the user may have opened this screen minutes
            // later and a reconnect may have happened in between. The walk itself belongs to
            // IObdConnection.ReadSupportedPidsAsync - the "next range" bit rule is subtle enough
            // that a second implementation of it would eventually disagree with the first.
            IReadOnlyList<byte> supported = session.SupportedPids;
            if (session.State == ObdSessionState.Connected)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(scanTimeout);
                    var scanned = await connection.ReadSupportedPidsAsync(liveDataMode, timeout.Token);
                    if (scanned.Count > 0)
                    {
                        supported = scanned;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Not fatal: the handshake's own map is still the best answer we have.
                    StatusMessage = $"Сканування не завершилось ({ex.Message}); показано карту з підключення.";
                }
            }

            ScanProgress = 0.7d;
            ApplySupport(supported);
            ScanProgress = 0.9d;

            SyncPolledFlags();
            RebuildGroups();
            ScanProgress = 1d;

            var supportedCount = rows.Count(row => row.Availability == AllParametersAvailability.Supported);
            SupportSummary = supported.Count == 0
                ? $"Карта не прочитана · {rows.Count} параметрів у каталозі"
                : $"Підтримує {supportedCount} з {rows.Count} параметрів каталогу";

            if (supported.Count > 0)
            {
                StatusMessage = "Карту підтримуваних параметрів прочитано.";
            }
            else if (session.State != ObdSessionState.Connected)
            {
                StatusMessage = "Немає підключення: підтримка параметрів невідома.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Сканування перервано за часом очікування.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Сканування не вдалося: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            UpdateRates();
        }
    }

    void EnsureRows()
    {
        if (rows.Count > 0)
        {
            return;
        }

        foreach (var definition in catalog.All.Where(definition => definition.Mode == liveDataMode))
        {
            var row = new AllParametersRowViewModel(this, definition);
            rows.Add(row);
            rowsByCommand[definition.CommandHex] = row;
        }

        ExportCsvCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Fills the rows from the session's live snapshot so the screen never opens blank.</summary>
    void SeedFromSnapshot()
    {
        var now = clock.GetLocalNow();
        foreach (var reading in session.LatestReadings.Values)
        {
            if (rowsByCommand.TryGetValue(reading.Definition.CommandHex, out var row))
            {
                row.Apply(reading, now);
            }
        }
    }

    /// <summary>
    /// Marries the two answers to "does this car have it": the bitmaps and the wire.
    /// </summary>
    /// <remarks>
    /// The wire wins. On the bench Espace the bitmaps 98 3B 80 11 / A0 01 80 00 are honest, but a
    /// PID the poller had to drop after three refusals is a fact, and a bitmap bit is a claim.
    /// </remarks>
    void ApplySupport(IReadOnlyList<byte> supported)
    {
        var claimed = new HashSet<byte>(supported);
        var refused = new HashSet<string>(
            session.UnsupportedPids.Select(definition => definition.CommandHex),
            StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var availability = refused.Contains(row.CommandHex)
                ? AllParametersAvailability.Unsupported
                : claimed.Count == 0
                    ? AllParametersAvailability.Unknown
                    : claimed.Contains(row.Definition.Pid)
                        ? AllParametersAvailability.Supported
                        : AllParametersAvailability.Unsupported;

            row.ApplyAvailability(availability);
        }
    }

    void SyncPolledFlags()
    {
        var subscribed = new HashSet<string>(
            poller.Subscriptions.Select(definition => definition.CommandHex),
            StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            row.IsPolled = subscribed.Contains(row.CommandHex);
        }

        PolledCount = subscribed.Count;
    }

    void SyncSessionState()
    {
        var state = session.State;
        IsConnected = state == ObdSessionState.Connected;

        var name = state switch
        {
            ObdSessionState.Disconnected => "Немає підключення",
            ObdSessionState.Connecting => "Підключення…",
            ObdSessionState.Initialising => "Ініціалізація адаптера…",
            ObdSessionState.Connected => "На зв'язку",
            ObdSessionState.Reconnecting => "Відновлення зв'язку…",
            ObdSessionState.Failed => "Помилка зв'язку",
            ObdSessionState.PermissionDenied => "Немає дозволу Bluetooth",
            _ => "Невідомий стан",
        };

        ConnectionText = session.StatusMessage is { Length: > 0 } detail
            ? $"{name} · {detail}"
            : name;

        foreach (var row in rows)
        {
            row.HostStateChanged();
        }
    }

    /// <summary>Recomputes the two numbers that make the cost of the selection visible.</summary>
    void UpdateRates()
    {
        var polled = poller.Subscriptions.Count;
        PolledCount = polled;

        var measured = session.RefreshRateHz;
        RefreshRateText = measured > 0.05d
            ? measured.ToString("F1", CultureInfo.InvariantCulture)
            : noValue;

        if (polled == 0)
        {
            CostText = "Цикл порожній. Кожен доданий параметр — це ще один запит по ~56 мс: "
                + "адаптер напівдуплексний, тому чим більше параметрів, тим нижча частота.";
            return;
        }

        var expected = 1000d / (polled * millisecondsPerRequest);
        CostText = $"{polled} × ~56 мс ≈ {expected.ToString("F1", CultureInfo.InvariantCulture)} Гц "
            + "повного циклу. Кожен новий параметр знижує частоту оновлення.";
    }

    void RebuildGroups()
    {
        var visible = rows.Where(Matches).ToList();

        Groups.Clear();
        foreach (var category in categoryOrder)
        {
            var items = visible.Where(row => row.Definition.Category == category).ToList();
            if (items.Count == 0)
            {
                continue;
            }

            var supported = items.Count(row => row.Availability == AllParametersAvailability.Supported);
            Groups.Add(new AllParametersGroup(CategoryTitle(category), $"{supported}/{items.Count}", items));
        }

        VisibleCount = visible.Count;
    }

    bool Matches(AllParametersRowViewModel row)
    {
        if (SupportedOnly && row.Availability == AllParametersAvailability.Unsupported)
        {
            return false;
        }

        var term = SearchText?.Trim();
        if (string.IsNullOrEmpty(term))
        {
            return true;
        }

        return row.Definition.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || row.Definition.ShortName.Contains(term, StringComparison.OrdinalIgnoreCase)
            || row.CommandHex.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    void ApplyReading(PidReading reading)
    {
        if (rowsByCommand.TryGetValue(reading.Definition.CommandHex, out var row))
        {
            row.Apply(reading, clock.GetLocalNow());
        }

        UpdateRates();
    }

    partial void OnSearchTextChanged(string value) => RebuildGroups();

    partial void OnSupportedOnlyChanged(bool value) => RebuildGroups();

    // ---- Session events: every one of these arrives on a worker thread --------------------

    void OnSessionStateChanged(object? sender, ObdSessionState state) =>
        MainThread.BeginInvokeOnMainThread(SyncSessionState);

    void OnReadingReceived(object? sender, PidReading reading) =>
        MainThread.BeginInvokeOnMainThread(() => ApplyReading(reading));

    void OnPidDropped(object? sender, PidDefinition definition) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (rowsByCommand.TryGetValue(definition.CommandHex, out var row))
            {
                row.ApplyAvailability(AllParametersAvailability.Unsupported);
            }

            SyncPolledFlags();
            UpdateRates();
            RebuildGroups();
        });

    // ---- CSV ------------------------------------------------------------------------------

    string BuildFileName(DateTimeOffset now)
    {
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var vin = session.Profile?.Vin;
        if (string.IsNullOrWhiteSpace(vin) || string.Equals(vin, unknownVin, StringComparison.OrdinalIgnoreCase))
        {
            return $"cardoc-parameters-{stamp}.csv";
        }

        var safe = new string([.. vin.Where(static character => char.IsAsciiLetterOrDigit(character))]);
        return safe.Length == 0
            ? $"cardoc-parameters-{stamp}.csv"
            : $"cardoc-parameters-{safe}-{stamp}.csv";
    }

    string BuildCsv(DateTimeOffset now)
    {
        var builder = new StringBuilder();
        builder.AppendLine("pid,назва,сирі байти,значення,одиниця,доступність,час");

        foreach (var row in rows)
        {
            builder.Append(Escape(row.CommandHex)).Append(',')
                .Append(Escape(row.Definition.Name)).Append(',')
                .Append(Escape(row.RawText)).Append(',')
                .Append(Escape(row.ValueForCsv)).Append(',')
                .Append(Escape(row.Definition.Unit)).Append(',')
                .Append(Escape(AvailabilityForCsv(row.Availability))).Append(',')
                .Append(Escape(row.UpdatedAt?.ToString("O", CultureInfo.InvariantCulture)
                    ?? now.ToString("O", CultureInfo.InvariantCulture)))
                .AppendLine();
        }

        return builder.ToString();
    }

    static string AvailabilityForCsv(AllParametersAvailability availability) => availability switch
    {
        AllParametersAvailability.Supported => "підтримується",
        AllParametersAvailability.Unsupported => "не підтримується",
        _ => "невідомо",
    };

    /// <summary>RFC 4180 quoting. A Ukrainian name with a comma in it must not split a column.</summary>
    static string Escape(string? field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        return field.AsSpan().IndexOfAny(",\"\r\n") >= 0
            ? string.Concat("\"", field.Replace("\"", "\"\"", StringComparison.Ordinal), "\"")
            : field;
    }

    static string CategoryTitle(PidCategory category) => category switch
    {
        PidCategory.Engine => "Двигун",
        PidCategory.FuelSystem => "Паливна система",
        PidCategory.AirAndEmissions => "Повітря та викиди",
        PidCategory.Temperatures => "Температури",
        PidCategory.Transmission => "Трансмісія",
        _ => "Інше",
    };
}

/// <summary>One catalog parameter as the list shows it.</summary>
/// <remarks>
/// The row owns its own two commands instead of reaching for the page's view model through a
/// RelativeSource binding: the toggle and the one-shot read both need the session, and a row that
/// asks its owner keeps the XAML to a plain <c>{Binding TogglePollingCommand}</c>.
/// </remarks>
public partial class AllParametersRowViewModel : ObservableObject
{
    const string noValue = "—";

    readonly AllParametersViewModel owner;

    public AllParametersRowViewModel(AllParametersViewModel owner, PidDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(definition);

        this.owner = owner;
        Definition = definition;

        ValueText = noValue;
        RawText = string.Empty;
        HexText = definition.CommandHex;
        StateText = "підтримка невідома";
    }

    public PidDefinition Definition { get; }

    /// <summary>"010C" - exactly what you would type into a terminal.</summary>
    public string CommandHex => Definition.CommandHex;

    public string Name => Definition.Name;

    public string Unit => Definition.Unit;

    /// <summary>When the value below was last refreshed; null while the row has never been read.</summary>
    public DateTimeOffset? UpdatedAt { get; private set; }

    [ObservableProperty]
    public partial string ValueText { get; set; }

    /// <summary>The stripped payload as hex, e.g. "6A". Empty until the car has answered.</summary>
    [ObservableProperty]
    public partial string RawText { get; set; }

    /// <summary>The PID and, once we have it, the raw answer: "0105 → 6A".</summary>
    [ObservableProperty]
    public partial string HexText { get; set; }

    [ObservableProperty]
    public partial string StateText { get; set; }

    [ObservableProperty]
    public partial bool HasValue { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWarning))]
    [NotifyPropertyChangedFor(nameof(IsCritical))]
    public partial ValueZone Zone { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupported))]
    [NotifyCanExecuteChangedFor(nameof(TogglePollingCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReadOnceCommand))]
    public partial AllParametersAvailability Availability { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    [NotifyCanExecuteChangedFor(nameof(ReadOnceCommand))]
    public partial bool IsPolled { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePollingCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReadOnceCommand))]
    public partial bool IsReading { get; set; }

    public bool IsWarning => Zone == ValueZone.Warning;

    public bool IsCritical => Zone == ValueZone.Critical;

    public bool IsUnsupported => Availability == AllParametersAvailability.Unsupported;

    public string ToggleText => IsPolled ? "З циклу" : "У цикл";

    /// <summary>The decoded value for the export, invariant and without a unit.</summary>
    public string ValueForCsv { get; private set; } = string.Empty;

    [RelayCommand(CanExecute = nameof(CanTogglePolling))]
    Task TogglePollingAsync() => owner.TogglePollingAsync(this);

    bool CanTogglePolling() => !IsReading && !IsUnsupported && owner.IsConnected;

    [RelayCommand(CanExecute = nameof(CanReadOnce))]
    Task ReadOnceAsync() => owner.ReadOnceAsync(this);

    /// <summary>
    /// A one-shot read is offered exactly for what the loop is not already doing.
    /// </summary>
    bool CanReadOnce() => !IsReading && !IsPolled && !IsUnsupported && owner.IsConnected;

    /// <summary>Folds one measurement into the row. Main thread only.</summary>
    internal void Apply(PidReading reading, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(reading);

        RawText = FormatBytes(reading.RawBytes);
        HexText = RawText.Length == 0 ? CommandHex : $"{CommandHex} → {RawText}";

        if (!reading.IsSupported)
        {
            // The car was asked and said no. Blank it rather than leave a stale number that now
            // pretends to be live, and never substitute a zero.
            Availability = AllParametersAvailability.Unsupported;
            HasValue = false;
            ValueText = noValue;
            ValueForCsv = string.Empty;
            Zone = ValueZone.Normal;
            StateText = "немає на цьому авто";
            UpdatedAt = timestamp;
            return;
        }

        if (reading.Value is { } value)
        {
            Availability = AllParametersAvailability.Supported;
            HasValue = true;
            ValueText = FormatValue(Definition, value);
            ValueForCsv = value.ToString("0.###", CultureInfo.InvariantCulture);
            Zone = reading.Zone;
            StateText = $"оновлено {timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
            UpdatedAt = timestamp;
            return;
        }

        // A failed exchange proves nothing about support, so availability is left alone and the
        // previous value stays on screen with an explicit note that it is not fresh.
        StateText = reading.Error is { Length: > 0 } error
            ? $"помилка читання: {error}"
            : "помилка читання";
    }

    /// <summary>Applies the support map. Main thread only.</summary>
    internal void ApplyAvailability(AllParametersAvailability availability)
    {
        Availability = availability;

        if (availability == AllParametersAvailability.Unsupported)
        {
            HasValue = false;
            ValueText = noValue;
            ValueForCsv = string.Empty;
            Zone = ValueZone.Normal;
            StateText = "немає на цьому авто";
            return;
        }

        if (!HasValue)
        {
            StateText = availability == AllParametersAvailability.Supported
                ? "підтримується, ще не зчитано"
                : "підтримка невідома";
        }
    }

    /// <summary>The session changed state, so both guards may have flipped.</summary>
    internal void HostStateChanged()
    {
        TogglePollingCommand.NotifyCanExecuteChanged();
        ReadOnceCommand.NotifyCanExecuteChanged();
    }

    static string FormatBytes(byte[] bytes) =>
        bytes.Length == 0
            ? string.Empty
            : string.Join(' ', bytes.Select(static value => value.ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>
    /// Digits are monospaced on screen, so the count of them has to be stable per parameter.
    /// </summary>
    static string FormatValue(PidDefinition definition, double value) =>
        definition.Max >= 1000d || Math.Abs(value) >= 1000d
            ? value.ToString("F0", CultureInfo.InvariantCulture)
            : value.ToString("F1", CultureInfo.InvariantCulture);
}

/// <summary>One category of the grouped list.</summary>
/// <remarks>
/// A CollectionView with IsGrouped="True" wants a collection of collections, so the group IS the
/// item list and carries its own header data.
/// </remarks>
public sealed class AllParametersGroup : List<AllParametersRowViewModel>
{
    public AllParametersGroup(string title, string summary, IEnumerable<AllParametersRowViewModel> items)
        : base(items)
    {
        Title = title;
        Summary = summary;
    }

    public string Title { get; }

    /// <summary>"3/11" - supported out of shown, so the header says something true at a glance.</summary>
    public string Summary { get; }
}