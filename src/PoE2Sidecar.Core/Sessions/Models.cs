using System.Text.RegularExpressions;

namespace PoE2Sidecar.Core.Sessions;

public enum SessionEnd { Running, Graceful, Abrupt }

public enum AreaCategory { Map, Town, Hideout, Campaign, Other }

/// <summary>One launch of the game client, from "LOG FILE OPENING" to exit.</summary>
public sealed class GameSession
{
    public int Pid { get; set; }
    public DateTime Start { get; set; }
    public DateTime LastSeen { get; set; }
    public DateTime? End { get; set; }
    public SessionEnd EndKind { get; set; } = SessionEnd.Running;
    public string? ClientVersion { get; set; }
    public string? GpuAdapter { get; set; }
    public string? Renderer { get; set; }
    public string? Gateway { get; set; }
    public string? SettingsDirectory { get; set; }
    public double? MemUsedGb { get; set; }
    public double? MemOsUsedGb { get; set; }
    public double? MemTotalGb { get; set; }
    public AreaVisit? CurrentArea { get; set; }
    /// <summary>Last lines of the session, chat removed. Kept for crash context.</summary>
    public List<string> Tail { get; } = new();
    public string Key => $"{Pid}@{Start:yyyy-MM-ddTHH:mm:ss}";
}

/// <summary>One stay in one area instance: a map run, a town visit, etc.</summary>
public sealed class AreaVisit
{
    public required string Key { get; init; }
    public required string SessionKey { get; init; }
    public int Pid { get; init; }
    public required string AreaId { get; init; }
    public string? AreaName { get; set; }
    public AreaCategory Category { get; init; }
    public int Level { get; init; }
    public long Seed { get; init; }
    public string? Gateway { get; init; }
    public string? InstanceIp { get; init; }
    public int? InstanceConnectMs { get; init; }
    public double? LoadSeconds { get; set; }
    public DateTime Start { get; init; }
    public DateTime? End { get; set; }
    public int Disconnects { get; set; }
    public string? DisconnectReason { get; set; }
    public bool Crashed { get; set; }

    public string DisplayName => AreaName ?? Areas.KnownName(AreaId) ?? Areas.FriendlyFromId(AreaId);
}

public static partial class Areas
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Learned = new();

    /// <summary>Remembers the display name the loading screen showed for an area id.</summary>
    public static void LearnName(string areaId, string name)
    {
        if (!string.IsNullOrWhiteSpace(name) && name != "(unknown)") Learned[areaId] = name;
    }

    public static string? KnownName(string areaId) => Learned.TryGetValue(areaId, out var n) ? n : null;

    [GeneratedRegex(@"^G\d+_\d")] private static partial Regex CampaignRx();

    public static AreaCategory Classify(string areaId)
    {
        if (areaId.StartsWith("Hideout", StringComparison.OrdinalIgnoreCase)) return AreaCategory.Hideout;
        if (areaId.EndsWith("_town", StringComparison.OrdinalIgnoreCase) || areaId.EndsWith("Town", StringComparison.Ordinal))
            return AreaCategory.Town;
        if (areaId.StartsWith("Map", StringComparison.Ordinal)) return AreaCategory.Map;
        if (CampaignRx().IsMatch(areaId)) return AreaCategory.Campaign;
        return AreaCategory.Other;
    }

    /// <summary>"MapVoidReliquary" → "Void Reliquary" when the log gave no display name.</summary>
    public static string FriendlyFromId(string areaId)
    {
        var s = areaId.StartsWith("Map", StringComparison.Ordinal) && areaId.Length > 3 ? areaId[3..] : areaId;
        return SplitCamel().Replace(s.Replace('_', ' '), " $1").Replace("  ", " ").Trim();
    }

    [GeneratedRegex(@"(?<=[a-z])([A-Z])")] private static partial Regex SplitCamel();
}

/// <summary>A login gateway as listed in the game's gateway_list.txt.</summary>
public sealed record GatewayInfo(string Code, string Name, string LoginHost, int Port, string? SpeedTestHost);

