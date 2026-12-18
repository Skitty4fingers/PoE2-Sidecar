using PoE2Sidecar.Core.Sessions;
using PoE2Sidecar.Core.Storage;

namespace PoE2Sidecar.Core.Analysis;

public sealed class MapGatewayRow
{
    public required string Map { get; init; }
    public required string Gateway { get; init; }
    public string GatewayName => Gateways.DisplayName(Gateway);
    public string GatewayShortName => Gateways.ShortName(Gateway);
    public int Runs { get; init; }
    public double? AvgLoadSeconds { get; init; }
    public double? MedianConnectMs { get; init; }
    public double? AvgPingMs { get; init; }
    public double? PingLossPct { get; init; }
    public double DisconnectRatePct { get; init; }
    public double CrashRatePct { get; init; }
    public double? AvgFps { get; init; }
}

public enum InsightKind { Info, Better, Worse, ServerSide }

public enum InsightConfidence { Low, Medium, High }

public sealed record Insight(InsightKind Kind, string Text, bool SuggestsGggReport = false, string? Detail = null,
    InsightConfidence? Confidence = null);

public sealed class TrendResult
{
    public List<MapGatewayRow> Rows { get; init; } = new();
    public List<Insight> Insights { get; init; } = new();
}

/// <summary>Finds map/gateway patterns in recorded area visits: load times, connect times, ping, disconnects, crashes, FPS.</summary>
public static class TrendAnalyzer
{
    public const int MinRunsPerGroup = 3;

    private sealed record Metric(string Name, Func<IReadOnlyList<VisitStats>, double?> Value, bool HigherIsBetter,
        double MinAbsDiff, double MinRelDiff, Func<double, string> Format);

    private static readonly Metric[] Metrics =
    [
        new("load time", g => Avg(g, v => v.LoadSeconds), false, 0.3, 0.25, v => $"{v:0.0}s"),
        new("connect time", g => Median(g, v => v.ConnectMs), false, 10, 0.25, v => $"{v:0}ms"),
        new("ping", g => Avg(g, v => v.AvgPingMs), false, 10, 0.2, v => $"{v:0}ms"),
        new("disconnects", g => Rate(g, v => v.Disconnects > 0), false, 5, 0.5, v => $"{v:0}%"),
        new("crashes", g => Rate(g, v => v.Crashed), false, 5, 0.5, v => $"{v:0}%"),
        new("FPS", g => Avg(g, v => v.AvgFps), true, 5, 0.1, v => $"{v:0}"),
    ];

    /// <summary>Runs needed per gateway before the all-maps comparison is made.</summary>
    public const int MinRunsOverall = MinRunsPerGroup * 3;

    public static TrendResult Analyze(IReadOnlyList<VisitStats> visits)
    {
        var result = new TrendResult();
        var withGw = visits.Where(v => v.Gateway is not null).ToList();
        if (withGw.Count == 0)
        {
            result.Insights.Add(new Insight(InsightKind.Info, "No map runs recorded yet. Trends appear after a few maps."));
            return result;
        }

        // Per map × gateway table.
        foreach (var g in withGw.GroupBy(v => (v.AreaName, v.Gateway!)).OrderBy(g => g.Key.AreaName).ThenBy(g => g.Key.Item2))
        {
            var list = g.ToList();
            result.Rows.Add(new MapGatewayRow
            {
                Map = g.Key.AreaName,
                Gateway = g.Key.Item2,
                Runs = list.Count,
                AvgLoadSeconds = Avg(list, v => v.LoadSeconds),
                MedianConnectMs = Median(list, v => v.ConnectMs),
                AvgPingMs = Avg(list, v => v.AvgPingMs),
                PingLossPct = Avg(list, v => v.PingLossRate) * 100,
                DisconnectRatePct = Rate(list, v => v.Disconnects > 0) ?? 0,
                CrashRatePct = Rate(list, v => v.Crashed) ?? 0,
                AvgFps = Avg(list, v => v.AvgFps),
            });
        }

        var gaps = new List<string>();
        CompareGateways(withGw, "All maps", MinRunsOverall, result.Insights, gaps);
        foreach (var map in withGw.GroupBy(v => v.AreaName).OrderBy(g => g.Key))
            CompareGateways(map.ToList(), map.Key, MinRunsPerGroup, result.Insights, gaps: null);
        ProblemMaps(withGw, result.Insights);
        ServerSideSignals(withGw, result.Insights);

        if (result.Insights.Count == 0)
            result.Insights.Add(new Insight(InsightKind.Info,
                $"No clear differences across {withGw.Count} runs. A map is compared once it has {MinRunsPerGroup} runs on each of two gateways " +
                $"on the same game version; all maps together need {MinRunsOverall} runs per gateway."));
        if (gaps.Count > 0)
            result.Insights.Add(new Insight(InsightKind.Info, "Not enough data to compare yet: " + string.Join("; ", gaps) + "."));
        return result;
    }

