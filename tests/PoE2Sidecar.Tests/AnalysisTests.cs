using PoE2Sidecar.Core.Analysis;
using PoE2Sidecar.Core.Crash;
using PoE2Sidecar.Core.Logs;
using PoE2Sidecar.Core.Reporting;
using PoE2Sidecar.Core.Sessions;
using PoE2Sidecar.Core.Storage;

namespace PoE2Sidecar.Tests;

public class CrashAnalyzerTests
{
    private static WerCrash Wer(string module, string code, string offset, DateTime t, string ts = "6b236ff9") =>
        new(t, "PathOfExileSteam.exe", ts, module, "0.0.0.0", code, "0x" + offset, 37904, null, Guid.NewGuid().ToString());

    private static CrashContext Ctx(WerCrash? w, IReadOnlyList<WerCrash>? recent = null, IReadOnlyList<SystemEventInfo>? sys = null,
        IReadOnlyList<string>? tail = null) => new()
    {
        SessionKey = "37904@2026-12-17T15:04:32",
        Pid = 37904,
        SessionStart = new DateTime(2026, 12, 17, 15, 4, 32),
        LastLogTime = new DateTime(2026, 12, 17, 15, 5, 29),
        AreaName = "Atlas",
        Gateway = "sjc",
        Renderer = "DirectX 12",
        Wer = w,
        RecentCrashes = recent ?? (w is null ? [] : [w]),
        SystemEvents = sys ?? [],
        LogTail = tail ?? [],
    };

    [Fact]
    public void Repeated_access_violations_in_game_exe_are_game_bugs_worth_reporting()
    {
        var t = new DateTime(2026, 12, 17, 15, 5, 41);
        var w = Wer("PathOfExileSteam.exe", "c0000005", "000000000209314b", t);
        var recent = new[]
        {
            Wer("PathOfExileSteam.exe", "c0000005", "000000000312972d", t.AddMinutes(-1)),
            Wer("PathOfExileSteam.exe", "c0000005", "0000000002bdc5a1", t.AddMinutes(-4)),
            w,
        };
        var r = CrashAnalyzer.Analyze(Ctx(w, recent));
        Assert.Equal(CrashClass.GameClient, r.Classification);
        Assert.True(r.SuggestReportToGgg);
        Assert.Equal("access violation", r.ExceptionName);
        Assert.Contains(r.Findings, f => f.Contains("3 times"));
        Assert.Contains(r.Remediations, x => x.Title.Contains("Vulkan"));
        Assert.Contains(r.Remediations, x => x.Title.Contains("Verify game files"));
    }

    [Fact]
    public void Driver_module_is_driver_issue_not_reported()
    {
        var w = Wer("nvwgf2umx.dll", "c0000005", "1234", DateTime.Now);
        var r = CrashAnalyzer.Analyze(Ctx(w));
        Assert.Equal(CrashClass.GpuDriver, r.Classification);
        Assert.False(r.SuggestReportToGgg);
    }

    [Fact]
    public void Overlay_module_detected()
    {
        var r = CrashAnalyzer.Analyze(Ctx(Wer("RTSSHooks64.dll", "c0000005", "10", DateTime.Now)));
        Assert.Equal(CrashClass.Overlay, r.Classification);
        Assert.Contains("RivaTuner", r.Headline);
    }

    [Fact]
    public void Whea_event_means_hardware()
    {
        var w = Wer("PathOfExileSteam.exe", "c0000005", "10", DateTime.Now);
        var r = CrashAnalyzer.Analyze(Ctx(w, sys: [new SystemEventInfo(DateTime.Now, "Microsoft-Windows-WHEA-Logger", 19, "Hardware error")]));
        Assert.Equal(CrashClass.Hardware, r.Classification);
    }

    [Fact]
    public void No_evidence_is_unexplained_exit()
    {
        var r = CrashAnalyzer.Analyze(Ctx(null));
        Assert.Equal(CrashKind.UnexplainedExit, r.Kind);
    }

