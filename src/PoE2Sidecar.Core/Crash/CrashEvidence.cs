using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using PoE2Sidecar.Core.Platform;

namespace PoE2Sidecar.Core.Crash;

public sealed record WerCrash(
    DateTime Time, string AppName, string? AppTimestamp, string Module, string? ModuleVersion,
    string ExceptionCode, string? Offset, int? Pid, string? ModulePath, string? ReportId);

public sealed record WerHang(DateTime Time, string AppName, int? Pid);

public sealed record SystemEventInfo(DateTime Time, string Source, int Id, string Summary);

public sealed record DumpFile(string Path, DateTime Time, long Bytes);

/// <summary>
/// Gathers crash evidence Windows already records: Application/System event logs and local crash dumps.
/// Everything is read-only and needs no administrator rights.
/// </summary>
public static class CrashEvidenceCollector
{
    private static bool IsGame(string appName) =>
        GameLocator.ProcessNames.Any(n => appName.Equals(n + ".exe", StringComparison.OrdinalIgnoreCase));

    public static List<WerCrash> GameCrashes(DateTime since)
    {
        var list = new List<WerCrash>();
        foreach (var rec in Query("Application", "Application Error", [1000], since))
        {
            using (rec)
            {
                var p = rec.Properties;
                if (p.Count < 9) continue;
                var app = Str(p, 0);
                if (!IsGame(app)) continue;
                list.Add(new WerCrash(
                    rec.TimeCreated ?? DateTime.MinValue, app, Str(p, 2), Str(p, 3), Str(p, 4),
                    NormalizeCode(Str(p, 6)), Str(p, 7), ParsePid(Str(p, 8)),
                    p.Count > 11 ? Str(p, 11) : null, p.Count > 12 ? Str(p, 12) : null));
            }
        }
        return list;
    }

    public static List<WerHang> GameHangs(DateTime since)
    {
        var list = new List<WerHang>();
        foreach (var rec in Query("Application", "Application Hang", [1002], since))
        {
            using (rec)
            {
                var p = rec.Properties;
                if (p.Count < 3) continue;
                var app = Str(p, 0);
                if (!IsGame(app)) continue;
                list.Add(new WerHang(rec.TimeCreated ?? DateTime.MinValue, app, ParsePid(Str(p, 2))));
            }
        }
        return list;
    }

    /// <summary>System-level events that explain many game crashes: GPU resets, hardware errors, memory exhaustion.</summary>
    public static List<SystemEventInfo> SystemEvents(DateTime from, DateTime to)
    {
        var list = new List<SystemEventInfo>();
        (string Provider, int[] Ids, string Summary)[] wanted =
        [
            ("Display", [4101], "Display driver stopped responding and recovered (GPU TDR)"),
            ("nvlddmkm", [13, 14, 153], "NVIDIA kernel driver reported a GPU error"),
            ("amdkmdag", [4101], "AMD kernel driver reported a GPU timeout"),
            ("Microsoft-Windows-WHEA-Logger", [1, 17, 18, 19, 46, 47], "Hardware error reported (WHEA)"),
            ("Microsoft-Windows-Resource-Exhaustion-Detector", [2004], "Windows ran low on virtual memory"),
            ("Microsoft-Windows-Kernel-Power", [41], "System rebooted without shutting down cleanly"),
            ("disk", [7, 11, 51, 153], "Disk reported an I/O error"),
        ];
        foreach (var (provider, ids, summary) in wanted)
        {
            foreach (var rec in Query("System", provider, ids, from, to))
            {
                using (rec)
                    list.Add(new SystemEventInfo(rec.TimeCreated ?? DateTime.MinValue, provider, rec.Id, summary));
            }
        }
        return list.OrderBy(e => e.Time).ToList();
    }

    /// <summary>Crash dumps Windows wrote for the game (only exist if LocalDumps is enabled or WER kept them).</summary>
    public static List<DumpFile> Dumps(int? pid, DateTime around)
    {
        var list = new List<DumpFile>();
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps");
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.EnumerateFiles(dir, "*.dmp"))
        {
            var name = Path.GetFileName(f);
            if (!GameLocator.ProcessNames.Any(n => name.StartsWith(n + ".exe", StringComparison.OrdinalIgnoreCase))) continue;
            var fi = new FileInfo(f);
            bool pidMatch = pid is int p && name.Contains($".exe.{p}.", StringComparison.OrdinalIgnoreCase);
            bool timeMatch = Math.Abs((fi.LastWriteTime - around).TotalMinutes) < 5;
            if (pidMatch || (pid is null && timeMatch)) list.Add(new DumpFile(f, fi.LastWriteTime, fi.Length));
        }
        return list;
    }

    private static IEnumerable<EventRecord> Query(string log, string provider, int[] ids, DateTime from, DateTime? to = null)
    {
        var idFilter = string.Join(" or ", ids.Select(i => $"EventID={i}"));
        var fromUtc = from.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        var time = $"TimeCreated[@SystemTime>='{fromUtc}'";
        if (to is { } t) time += $" and @SystemTime<='{t.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)}'";
        time += "]";
        var xpath = $"*[System[Provider[@Name='{provider}'] and ({idFilter}) and {time}]]";

        EventLogReader reader;
        try
        {
            reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true });
        }
        catch (EventLogException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        using (reader)
        {
            while (true)
            {
                EventRecord? rec;
                try { rec = reader.ReadEvent(); }
                catch (EventLogException) { yield break; }
                if (rec is null) yield break;
                yield return rec;
            }
        }
    }

    private static string Str(IList<EventProperty> p, int i) => i < p.Count ? p[i].Value?.ToString()?.Trim() ?? "" : "";

    private static int? ParsePid(string s)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)) return hex;
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) ? dec : null;
    }

    private static string NormalizeCode(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s.StartsWith("0x")) s = s[2..];
        if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) && s.Length != 8)
            s = dec.ToString("x8", CultureInfo.InvariantCulture);
        return s;
    }
}
