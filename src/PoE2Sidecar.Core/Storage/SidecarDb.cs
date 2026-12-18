using System.Globalization;
using Microsoft.Data.Sqlite;
using PoE2Sidecar.Core.Crash;
using PoE2Sidecar.Core.Perf;
using PoE2Sidecar.Core.Sessions;

namespace PoE2Sidecar.Core.Storage;

/// <summary>The sidecar's own local database. Nothing here touches game files.</summary>
public sealed class SidecarDb : IDisposable
{
    private const string Ts = "yyyy-MM-ddTHH:mm:ss";
    private readonly SqliteConnection _cn;
    private readonly object _lock = new();
    private SqliteTransaction? _tx;

    public SidecarDb(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _cn = new SqliteConnection($"Data Source={path}");
        _cn.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Exec("""
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE IF NOT EXISTS sessions(
                key TEXT PRIMARY KEY, pid INTEGER, start TEXT, end TEXT, end_kind TEXT,
                version TEXT, gpu TEXT, renderer TEXT, gateway TEXT, settings_dir TEXT,
                mem_used REAL, mem_os REAL, mem_total REAL, last_area TEXT, tail TEXT);
            CREATE TABLE IF NOT EXISTS visits(
                key TEXT PRIMARY KEY, session_key TEXT, pid INTEGER, area_id TEXT, area_name TEXT,
                category TEXT, level INTEGER, seed INTEGER, gateway TEXT, instance_ip TEXT,
                connect_ms INTEGER, load_s REAL, start TEXT, end TEXT, disconnects INTEGER,
                dc_reason TEXT, crashed INTEGER);
            CREATE INDEX IF NOT EXISTS ix_visits_area ON visits(area_id, gateway);
            CREATE TABLE IF NOT EXISTS samples(
                time TEXT, pid INTEGER, visit_key TEXT, cpu REAL, ws_mb REAL, gpu REAL, vram_mb REAL,
                ping_ms REAL, ping_lost INTEGER, fps REAL, fps_low REAL);
            CREATE INDEX IF NOT EXISTS ix_samples_visit ON samples(visit_key);
            CREATE TABLE IF NOT EXISTS crashes(
                session_key TEXT PRIMARY KEY, pid INTEGER, time TEXT, area_name TEXT, gateway TEXT,
                kind TEXT, exception_code TEXT, module TEXT, classification TEXT, confidence TEXT,
                suggest_report INTEGER, headline TEXT, report_json TEXT, analyzed_at TEXT);
            """);
        // GPU sensor columns were added later; add them to databases created before that.
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = Cmd("PRAGMA table_info(samples)"))
        using (var rd = cmd.ExecuteReader())
            while (rd.Read()) have.Add(rd.GetString(1));
        foreach (var (col, type) in GpuColumns)
            if (!have.Contains(col)) Exec($"ALTER TABLE samples ADD COLUMN {col} {type}");
        Exec("CREATE INDEX IF NOT EXISTS ix_samples_pid_time ON samples(pid, time)");
    }

    private static readonly (string Col, string Type)[] GpuColumns =
    [
        ("gpu_vendor", "TEXT"), ("gpu_name", "TEXT"), ("gpu_temp", "REAL"), ("gpu_hotspot", "REAL"), ("gpu_slowdown_temp", "REAL"),
        ("gpu_power", "REAL"), ("gpu_power_limit", "REAL"), ("gpu_clock", "INTEGER"), ("gpu_mem_clock", "INTEGER"),
        ("gpu_fan_pct", "INTEGER"), ("gpu_fan_rpm", "INTEGER"), ("gpu_usage", "REAL"), ("gpu_throttle", "INTEGER"),
    ];

    /// <summary>GPU sensor readings the sidecar recorded for <paramref name="pid"/> between two times, oldest first.</summary>
    public List<(DateTime Time, GpuReading Reading)> LoadGpuReadings(int pid, DateTime from, DateTime to)
    {
        lock (_lock)
        {
            using var cmd = Cmd("""
                SELECT time,gpu_vendor,gpu_name,gpu_temp,gpu_hotspot,gpu_slowdown_temp,gpu_power,gpu_power_limit,gpu_clock,
                       gpu_mem_clock,gpu_fan_pct,gpu_fan_rpm,gpu_usage,gpu_throttle
                FROM samples WHERE pid=$pid AND time>=$from AND time<=$to AND gpu_vendor IS NOT NULL ORDER BY time
                """, ("$pid", pid), ("$from", from.ToString(Ts)), ("$to", to.ToString(Ts)));
            using var rd = cmd.ExecuteReader();
            var list = new List<(DateTime, GpuReading)>();
            double? D(int i) => rd.IsDBNull(i) ? null : rd.GetDouble(i);
            int? I(int i) => rd.IsDBNull(i) ? null : rd.GetInt32(i);
            while (rd.Read())
            {
                var t = DateTime.ParseExact(rd.GetString(0), Ts, CultureInfo.InvariantCulture);
                list.Add((t, new GpuReading(rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2), D(3), D(4), D(5), D(6), D(7),
                    I(8), I(9), I(10), I(11), D(12), rd.IsDBNull(13) ? null : (ulong)rd.GetInt64(13))));
            }
            return list;
        }
    }

    public string? GetMeta(string key)
    {
        lock (_lock)
        {
            using var cmd = Cmd("SELECT value FROM meta WHERE key=$k", ("$k", key));
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetMeta(string key, string value)
    {
        lock (_lock) Exec("INSERT OR REPLACE INTO meta(key,value) VALUES($k,$v)", ("$k", key), ("$v", value));
    }

    public void UpsertSession(GameSession s)
    {
        lock (_lock)
            Exec("""
                INSERT OR REPLACE INTO sessions(key,pid,start,end,end_kind,version,gpu,renderer,gateway,settings_dir,
                    mem_used,mem_os,mem_total,last_area,tail)
                VALUES($key,$pid,$start,$end,$kind,$ver,$gpu,$ren,$gw,$sd,$mu,$mo,$mt,$la,$tail)
                """,
                ("$key", s.Key), ("$pid", s.Pid), ("$start", s.Start.ToString(Ts)), ("$end", s.End?.ToString(Ts)),
                ("$kind", s.EndKind.ToString()), ("$ver", s.ClientVersion), ("$gpu", s.GpuAdapter), ("$ren", s.Renderer),
                ("$gw", s.Gateway), ("$sd", s.SettingsDirectory), ("$mu", s.MemUsedGb), ("$mo", s.MemOsUsedGb),
                ("$mt", s.MemTotalGb), ("$la", s.CurrentArea?.DisplayName),
                // The tail is only worth keeping for sessions that may need a crash analysis.
                ("$tail", s.EndKind == SessionEnd.Graceful ? null : string.Join('\n', s.Tail)));
    }

    public void UpsertVisit(AreaVisit v)
    {
        lock (_lock)
            Exec("""
                INSERT OR REPLACE INTO visits(key,session_key,pid,area_id,area_name,category,level,seed,gateway,instance_ip,
                    connect_ms,load_s,start,end,disconnects,dc_reason,crashed)
                VALUES($key,$sk,$pid,$aid,$an,$cat,$lvl,$seed,$gw,$ip,$cms,$load,$start,$end,$dc,$dcr,$cr)
                """,
                ("$key", v.Key), ("$sk", v.SessionKey), ("$pid", v.Pid), ("$aid", v.AreaId), ("$an", v.AreaName ?? Areas.KnownName(v.AreaId)),
                ("$cat", v.Category.ToString()), ("$lvl", v.Level), ("$seed", v.Seed), ("$gw", v.Gateway),
                ("$ip", v.InstanceIp), ("$cms", v.InstanceConnectMs), ("$load", v.LoadSeconds),
                ("$start", v.Start.ToString(Ts)), ("$end", v.End?.ToString(Ts)), ("$dc", v.Disconnects),
                ("$dcr", v.DisconnectReason), ("$cr", v.Crashed ? 1 : 0));
    }

    public void InsertSample(PerfSample p)
    {
        lock (_lock)
            Exec("""
                INSERT INTO samples(time,pid,visit_key,cpu,ws_mb,gpu,vram_mb,ping_ms,ping_lost,fps,fps_low,
                    gpu_vendor,gpu_name,gpu_temp,gpu_hotspot,gpu_slowdown_temp,gpu_power,gpu_power_limit,gpu_clock,gpu_mem_clock,
                    gpu_fan_pct,gpu_fan_rpm,gpu_usage,gpu_throttle)
                VALUES($t,$pid,$vk,$cpu,$ws,$gpu,$vram,$ping,$lost,$fps,$low,
                    $gv,$gn,$gt,$gh,$gs,$gp,$gpl,$gc,$gmc,$gfp,$gfr,$gu,$gth)
                """,
                ("$t", p.Time.ToString(Ts)), ("$pid", p.Pid), ("$vk", p.VisitKey), ("$cpu", p.CpuPercent),
                ("$ws", p.WorkingSetMb), ("$gpu", p.GpuPercent), ("$vram", p.VramMb), ("$ping", p.PingMs),
                ("$lost", p.PingLost ? 1 : 0), ("$fps", p.Fps), ("$low", p.FpsLow1Pct),
                ("$gv", p.GpuHw?.Vendor), ("$gn", p.GpuHw?.Name), ("$gt", p.GpuHw?.TempC), ("$gh", p.GpuHw?.HotspotC),
                ("$gs", p.GpuHw?.SlowdownTempC), ("$gp", p.GpuHw?.PowerW), ("$gpl", p.GpuHw?.PowerLimitW), ("$gc", p.GpuHw?.ClockMhz),
                ("$gmc", p.GpuHw?.MemClockMhz), ("$gfp", p.GpuHw?.FanPercent), ("$gfr", p.GpuHw?.FanRpm), ("$gu", p.GpuHw?.UsagePercent),
                ("$gth", p.GpuHw?.ThrottleReasons is ulong r ? (long?)r : null));
    }

    public void UpsertCrash(CrashReport r)
    {
        lock (_lock)
            Exec("""
                INSERT OR REPLACE INTO crashes(session_key,pid,time,area_name,gateway,kind,exception_code,module,
                    classification,confidence,suggest_report,headline,report_json,analyzed_at)
                VALUES($sk,$pid,$t,$area,$gw,$kind,$ex,$mod,$cls,$conf,$rep,$head,$json,$at)
                """,
                ("$sk", r.SessionKey), ("$pid", r.Pid), ("$t", r.Time.ToString(Ts)), ("$area", r.AreaName),
                ("$gw", r.Gateway), ("$kind", r.Kind.ToString()), ("$ex", r.ExceptionCode), ("$mod", r.FaultingModule),
                ("$cls", r.Classification.ToString()), ("$conf", r.Confidence.ToString()), ("$rep", r.SuggestReportToGgg ? 1 : 0),
                ("$head", r.Headline), ("$json", r.ToJson()), ("$at", DateTime.Now.ToString(Ts)));
    }

    public List<CrashReport> LoadCrashes(int limit = 200)
    {
        var list = new List<CrashReport>();
        lock (_lock)
        {
            using var cmd = Cmd("SELECT report_json FROM crashes ORDER BY time DESC LIMIT $n", ("$n", limit));
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
                if (CrashReport.FromJson(rd.GetString(0)) is { } r) list.Add(r);
        }
        return list;
    }

    public bool HasCrash(string sessionKey)
    {
        lock (_lock)
        {
            using var cmd = Cmd("SELECT 1 FROM crashes WHERE session_key=$k", ("$k", sessionKey));
            return cmd.ExecuteScalar() is not null;
        }
    }

    /// <summary>Sessions that ended without "Closing game gracefully", newest first.</summary>
    public List<StoredSession> LoadAbruptSessions(DateTime since)
    {
        var list = new List<StoredSession>();
        lock (_lock)
        {
            using var cmd = Cmd("""
                SELECT key,pid,start,end,version,gpu,renderer,gateway,settings_dir,mem_used,mem_os,mem_total,last_area,tail
                FROM sessions WHERE end_kind='Abrupt' AND start >= $since ORDER BY start DESC
                """, ("$since", since.ToString(Ts)));
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) list.Add(ReadSession(rd));
        }
        return list;
    }

    public StoredSession? LoadSessionByPid(int pid, DateTime around)
    {
        lock (_lock)
        {
            using var cmd = Cmd("""
                SELECT key,pid,start,end,version,gpu,renderer,gateway,settings_dir,mem_used,mem_os,mem_total,last_area,tail
                FROM sessions WHERE pid=$pid AND start <= $t ORDER BY start DESC LIMIT 1
                """, ("$pid", pid), ("$t", around.ToString(Ts)));
            using var rd = cmd.ExecuteReader();
            return rd.Read() ? ReadSession(rd) : null;
        }
    }

    public int CountSessionsSince(DateTime since, string? endKind = null)
    {
        lock (_lock)
        {
            using var cmd = Cmd("SELECT COUNT(*) FROM sessions WHERE start >= $s AND ($k IS NULL OR end_kind=$k)",
                ("$s", since.ToString(Ts)), ("$k", endKind));
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Every stored area visit of the given categories, joined with its live performance samples.</summary>
    public List<VisitStats> LoadVisitStats(IEnumerable<AreaCategory> categories, DateTime since)
    {
        var cats = string.Join(',', categories.Select(c => $"'{c}'"));
        var list = new List<VisitStats>();
        lock (_lock)
        {
            using var cmd = Cmd($"""
                SELECT v.key, v.area_id, COALESCE(v.area_name, v.area_id), v.category, v.gateway, v.instance_ip,
                       v.connect_ms, v.load_s, v.start, v.end, v.disconnects, v.dc_reason, v.crashed,
                       AVG(s.ping_ms), AVG(s.ping_lost * 1.0), MAX(s.ping_ms), AVG(s.cpu), AVG(s.gpu), AVG(s.fps), MIN(s.fps_low),
                       COUNT(s.time), (SELECT version FROM sessions ss WHERE ss.key = v.session_key)
                FROM visits v LEFT JOIN samples s ON s.visit_key = v.key
                WHERE v.category IN ({cats}) AND v.start >= $since
                GROUP BY v.key
                """, ("$since", since.ToString(Ts)));
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                list.Add(new VisitStats
                {
                    Key = rd.GetString(0),
                    AreaId = rd.GetString(1),
                    AreaName = rd.GetString(2),
                    Category = Enum.TryParse<AreaCategory>(rd.GetString(3), out var c) ? c : AreaCategory.Other,
                    Gateway = rd.IsDBNull(4) ? null : rd.GetString(4),
                    InstanceIp = rd.IsDBNull(5) ? null : rd.GetString(5),
                    ConnectMs = rd.IsDBNull(6) ? null : rd.GetInt32(6),
                    LoadSeconds = rd.IsDBNull(7) ? null : rd.GetDouble(7),
                    Start = ParseTs(rd.GetString(8)),
                    End = rd.IsDBNull(9) ? null : ParseTs(rd.GetString(9)),
                    Disconnects = rd.GetInt32(10),
                    DisconnectReason = rd.IsDBNull(11) ? null : rd.GetString(11),
                    Crashed = rd.GetInt32(12) == 1,
                    AvgPingMs = rd.IsDBNull(13) ? null : rd.GetDouble(13),
                    PingLossRate = rd.IsDBNull(14) ? null : rd.GetDouble(14),
                    MaxPingMs = rd.IsDBNull(15) ? null : rd.GetDouble(15),
                    AvgCpu = rd.IsDBNull(16) ? null : rd.GetDouble(16),
                    AvgGpu = rd.IsDBNull(17) ? null : rd.GetDouble(17),
                    AvgFps = rd.IsDBNull(18) ? null : rd.GetDouble(18),
                    MinFpsLow = rd.IsDBNull(19) ? null : rd.GetDouble(19),
                    SampleCount = rd.GetInt32(20),
                    ClientVersion = rd.IsDBNull(21) ? null : rd.GetString(21),
                });
            }
        }
        return list;
    }

    private static StoredSession ReadSession(SqliteDataReader rd) => new()
    {
        Key = rd.GetString(0),
        Pid = rd.GetInt32(1),
        Start = ParseTs(rd.GetString(2)),
        End = rd.IsDBNull(3) ? null : ParseTs(rd.GetString(3)),
        ClientVersion = rd.IsDBNull(4) ? null : rd.GetString(4),
        GpuAdapter = rd.IsDBNull(5) ? null : rd.GetString(5),
        Renderer = rd.IsDBNull(6) ? null : rd.GetString(6),
        Gateway = rd.IsDBNull(7) ? null : rd.GetString(7),
        SettingsDirectory = rd.IsDBNull(8) ? null : rd.GetString(8),
        MemUsedGb = rd.IsDBNull(9) ? null : rd.GetDouble(9),
        MemOsUsedGb = rd.IsDBNull(10) ? null : rd.GetDouble(10),
        MemTotalGb = rd.IsDBNull(11) ? null : rd.GetDouble(11),
        LastArea = rd.IsDBNull(12) ? null : rd.GetString(12),
        Tail = rd.IsDBNull(13) ? [] : rd.GetString(13).Split('\n'),
    };

    private static DateTime ParseTs(string s) => DateTime.ParseExact(s, Ts, CultureInfo.InvariantCulture);

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(sql, args);
        cmd.ExecuteNonQuery();
    }

    private SqliteCommand Cmd(string sql, params (string Name, object? Value)[] args)
    {
        var cmd = _cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _tx;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public void RunInTransaction(Action a)
    {
        lock (_lock)
        {
            if (_tx is not null) { a(); return; }
            _tx = _cn.BeginTransaction();
            try
            {
                a();
                _tx.Commit();
            }
            finally
            {
                _tx.Dispose();
                _tx = null;
            }
        }
    }

    public void Dispose() => _cn.Dispose();
}

public sealed class StoredSession
{
    public required string Key { get; init; }
    public int Pid { get; init; }
    public DateTime Start { get; init; }
    public DateTime? End { get; init; }
    public string? ClientVersion { get; init; }
    public string? GpuAdapter { get; init; }
    public string? Renderer { get; init; }
    public string? Gateway { get; init; }
    public string? SettingsDirectory { get; init; }
    public double? MemUsedGb { get; init; }
    public double? MemOsUsedGb { get; init; }
    public double? MemTotalGb { get; init; }
    public string? LastArea { get; init; }
    public string[] Tail { get; init; } = [];
}

public sealed class VisitStats
{
    public required string Key { get; init; }
    public required string AreaId { get; init; }
    public required string AreaName { get; init; }
    public AreaCategory Category { get; init; }
    public string? Gateway { get; init; }
    public string? InstanceIp { get; init; }
    public int? ConnectMs { get; init; }
    public double? LoadSeconds { get; init; }
    public DateTime Start { get; init; }
    public DateTime? End { get; init; }
    public int Disconnects { get; init; }
    public string? DisconnectReason { get; init; }
    public bool Crashed { get; init; }
    public double? AvgPingMs { get; init; }
    public double? PingLossRate { get; init; }
    public double? MaxPingMs { get; init; }
    public double? AvgCpu { get; init; }
    public double? AvgGpu { get; init; }
    public double? AvgFps { get; init; }
    public double? MinFpsLow { get; init; }
    public int SampleCount { get; init; }
    /// <summary>Game client version of the session this run belongs to, e.g. "poe2_production/tags/1.0.0c".</summary>
    public string? ClientVersion { get; init; }
}
