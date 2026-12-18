using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PoE2Sidecar.Core.Analysis;
using PoE2Sidecar.Core.Crash;
using PoE2Sidecar.Core.Logs;
using PoE2Sidecar.Core.Platform;
using PoE2Sidecar.Core.Sessions;

namespace PoE2Sidecar.Core.Reporting;

public sealed class ReportPackage
{
    public required string Folder { get; init; }
    public required string ZipPath { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
}

/// <summary>
/// Builds a bug report for Grinding Gear Games. Nothing is sent anywhere: the report is written to disk,
/// the user reviews it, and submits it themselves on GGG's site or by email.
/// Chat lines, the Windows user name and organisation folder names are removed.
/// </summary>
public static partial class GggReportBuilder
{
    public const string DefaultFeedbackUrl = "https://pathofexile2.com/community/feedback";
    public const string DefaultSupportEmail = "support@grindinggear.com";

    public static ReportPackage BuildCrashReport(string reportsRoot, CrashReport crash, SystemSnapshot sys, ClientConfig cfg,
        IEnumerable<CrashReport> relatedCrashes, bool includeDump)
    {
        var related = relatedCrashes.Where(c => c.SessionKey != crash.SessionKey && c.Kind == CrashKind.Crash).Take(10).ToList();
        var title = $"[Crash] {Cap(crash.ExceptionName)} in {crash.FaultingModule ?? "client"}" +
                    (crash.FaultOffset is { } off ? $" at {off}" : "") +
                    (crash.AreaName is { } a ? $" ({a})" : "");

        var sb = new StringBuilder();
        sb.AppendLine($"## {title}").AppendLine();
        sb.AppendLine("### Summary");
        sb.AppendLine($"The client crashed at {crash.Time:yyyy-MM-dd HH:mm} (local time) {(crash.AreaName is null ? "" : $"in {crash.AreaName} ")}" +
                      $"while connected to the {Gateways.DisplayName(crash.Gateway)} gateway.");
        sb.AppendLine($"Sidecar diagnosis: {crash.Headline} (confidence: {crash.Confidence}).").AppendLine();

        sb.AppendLine("### Crash details");
        sb.AppendLine($"- Client version: {crash.ClientVersion ?? "unknown"}");
        sb.AppendLine($"- Executable build timestamp: {crash.AppTimestamp ?? "unknown"}");
        sb.AppendLine($"- Exception: 0x{crash.ExceptionCode ?? "?"} ({crash.ExceptionName ?? "unknown"})");
        sb.AppendLine($"- Faulting module: {crash.FaultingModule ?? "unknown"}, offset {crash.FaultOffset ?? "?"}");
        if (crash.WerReportId is { } rid) sb.AppendLine($"- Windows Error Reporting ID: {rid}");
        sb.AppendLine($"- Renderer: {crash.Renderer ?? "unknown"}");
        sb.AppendLine($"- Crash dump: {(includeDump && crash.DumpPath is not null ? "attached" : crash.DumpPath is not null ? "available on request" : "none")}");
        sb.AppendLine();

        if (related.Count > 0)
        {
            sb.AppendLine("### Other recent crashes");
            foreach (var r in related)
                sb.AppendLine($"- {r.Time:yyyy-MM-dd HH:mm} 0x{r.ExceptionCode} in {r.FaultingModule} at {r.FaultOffset}, build {r.AppTimestamp}, {r.AreaName ?? "unknown area"}");
            sb.AppendLine();
        }

        sb.AppendLine("### What I already tried");
        sb.AppendLine("- (fill in: verified files / switched renderer / updated driver / ...)").AppendLine();

        AppendSystem(sb, sys, cfg);
        sb.AppendLine("### Evidence");
        foreach (var e in crash.Evidence) sb.AppendLine($"- {Redact(e)}");
        sb.AppendLine();
        sb.AppendLine("The last lines of Client.txt before the crash are attached (chat removed).");

        var folder = NewFolder(reportsRoot, "crash", crash.Time);
        File.WriteAllText(Path.Combine(folder, "report.md"), sb.ToString());
        File.WriteAllLines(Path.Combine(folder, "client-log-excerpt.txt"), RedactLines(crash.LogTail));
        if (includeDump && crash.DumpPath is { } dump && File.Exists(dump))
        {
            try { File.Copy(dump, Path.Combine(folder, Path.GetFileName(dump)), overwrite: true); }
            catch (IOException) { }
        }
        return Package(folder, title, sb.ToString());
    }

