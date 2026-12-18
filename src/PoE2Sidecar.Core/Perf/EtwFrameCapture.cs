using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PoE2Sidecar.Core.Perf;

/// <summary>
/// Measures the game's frame rate from Windows' own graphics events (ETW), the same events PresentMon and
/// NVIDIA FrameView read. Windows raises them for every application that presents a frame; the sidecar only
/// listens. Nothing is loaded into, hooked in or read from the game process.
/// <para>
/// Windows only lets administrators and members of the "Performance Log Users" group start an event session.
/// Without that, <see cref="Start"/> fails with <see cref="NeedsPermission"/> set and the sidecar runs without FPS.
/// </para>
/// </summary>
public sealed unsafe class EtwFrameCapture : IDisposable
{
    public const string SessionName = "PoE2Sidecar-Frames";

    // Providers and event IDs, as registered on Windows 10/11 (check with ProviderMetadata).
    private static readonly Guid DxgiProvider = new("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");    // Microsoft-Windows-DXGI
    private static readonly Guid D3D9Provider = new("783aca0a-790e-4d7f-8451-aa850511c6b9");    // Microsoft-Windows-D3D9
    private static readonly Guid DxgKrnlProvider = new("802ec45a-1e99-4b83-9920-87c98277ba9d"); // Microsoft-Windows-DxgKrnl
    private const ushort DxgiPresentStart = 42, D3D9PresentStart = 1, DxgKrnlPresentInfo = 184;
    private const ulong DxgiEventsKeyword = 0x2, D3D9EventsKeyword = 0x2, DxgKrnlPresentKeyword = 0x8000000;

    // Sources in order of preference: DXGI covers DirectX 10-12 (and Vulkan when the driver presents through DXGI);
    // the kernel's present event covers everything else, such as native Vulkan presents.
    private static readonly string[] SourceNames = ["DXGI", "Direct3D 9", "graphics kernel"];

    private const int ErrorAccessDenied = 5, ErrorAlreadyExists = 183;
    private const int PropsSize = 120, NameBytes = 1024;
    private const ulong InvalidTrace = ulong.MaxValue;

    private readonly object _lock = new();
    private readonly List<long>[] _stamps = [new(), new(), new()];
    private readonly long[] _last = new long[3];
    private volatile int _pid;
    private ulong _session;
    private ulong _trace = InvalidTrace;
    private Thread? _thread;
    private EventRecordCallback? _callback; // kept alive while ETW holds the pointer
    private IntPtr _logFile, _loggerName;

    public string? LastError { get; private set; }
    public bool NeedsPermission { get; private set; }
    public bool IsRunning => _thread is { IsAlive: true };
    /// <summary>Which event stream the last frame rate came from, for display.</summary>
    public string? ActiveSource { get; private set; }

    /// <summary>Starts the event session (once) and counts presents from <paramref name="pid"/>.</summary>
    public bool Start(int pid)
    {
        lock (_lock)
        {
            if (_pid != pid)
            {
                _pid = pid;
                foreach (var s in _stamps) s.Clear();
                Array.Clear(_last);
            }
        }
        if (IsRunning) return true;
        Stop();
        LastError = null;
        NeedsPermission = false;
        try
        {
            int err = StartSession(out _session);
            if (err == ErrorAlreadyExists)
            {
                StopSessionByName(); // a session left behind by an earlier run
                err = StartSession(out _session);
            }
            if (err != 0) return Fail(err);

            var level = (byte)4; // information
            foreach (var (provider, keyword) in new[] { (DxgiProvider, DxgiEventsKeyword), (D3D9Provider, D3D9EventsKeyword), (DxgKrnlProvider, DxgKrnlPresentKeyword) })
            {
                var g = provider;
                err = EnableTraceEx2(_session, &g, 1 /* EVENT_CONTROL_CODE_ENABLE_PROVIDER */, level, keyword, 0, 0, IntPtr.Zero);
                if (err != 0 && provider == DxgiProvider) { StopSessionByName(); return Fail(err); }
            }

            _callback = OnEvent;
            _loggerName = Marshal.StringToHGlobalUni(SessionName);
            _logFile = Marshal.AllocHGlobal(448); // sizeof(EVENT_TRACE_LOGFILEW) on x64
            new Span<byte>((void*)_logFile, 448).Clear();
            Marshal.WriteIntPtr(_logFile, 8, _loggerName);                         // LoggerName
            Marshal.WriteInt32(_logFile, 28, 0x100 | 0x1000 | 0x10000000);         // REAL_TIME | RAW_TIMESTAMP | EVENT_RECORD
            Marshal.WriteIntPtr(_logFile, 424, Marshal.GetFunctionPointerForDelegate(_callback)); // EventRecordCallback
            _trace = OpenTraceW(_logFile);
            if (_trace == InvalidTrace) { err = Marshal.GetLastWin32Error(); StopSessionByName(); return Fail(err); }

            var handle = _trace;
            _thread = new Thread(() =>
            {
                var h = handle;
                ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero); // returns when the session stops
            })
            { IsBackground = true, Name = "ETW frames", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or Win32Exception)
        {
            LastError = e.Message;
            return false;
        }
    }

