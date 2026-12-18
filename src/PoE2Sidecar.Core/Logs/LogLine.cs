using System.Globalization;
using System.Text.RegularExpressions;

namespace PoE2Sidecar.Core.Logs;

/// <summary>One parsed line of the PoE2 Client.txt log.</summary>
public sealed record LogLine(DateTime Time, int? Pid, string Level, string Message, string Raw)
{
    public bool IsFileOpening => Message.Contains("***** LOG FILE OPENING *****", StringComparison.Ordinal);

    /// <summary>
    /// Chat, whispers, guild and party messages. These are other players' words and the
    /// user's own conversations: never stored in crash context or sent in reports.
    /// </summary>
    public bool IsChat =>
        Message.Length > 0 && (Message[0] is '#' or '$' or '&' or '%' or '@' or '^' or '~')
        || Message.StartsWith(": ", StringComparison.Ordinal) && (Message.Contains(" has joined the area", StringComparison.Ordinal)
                                                                 || Message.Contains(" has left the area", StringComparison.Ordinal)
                                                                 || Message.Contains(" has been slain", StringComparison.Ordinal));
}

public static partial class LogLineParser
{
    // 2026/12/17 15:05:12 82280359 91c6ce0 [INFO Client 37904] Connecting to instance server at 162.245.207.45:21360
    // 2026/12/17 15:05:51 ***** LOG FILE OPENING *****
    [GeneratedRegex(@"^(?<ts>\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}) (?:\d+ [0-9a-fA-F]+ \[(?<lvl>\w+) Client (?<pid>\d+)\] ?)?(?<msg>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex LineRegex();

    public static LogLine? Parse(string raw)
    {
        if (raw.Length < 20) return null;
        var m = LineRegex().Match(raw);
        if (!m.Success) return null;
        if (!DateTime.TryParseExact(m.Groups["ts"].Value, "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var ts)) return null;
        int? pid = m.Groups["pid"].Success ? int.Parse(m.Groups["pid"].Value, CultureInfo.InvariantCulture) : null;
        var lvl = m.Groups["lvl"].Success ? m.Groups["lvl"].Value : "";
        return new LogLine(ts, pid, lvl, m.Groups["msg"].Value.TrimEnd(), raw);
    }
}