    public static ReportPackage BuildServerReport(string reportsRoot, IReadOnlyList<Insight> insights, IReadOnlyList<MapGatewayRow> rows,
        IReadOnlyList<VisitAffected> affected, SystemSnapshot sys, ClientConfig cfg)
    {
        var gw = affected.Select(a => a.Gateway).Where(g => g is not null).GroupBy(g => g).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        var title = $"[Server] Disconnects/latency on {Gateways.DisplayName(gw)} gateway";

        var sb = new StringBuilder();
        sb.AppendLine($"## {title}").AppendLine();
        sb.AppendLine("### Summary");
        foreach (var i in insights) sb.AppendLine($"- {i.Text}");
        sb.AppendLine();

        if (affected.Count > 0)
        {
            sb.AppendLine("### Affected runs (local time)");
            sb.AppendLine("| Time | Area | Gateway | Instance server | Connect ms | Disconnect reason |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (var a in affected.Take(40))
                sb.AppendLine($"| {a.Time:yyyy-MM-dd HH:mm} | {a.Area} | {Gateways.DisplayName(a.Gateway)} | {a.InstanceIp ?? "?"} | {a.ConnectMs?.ToString() ?? "?"} | {a.Reason ?? ""} |");
            sb.AppendLine();
        }

        var relevantMaps = affected.Select(a => a.Area).ToHashSet();
        var relevantRows = rows.Where(r => relevantMaps.Contains(r.Map)).ToList();
        if (relevantRows.Count > 0)
        {
            sb.AppendLine("### Per-gateway comparison for these areas");
            sb.AppendLine("| Area | Gateway | Runs | Avg load | Connect ms | Ping | Disconnect % |");
            sb.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var r in relevantRows)
                sb.AppendLine($"| {r.Map} | {r.GatewayName} | {r.Runs} | {F(r.AvgLoadSeconds, "0.0s")} | {F(r.MedianConnectMs, "0")} | {F(r.AvgPingMs, "0")} | {r.DisconnectRatePct:0} |");
            sb.AppendLine();
        }

        AppendSystem(sb, sys, cfg);
        sb.AppendLine("Data collected by a read-only log/telemetry sidecar from Client.txt and Windows performance counters.");

        var folder = NewFolder(reportsRoot, "server", DateTime.Now);
        File.WriteAllText(Path.Combine(folder, "report.md"), sb.ToString());
        return Package(folder, title, sb.ToString());
    }

    private static void AppendSystem(StringBuilder sb, SystemSnapshot sys, ClientConfig cfg)
    {
        sb.AppendLine("### System");
        foreach (var l in sys.Describe()) sb.AppendLine($"- {l}");
        var settings = cfg.StabilityRelevant().ToList();
        if (settings.Count > 0) sb.AppendLine($"- Game settings: {string.Join(", ", settings)}");
        sb.AppendLine();
    }

    private static ReportPackage Package(string folder, string title, string body)
    {
        var zip = folder + ".zip";
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(folder, zip);
        return new ReportPackage { Folder = folder, ZipPath = zip, Title = title, Body = body };
    }

    private static string NewFolder(string root, string kind, DateTime t)
    {
        var folder = Path.Combine(root, $"{t:yyyyMMdd-HHmmss}-{kind}");
        Directory.CreateDirectory(folder);
        return folder;
    }

    [GeneratedRegex(@"(?i)([a-z]:[\\/]+Users[\\/]+)[^\\/\s'""]+")] private static partial Regex UserPathRx();
    [GeneratedRegex(@"(?i)OneDrive - [^\\/'""]+")] private static partial Regex OneDriveOrgRx();
    [GeneratedRegex(@"(?i)Joined guild named .*")] private static partial Regex GuildRx();
    [GeneratedRegex(@"(?i)\b[\w.+-]+@[\w-]+\.[\w.]+\b")] private static partial Regex EmailRx();

    public static string Redact(string s)
    {
        s = UserPathRx().Replace(s, "$1<user>");
        s = OneDriveOrgRx().Replace(s, "OneDrive - <org>");
        s = GuildRx().Replace(s, "Joined guild <redacted>");
        s = EmailRx().Replace(s, "<email>");
        var user = Environment.UserName;
        if (user.Length >= 3) s = s.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        return s;
    }

    public static IEnumerable<string> RedactLines(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var parsed = LogLineParser.Parse(raw);
            if (parsed is { IsChat: true }) continue;
            yield return Redact(raw);
        }
    }

    private static string F(double? v, string fmt) => v is double d ? d.ToString(fmt.Replace("s", "")) + (fmt.EndsWith('s') ? "s" : "") : "-";
    private static string Cap(string? s) => string.IsNullOrEmpty(s) ? "Crash" : char.ToUpperInvariant(s[0]) + s[1..];
}

public sealed record VisitAffected(DateTime Time, string Area, string? Gateway, string? InstanceIp, int? ConnectMs, string? Reason);
