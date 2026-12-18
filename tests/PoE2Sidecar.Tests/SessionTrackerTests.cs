using PoE2Sidecar.Core.Logs;
using PoE2Sidecar.Core.Sessions;

namespace PoE2Sidecar.Tests;

public class SessionTrackerTests
{
    private static readonly string[] MapRun =
    [
        "2026/12/17 14:30:00 ***** LOG FILE OPENING *****",
        "2026/12/17 14:30:00 18207109 a1e2d233 [INFO Client 42224] [HTTP2] User agent: PoE poe2_production/tags/4.1.0e Windows x64",
        "2026/12/17 14:30:05 82620281 4f3e48c6 [INFO Client 42224] Connected to dal.login.pathofexile2.com in 12ms.",
        "2026/12/17 14:41:23 80850875 91c6ce0 [INFO Client 42224] Connecting to instance server at 172.240.160.179:21360 ",
        "2026/12/17 14:41:23 80850921 91c4ec5 [DEBUG Client 42224] Connect time to instance server was 31ms",
        "2026/12/17 14:41:23 80850968 2caa05ff [DEBUG Client 42224] Generating level 66 area \"MapExcavation\" with seed 1957972614",
        "2026/12/17 14:41:23 80851046 775ae813 [INFO Client 42224] [SCENE] Set Source [Digsite]",
        "2026/12/17 14:41:23 80851609 4cba6a99 [INFO Client 42224] [LOADING SCREEN] (Digsite) Duration = 0.746833 seconds",
        "2026/12/17 14:41:36 80863921 3ef23181 [INFO Client 42224] #someone: hello",
    ];

    private static SessionTracker Feed(IEnumerable<string> lines, List<AreaVisit>? ended = null, List<GameSession>? sessions = null)
    {
        var t = new SessionTracker();
        if (ended is not null) t.AreaEnded += ended.Add;
        if (sessions is not null) t.SessionEnded += sessions.Add;
        foreach (var raw in lines) t.Feed(LogLineParser.Parse(raw)!);
        return t;
    }

    [Fact]
    public void Builds_map_visit_with_gateway_connect_and_load_time()
    {
        var t = Feed(MapRun);
        var v = t.Current!.CurrentArea!;
        Assert.Equal("MapExcavation", v.AreaId);
        Assert.Equal("Digsite", v.AreaName);
        Assert.Equal(AreaCategory.Map, v.Category);
        Assert.Equal("dal", v.Gateway);
        Assert.Equal("172.240.160.179", v.InstanceIp);
        Assert.Equal(31, v.InstanceConnectMs);
        Assert.Equal(0.746833, v.LoadSeconds!.Value, 5);
        Assert.Equal("poe2_production/tags/4.1.0e", t.Current.ClientVersion);
        Assert.DoesNotContain(t.Current.Tail, l => l.Contains("#someone"));
    }

    [Fact]
    public void Graceful_exit_is_not_a_crash()
    {
        var sessions = new List<GameSession>();
        var ended = new List<AreaVisit>();
        Feed(MapRun.Append("2026/12/17 14:50:00 588703 a1e5a9bf [INFO Client 42224] Closing game gracefully"), ended, sessions);
        Assert.Equal(SessionEnd.Graceful, sessions.Single().EndKind);
        Assert.False(ended.Single().Crashed);
    }

    [Fact]
    public void New_launch_without_goodbye_marks_previous_session_abrupt_and_area_crashed()
    {
        var sessions = new List<GameSession>();
        var ended = new List<AreaVisit>();
        Feed(MapRun.Concat([
            "2026/12/17 15:01:26 ***** LOG FILE OPENING *****",
            "2026/12/17 15:01:26 82054171 1b5f1d21 [INFO Client 1724] [JOB] Irrecoverable Exception Callback: SET",
        ]), ended, sessions);
        var s = sessions.Single();
        Assert.Equal(SessionEnd.Abrupt, s.EndKind);
        Assert.Equal(42224, s.Pid);
        Assert.True(ended.Single().Crashed);
    }

    [Fact]
    public void Disconnect_is_attributed_to_current_area()
    {
        var t = Feed(MapRun.Append("2026/12/17 14:45:00 15506687 2d8e8f7d [INFO Client 42224] Abnormal disconnect: An unexpected disconnection occurred."));
        Assert.Equal(1, t.Current!.CurrentArea!.Disconnects);
        Assert.Equal("An unexpected disconnection occurred.", t.Current.CurrentArea.DisconnectReason);
    }

    [Fact]
    public void Process_gone_ends_session_abruptly()
    {
        var sessions = new List<GameSession>();
        var t = Feed(MapRun, sessions: sessions);
        t.MarkProcessGone(42224, DateTime.Now);
        Assert.Equal(SessionEnd.Abrupt, sessions.Single().EndKind);
    }
}
