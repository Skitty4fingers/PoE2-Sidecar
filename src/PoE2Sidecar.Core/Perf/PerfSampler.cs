using System.Diagnostics;
using System.Net.NetworkInformation;

namespace PoE2Sidecar.Core.Perf;

public sealed record PerfSample(
    DateTime Time, int Pid, string? VisitKey, double? CpuPercent, double? WorkingSetMb, double? GpuPercent,
    double? VramMb, double? PingMs, bool PingLost, double? Fps, double? FpsLow1Pct, GpuReading? GpuHw = null);

/// <summary>
/// Samples the game's resource use through Windows performance counters (PDH) and pings the
/// instance server. Performance counters are served by Windows itself: the sidecar never opens
/// a handle to the game process, reads its memory or injects anything into it.
/// </summary>
public sealed class PerfSampler : IDisposable
{
    private readonly int _pid;
    private PerformanceCounter? _cpu;
    private PerformanceCounter? _ws;
    private List<PerformanceCounter> _gpu = new();
    private List<PerformanceCounter> _vram = new();
    private DateTime _gpuRefreshed = DateTime.MinValue;
    private readonly Ping _ping = new();
    private bool _initTried;

    public PerfSampler(int pid) => _pid = pid;

    public async Task<(double? Cpu, double? WsMb, double? Gpu, double? VramMb)> SampleCountersAsync()
    {
        return await Task.Run(() =>
        {
            if (!_initTried) { _initTried = true; InitProcessCounters(); }
            if (DateTime.UtcNow - _gpuRefreshed > TimeSpan.FromSeconds(20)) RefreshGpuCounters();

            double? cpu = Safe(() => _cpu?.NextValue() / Environment.ProcessorCount);
            double? ws = Safe(() => _ws?.NextValue() / (1024 * 1024));
            double? gpu = _gpu.Count == 0 ? null : Safe(() => Math.Min(100, _gpu.Sum(c => (double)c.NextValue())));
            double? vram = _vram.Count == 0 ? null : Safe(() => _vram.Sum(c => (double)c.NextValue()) / (1024 * 1024));
            return (cpu, ws, gpu, vram);
        }).ConfigureAwait(false);
    }

    public async Task<(double? Ms, bool Lost)> PingAsync(string? host, int timeoutMs = 1000)
    {
        if (string.IsNullOrEmpty(host)) return (null, false);
        try
        {
            var reply = await _ping.SendPingAsync(host, timeoutMs).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? (reply.RoundtripTime, false) : (null, true);
        }
        catch (PingException) { return (null, true); }
        catch (InvalidOperationException) { return (null, false); } // a ping is already in flight
    }

    private void InitProcessCounters()
    {
        // Windows 11 / recent Windows 10: "Process V2" instances are named "exe:pid", so no lookup is needed.
        try
        {
            if (PerformanceCounterCategory.Exists("Process V2"))
            {
                var cat = new PerformanceCounterCategory("Process V2");
                var inst = cat.GetInstanceNames().FirstOrDefault(n => n.EndsWith($":{_pid}", StringComparison.Ordinal));
                if (inst is not null)
                {
                    _cpu = new PerformanceCounter("Process V2", "% Processor Time", inst, true);
                    _ws = new PerformanceCounter("Process V2", "Working Set - Private", inst, true);
                    _cpu.NextValue();
                    return;
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }

        try
        {
            var cat = new PerformanceCounterCategory("Process");
            foreach (var inst in cat.GetInstanceNames().Where(n => n.StartsWith("PathOfExile", StringComparison.OrdinalIgnoreCase)))
            {
                using var id = new PerformanceCounter("Process", "ID Process", inst, true);
                if ((int)id.RawValue != _pid) continue;
                _cpu = new PerformanceCounter("Process", "% Processor Time", inst, true);
                _ws = new PerformanceCounter("Process", "Working Set - Private", inst, true);
                _cpu.NextValue();
                return;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private void RefreshGpuCounters()
    {
        _gpuRefreshed = DateTime.UtcNow;
        foreach (var c in _gpu.Concat(_vram)) c.Dispose();
        _gpu = new();
        _vram = new();
        var tag = $"pid_{_pid}_";
        try
        {
            if (PerformanceCounterCategory.Exists("GPU Engine"))
            {
                foreach (var inst in new PerformanceCounterCategory("GPU Engine").GetInstanceNames())
                    if (inst.Contains(tag, StringComparison.Ordinal) && inst.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
                    {
                        var c = new PerformanceCounter("GPU Engine", "Utilization Percentage", inst, true);
                        c.NextValue();
                        _gpu.Add(c);
                    }
            }
            if (PerformanceCounterCategory.Exists("GPU Process Memory"))
            {
                foreach (var inst in new PerformanceCounterCategory("GPU Process Memory").GetInstanceNames())
                    if (inst.Contains(tag, StringComparison.Ordinal))
                        _vram.Add(new PerformanceCounter("GPU Process Memory", "Dedicated Usage", inst, true));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private static double? Safe(Func<double?> f)
    {
        try
        {
            var v = f();
            return v is double d && (double.IsNaN(d) || double.IsInfinity(d)) ? null : v;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    public void Dispose()
    {
        _cpu?.Dispose();
        _ws?.Dispose();
        foreach (var c in _gpu.Concat(_vram)) c.Dispose();
        _ping.Dispose();
    }
}
