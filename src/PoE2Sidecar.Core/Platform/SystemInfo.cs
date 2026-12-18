using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PoE2Sidecar.Core.Platform;

public sealed record GpuDriver(string Name, string? Version, string? Date);

public sealed class SystemSnapshot
{
    public string Os { get; init; } = "";
    public string Cpu { get; init; } = "";
    public double RamGb { get; init; }
    public double RamAvailableGb { get; init; }
    public List<GpuDriver> Gpus { get; init; } = new();
    public List<string> OverlayProcesses { get; init; } = new();

    public IEnumerable<string> Describe()
    {
        yield return $"OS: {Os}";
        yield return $"CPU: {Cpu}";
        yield return $"RAM: {RamGb:0.#} GB ({RamAvailableGb:0.#} GB free at capture)";
        foreach (var g in Gpus) yield return $"GPU: {g.Name} — driver {g.Version ?? "?"} ({g.Date ?? "?"})";
        if (OverlayProcesses.Count > 0) yield return $"Overlay/hook tools running: {string.Join(", ", OverlayProcesses)}";
    }
}

/// <summary>Read-only system facts from the registry and Win32. No WMI, no admin.</summary>
public static class SystemInfo
{
    /// <summary>Process names of tools known to inject overlays or hooks into games.</summary>
    public static readonly Dictionary<string, string> KnownOverlayTools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RTSS"] = "RivaTuner Statistics Server",
        ["MSIAfterburner"] = "MSI Afterburner",
        ["Overwolf"] = "Overwolf",
        ["obs64"] = "OBS Studio (game capture)",
        ["Discord"] = "Discord (in-game overlay)",
        ["NahimicSvc64"] = "Nahimic audio (known to crash DX12 games)",
        ["NahimicSvc32"] = "Nahimic audio (known to crash DX12 games)",
        ["SignalRgb"] = "SignalRGB",
        ["FPSMonitor"] = "FPS Monitor",
        ["XSplit.Core"] = "XSplit",
        ["medal"] = "Medal.tv",
        ["Action_x64"] = "Mirillis Action!",
        ["Bandicam"] = "Bandicam",
        ["SpecialK64"] = "Special K",
    };

    public static SystemSnapshot Capture()
    {
        var (total, avail) = Memory();
        return new SystemSnapshot
        {
            Os = OsDescription(),
            Cpu = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                "ProcessorNameString", null) as string)?.Trim() ?? "Unknown CPU",
            RamGb = total,
            RamAvailableGb = avail,
            Gpus = GpuDrivers(),
            OverlayProcesses = RunningOverlayTools(),
        };
    }

    public static List<string> RunningOverlayTools()
    {
        var found = new SortedSet<string>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (KnownOverlayTools.TryGetValue(p.ProcessName, out var label)) found.Add(label);
            }
            finally { p.Dispose(); }
        }
        return found.ToList();
    }

    private static string OsDescription()
    {
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        var build = Registry.GetValue(key, "CurrentBuild", null) as string;
        var ubr = Registry.GetValue(key, "UBR", null);
        var display = Registry.GetValue(key, "DisplayVersion", null) as string;
        var name = int.TryParse(build, out var b) && b >= 22000 ? "Windows 11" : "Windows 10";
        var edition = Registry.GetValue(key, "EditionID", null) as string;
        return $"{name} {edition} {display} (build {build}.{ubr})".Replace("  ", " ");
    }

    private static List<GpuDriver> GpuDrivers()
    {
        var list = new List<GpuDriver>();
        const string cls = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        using var root = Registry.LocalMachine.OpenSubKey(cls);
        if (root is null) return list;
        foreach (var sub in root.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
        {
            try
            {
                using var k = root.OpenSubKey(sub);
                if (k?.GetValue("DriverDesc") is not string desc) continue;
                if (desc.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new GpuDriver(desc, k.GetValue("DriverVersion") as string, k.GetValue("DriverDate") as string));
            }
            catch (System.Security.SecurityException) { }
        }
        return list.DistinctBy(g => g.Name + g.Version).ToList();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx m);

    private static (double TotalGb, double AvailGb) Memory()
    {
        var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref m)) return (0, 0);
        const double gb = 1024d * 1024 * 1024;
        return (m.ullTotalPhys / gb, m.ullAvailPhys / gb);
    }

    /// <summary>Total commit limit (RAM + page file) in GB; low values make out-of-memory crashes likely.</summary>
    public static double CommitLimitGb()
    {
        var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref m) ? m.ullTotalPageFile / (1024d * 1024 * 1024) : 0;
    }
}
