using PoE2Sidecar.Core;
using PoE2Sidecar.Core.Platform;
using Xunit.Abstractions;

namespace PoE2Sidecar.Tests;

/// <summary>
/// Runs the whole engine against the real PoE2 install on this machine.
/// Only runs when POE2_SIDECAR_SMOKE=1, so CI and other machines skip it.
/// </summary>
public class RealLogSmokeTest(ITestOutputHelper output)
{
    [Fact]
    public async Task Ingests_real_log_and_discovers_crashes()
    {
        if (Environment.GetEnvironmentVariable("POE2_SIDECAR_SMOKE") != "1") return;
        Assert.NotNull(GameLocator.FindClientLog());

        var dir = Path.Combine(Path.GetTempPath(), "poe2sidecar-smoke-" + Guid.NewGuid().ToString("N"));
        using var engine = new SidecarEngine(dir);
        engine.IngestProgress += m => { if (m.Length > 0) output.WriteLine(m); };
        engine.Start();

        for (int i = 0; i < 120 && engine.LogPath is null; i++) await Task.Delay(500);
        for (int i = 0; i < 240 && engine.LoadCrashes().Count == 0 && engine.Status.Message == "Starting…"; i++) await Task.Delay(500);
        await Task.Delay(1000);

        output.WriteLine($"Log: {engine.LogPath}");
        output.WriteLine($"Status: {engine.Status}");
        var (found, msg) = await engine.RunDiscoveryAsync();
        output.WriteLine($"Discovery: {msg}");
        foreach (var c in engine.LoadCrashes().Take(6))
        {
            output.WriteLine($"--- {c.Time:yyyy-MM-dd HH:mm:ss} [{c.Kind}/{c.Classification}/{c.Confidence}] {c.Headline} report={c.SuggestReportToGgg}");
            foreach (var f in c.Findings) output.WriteLine("  finding: " + f);
            foreach (var r in c.Remediations) output.WriteLine("  fix: " + r.Title);
        }

        var trends = engine.GetTrends(includeNonMaps: false, days: 365);
        output.WriteLine($"Map/gateway rows: {trends.Rows.Count}");
        foreach (var row in trends.Rows.OrderByDescending(r => r.Runs).Take(12))
            output.WriteLine($"  {row.Map,-28} {row.GatewayName,-18} runs={row.Runs,3} load={row.AvgLoadSeconds:0.00}s connect={row.MedianConnectMs}ms dc={row.DisconnectRatePct:0}% crash={row.CrashRatePct:0}%");
        foreach (var ins in trends.Insights) output.WriteLine($"  insight [{ins.Kind}] {ins.Text}");

        if (engine.LoadCrashes().FirstOrDefault() is { } latest)
        {
            var pkg = engine.BuildCrashReport(latest);
            output.WriteLine($"Report: {pkg.ZipPath}");
            output.WriteLine(pkg.Body);
        }
        var gws = await engine.PingGatewaysAsync(2);
        foreach (var g in gws.Take(5)) output.WriteLine($"  gateway {g.Gateway.Name,-22} {g.AvgMs:0}ms lost {g.Lost}/{g.Sent}");
    }
}
