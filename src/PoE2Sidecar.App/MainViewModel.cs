using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PoE2Sidecar.Core;
using PoE2Sidecar.Core.Analysis;
using PoE2Sidecar.Core.Crash;
using PoE2Sidecar.Core.Reporting;
using PoE2Sidecar.Core.Sessions;

namespace PoE2Sidecar.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
}

public sealed class MainViewModel : Observable
{
    private readonly SidecarEngine _engine;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _refreshTimer;
    private bool _refreshPending;

    public MainViewModel(SidecarEngine engine, Dispatcher ui)
    {
        _engine = engine;
        _ui = ui;
        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => RefreshIfPending(), ui);
        _refreshTimer.Start();

        engine.StatusChanged += s => _ui.BeginInvoke(() => ApplyStatus(s));
        engine.IngestProgress += m => _ui.BeginInvoke(() => BusyText = m);
        engine.DataChanged += () => _refreshPending = true;

        DiscoverCommand = new RelayCommand(async () => await Discover(), () => !IsBusy);
        PingGatewaysCommand = new RelayCommand(async () => await PingGateways(), () => !IsBusy);
        ReportCrashCommand = new RelayCommand(ReportCrash, () => SelectedCrash is not null);
        ReportServerCommand = new RelayCommand(ReportServer, () => CanReportServer);
        OpenDumpCommand = new RelayCommand(OpenDump, () => SelectedCrash?.Report.DumpPath is not null);
        RefreshTrendsCommand = new RelayCommand(RefreshTrends);
    }

    public SidecarSettings Settings => _engine.Settings;
    public ICommand DiscoverCommand { get; }
    public ICommand PingGatewaysCommand { get; }
    public ICommand ReportCrashCommand { get; }
    public ICommand ReportServerCommand { get; }
    public ICommand OpenDumpCommand { get; }
    public ICommand RefreshTrendsCommand { get; }

    // ---- live status ----
    private string _statusText = "Starting…";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    private string _subStatus = "";
    public string SubStatus { get => _subStatus; set => Set(ref _subStatus, value); }
    private Brush _statusBrush = Brushes.Gray;
    public Brush StatusBrush { get => _statusBrush; set => Set(ref _statusBrush, value); }
    private string _ping = "–", _cpu = "–", _gpu = "–", _ram = "–", _fps = "–";
    public string PingText { get => _ping; set => Set(ref _ping, value); }
    public string CpuText { get => _cpu; set => Set(ref _cpu, value); }
    public string GpuText { get => _gpu; set => Set(ref _gpu, value); }
    public string RamText { get => _ram; set => Set(ref _ram, value); }
    public string FpsText { get => _fps; set => Set(ref _fps, value); }
    private string _gpuTip = "Game's share of the GPU, and GPU temperature from the NVIDIA/AMD driver.";
    public string GpuToolTip { get => _gpuTip; set => Set(ref _gpuTip, value); }
    private Brush _gpuBrush = Brushes.White;
    public Brush GpuBrush { get => _gpuBrush; set => Set(ref _gpuBrush, value); }
    private string _fpsTip = "Average FPS (1% low), measured from Windows' graphics events.";
    public string FpsToolTip { get => _fpsTip; set => Set(ref _fpsTip, value); }
    private string _fpsStatus = "FPS is measured while the game runs.";
    public string FpsStatus { get => _fpsStatus; set => Set(ref _fpsStatus, value); }
    private string _gpuStatus = "";
    public string GpuSensorStatus { get => _gpuStatus; set => Set(ref _gpuStatus, value); }
    /// <summary>The one-time command that lets this Windows account read graphics events (run by the user, as administrator).</summary>
    // In demo mode (--no-game, used for public screenshots) the account name is left out.
    public string JoinPerfLogUsersCommand => $"net localgroup \"Performance Log Users\" \"{(_engine.WatchGame ? Environment.UserName : "your-user-name")}\" /add";
    private string _busyText = "";
    public string BusyText { get => _busyText; set { if (Set(ref _busyText, value)) Raise(nameof(HasBusyText)); } }
    public bool HasBusyText => !string.IsNullOrEmpty(BusyText);
    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set { Set(ref _isBusy, value); CommandManager.InvalidateRequerySuggested(); } }

    private void ApplyStatus(LiveStatus s)
    {
        if (s.GameRunning && s.Area is not null)
        {
            StatusText = $"PoE2 running · PID {s.Pid}";
            StatusBrush = (Brush)Application.Current.Resources["Good"];
            SubStatus = $"{Gateways.DisplayName(s.Gateway)} · {s.Area}" + (s.InstanceIp is null ? "" : $" · {s.InstanceIp}");
        }
        else if (s.GameRunning)
        {
            StatusText = s.Message ?? "PoE2 running";
            StatusBrush = (Brush)Application.Current.Resources["Warn"];
            SubStatus = s.Gateway is null ? "" : Gateways.DisplayName(s.Gateway);
        }
        else
        {
            StatusText = s.Message ?? "Game not running";
            StatusBrush = (Brush)Application.Current.Resources["MutedBrush"];
            SubStatus = s.LogPath is null ? "" : "Watching " + s.LogPath;
        }
        PingText = s.PingMs is double p ? $"{p:0} ms" : s.GameRunning && s.InstanceIp is not null && Settings.PingInstanceServer ? "no reply" : "–";
        CpuText = s.Cpu is double c ? $"{c:0}%" : "–";
        var hw = s.GpuHw;
        GpuText = (s.Gpu is double g ? $"{g:0}%" : "–") + (hw?.TempC is double t ? $" {t:0}°C" : "");
        GpuToolTip = hw is null
            ? "Game's share of the GPU. GPU temperature appears here when the NVIDIA/AMD driver library is available."
            : $"{hw.Name ?? hw.Vendor}: {hw.Describe()}" + (hw.ThermalThrottling ? "\nAt its temperature limit: the driver is lowering clocks to cool it." : "");
        GpuBrush = (Brush)Application.Current.Resources[hw is { ThermalThrottling: true } or { HardwareSlowdown: true } ? "Warn" : "Fg"];
        RamText = s.WorkingSetMb is double w ? $"{w / 1024:0.0} GB" : "–";
        FpsText = s.Fps is double f ? (s.FpsLow is double l ? $"{f:0} ({l:0})" : $"{f:0}") : "–";
        FpsToolTip = s.FpsNote is { } note ? note + " See Settings." : "Average FPS (1% low), measured from Windows' graphics events.";
        FpsStatus = s.FpsNote ?? (s.GameRunning && s.Fps is not null ? "FPS capture is working." : "FPS is measured while the game runs.");
        GpuSensorStatus = _engine.GpuSensorStatus;
    }

    // ---- crashes ----
    public ObservableCollection<CrashItem> Crashes { get; } = new();
    private CrashItem? _selectedCrash;
    public CrashItem? SelectedCrash
    {
        get => _selectedCrash;
        set { if (Set(ref _selectedCrash, value)) { Raise(nameof(HasSelectedCrash)); CommandManager.InvalidateRequerySuggested(); } }
    }
    public bool HasSelectedCrash => SelectedCrash is not null;
    private string _crashesHint = "No crashes recorded.";
    public string CrashesHint { get => _crashesHint; set => Set(ref _crashesHint, value); }
    private string? _pendingSelect;
    private int _selectedTab;
    public int SelectedTab { get => _selectedTab; set => Set(ref _selectedTab, value); }

    public void SelectCrash(string sessionKey)
    {
        _pendingSelect = sessionKey;
        ReloadCrashes();
        SelectedTab = 0;
    }

    private void ReloadCrashes()
    {
        var keep = _pendingSelect ?? SelectedCrash?.Report.SessionKey;
        _pendingSelect = null;
        Crashes.Clear();
        foreach (var r in _engine.LoadCrashes()) Crashes.Add(new CrashItem(r));
        SelectedCrash = Crashes.FirstOrDefault(c => c.Report.SessionKey == keep) ?? Crashes.FirstOrDefault();
        CrashesHint = Crashes.Count == 0 ? "No crashes recorded. If the game just closed on you, press Discover crash." : $"{Crashes.Count} unexpected exits";
    }

    private async Task Discover()
    {
        IsBusy = true;
        BusyText = "Looking for crashes…";
        try
        {
            var (found, msg) = await _engine.RunDiscoveryAsync();
            if (found.Count > 0) _pendingSelect = found[0].SessionKey;
            ReloadCrashes();
            SelectedTab = 0;
            BusyText = msg;
        }
        catch (Exception e) { BusyText = "Discovery failed: " + e.Message; }
        finally { IsBusy = false; }
    }

    private void ReportCrash()
    {
        if (SelectedCrash is null) return;
        try
        {
            var pkg = _engine.BuildCrashReport(SelectedCrash.Report);
            new ReportWindow(pkg, Settings) { Owner = Application.Current.MainWindow }.Show();
        }
        catch (Exception e) { BusyText = "Could not build report: " + e.Message; }
    }

    private void OpenDump()
    {
        if (SelectedCrash?.Report.DumpPath is { } p && System.IO.File.Exists(p))
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{p}\"");
    }

    // ---- trends ----
    public ObservableCollection<MapGatewayRow> Rows { get; } = new();
    public ObservableCollection<InsightItem> Insights { get; } = new();
    private bool _includeNonMaps;
    public bool IncludeNonMaps { get => _includeNonMaps; set { if (Set(ref _includeNonMaps, value)) RefreshTrends(); } }
    public int[] DayChoices { get; } = [7, 30, 90, 365];
    private int _days = 7; // the past week by default: recent patches, recent routing
    public int Days { get => _days; set { if (Set(ref _days, value)) RefreshTrends(); } }
    private bool _canReportServer;
    public bool CanReportServer { get => _canReportServer; set => Set(ref _canReportServer, value); }

    private void RefreshTrends()
    {
        var t = _engine.GetTrends(IncludeNonMaps, Days);
        Rows.Clear();
        foreach (var r in t.Rows.OrderByDescending(r => r.Runs)) Rows.Add(r);
        Insights.Clear();
        foreach (var i in t.Insights) Insights.Add(new InsightItem(i));
        CanReportServer = t.Insights.Any(i => i.SuggestsGggReport);
    }

    private void ReportServer()
    {
        try
        {
            var pkg = _engine.BuildServerReport();
            new ReportWindow(pkg, Settings) { Owner = Application.Current.MainWindow }.Show();
        }
        catch (Exception e) { BusyText = "Could not build report: " + e.Message; }
    }

    public ObservableCollection<string> GatewayPings { get; } = new();

    private async Task PingGateways()
    {
        IsBusy = true;
        BusyText = "Pinging every gateway's speed-test server…";
        GatewayPings.Clear();
        try
        {
            var res = await _engine.PingGatewaysAsync();
            foreach (var r in res)
                GatewayPings.Add($"{r.Gateway.Name,-24} {(r.AvgMs is double ms ? $"{ms,4:0} ms" : "  n/a")}{(r.Lost > 0 ? $"  ({r.Lost}/{r.Sent} lost)" : "")}");
            BusyText = res.FirstOrDefault(r => r.AvgMs is not null) is { } best ? $"Closest gateway right now: {best.Gateway.Name} ({best.AvgMs:0} ms)." : "No gateway answered.";
            SelectedTab = 2;
        }
        finally { IsBusy = false; }
    }

    // ---- refresh ----
    public void InitialLoad()
    {
        ReloadCrashes();
        RefreshTrends();
    }

    private void RefreshIfPending()
    {
        if (!_refreshPending) return;
        _refreshPending = false;
        ReloadCrashes();
        RefreshTrends();
    }

    public void SaveSettings()
    {
        _engine.SaveSettings();
        _engine.ReloadLogPath();
        BusyText = "Settings saved.";
    }
}