    private bool Fail(int err)
    {
        NeedsPermission = err == ErrorAccessDenied;
        LastError = NeedsPermission
            ? "Windows only lets administrators and members of the 'Performance Log Users' group read graphics events."
            : new Win32Exception(err).Message;
        return false;
    }

    private void OnEvent(IntPtr record)
    {
        // EVENT_RECORD starts with EVENT_HEADER: ProcessId at 12, TimeStamp at 16, ProviderId at 24, EventDescriptor.Id at 40.
        var p = (byte*)record;
        if (*(int*)(p + 12) != _pid) return;
        var provider = *(Guid*)(p + 24);
        var id = *(ushort*)(p + 40);
        int src;
        if (id == DxgiPresentStart && provider == DxgiProvider) src = 0;
        else if (id == D3D9PresentStart && provider == D3D9Provider) src = 1;
        else if (id == DxgKrnlPresentInfo && provider == DxgKrnlProvider) src = 2;
        else return;
        var ts = *(long*)(p + 16); // raw QPC ticks (ClientContext = 1)
        lock (_lock) _stamps[src].Add(ts);
    }

    /// <summary>Average FPS and 1% low FPS since the previous call.</summary>
    public (double? Fps, double? Low1) Drain()
    {
        var frames = new List<double>();
        lock (_lock)
        {
            int src = Array.FindIndex(_stamps, s => s.Count >= 2);
            if (src >= 0)
            {
                long prev = _last[src];
                foreach (var ts in _stamps[src])
                {
                    if (prev != 0 && ts > prev) frames.Add((ts - prev) * 1000.0 / Stopwatch.Frequency);
                    prev = ts;
                }
                ActiveSource = SourceNames[src];
            }
            for (int i = 0; i < _stamps.Length; i++)
            {
                if (_stamps[i].Count > 0) _last[i] = _stamps[i][^1];
                _stamps[i].Clear();
            }
        }
        return FrameStats.From(frames);
    }

    public void Stop()
    {
        if (_trace != InvalidTrace || _thread is not null) StopSessionByName();
        _thread?.Join(2000);
        _thread = null;
        if (_trace != InvalidTrace) { CloseTrace(_trace); _trace = InvalidTrace; }
        if (_logFile != IntPtr.Zero) { Marshal.FreeHGlobal(_logFile); _logFile = IntPtr.Zero; }
        if (_loggerName != IntPtr.Zero) { Marshal.FreeHGlobal(_loggerName); _loggerName = IntPtr.Zero; }
        _session = 0;
        ActiveSource = null;
    }

    public void Dispose() => Stop();

    private static int StartSession(out ulong session)
    {
        var props = NewProperties();
        try
        {
            ulong h;
            int err = StartTraceW(&h, SessionName, props);
            session = h;
            return err;
        }
        finally { Marshal.FreeHGlobal(props); }
    }

    private static void StopSessionByName()
    {
        var props = NewProperties();
        try { ControlTraceW(0, SessionName, props, 1 /* EVENT_TRACE_CONTROL_STOP */); }
        finally { Marshal.FreeHGlobal(props); }
    }

    /// <summary>EVENT_TRACE_PROPERTIES (120 bytes on x64) followed by room for the session name.</summary>
    private static IntPtr NewProperties()
    {
        var p = Marshal.AllocHGlobal(PropsSize + NameBytes);
        new Span<byte>((void*)p, PropsSize + NameBytes).Clear();
        Marshal.WriteInt32(p, 0, PropsSize + NameBytes); // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);                     // Wnode.ClientContext: QPC timestamps
        Marshal.WriteInt32(p, 44, 0x00020000);            // Wnode.Flags: WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);                    // BufferSize (KB)
        Marshal.WriteInt32(p, 52, 4);                     // MinimumBuffers
        Marshal.WriteInt32(p, 56, 32);                    // MaximumBuffers
        Marshal.WriteInt32(p, 64, 0x100);                 // LogFileMode: EVENT_TRACE_REAL_TIME_MODE
        Marshal.WriteInt32(p, 68, 1);                     // FlushTimer (s)
        Marshal.WriteInt32(p, 116, PropsSize);            // LoggerNameOffset
        return p;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(IntPtr eventRecord);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int StartTraceW(ulong* sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int ControlTraceW(ulong sessionHandle, string? sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern int EnableTraceEx2(ulong sessionHandle, Guid* providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern ulong OpenTraceW(IntPtr logFile);

    [DllImport("advapi32.dll")]
    private static extern int ProcessTrace(ulong* handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern int CloseTrace(ulong traceHandle);
}
