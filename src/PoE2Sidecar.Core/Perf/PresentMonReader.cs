using System.Diagnostics;
using System.Globalization;

namespace PoE2Sidecar.Core.Perf;

/// <summary>
/// Optional frame-rate source. Runs Intel's PresentMon (which the user installs) and reads its CSV output.
/// PresentMon watches Windows' own ETW graphics events: like the rest of the sidecar it never injects into the game.
/// It needs to run as administrator or as a member of the "Performance Log Users" group.
/// </summary>
public sealed class PresentMonReader : IDisposable
{
    private readonly object _lock = new();
    private readonly List<double> _frameTimes = new();
    private Process? _proc;
    private int _col = -1;

    public string? LastError { get; private set; }
    public bool IsRunning => _proc is { HasExited: false };

    public bool Start(string exePath, int pid)
    {
        Stop();
        if (!File.Exists(exePath)) { LastError = "PresentMon executable not found."; return false; }
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "--process_id", pid.ToString(CultureInfo.InvariantCulture), "--output_stdout",
                     "--stop_existing_session", "--session_name", "PoE2Sidecar", "--terminate_on_proc_exit" })
            psi.ArgumentList.Add(a);
        try
        {
            _proc = Process.Start(psi);
            if (_proc is null) { LastError = "PresentMon did not start."; return false; }
            _proc.PriorityClass = ProcessPriorityClass.BelowNormal;
            _proc.OutputDataReceived += (_, e) => OnLine(e.Data);
            _proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LastError = e.Data; };
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
            return true;
        }
        catch (System.ComponentModel.Win32Exception e) { LastError = e.Message; return false; }
    }

    private void OnLine(string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        var cols = line.Split(',');
        if (_col < 0)
        {
            // PresentMon 1.x: MsBetweenPresents. PresentMon 2.x: FrameTime (or MsBetweenPresents with --v1_metrics).
            _col = Array.FindIndex(cols, c => c is "FrameTime" or "MsBetweenPresents");
            return;
        }
        if (_col >= cols.Length) return;
        if (double.TryParse(cols[_col], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms > 0 && ms < 5000)
            lock (_lock) _frameTimes.Add(ms);
    }

    /// <summary>Average FPS and 1% low FPS since the previous call.</summary>
    public (double? Fps, double? Low1) Drain()
    {
        double[] ft;
        lock (_lock)
        {
            ft = _frameTimes.ToArray();
            _frameTimes.Clear();
        }
        if (ft.Length < 5) return (null, null);
        var avg = ft.Average();
        Array.Sort(ft);
        var worst = ft[(int)Math.Floor(ft.Length * 0.99)];
        return (1000.0 / avg, 1000.0 / worst);
    }

    public void Stop()
    {
        try { if (_proc is { HasExited: false }) _proc.Kill(); }
        catch (InvalidOperationException) { }
        _proc?.Dispose();
        _proc = null;
        _col = -1;
    }

    public void Dispose() => Stop();
}
