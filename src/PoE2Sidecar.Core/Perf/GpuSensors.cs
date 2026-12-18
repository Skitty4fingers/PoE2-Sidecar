using System.Globalization;
using System.Text;

namespace PoE2Sidecar.Core.Perf;

/// <summary>One reading of the graphics card's own sensors. Every value is optional: drivers expose different sets.</summary>
public sealed record GpuReading(
    string Vendor, string? Name, double? TempC, double? HotspotC, double? SlowdownTempC, double? PowerW, double? PowerLimitW,
    int? ClockMhz, int? MemClockMhz, int? FanPercent, int? FanRpm, double? UsagePercent, ulong? ThrottleReasons)
{
    // NVML clock event (throttle) reason bits.
    public const ulong SwPowerCap = 0x4, HwSlowdown = 0x8, SwThermalSlowdown = 0x20, HwThermalSlowdown = 0x40, HwPowerBrake = 0x80;

    public bool ThermalThrottling => (ThrottleReasons is ulong r && (r & (SwThermalSlowdown | HwThermalSlowdown)) != 0)
                                     || (TempC is double t && SlowdownTempC is double s && t >= s - 1)
                                     || HotspotC >= 105;
    public bool HardwareSlowdown => ThrottleReasons is ulong r && (r & (HwSlowdown | HwPowerBrake)) != 0;
    public bool PowerLimited => ThrottleReasons is ulong r && (r & SwPowerCap) != 0;

    /// <summary>Plain-language list of the active slowdown reasons, or null when none is active.</summary>
    public string? ThrottleText
    {
        get
        {
            if (ThrottleReasons is not ulong r) return null;
            var parts = new List<string>();
            if ((r & HwThermalSlowdown) != 0) parts.Add("hardware thermal slowdown");
            else if ((r & SwThermalSlowdown) != 0) parts.Add("thermal slowdown");
            if ((r & HwPowerBrake) != 0) parts.Add("power brake (external power signal)");
            else if ((r & HwSlowdown) != 0) parts.Add("hardware slowdown");
            if ((r & SwPowerCap) != 0) parts.Add("power limit");
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }
    }

    /// <summary>"88°C (slowdown 93°C), 345 of 420 W, 1575 MHz, fan 87%; thermal slowdown".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (TempC is double t)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{t:0}°C") +
                      (HotspotC is double h ? $" (hotspot {h:0}°C)" : SlowdownTempC is double s ? $" (slowdown at {s:0}°C)" : ""));
        if (PowerW is double p) parts.Add(PowerLimitW is double l ? $"{p:0} of {l:0} W" : $"{p:0} W");
        if (ClockMhz is int c) parts.Add($"{c} MHz");
        if (FanPercent is int f) parts.Add($"fan {f}%");
        else if (FanRpm is int rpm) parts.Add($"fan {rpm} RPM");
        var s2 = string.Join(", ", parts);
        return ThrottleText is { } tt ? $"{s2}; {tt}" : s2;
    }
}

/// <summary>Reads the graphics card's sensors through its vendor's driver library. Read-only; never changes clocks or fans.</summary>
public interface IGpuSensors : IDisposable
{
    string Vendor { get; }
    GpuReading? Read();
}

public static class GpuSensors
{
    /// <summary>NVIDIA (NVML) first, then AMD (ADLX). Null when neither driver library is available.</summary>
    public static IGpuSensors? Open()
    {
        IGpuSensors? s = null;
        try { s = NvmlGpu.TryOpen(); } catch (Exception e) when (e is not OutOfMemoryException) { }
        if (s is not null) return s;
        try { s = AdlxGpu.TryOpen(); } catch (Exception e) when (e is not OutOfMemoryException) { }
        return s;
    }

    internal static unsafe string? Utf8(byte* p)
    {
        if (p == null) return null;
        int n = 0;
        while (n < 256 && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n);
    }
}