    /// <summary>
    /// Compares every pair of gateways that has enough runs, using only runs from game versions both gateways were played on
    /// (so a patch can't masquerade as a gateway difference). Emits one insight per pair listing every metric that differs.
    /// </summary>
    private static void CompareGateways(List<VisitStats> visits, string scope, int minRuns, List<Insight> insights, List<string>? gaps)
    {
        var byGw = visits.GroupBy(v => v.Gateway!).ToDictionary(g => g.Key, g => g.ToList());
        var qualifying = byGw.Where(kv => kv.Value.Count >= minRuns).OrderByDescending(kv => kv.Value.Count).Select(kv => kv.Key).ToList();

        if (gaps is not null)
            foreach (var (gw, runs) in byGw.Where(kv => kv.Value.Count < minRuns).OrderByDescending(kv => kv.Value.Count))
                gaps.Add($"{Gateways.DisplayName(gw)} has {runs.Count} map run{(runs.Count == 1 ? "" : "s")} (needs {minRuns})");

        for (int i = 0; i < qualifying.Count; i++)
        for (int j = i + 1; j < qualifying.Count; j++)
        {
            var (a, b) = (qualifying[i], qualifying[j]);
            var shared = byGw[a].Select(VersionKey).ToHashSet();
            shared.IntersectWith(byGw[b].Select(VersionKey));
            var ra = byGw[a].Where(v => shared.Contains(VersionKey(v))).ToList();
            var rb = byGw[b].Where(v => shared.Contains(VersionKey(v))).ToList();
            if (ra.Count < minRuns || rb.Count < minRuns)
            {
                gaps?.Add($"{Gateways.DisplayName(a)} and {Gateways.DisplayName(b)} don't have {minRuns} runs each on the same game version");
                continue;
            }

            var aBetter = new List<string>();
            var bBetter = new List<string>();
            foreach (var m in Metrics)
            {
                if (m.Value(ra) is not double va || m.Value(rb) is not double vb) continue;
                var abs = Math.Abs(va - vb);
                var rel = abs / Math.Max(Math.Max(Math.Abs(va), Math.Abs(vb)), 1e-9);
                if (abs < m.MinAbsDiff || rel < m.MinRelDiff) continue;
                bool aWins = m.HigherIsBetter ? va > vb : va < vb;
                (aWins ? aBetter : bBetter).Add($"{m.Name} {m.Format(aWins ? va : vb)} vs {m.Format(aWins ? vb : va)}");
            }
            if (aBetter.Count == 0 && bBetter.Count == 0) continue;

            var (an, bn) = (Gateways.DisplayName(a), Gateways.DisplayName(b));
            var parts = new List<string>();
            if (aBetter.Count > 0) parts.Add($"{an} is better on {string.Join(", ", aBetter)}");
            if (bBetter.Count > 0) parts.Add($"{bn} is better on {string.Join(", ", bBetter)}");

            var (conf, why) = Confidence(an, ra, bn, rb);
            var detail = why;
            int dropped = byGw[a].Count + byGw[b].Count - ra.Count - rb.Count;
            if (dropped > 0)
                detail += $" {dropped} run{(dropped == 1 ? "" : "s")} from game versions played on only one of the two gateways were left out.";
            if (!Overlaps(ra, rb))
                detail += " The runs were played on different days, so something else that changed in between could explain the gap.";

            insights.Add(new Insight(InsightKind.Better, $"{scope}: {an} vs {bn}. {string.Join("; ", parts)}.",
                Detail: detail.Trim(), Confidence: conf));
        }
    }

