using System.Globalization;
using System.Text.RegularExpressions;

namespace PoE2Sidecar.Core.Logs;

public abstract record LogEvent(LogLine Line);

public sealed record LogOpenedEvent(LogLine Line) : LogEvent(Line);
public sealed record ClientVersionEvent(LogLine Line, string Version) : LogEvent(Line);
public sealed record GpuAdapterEvent(LogLine Line, string Adapter) : LogEvent(Line);
public sealed record RendererEvent(LogLine Line, string Renderer) : LogEvent(Line);
public sealed record GatewayConnectedEvent(LogLine Line, string Host, int Ms) : LogEvent(Line);
public sealed record InstanceConnectingEvent(LogLine Line, string Ip, int Port) : LogEvent(Line);
public sealed record InstanceConnectTimeEvent(LogLine Line, int Ms) : LogEvent(Line);
public sealed record AreaGeneratedEvent(LogLine Line, int Level, string AreaId, long Seed) : LogEvent(Line);
public sealed record LoadingScreenEvent(LogLine Line, string AreaName, double Seconds) : LogEvent(Line);
public sealed record AbnormalDisconnectEvent(LogLine Line, string Reason) : LogEvent(Line);
public sealed record MemoryStatEvent(LogLine Line, double UsedGb, double OsUsedGb, double TotalGb) : LogEvent(Line);
public sealed record GracefulExitEvent(LogLine Line) : LogEvent(Line);

/// <summary>Turns log lines into the events the sidecar cares about. Everything else is ignored.</summary>
public static partial class LogEventExtractor
{
    [GeneratedRegex(@"^Connected to (?<host>[\w.-]+\.login\.pathofexile2?\.com) in (?<ms>\d+)ms\.?$")]
    private static partial Regex GatewayRx();
    [GeneratedRegex(@"^Connecting to instance server at (?<ip>[\d.]+):(?<port>\d+)")]
    private static partial Regex InstanceRx();
    [GeneratedRegex(@"^Connect time to instance server was (?<ms>\d+)ms")]
    private static partial Regex ConnectTimeRx();
    [GeneratedRegex(@"^Generating level (?<lvl>\d+) area ""(?<area>[^""]+)""(?: with seed (?<seed>\d+))?")]
    private static partial Regex AreaRx();
    [GeneratedRegex(@"^\[LOADING SCREEN\] \((?<name>.*)\) Duration = (?<s>[\d.eE+-]+) seconds")]
    private static partial Regex LoadingRx();
    [GeneratedRegex(@"^Abnormal disconnect: (?<reason>.*)$")]
    private static partial Regex DisconnectRx();
    [GeneratedRegex(@"^\[MEMORY\] Used=(?<u>[\d.]+) GB, OsUsed=(?<o>[\d.]+) GB, Total=(?<t>[\d.]+) GB")]
    private static partial Regex MemoryRx();
    [GeneratedRegex(@"User agent: PoE (?<v>\S+)")]
    private static partial Regex VersionRx();
    [GeneratedRegex(@"^\[(?<r>D3D12|D3D11|VULKAN|Vulkan)\] Found matching adapter using LUID \S+ \((?<a>.+)\)$")]
    private static partial Regex AdapterRx();
    [GeneratedRegex(@"^\[(?<r>D3D12|D3D11|VULKAN|Vulkan)\] ")]
    private static partial Regex RendererRx();

    public static LogEvent? Extract(LogLine l)
    {
        var msg = l.Message;
        if (l.IsFileOpening) return new LogOpenedEvent(l);
        if (msg.Length == 0 || l.IsChat) return null;

        Match m;
        switch (msg[0])
        {
            case 'C':
                if (msg.StartsWith("Closing game gracefully", StringComparison.Ordinal)) return new GracefulExitEvent(l);
                if ((m = GatewayRx().Match(msg)).Success) return new GatewayConnectedEvent(l, m.Groups["host"].Value, Int(m, "ms"));
                if ((m = InstanceRx().Match(msg)).Success) return new InstanceConnectingEvent(l, m.Groups["ip"].Value, Int(m, "port"));
                if ((m = ConnectTimeRx().Match(msg)).Success) return new InstanceConnectTimeEvent(l, Int(m, "ms"));
                break;
            case 'G':
                if ((m = AreaRx().Match(msg)).Success)
                    return new AreaGeneratedEvent(l, Int(m, "lvl"), m.Groups["area"].Value,
                        m.Groups["seed"].Success ? long.Parse(m.Groups["seed"].Value, CultureInfo.InvariantCulture) : 0);
                break;
            case 'A':
                if ((m = DisconnectRx().Match(msg)).Success) return new AbnormalDisconnectEvent(l, m.Groups["reason"].Value.Trim());
                break;
            case '[':
                if ((m = LoadingRx().Match(msg)).Success)
                    return new LoadingScreenEvent(l, m.Groups["name"].Value,
                        double.Parse(m.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture));
                if ((m = MemoryRx().Match(msg)).Success)
                    return new MemoryStatEvent(l, Dbl(m, "u"), Dbl(m, "o"), Dbl(m, "t"));
                if ((m = AdapterRx().Match(msg)).Success)
                    return new GpuAdapterEvent(l, m.Groups["a"].Value);
                if ((m = RendererRx().Match(msg)).Success)
                    return new RendererEvent(l, NormalizeRenderer(m.Groups["r"].Value));
                if ((m = VersionRx().Match(msg)).Success)
                    return new ClientVersionEvent(l, m.Groups["v"].Value);
                break;
        }
        return null;
    }

    private static string NormalizeRenderer(string r) => r.ToUpperInvariant() switch
    {
        "VULKAN" => "Vulkan",
        "D3D11" => "DirectX 11",
        _ => "DirectX 12",
    };

    private static int Int(Match m, string g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
    private static double Dbl(Match m, string g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
}
