using PoE2Sidecar.Core.Logs;
using PoE2Sidecar.Core.Sessions;

namespace PoE2Sidecar.Tests;

public class LogParsingTests
{
    [Fact]
    public void Parses_standard_line()
    {
        var l = LogLineParser.Parse("2026/12/17 15:05:12 82280359 91c6ce0 [INFO Client 37904] Connecting to instance server at 162.245.207.45:21360 ")!;
        Assert.Equal(new DateTime(2026, 12, 17, 15, 5, 12), l.Time);
        Assert.Equal(37904, l.Pid);
        Assert.Equal("INFO", l.Level);
        Assert.Equal("Connecting to instance server at 162.245.207.45:21360", l.Message);
    }

    [Fact]
    public void Parses_file_opening_banner()
    {
        var l = LogLineParser.Parse("2026/12/17 15:05:51 ***** LOG FILE OPENING *****")!;
        Assert.True(l.IsFileOpening);
        Assert.Null(l.Pid);
    }

    [Theory]
    [InlineData("2026/12/17 14:51:06 81434234 3ef23181 [INFO Client 42224] #Stabstabzz: only a mirror beats a divine")]
    [InlineData("2026/12/17 14:06:49 78777812 3ef23181 [INFO Client 33584] $CQYY: WTS 4th Trial carry")]
    [InlineData("2026/12/16 16:12:37 51567359 3ef23181 [INFO Client 3576] &: GUILD UPDATE: {insert words of inspiration.}")]
    [InlineData("2026/12/17 14:41:19 80847328 3ef23181 [INFO Client 42224] : AlethiBrightlord has been slain.")]
    public void Detects_chat(string raw) => Assert.True(LogLineParser.Parse(raw)!.IsChat);

    [Fact]
    public void Chat_line_cannot_fake_an_event()
    {
        var l = LogLineParser.Parse("2026/12/17 14:51:06 81434234 3ef23181 [INFO Client 42224] #troll: Abnormal disconnect: An unexpected disconnection occurred.")!;
        Assert.Null(LogEventExtractor.Extract(l));
    }

    [Theory]
    [InlineData("Connected to sjc01.login.pathofexile2.com in 15ms.", typeof(GatewayConnectedEvent))]
    [InlineData("Connect time to instance server was 31ms", typeof(InstanceConnectTimeEvent))]
    [InlineData("Generating level 66 area \"MapExcavation\" with seed 1957972614", typeof(AreaGeneratedEvent))]
    [InlineData("[LOADING SCREEN] (Digsite) Duration = 0.746833 seconds", typeof(LoadingScreenEvent))]
    [InlineData("Abnormal disconnect: An unexpected disconnection occurred.", typeof(AbnormalDisconnectEvent))]
    [InlineData("[MEMORY] Used=2.49 GB, OsUsed=16.56 GB, Total=31.72 GB", typeof(MemoryStatEvent))]
    [InlineData("[HTTP2] User agent: PoE poe2_production/tags/4.1.0e Windows x64", typeof(ClientVersionEvent))]
    [InlineData("[D3D12] Found matching adapter using LUID 000000044FBFE8F0 (NVIDIA GeForce RTX 3090 - AORUS FO48U)", typeof(GpuAdapterEvent))]
    [InlineData("Closing game gracefully", typeof(GracefulExitEvent))]
    public void Extracts_events(string message, Type expected)
    {
        var l = LogLineParser.Parse($"2026/12/17 14:41:23 80850875 2d913a95 [DEBUG Client 42224] {message}")!;
        var ev = LogEventExtractor.Extract(l);
        Assert.IsType(expected, ev);
    }

    [Fact]
    public void Gateway_codes_and_names()
    {
        Assert.Equal("sjc", Gateways.CodeFromHost("sjc01.login.pathofexile2.com"));
        Assert.Equal("dal", Gateways.CodeFromHost("dal.login.pathofexile2.com"));
        Assert.Equal("Texas (US)", Gateways.DisplayName("dal"));
        Assert.Equal("California (US)", Gateways.DisplayName("sjc"));
    }

    [Fact]
    public void Parses_gateway_list_format()
    {
        var d = Gateways.Parse("America;Texas (US);dal.login.pathofexile2.com:21262;us.speedtest.pathofexile.com;false\r\n");
        Assert.Equal("us.speedtest.pathofexile.com", d["dal"].SpeedTestHost);
        Assert.Equal(21262, d["dal"].Port);
    }

    [Theory]
    [InlineData("MapExcavation", AreaCategory.Map)]
    [InlineData("G1_town", AreaCategory.Town)]
    [InlineData("G_Endgame_Town", AreaCategory.Town)]
    [InlineData("HideoutShoreline", AreaCategory.Hideout)]
    [InlineData("G2_12", AreaCategory.Campaign)]
    [InlineData("ExpeditionLogBook_Gully", AreaCategory.Other)]
    public void Classifies_areas(string id, AreaCategory cat) => Assert.Equal(cat, Areas.Classify(id));

    [Fact]
    public void Friendly_name_from_id() => Assert.Equal("Void Reliquary", Areas.FriendlyFromId("MapVoidReliquary"));
}