public sealed class CrashItem(CrashReport r)
{
    public CrashReport Report { get; } = r;
    public string TimeText => Report.Time.ToString("MMM d  HH:mm");
    public string Headline => Report.Headline;
    public string Area => Report.AreaName ?? "";
    public string ClassText => Report.Classification switch
    {
        CrashClass.GameClient => "Game bug",
        CrashClass.GpuDriver => "GPU driver",
        CrashClass.GraphicsRuntime => "Graphics runtime",
        CrashClass.Overlay => "Overlay",
        CrashClass.Hardware => "Hardware",
        CrashClass.LowMemory => "Memory",
        CrashClass.Storage => "Disk",
        CrashClass.ServerOrNetwork => "Server",
        _ => Report.Kind == CrashKind.Hang ? "Freeze" : "Unknown",
    };
    public Brush ClassBrush => (Brush)Application.Current.Resources[Report.Classification switch
    {
        CrashClass.GameClient or CrashClass.ServerOrNetwork => "Accent",
        CrashClass.Hardware or CrashClass.LowMemory or CrashClass.Storage => "Bad",
        CrashClass.GpuDriver or CrashClass.GraphicsRuntime or CrashClass.Overlay => "Info",
        _ => "MutedBrush",
    }];
    public string Meta =>
        $"{Report.Kind} · {Report.Confidence} confidence" +
        (Report.ExceptionCode is null ? "" : $" · 0x{Report.ExceptionCode} in {Report.FaultingModule}") +
        (Report.AreaName is null ? "" : $" · {Report.AreaName}") +
        (Report.Gateway is null ? "" : $" · {Gateways.DisplayName(Report.Gateway)}");
    public IEnumerable<string> Findings => Report.Findings;
    public IEnumerable<string> Fixes => Report.Remediations.Select((x, i) => $"{i + 1}. {x.Title}\n    {x.Detail}");
    public IEnumerable<string> Evidence => Report.Evidence;
    public bool SuggestReport => Report.SuggestReportToGgg;
    public string ReportHint => Report.SuggestReportToGgg
        ? "Looks like a game-side problem. " + Report.ReportReason
        : "This looks client-side, so try the fixes above first. You can still build a report if they don't help.";
}

public sealed class InsightItem(Insight i)
{
    public string Text => i.Text;
    public string? Detail => i.Detail;
    public bool HasDetail => i.Detail is not null;
    public Brush Brush => (Brush)Application.Current.Resources[i.Kind switch
    {
        InsightKind.Better => "Good",
        InsightKind.Worse => "Warn",
        InsightKind.ServerSide => "Bad",
        _ => "MutedBrush",
    }];
    public string Tag => (i.Kind switch
    {
        InsightKind.ServerSide => "SERVER",
        InsightKind.Worse => "PROBLEM",
        InsightKind.Better => "TREND",
        _ => "INFO",
    }) + (i.Confidence is { } c ? $" · {c.ToString().ToUpperInvariant()} CONFIDENCE" : "");
}