    [Fact]
    public void Detects_crash_during_load()
    {
        Assert.True(CrashAnalyzer.LooksLikeCrashDuringLoad([
            "... [LOADING SCREEN] (Atlas) Duration = 1 seconds",
            "2026/12/17 14:41:23 80850968 2caa05ff [DEBUG Client 42224] Generating level 66 area \"MapExcavation\" with seed 1",
        ]));
        Assert.False(CrashAnalyzer.LooksLikeCrashDuringLoad([
            "2026/12/17 14:41:23 80850968 2caa05ff [DEBUG Client 42224] Generating level 66 area \"MapExcavation\" with seed 1",
            "2026/12/17 14:41:23 80851609 4cba6a99 [INFO Client 42224] [LOADING SCREEN] (Digsite) Duration = 0.7 seconds",
        ]));
    }

    [Fact]
    public void Report_json_round_trips()
    {
        var r = CrashAnalyzer.Analyze(Ctx(Wer("PathOfExileSteam.exe", "c0000005", "10", DateTime.Now)));
        var back = CrashReport.FromJson(r.ToJson())!;
        Assert.Equal(r.Headline, back.Headline);
        Assert.Equal(r.Remediations.Count, back.Remediations.Count);
    }
}

public class TrendAnalyzerTests
{
    private static VisitStats V(string map, string gw, double load, bool dc = false, bool crash = false, string ip = "1.2.3.4",
        int connect = 30, string version = "poe2_production/tags/1.0.0c", int daysAgo = 0) => new()
    {
        Key = Guid.NewGuid().ToString(), AreaId = "Map" + map, AreaName = map, Category = AreaCategory.Map, Gateway = gw,
        InstanceIp = ip, ConnectMs = connect, LoadSeconds = load, Start = DateTime.Now.AddDays(-daysAgo).AddHours(-1),
        Disconnects = dc ? 1 : 0, DisconnectReason = dc ? "An unexpected disconnection occurred." : null, Crashed = crash,
        ClientVersion = version,
    };

    [Fact]
    public void Finds_gateway_where_map_loads_faster()
    {
        var visits = new List<VisitStats>();
        for (int i = 0; i < 4; i++) visits.Add(V("Digsite", "dal", 1.0));
        for (int i = 0; i < 4; i++) visits.Add(V("Digsite", "sjc", 2.0));
        var r = TrendAnalyzer.Analyze(visits);
        Assert.Contains(r.Insights, i => i.Text.StartsWith("Digsite:") && i.Text.Contains("Texas (US) is better on load time 1.0s vs 2.0s"));
        Assert.Equal(2, r.Rows.Count);
    }

    [Fact]
    public void One_insight_per_gateway_pair_lists_every_metric()
    {
        var visits = new List<VisitStats>();
        for (int i = 0; i < 4; i++) visits.Add(V("Digsite", "dal", 1.0, connect: 30));
        for (int i = 0; i < 4; i++) visits.Add(V("Digsite", "sjc", 2.0, connect: 80));
        var pair = Assert.Single(TrendAnalyzer.Analyze(visits).Insights, i => i.Kind == InsightKind.Better);
        Assert.Contains("load time 1.0s vs 2.0s", pair.Text);
        Assert.Contains("connect time 30ms vs 80ms", pair.Text);
    }

    [Fact]
    public void Mixed_results_name_each_gateway_where_it_wins()
    {
        var visits = new List<VisitStats>();
        for (int i = 0; i < 4; i++) visits.Add(V("Digsite", "dal", 1.0, connect: 80));
        for (int i = 0; i < 4; i++) visits.Add(V("Digsite", "sjc", 2.0, connect: 30));
        var pair = Assert.Single(TrendAnalyzer.Analyze(visits).Insights, i => i.Kind == InsightKind.Better);
        Assert.Contains("Texas (US) is better on load time", pair.Text);
        Assert.Contains("California (US) is better on connect time", pair.Text);
    }

