using System.Globalization;
using PoE2Sidecar.Core.Analysis;
using PoE2Sidecar.Core.Crash;
using PoE2Sidecar.Core.Logs;
using PoE2Sidecar.Core.Perf;
using PoE2Sidecar.Core.Platform;
using PoE2Sidecar.Core.Reporting;
using PoE2Sidecar.Core.Sessions;
using PoE2Sidecar.Core.Storage;

namespace PoE2Sidecar.Core;

public sealed record LiveStatus(
    bool GameRunning, int? Pid, string? Gateway, string? Area, string? InstanceIp,
    double? PingMs, double? Cpu, double? Gpu, double? WorkingSetMb, double? VramMb, double? Fps, double? FpsLow,
    string? LogPath, string? Message, GpuReading? GpuHw = null, string? FpsNote = null);

public sealed record GatewayPing(GatewayInfo Gateway, double? AvgMs, int Lost, int Sent);

/// <summary>
/// Runs the sidecar: tails the log, tracks sessions, samples performance while the game runs, and detects crashes.
/// It is strictly an observer: it reads the log, Windows event logs and performance counters, and never touches the game.
/// </summary>
public sealed class SidecarEngine : IDisposable
{
    private static readonly string[] HookFileNames =
    [
        "dxgi.dll", "d3d11.dll", "d3d12.dll", "d3d9.dll", "dinput8.dll", "version.dll", "winmm.dll", "opengl32.dll",
        "ReShade.ini", "ReShade64.dll", "SpecialK64.dll", "dxvk.conf", "xinput1_3.dll",
    ];

    private readonly string _dataDir;
    private readonly SessionTracker _tracker = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly object _work = new(); // serializes log reading and crash discovery
    private SidecarDb? _db;
    private LogTailer? _tailer;
    private Thread? _thread;
    private PerfSampler? _sampler;
    private EtwFrameCapture? _frames;
    private IGpuSensors? _gpuSensors;
    private bool _gpuSensorsTried;
    private DateTime _framesTried = DateTime.MinValue;
    private int _samplerPid;
    private long _lastOpeningOffset = -1;
    private bool _ingesting;
    private DateTime _lastSample = DateTime.MinValue;
    private DateTime? _goneSince;
    private readonly List<GameSession> _pendingCrashChecks = new();
    private LiveStatus _status = new(false, null, null, null, null, null, null, null, null, null, null, null, null, "Starting…");

    /// <summary>False ignores the running game, so the UI shows stored data only (used for demo screenshots).</summary>
    public bool WatchGame { get; init; } = true;

    private List<int> RunningGamePids() => WatchGame ? GameLocator.RunningGamePids() : [];

    public SidecarEngine(string dataDir)
    {
        _dataDir = dataDir;
        Settings = SidecarSettings.Load(SettingsPath);
        _tracker.SessionStarted += s => { if (!_ingesting) _db?.UpsertSession(s); };
        _tracker.SessionChanged += s => _db?.UpsertSession(s);
        _tracker.SessionEnded += OnSessionEnded;
        _tracker.AreaStarted += v => _db?.UpsertVisit(v);
        _tracker.AreaChanged += v => _db?.UpsertVisit(v);
        _tracker.AreaEnded += v => _db?.UpsertVisit(v);
    }

    public SidecarSettings Settings { get; }
    public string SettingsPath => Path.Combine(_dataDir, "settings.json");
    public string ReportsDir => Path.Combine(_dataDir, "reports");
    public string? LogPath => _tailer?.Path;
    public string? GameDir => LogPath is { } p ? Path.GetDirectoryName(Path.GetDirectoryName(p)) : null;
    public LiveStatus Status { get { lock (_gate) return _status; } }

    public event Action<LiveStatus>? StatusChanged;
    public event Action<CrashReport>? CrashDetected;
    public event Action<string>? IngestProgress;
    public event Action? DataChanged;

