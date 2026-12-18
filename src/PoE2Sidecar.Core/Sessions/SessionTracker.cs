using PoE2Sidecar.Core.Logs;

namespace PoE2Sidecar.Core.Sessions;

/// <summary>
/// Stateful reader of the log event stream. Builds game sessions and area visits and
/// reports them as they start, change and end.
/// </summary>
public sealed class SessionTracker
{
    public const int TailCapacity = 250;

    private string? _pendingIp;
    private int? _pendingConnectMs;

    public GameSession? Current { get; private set; }

    public event Action<GameSession>? SessionStarted;
    public event Action<GameSession>? SessionChanged;
    public event Action<GameSession>? SessionEnded;
    public event Action<AreaVisit>? AreaStarted;
    public event Action<AreaVisit>? AreaChanged;
    public event Action<AreaVisit>? AreaEnded;
    public event Action<GameSession, AbnormalDisconnectEvent>? Disconnected;

    public void Feed(LogLine line)
    {
        var ev = LogEventExtractor.Extract(line);

        if (ev is LogOpenedEvent)
        {
            // A new launch. If the previous one never said goodbye, it ended abruptly.
            if (Current is { EndKind: SessionEnd.Running } prev) EndSession(prev, SessionEnd.Abrupt, prev.LastSeen);
            Current = new GameSession { Start = line.Time, LastSeen = line.Time };
            _pendingIp = null;
            _pendingConnectMs = null;
            return;
        }

        var s = Current;
        if (s is null)
        {
            // Log picked up mid-session (no opening line seen): start an implicit session.
            if (line.Pid is null) return;
            s = Current = new GameSession { Start = line.Time, LastSeen = line.Time, Pid = line.Pid.Value };
            SessionStarted?.Invoke(s);
        }
        else if (s.Pid == 0 && line.Pid is int pid)
        {
            s.Pid = pid;
            SessionStarted?.Invoke(s);
        }
        else if (line.Pid is int p && p != s.Pid && s.EndKind == SessionEnd.Running)
        {
            // A different process wrote to the log without an opening banner.
            EndSession(s, SessionEnd.Abrupt, s.LastSeen);
            s = Current = new GameSession { Start = line.Time, LastSeen = line.Time, Pid = p };
            SessionStarted?.Invoke(s);
        }

        if (s.EndKind != SessionEnd.Running) return; // lines after a graceful exit belong to nobody

        s.LastSeen = line.Time;
        if (!line.IsChat)
        {
            s.Tail.Add(line.Raw);
            if (s.Tail.Count > TailCapacity) s.Tail.RemoveRange(0, s.Tail.Count - TailCapacity);
        }

        if (s.SettingsDirectory is null && line.Message.StartsWith("[ENGINE] Settings directory: ", StringComparison.Ordinal))
            s.SettingsDirectory = line.Message["[ENGINE] Settings directory: ".Length..].Trim();

        switch (ev)
        {
            case ClientVersionEvent v:
                s.ClientVersion = v.Version; SessionChanged?.Invoke(s); break;
            case GpuAdapterEvent g:
                s.GpuAdapter = g.Adapter; SessionChanged?.Invoke(s); break;
            case RendererEvent r when s.Renderer is null:
                s.Renderer = r.Renderer; SessionChanged?.Invoke(s); break;
            case GatewayConnectedEvent gw:
                s.Gateway = Gateways.CodeFromHost(gw.Host); SessionChanged?.Invoke(s); break;
            case MemoryStatEvent mem:
                s.MemUsedGb = mem.UsedGb; s.MemOsUsedGb = mem.OsUsedGb; s.MemTotalGb = mem.TotalGb; break;
            case InstanceConnectingEvent ic:
                _pendingIp = ic.Ip; _pendingConnectMs = null; break;
            case InstanceConnectTimeEvent ct:
                _pendingConnectMs = ct.Ms; break;
            case AreaGeneratedEvent a:
                StartArea(s, a); break;
            case LoadingScreenEvent ls when s.CurrentArea is { LoadSeconds: null } area:
                Areas.LearnName(area.AreaId, ls.AreaName);
                area.LoadSeconds = ls.Seconds;
                area.AreaName ??= ls.AreaName;
                AreaChanged?.Invoke(area);
                break;
            case AbnormalDisconnectEvent dc:
                if (s.CurrentArea is { } cur)
                {
                    cur.Disconnects++;
                    cur.DisconnectReason = dc.Reason;
                    AreaChanged?.Invoke(cur);
                }
                Disconnected?.Invoke(s, dc);
                break;
            case GracefulExitEvent:
                EndSession(s, SessionEnd.Graceful, line.Time); break;
        }
    }

    /// <summary>Call once the log has been read to the end and the game process is known to be gone.</summary>
    public void MarkProcessGone(int pid, DateTime when)
    {
        if (Current is { EndKind: SessionEnd.Running } s && s.Pid == pid) EndSession(s, SessionEnd.Abrupt, s.LastSeen);
    }

    private void StartArea(GameSession s, AreaGeneratedEvent a)
    {
        if (s.CurrentArea is { } prev)
        {
            prev.End = a.Line.Time;
            AreaEnded?.Invoke(prev);
        }
        var visit = new AreaVisit
        {
            Key = $"{s.Key}#{a.Line.Time:HHmmss}#{a.AreaId}#{a.Seed}",
            SessionKey = s.Key,
            Pid = s.Pid,
            AreaId = a.AreaId,
            Category = Areas.Classify(a.AreaId),
            Level = a.Level,
            Seed = a.Seed,
            Gateway = s.Gateway,
            InstanceIp = _pendingIp,
            InstanceConnectMs = _pendingConnectMs,
            Start = a.Line.Time,
        };
        _pendingIp = null;
        _pendingConnectMs = null;
        s.CurrentArea = visit;
        AreaStarted?.Invoke(visit);
    }

    private void EndSession(GameSession s, SessionEnd kind, DateTime when)
    {
        s.EndKind = kind;
        s.End = when;
        if (s.CurrentArea is { } area)
        {
            area.End = when;
            area.Crashed = kind == SessionEnd.Abrupt;
            AreaEnded?.Invoke(area);
        }
        SessionEnded?.Invoke(s);
    }
}