    [Fact]
    public void Runs_from_different_game_versions_are_not_compared()
    {
        var visits = new List<VisitStats>();
        for (int i = 0; i < 10; i++) visits.Add(V("Digsite", "dal", 1.0, version: "4.1.0e"));
        for (int i = 0; i < 10; i++) visits.Add(V("Digsite", "sjc", 3.0, version: "1.0.0c"));
        var r = TrendAnalyzer.Analyze(visits);
        Assert.DoesNotContain(r.Insights, i => i.Kind == InsightKind.Better);
        Assert.Contains(r.Insights, i => i.Kind == InsightKind.Info && i.Text.Contains("same game version"));
    }

    [Fact]
    public void Thin_data_is_low_confidence()
    {
        var visits = new List<VisitStats>();
        for (int i = 0; i < 3; i++) visits.Add(V("Digsite", "dal", 1.0));
        for (int i = 0; i < 30; i++) visits.Add(V("Digsite", "sjc", 2.0, daysAgo: i % 5));
        var pair = TrendAnalyzer.Analyze(visits).Insights.First(i => i.Kind == InsightKind.Better);
        Assert.Equal(InsightConfidence.Low, pair.Confidence);
        Assert.Contains("Texas (US) has 3 runs over 1 day", pair.Detail);
    }

    [Fact]
    public void Lists_gateways_without_enough_runs()
    {
        var visits = new List<VisitStats> { V("Digsite", "dal", 1.0) };
        for (int i = 0; i < 12; i++) visits.Add(V("Digsite", "sjc", 2.0));
        var r = TrendAnalyzer.Analyze(visits);
        Assert.Contains(r.Insights, i => i.Kind == InsightKind.Info && i.Text.Contains("Texas (US) has 1 map run (needs 9)"));
    }

    [Fact]
    public void Disconnects_concentrated_on_one_gateway_suggest_server_issue()
    {
        var visits = new List<VisitStats>();
        for (int i = 0; i < 6; i++) visits.Add(V("Digsite", "sjc", 1.0, dc: i < 4));
        for (int i = 0; i < 8; i++) visits.Add(V("Digsite", "dal", 1.0));
        var r = TrendAnalyzer.Analyze(visits);
        Assert.Contains(r.Insights, i => i.Kind == InsightKind.ServerSide && i.SuggestsGggReport && i.Text.Contains("California"));
    }

    [Fact]
    public void Too_few_runs_gives_no_comparison()
    {
        var r = TrendAnalyzer.Analyze([V("Digsite", "dal", 1.0), V("Digsite", "sjc", 3.0)]);
        Assert.DoesNotContain(r.Insights, i => i.Kind == InsightKind.Better);
    }
}

public class RedactionTests
{
    [Fact]
    public void Removes_user_paths_org_and_chat()
    {
        var lines = new[]
        {
            @"2025/01/07 21:28:29 18207484 b3949654 [INFO Client 34932] [ENGINE] Settings directory: C:\Users\Someone\OneDrive - Contoso\Documents\My Games\Path of Exile 2\",
            "2026/12/17 14:51:06 81434234 3ef23181 [INFO Client 42224] #Stabstabzz: only a mirror beats a divine",
            "2026/12/17 14:41:23 80851343 669e95f1 [DEBUG Client 42224] Joined guild named Go outside nerd... with 8 members ",
        };
        var outp = GggReportBuilder.RedactLines(lines).ToList();
        Assert.Equal(2, outp.Count);
        Assert.Contains(@"C:\Users\<user>\OneDrive - <org>\Documents", outp[0]);
        Assert.DoesNotContain("Go outside nerd", outp[1]);
    }
}

public class LogTailerTests
{
    [Fact]
    public void Reads_appended_lines_and_resumes_from_offset()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "line one\r\nline two\r\npartial");
            var t = new LogTailer(path, 0);
            var first = t.ReadNewLines();
            Assert.Equal(["line one", "line two"], first.Select(x => x.Text));
            Assert.Equal(10, first[1].Offset);

            File.AppendAllText(path, " done\nline four\n");
            var second = t.ReadNewLines();
            Assert.Equal(["partial done", "line four"], second.Select(x => x.Text));
            Assert.Equal(20, second[0].Offset);

            var resumed = new LogTailer(path, second[1].Offset).ReadNewLines();
            Assert.Equal(["line four"], resumed.Select(x => x.Text));
        }
        finally { File.Delete(path); }
    }
}