    public void Start()
    {
        _db = new SidecarDb(Path.Combine(_dataDir, "sidecar.db"));
        _thread = new Thread(Run) { IsBackground = true, Name = "PoE2Sidecar engine", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void SaveSettings() => Settings.Save(SettingsPath);

    /// <summary>Re-reads the log path setting; used after the user changes it.</summary>
    public void ReloadLogPath()
    {
        lock (_work) _tailer = null;
    }

    private void Run()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lock (_work) Tick();
            }
            catch (Exception e)
            {
                SetStatus(_status with { Message = "Error: " + e.Message });
            }
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(2));
        }
    }

    private void Tick()
    {
        if (_tailer is null && !OpenLog()) return;

        ReadLog();
        var running = RunningGamePids();
        var s = _tracker.Current;
        bool live = s is { EndKind: SessionEnd.Running, Pid: > 0 } && running.Contains(s.Pid);

        if (s is { EndKind: SessionEnd.Running, Pid: > 0 } && !live)
        {
            // The process is gone but its log never said goodbye. Give the log a moment to flush, then call it.
            _goneSince ??= DateTime.Now;
            if (DateTime.Now - _goneSince > TimeSpan.FromSeconds(4))
            {
                ReadLog();
                _tracker.MarkProcessGone(s.Pid, DateTime.Now);
                _goneSince = null;
            }
        }
        else _goneSince = null;

        ProcessPendingCrashChecks();

        if (live) SampleLive(s!);
        else
        {
            StopSampler();
            SetStatus(new LiveStatus(running.Count > 0, running.Count > 0 ? running[0] : null, s?.Gateway, null, null,
                null, null, null, null, null, null, null, LogPath, running.Count > 0 ? "Game starting…" : "Game not running"));
        }
    }

    private bool OpenLog()
    {
        var path = string.IsNullOrWhiteSpace(Settings.LogPath) ? GameLocator.FindClientLog() : Settings.LogPath;
        if (path is null || !File.Exists(path))
        {
            SetStatus(_status with { Message = "Client.txt not found. Set its location in Settings." });
            return false;
        }

        var gameDir = Path.GetDirectoryName(Path.GetDirectoryName(path));
        if (gameDir is not null) Gateways.LoadFromGameFolder(gameDir);

        long offset = 0;
        if (string.Equals(_db!.GetMeta("log_path"), path, StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(_db.GetMeta("resume_offset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o))
            offset = o; // re-read the newest session so tracker state is rebuilt; upserts make this idempotent
        _db.SetMeta("log_path", path);
        _tailer = new LogTailer(path, offset);
        _ingesting = true;

        IngestProgress?.Invoke(offset == 0 ? "Reading game log history…" : "Catching up on game log…");
        while (ReadLog(16L * 1024 * 1024) > 0)
            IngestProgress?.Invoke($"Reading game log… {_tailer.Offset / (1024 * 1024)} MB");
        _ingesting = false;

        // The log ended in a session whose process is no longer running: it ended abruptly while we were not watching.
        if (_tracker.Current is { EndKind: SessionEnd.Running, Pid: > 0 } last && !RunningGamePids().Contains(last.Pid))
            _tracker.MarkProcessGone(last.Pid, DateTime.Now);

        // Analyze recent abrupt exits found in history (Windows keeps crash events for a while).
        DiscoverCrashes(DateTime.Now.AddDays(-14), force: false, notify: false);
        IngestProgress?.Invoke("");
        DataChanged?.Invoke();
        return true;
    }

    private int ReadLog(long maxBytes = 8L * 1024 * 1024)
    {
        if (_tailer is null) return 0;
        var lines = _tailer.ReadNewLines(maxBytes);
        if (lines.Count == 0) return 0;
        _db!.RunInTransaction(() =>
        {
            foreach (var (off, text) in lines)
            {
                var line = LogLineParser.Parse(text);
                if (line is null) continue;
                if (line.IsFileOpening) _lastOpeningOffset = off;
                _tracker.Feed(line);
            }
            if (_tracker.Current is { } cur) _db.UpsertSession(cur);
            if (_lastOpeningOffset >= 0) _db.SetMeta("resume_offset", _lastOpeningOffset.ToString(CultureInfo.InvariantCulture));
        });
        if (!_ingesting) DataChanged?.Invoke();
        return lines.Count;
    }

    private void OnSessionEnded(GameSession s)
    {
        _db?.UpsertSession(s);
        if (s.EndKind == SessionEnd.Abrupt && !_ingesting)
            lock (_pendingCrashChecks) _pendingCrashChecks.Add(s);
    }

    private void ProcessPendingCrashChecks()
    {
        List<GameSession> due;
        lock (_pendingCrashChecks)
        {
            // Windows Error Reporting writes its event a few seconds after the process dies.
            due = _pendingCrashChecks.Where(s => DateTime.Now - (s.End ?? s.LastSeen) > TimeSpan.FromSeconds(10)).ToList();
            foreach (var d in due) _pendingCrashChecks.Remove(d);
        }
        if (due.Count > 0) DiscoverCrashes(due.Min(d => d.Start).AddMinutes(-1), force: false, notify: Settings.NotifyOnCrash);
    }

    private void SampleLive(GameSession s)
    {
        if (DateTime.Now - _lastSample < TimeSpan.FromSeconds(Math.Max(2, Settings.SampleIntervalSeconds))) return;
        _lastSample = DateTime.Now;

        if (_sampler is null || _samplerPid != s.Pid)
        {
            StopSampler();
            _sampler = new PerfSampler(s.Pid);
            _samplerPid = s.Pid;
        }

        if (Settings.CaptureFps)
        {
            _frames ??= new EtwFrameCapture();
            if (_frames.IsRunning) _frames.Start(s.Pid); // follows a new game process
            // Otherwise retry now and then: the user may have joined Performance Log Users and signed in again.
            else if (DateTime.Now - _framesTried > TimeSpan.FromMinutes(2))
            {
                _framesTried = DateTime.Now;
                _frames.Start(s.Pid);
            }
        }
        else if (_frames is not null) { _frames.Dispose(); _frames = null; }

        GpuReading? hw = null;
        if (Settings.ReadGpuSensors)
        {
            if (!_gpuSensorsTried) { _gpuSensorsTried = true; _gpuSensors = GpuSensors.Open(); }
            try { hw = _gpuSensors?.Read(); }
            catch (Exception e) when (e is not OutOfMemoryException) { hw = null; }
        }

        var (cpu, ws, gpu, vram) = _sampler.SampleCountersAsync().GetAwaiter().GetResult();
        var area = s.CurrentArea;
        (double? Ms, bool Lost) ping = (null, false);
        if (Settings.PingInstanceServer && area?.InstanceIp is { } ip)
            ping = _sampler.PingAsync(ip).GetAwaiter().GetResult();
        var (fps, low) = _frames is { IsRunning: true } ? _frames.Drain() : (null, null);

        var sample = new PerfSample(DateTime.Now, s.Pid, area?.Key, cpu, ws, gpu, vram, ping.Ms, ping.Lost, fps, low, hw);
        _db!.InsertSample(sample);
        SetStatus(new LiveStatus(true, s.Pid, s.Gateway, area?.DisplayName, area?.InstanceIp, ping.Ms, cpu, gpu, ws, vram, fps, low,
            LogPath, null, hw, FrameCaptureStatus));
    }

    private void StopSampler()
    {
        _sampler?.Dispose();
        _sampler = null;
        _frames?.Stop();
        _framesTried = DateTime.MinValue;
        _samplerPid = 0;
    }

    /// <summary>One line about FPS capture for the UI: null while it works.</summary>
    public string? FrameCaptureStatus =>
        !Settings.CaptureFps ? "FPS capture is off."
        : _frames is null ? null
        : _frames.NeedsPermission ? "FPS needs the 'Performance Log Users' group."
        : _frames.LastError is { } e ? "FPS capture failed: " + e
        : null;

    /// <summary>Which GPU sensor library is in use, for the Settings tab.</summary>
    public string GpuSensorStatus =>
        !Settings.ReadGpuSensors ? "GPU sensors are off."
        : !_gpuSensorsTried ? "GPU sensors are read once the game is running."
        : _gpuSensors is null ? "No NVIDIA (NVML) or AMD (ADLX) driver library found; GPU temperature is unavailable."
        : $"Reading {_gpuSensors.Vendor} GPU sensors through the driver.";

    /// <summary>
    /// Looks for crashes: sessions that ended without a graceful exit, matched with Windows crash records.
    /// Returns the reports created (or re-created when <paramref name="force"/> is set), newest first.
    /// </summary>
    public List<CrashReport> DiscoverCrashes(DateTime since, bool force, bool notify)
    {
        var db = _db!;
        var wer = SafeList(() => CrashEvidenceCollector.GameCrashes(since.AddDays(-7)));
        var hangs = SafeList(() => CrashEvidenceCollector.GameHangs(since));
        var sys = SystemInfo.Capture();
        var hookFiles = GameDir is { } gd ? HookFileNames.Where(f => File.Exists(Path.Combine(gd, f))).ToList() : new List<string>();
        var created = new List<CrashReport>();
        var matchedWer = new HashSet<WerCrash>();
        var gpuResets = SafeList(() => CrashEvidenceCollector.SystemEvents(since.AddDays(-7), DateTime.Now))
            .Where(CrashAnalyzer.IsGpuReset).ToList();

        foreach (var s in db.LoadAbruptSessions(since))
        {
            var end = s.End ?? s.Start;
            var w = wer.FirstOrDefault(x => x.Pid == s.Pid && x.Time >= s.Start.AddMinutes(-1) && x.Time <= end.AddMinutes(10));
            if (w is not null) matchedWer.Add(w);
            if (!force && db.HasCrash(s.Key)) continue;
            var h = hangs.FirstOrDefault(x => x.Pid == s.Pid && x.Time >= s.Start && x.Time <= end.AddMinutes(10));
            var crashTime = w?.Time ?? h?.Time ?? end;
            var ctx = new CrashContext
            {
                SessionKey = s.Key,
                Pid = s.Pid,
                SessionStart = s.Start,
                LastLogTime = end,
                AreaName = s.LastArea,
                Gateway = s.Gateway,
                ClientVersion = s.ClientVersion,
                Renderer = s.Renderer,
                GpuAdapter = s.GpuAdapter,
                MemOsUsedGb = s.MemOsUsedGb,
                MemTotalGb = s.MemTotalGb,
                LogTail = s.Tail,
                Wer = w,
                Hang = h,
                SystemEvents = SafeList(() => CrashEvidenceCollector.SystemEvents(crashTime.AddMinutes(-30), crashTime.AddMinutes(15))),
                Dumps = SafeList(() => CrashEvidenceCollector.Dumps(s.Pid, crashTime)),
                Config = ClientConfig.Load(s.SettingsDirectory),
                OverlayTools = sys.OverlayProcesses,
                GameFolderHookFiles = hookFiles,
                RecentGpuResets = gpuResets.Where(e => e.Time >= crashTime.AddDays(-7)).ToList(),
                RecentCrashes = wer.Where(x => x != w && x.Time <= crashTime && x.Time >= crashTime.AddDays(-7)).Append(w).OfType<WerCrash>().ToList(),
                GpuReadings = db.LoadGpuReadings(s.Pid, crashTime.AddMinutes(-5), crashTime.AddSeconds(15)),
            };
            var report = CrashAnalyzer.Analyze(ctx);
            db.UpsertCrash(report);
            created.Add(report);
        }

        // Windows crash records with no matching log session (for example the log was cleared).
        foreach (var w in wer.Where(x => x.Time >= since && !matchedWer.Contains(x)))
        {
            var key = $"wer:{w.Pid}@{w.Time:yyyy-MM-ddTHH:mm:ss}";
            if (!force && db.HasCrash(key)) continue;
            var stored = w.Pid is int pid ? db.LoadSessionByPid(pid, w.Time) : null;
            if (stored is not null && stored.Start >= w.Time.AddDays(-2)) continue; // that session ended gracefully per the log
            var ctx = new CrashContext
            {
                SessionKey = key,
                Pid = w.Pid ?? 0,
                SessionStart = w.Time,
                LastLogTime = w.Time,
                Wer = w,
                SystemEvents = SafeList(() => CrashEvidenceCollector.SystemEvents(w.Time.AddMinutes(-30), w.Time.AddMinutes(15))),
                Dumps = SafeList(() => CrashEvidenceCollector.Dumps(w.Pid, w.Time)),
                Config = ClientConfig.Load(null),
                OverlayTools = sys.OverlayProcesses,
                GameFolderHookFiles = hookFiles,
                RecentGpuResets = gpuResets.Where(e => e.Time >= w.Time.AddDays(-7)).ToList(),
                RecentCrashes = wer.Where(x => x.Time <= w.Time && x.Time >= w.Time.AddDays(-7)).ToList(),
                GpuReadings = w.Pid is int wp ? db.LoadGpuReadings(wp, w.Time.AddMinutes(-5), w.Time.AddSeconds(15)) : [],
            };
            var report = CrashAnalyzer.Analyze(ctx);
            db.UpsertCrash(report);
            created.Add(report);
        }

        created.Sort((a, b) => b.Time.CompareTo(a.Time));
        if (created.Count > 0)
        {
            DataChanged?.Invoke();
            if (notify) CrashDetected?.Invoke(created[0]);
        }
        return created;
    }

    /// <summary>The "something went wrong" button: catch up on the log, then look hard at the last two days.</summary>
    public Task<(List<CrashReport> Found, string Message)> RunDiscoveryAsync() => Task.Run(() =>
    {
        if (_db is null || _tailer is null) return (new List<CrashReport>(), "The game log has not been found yet.");
        List<CrashReport> found;
        lock (_work)
        {
            ReadLog();
            var s = _tracker.Current;
            if (s is { EndKind: SessionEnd.Running, Pid: > 0 } && !RunningGamePids().Contains(s.Pid))
                _tracker.MarkProcessGone(s.Pid, DateTime.Now);
            found = DiscoverCrashes(DateTime.Now.AddDays(-2), force: true, notify: false);
        }
        string msg;
        if (found.Count > 0)
            msg = $"Found {found.Count} unexpected exit(s) in the last 48 hours. Newest: {found[0].Headline}.";
        else if (_tracker.Current is { EndKind: SessionEnd.Running } && RunningGamePids().Count > 0)
            msg = "The game is still running and no crash was recorded. If it is frozen, wait ~10 s after closing it and run discovery again.";
        else
            msg = "No crash found in the last 48 hours: every session ended normally and Windows recorded no game crash.";
        return (found, msg);
    });

    public List<CrashReport> LoadCrashes() => _db?.LoadCrashes() ?? new();

    public TrendResult GetTrends(bool includeNonMaps, int days)
    {
        if (_db is null) return new TrendResult();
        AreaCategory[] cats = includeNonMaps
            ? [AreaCategory.Map, AreaCategory.Campaign, AreaCategory.Other, AreaCategory.Town, AreaCategory.Hideout]
            : [AreaCategory.Map];
        return TrendAnalyzer.Analyze(_db.LoadVisitStats(cats, DateTime.Now.AddDays(-days)));
    }

    /// <summary>Pings every gateway's official speed-test host (from gateway_list.txt) to show which is closest right now.</summary>
    public async Task<List<GatewayPing>> PingGatewaysAsync(int count = 4)
    {
        var tasks = Gateways.All.Where(g => g.SpeedTestHost is not null).Select(async g =>
        {
            using var sampler = new PerfSampler(0);
            var times = new List<double>();
            int lost = 0;
            for (int i = 0; i < count; i++)
            {
                var (ms, isLost) = await sampler.PingAsync(g.SpeedTestHost, 1500).ConfigureAwait(false);
                if (ms is double d) times.Add(d); else if (isLost) lost++;
                await Task.Delay(150).ConfigureAwait(false);
            }
            return new GatewayPing(g, times.Count > 0 ? times.Average() : null, lost, count);
        });
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.OrderBy(r => r.AvgMs ?? double.MaxValue).ToList();
    }

    public ReportPackage BuildCrashReport(CrashReport crash)
    {
        var cfg = ClientConfig.Load(null);
        return GggReportBuilder.BuildCrashReport(ReportsDir, crash, SystemInfo.Capture(), cfg, LoadCrashes(), Settings.IncludeDumpInReports);
    }

    public ReportPackage BuildServerReport()
    {
        var trends = GetTrends(includeNonMaps: true, days: 14);
        var insights = trends.Insights.Where(i => i.SuggestsGggReport).ToList();
        var visits = _db!.LoadVisitStats([AreaCategory.Map, AreaCategory.Campaign, AreaCategory.Other, AreaCategory.Town, AreaCategory.Hideout],
            DateTime.Now.AddDays(-14));
        var affected = visits.Where(v => v.Disconnects > 0).OrderByDescending(v => v.Start)
            .Select(v => new VisitAffected(v.Start, v.AreaName, v.Gateway, v.InstanceIp, v.ConnectMs, v.DisconnectReason)).ToList();
        return GggReportBuilder.BuildServerReport(ReportsDir, insights, trends.Rows, affected, SystemInfo.Capture(), ClientConfig.Load(null));
    }

    private void SetStatus(LiveStatus st)
    {
        lock (_gate) _status = st;
        StatusChanged?.Invoke(st);
    }

    private static List<T> SafeList<T>(Func<List<T>> f)
    {
        try { return f(); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Diagnostics.Eventing.Reader.EventLogException or IOException)
        { return new List<T>(); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(3));
        StopSampler();
        _frames?.Dispose();
        _gpuSensors?.Dispose();
        _db?.Dispose();
    }
}