    private static string VersionKey(VisitStats v) => v.ClientVersion ?? "";

    /// <summary>Confidence from the thinner side of the comparison: how many runs, spread over how many days.</summary>
    private static (InsightConfidence, string) Confidence(string an, List<VisitStats> ra, string bn, List<VisitStats> rb)
    {
        var (thinName, thin) = ra.Count <= rb.Count ? (an, ra) : (bn, rb);
        int days = thin.Select(v => v.Start.Date).Distinct().Count();
        var conf = thin.Count >= 25 && days >= 3 ? InsightConfidence.High
                 : thin.Count >= 10 && days >= 2 ? InsightConfidence.Medium
                 : InsightConfidence.Low;
        return (conf, $"{conf} confidence: {thinName} has {thin.Count} runs over {days} day{(days == 1 ? "" : "s")} ({ra.Count} vs {rb.Count} runs compared).");
    }

    private static bool Overlaps(List<VisitStats> a, List<VisitStats> b)
    {
        var (a0, a1) = (a.Min(v => v.Start.Date), a.Max(v => v.Start.Date));
        var (b0, b1) = (b.Min(v => v.Start.Date), b.Max(v => v.Start.Date));
        return a0 <= b1 && b0 <= a1;
    }

    private static void ProblemMaps(List<VisitStats> visits, List<Insight> insights)
    {
        var overallCrash = Rate(visits, v => v.Crashed) ?? 0;
        var overallDc = Rate(visits, v => v.Disconnects > 0) ?? 0;
        foreach (var map in visits.GroupBy(v => v.AreaName))
        {
            var list = map.ToList();
            int crashes = list.Count(v => v.Crashed);
            var rate = Rate(list, v => v.Crashed) ?? 0;
            if (crashes >= 2 && rate >= Math.Max(2 * overallCrash, 10))
                insights.Add(new Insight(InsightKind.Worse,
                    $"{map.Key}: {crashes} crashes in {list.Count} runs ({rate:0}% vs {overallCrash:0}% across all maps). Something in this map's content triggers it.",
                    SuggestsGggReport: true,
                    Detail: "A crash that concentrates in one map is usually a game-side bug in that map's assets or mechanics."));

            int dcs = list.Count(v => v.Disconnects > 0);
            var dcRate = Rate(list, v => v.Disconnects > 0) ?? 0;
            if (dcs >= 2 && dcRate >= Math.Max(2 * overallDc, 10))
                insights.Add(new Insight(InsightKind.Worse,
                    $"{map.Key}: disconnects in {dcs} of {list.Count} runs ({dcRate:0}% vs {overallDc:0}% overall).",
                    SuggestsGggReport: true));
        }
    }