/// <summary>Login gateways ("Connected to dal.login.pathofexile2.com"). Names come from the game's own gateway_list.txt.</summary>
public static partial class Gateways
{
    // Fallback copy of gateway_list.txt, used until the game folder is known.
    private const string BuiltIn = """
        America;Texas (US);dal.login.pathofexile2.com:21262;us.speedtest.pathofexile.com;false
        Europe;Amsterdam (EU);ams.login.pathofexile2.com:21263;eu.speedtest.pathofexile.com;false
        Singapore;Singapore;sng.login.pathofexile2.com:21264;sg.speedtest.pathofexile.com;false
        Australia;Australia;mel.login.pathofexile2.com:21265;au.speedtest.pathofexile.com;false
        London;London (EU);lon.login.pathofexile2.com:21266;lon.speedtest.pathofexile.com;false
        Frankfurt;Frankfurt (EU);fra.login.pathofexile2.com:21267;fra.speedtest.pathofexile.com;false
        WashingtonDC;Washington, D.C. (US);wdc.login.pathofexile2.com:21268;wdc.speedtest.pathofexile.com;false
        SanJose;California (US);sjc.login.pathofexile2.com:21269;sjc.speedtest.pathofexile.com;false
        Milan;Milan (EU);mil.login.pathofexile2.com:21270;mil.speedtest.pathofexile.com;false
        Brazil;Sao Paulo (BR);sao.login.pathofexile2.com:21271;br.speedtest.pathofexile.com;false
        Paris;Paris (EU);par.login.pathofexile2.com:21272;par.speedtest.pathofexile.com;false
        Russia;Moscow (RU);mos.login.pathofexile2.com:21273;mo.speedtest.pathofexile.com;false
        Aotearoa;Auckland (NZ);akl.login.pathofexile2.com:21274;nz.speedtest.pathofexile.com;false
        Japan;Japan;tok.login.pathofexile2.com:21275;jp.speedtest.pathofexile.com;false
        Korea;Seoul (KR);seo.login.pathofexile2.com:21276;kr.speedtest.pathofexile.com;false
        Canada;Canada (East);tor.login.pathofexile2.com:21277;tor.speedtest.pathofexile.com;false
        SouthAfrica;South Africa;zaf.login.pathofexile2.com:21278;zaf-m.speedtest.pathofexile.com;false
        HongKong;Hong Kong;hkg.login.pathofexile2.com:21279;hkg.speedtest.pathofexile.com;false
        Stockholm;Stockholm;sto.login.pathofexile2.com:21261;sto.speedtest.pathofexile.com;false
        """;

    private static Dictionary<string, GatewayInfo> _byCode = Parse(BuiltIn);

    public static IReadOnlyCollection<GatewayInfo> All => _byCode.Values;

    /// <summary>Loads gateway_list.txt from the game folder (UTF-16). Keeps the built-in list if it cannot be read.</summary>
    public static void LoadFromGameFolder(string gameDir)
    {
        var path = System.IO.Path.Combine(gameDir, "gateway_list.txt");
        try
        {
            if (!File.Exists(path)) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var rd = new StreamReader(fs, System.Text.Encoding.Unicode, detectEncodingFromByteOrderMarks: true);
            var parsed = Parse(rd.ReadToEnd());
            if (parsed.Count > 0) _byCode = parsed;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static Dictionary<string, GatewayInfo> Parse(string text)
    {
        var d = new Dictionary<string, GatewayInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Trim().Split(';');
            if (parts.Length < 3) continue;
            var hostPort = parts[2].Split(':');
            var host = hostPort[0].Trim();
            int.TryParse(hostPort.Length > 1 ? hostPort[1] : "0", out var port);
            var code = CodeFromHost(host);
            d[code] = new GatewayInfo(code, parts[1].Trim(), host, port, parts.Length > 3 ? parts[3].Trim() : null);
        }
        return d;
    }

    [GeneratedRegex(@"^(?<code>[a-z]+)\d*\.login\.", RegexOptions.IgnoreCase)]
    private static partial Regex CodeRx();

    /// <summary>"sjc01.login.pathofexile2.com" → "sjc".</summary>
    public static string CodeFromHost(string host)
    {
        var m = CodeRx().Match(host);
        return m.Success ? m.Groups["code"].Value.ToLowerInvariant() : host;
    }

    public static GatewayInfo? Find(string? code) => code is not null && _byCode.TryGetValue(code, out var g) ? g : null;

    public static string DisplayName(string? code)
    {
        if (string.IsNullOrEmpty(code)) return "Unknown";
        return Find(code)?.Name ?? code.ToUpperInvariant();
    }

    /// <summary>Display name without the region suffix, e.g. "Texas" for "Texas (US)"; for narrow columns.</summary>
    public static string ShortName(string? code)
    {
        var name = DisplayName(code);
        int paren = name.LastIndexOf(" (", StringComparison.Ordinal);
        return paren > 0 && name.EndsWith(')') ? name[..paren] : name;
    }
}