    /// <summary>Patterns that point at the servers rather than the PC.</summary>
    private static void ServerSideSignals(List<VisitStats> visits, List<Insight> insights)
    {
        var since = DateTime.Now.AddDays(-7);
        var recentDc = visits.Where(v => v.Disconnects > 0 && v.Start >= since).ToList();

        var realm = recentDc.Where(v => v.DisconnectReason is { } r &&
            (r.Contains("lost contact with the realm", StringComparison.OrdinalIgnoreCase) ||
             r.Contains("Failed to join any instances", StringComparison.OrdinalIgnoreCase) ||
             r.Contains("Failed to connect to instance", StringComparison.OrdinalIgnoreCase))).ToList();
        if (realm.Count > 0)
            insights.Add(new Insight(InsightKind.ServerSide,
                $"{realm.Count} disconnect(s) in the last 7 days were reported by the game as server-side " +
                $"(\"{realm[0].DisconnectReason}\").",
                SuggestsGggReport: true,
                Detail: "These messages come from GGG's servers, not your connection."));

        if (recentDc.Count >= 3)
        {
            var byGw = recentDc.GroupBy(v => v.Gateway!).OrderByDescending(g => g.Count()).First();
            var share = (double)byGw.Count() / recentDc.Count;
            var gwRuns = visits.Count(v => v.Gateway == byGw.Key && v.Start >= since);
            var otherGwRuns = visits.Count(v => v.Gateway != byGw.Key && v.Start >= since);
            if (share >= 0.7 && otherGwRuns >= MinRunsPerGroup * 2)
                insights.Add(new Insight(InsightKind.ServerSide,
                    $"{byGw.Count()} of {recentDc.Count} recent disconnects happened on {Gateways.DisplayName(byGw.Key)} " +
                    $"({gwRuns} runs there) while other gateways were stable ({otherGwRuns} runs).",
                    SuggestsGggReport: true,
                    Detail: "When only one gateway drops you, the problem is more likely that gateway's servers or the route to it than your PC."));
        }

        // Instance server subnets (/24) that perform clearly worse than the rest of the same gateway.
        foreach (var gw in visits.Where(v => v.InstanceIp is not null).GroupBy(v => v.Gateway!))
        {
            var subnets = gw.GroupBy(v => Subnet(v.InstanceIp!)).Where(g => g.Count() >= MinRunsPerGroup).ToList();
            if (subnets.Count < 2) continue;
            var gwDc = Rate(gw.ToList(), v => v.Disconnects > 0) ?? 0;
            foreach (var sn in subnets)
            {
                var snDc = Rate(sn.ToList(), v => v.Disconnects > 0) ?? 0;
                if (sn.Count(v => v.Disconnects > 0) >= 2 && snDc >= Math.Max(3 * gwDc, 15) && gwDc < snDc)
                    insights.Add(new Insight(InsightKind.ServerSide,
                        $"Instance servers in {sn.Key}.x ({Gateways.DisplayName(gw.Key)}) disconnect in {snDc:0}% of runs vs {gwDc:0}% for that gateway overall.",
                        SuggestsGggReport: true,
                        Detail: "A single bad server group inside a gateway is something only GGG can fix."));
                var snPing = Avg(sn.ToList(), v => v.AvgPingMs);
                var gwPing = Avg(gw.ToList(), v => v.AvgPingMs);
                if (snPing is double sp && gwPing is double gp && sp - gp > 25 && sp > gp * 1.4)
                    insights.Add(new Insight(InsightKind.ServerSide,
                        $"Instance servers in {sn.Key}.x ({Gateways.DisplayName(gw.Key)}) average {sp:0}ms ping vs {gp:0}ms for that gateway.",
                        SuggestsGggReport: true));
            }
        }
    }

    public static string Subnet(string ip)
    {
        var i = ip.LastIndexOf('.');
        return i > 0 ? ip[..i] : ip;
    }

    private static double? Avg(IReadOnlyList<VisitStats> g, Func<VisitStats, double?> f)
    {
        var vals = g.Select(f).Where(v => v is not null).Select(v => v!.Value).ToList();
        return vals.Count == 0 ? null : vals.Average();
    }

    private static double? Median(IReadOnlyList<VisitStats> g, Func<VisitStats, int?> f)
    {
        var vals = g.Select(f).Where(v => v is not null).Select(v => (double)v!.Value).OrderBy(v => v).ToList();
        if (vals.Count == 0) return null;
        int mid = vals.Count / 2;
        return vals.Count % 2 == 1 ? vals[mid] : (vals[mid - 1] + vals[mid]) / 2;
    }

    private static double? Rate(IReadOnlyList<VisitStats> g, Func<VisitStats, bool> f) =>
        g.Count == 0 ? null : 100.0 * g.Count(f) / g.Count;
}
