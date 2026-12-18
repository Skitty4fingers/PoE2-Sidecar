using PoE2Sidecar.Core.Perf;
using PoE2Sidecar.Core.Platform;

namespace PoE2Sidecar.Core.Crash;

/// <summary>Everything known about one game exit that did not go through "Closing game gracefully".</summary>
public sealed class CrashContext
{
    public required string SessionKey { get; init; }
    public int Pid { get; init; }
    public DateTime SessionStart { get; init; }
    public DateTime LastLogTime { get; init; }
    public string? AreaName { get; init; }
    public string? Gateway { get; init; }
    public string? ClientVersion { get; init; }
    public string? Renderer { get; init; }
    public string? GpuAdapter { get; init; }
    public double? MemOsUsedGb { get; init; }
    public double? MemTotalGb { get; init; }
    public IReadOnlyList<string> LogTail { get; init; } = [];
    public WerCrash? Wer { get; init; }
    public WerHang? Hang { get; init; }
    public IReadOnlyList<SystemEventInfo> SystemEvents { get; init; } = [];
    public IReadOnlyList<DumpFile> Dumps { get; init; } = [];
    public ClientConfig? Config { get; init; }
    public IReadOnlyList<string> OverlayTools { get; init; } = [];
    public IReadOnlyList<string> GameFolderHookFiles { get; init; } = [];
    /// <summary>GPU driver resets (TDR / nvlddmkm 153 / amdkmdag) in the previous 7 days, independent of this crash.</summary>
    public IReadOnlyList<SystemEventInfo> RecentGpuResets { get; init; } = [];
    /// <summary>Other game crashes in the previous 7 days, for spotting repeats and patch regressions.</summary>
    public IReadOnlyList<WerCrash> RecentCrashes { get; init; } = [];
    /// <summary>GPU sensor readings the sidecar took in the minutes before the crash, oldest first (only if it was running).</summary>
    public IReadOnlyList<(DateTime Time, GpuReading Reading)> GpuReadings { get; init; } = [];
}

/// <summary>
/// Rules that turn crash evidence into a diagnosis and client-side remediations.
/// Each rule is deliberately simple and explains itself in the findings.
/// </summary>
public static class CrashAnalyzer
{
    private static readonly string[] GameModules = ["PathOfExileSteam.exe", "PathOfExile.exe", "PathOfExile_x64.exe", "PathOfExileEGS.exe"];

    private static readonly (string Prefix, string Vendor)[] GpuDriverModules =
    [
        ("nvwgf2um", "NVIDIA"), ("nvoglv", "NVIDIA"), ("nvd3dum", "NVIDIA"), ("nvlddmkm", "NVIDIA"), ("nvgpucomp", "NVIDIA"),
        ("nvapi", "NVIDIA"), ("nvngx", "NVIDIA (DLSS)"), ("_nvngx", "NVIDIA (DLSS)"), ("nvcuda", "NVIDIA"),
        ("amdxc64", "AMD"), ("amdxx64", "AMD"), ("amdvlk64", "AMD"), ("atiumd", "AMD"), ("atidxx64", "AMD"), ("amdenc", "AMD"),
        ("igxelpicd", "Intel"), ("igd10iumd", "Intel"), ("igd12umd", "Intel"), ("igc64", "Intel"), ("igdumdim", "Intel"), ("igvk64", "Intel"),
    ];

    private static readonly string[] RuntimeModules = ["d3d12.dll", "d3d12core.dll", "dxgi.dll", "d3d11.dll", "vulkan-1.dll", "D3DSCache.dll", "dxcore.dll"];

    private static readonly (string Prefix, string Tool)[] OverlayModules =
    [
        ("GameOverlayRenderer", "Steam overlay"), ("RTSSHooks", "RivaTuner (RTSS)"), ("DiscordHook", "Discord overlay"),
        ("graphics-hook", "OBS game capture"), ("overlay64", "Overwolf / other overlay"), ("ow-graphics", "Overwolf"),
        ("ReShade", "ReShade"), ("SpecialK", "Special K"), ("Nahimic", "Nahimic audio"), ("NvCamera", "NVIDIA Ansel/Freestyle"),
        ("nvspcap", "NVIDIA ShadowPlay"), ("MedalHook", "Medal.tv"), ("bdcamvk", "Bandicam"), ("EOSOVH", "Epic overlay"),
        ("fraps", "Fraps"), ("mirillis", "Mirillis Action!"), ("xsplit", "XSplit"),
    ];

    public static CrashReport Analyze(CrashContext c)
    {
        var r = new CrashReport
        {
            SessionKey = c.SessionKey,
            Pid = c.Pid,
            Time = c.Wer?.Time ?? c.Hang?.Time ?? c.LastLogTime,
            SessionStart = c.SessionStart,
            AreaName = c.AreaName,
            Gateway = c.Gateway,
            ClientVersion = c.ClientVersion,
            Renderer = c.Renderer ?? c.Config?["renderer_type"],
            GpuAdapter = c.GpuAdapter,
            DumpPath = c.Dumps.FirstOrDefault()?.Path,
            LogTail = c.LogTail.TakeLast(120).ToList(),
        };

        Evidence(c, r);
        Classify(c, r);
        AddGeneralRemediations(c, r);
        return r;
    }

    private static void Evidence(CrashContext c, CrashReport r)
    {
        if (c.Wer is { } w)
        {
            r.Kind = CrashKind.Crash;
            r.ExceptionCode = w.ExceptionCode;
            r.ExceptionName = ExceptionCodes.Describe(w.ExceptionCode);
            r.FaultingModule = w.Module;
            r.FaultOffset = w.Offset;
            r.AppTimestamp = w.AppTimestamp;
            r.WerReportId = w.ReportId;
            r.Evidence.Add($"Windows Error Reporting: {w.AppName} crashed at {w.Time:yyyy-MM-dd HH:mm:ss} " +
                           $"(PID {w.Pid}) in module {w.Module} {w.ModuleVersion}, exception 0x{w.ExceptionCode} ({r.ExceptionName}), offset {w.Offset}.");
        }
        else if (c.Hang is { } h)
        {
            r.Kind = CrashKind.Hang;
            r.Evidence.Add($"Windows recorded that {h.AppName} stopped responding at {h.Time:yyyy-MM-dd HH:mm:ss} and was closed.");
        }
        else if (c.SystemEvents.Any(e => e.Source == "Microsoft-Windows-Kernel-Power"))
        {
            r.Kind = CrashKind.SystemCrash;
        }
        else
        {
            r.Kind = CrashKind.UnexplainedExit;
            r.Evidence.Add("The game's log stopped without \"Closing game gracefully\", and Windows recorded no crash for this process.");
        }

        foreach (var e in c.SystemEvents)
        {
            var delta = (e.Time - r.Time).TotalSeconds;
            var rel = Math.Abs(delta) < 60 ? $"{Math.Abs(delta):0}s {(delta < 0 ? "before" : "after")}" : $"{Math.Abs(delta) / 60:0} min {(delta < 0 ? "before" : "after")}";
            r.Evidence.Add($"System event {e.Time:HH:mm:ss} ({rel} the crash) {e.Source} #{e.Id}: {e.Summary}.");
        }
        foreach (var d in c.Dumps)
            r.Evidence.Add($"Crash dump: {d.Path} ({d.Bytes / 1024 / 1024.0:0.#} MB).");
        if (c.MemOsUsedGb is double used && c.MemTotalGb is double total && total > 0)
            r.Evidence.Add($"Last memory report in log: system using {used:0.#} of {total:0.#} GB.");
        if (c.GpuReadings.Count > 0)
        {
            var (t, g) = c.GpuReadings[^1];
            var before = (r.Time - t).TotalSeconds;
            r.Evidence.Add($"GPU sensors {(before >= 0 ? $"{before:0}s before" : $"{-before:0}s after")} the crash ({g.Name ?? g.Vendor}): {g.Describe()}.");
            if (c.GpuReadings.Max(x => x.Reading.TempC) is double peak && g.TempC is double last && peak >= last + 3)
                r.Evidence.Add($"Peak GPU temperature in the minutes before the crash: {peak:0}°C.");
        }
        if (c.AreaName is not null) r.Evidence.Add($"Last area: {c.AreaName}.");
        if (c.OverlayTools.Count > 0) r.Evidence.Add($"Overlay/hook tools running now: {string.Join(", ", c.OverlayTools)}.");
        if (c.GameFolderHookFiles.Count > 0) r.Evidence.Add($"Hook DLLs in the game folder: {string.Join(", ", c.GameFolderHookFiles)}.");
    }

    private static void Classify(CrashContext c, CrashReport r)
    {
        var module = r.FaultingModule ?? "";
        var code = r.ExceptionCode ?? "";
        var renderer = r.Renderer;
        var otherRenderer = renderer is not null && renderer.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ? "DirectX 12" : "Vulkan";

        var crashTime = r.Time;
        bool Within(SystemEventInfo e, double fromSec, double toSec)
        {
            var d = (e.Time - crashTime).TotalSeconds;
            return d >= fromSec && d <= toSec;
        }
        // Each kind of system event only explains a crash inside its own time window.
        bool tdr = c.SystemEvents.Any(e => IsGpuReset(e) && Within(e, -120, 30));
        var earlierTdr = c.SystemEvents.Where(e => IsGpuReset(e) && Within(e, -1800, -120)).ToList();
        bool whea = c.SystemEvents.Any(e => e.Source.Contains("WHEA", StringComparison.Ordinal) && Within(e, -1800, 60));
        bool lowMem = c.SystemEvents.Any(e => e.Source.Contains("Resource-Exhaustion", StringComparison.Ordinal) && Within(e, -1800, 60))
                      || (c.MemOsUsedGb is double u && c.MemTotalGb is double t && t > 0 && u / t > 0.92)
                      || code == "c0000017";
        bool diskErr = c.SystemEvents.Any(e => e.Source == "disk" && Within(e, -600, 60));
        bool duringLoad = LooksLikeCrashDuringLoad(c.LogTail);
        var gpuWindow = c.GpuReadings.Where(x => x.Time >= crashTime.AddMinutes(-3) && x.Time <= crashTime.AddSeconds(15))
            .Select(x => x.Reading).ToList();
        bool gpuHot = gpuWindow.Any(g => g.ThermalThrottling);
        bool gpuPowerFault = gpuWindow.Any(g => g.HardwareSlowdown);
        double? peakGpuTemp = gpuWindow.Max(g => g.TempC);
        var overlay = OverlayModules.FirstOrDefault(o => module.StartsWith(o.Prefix, StringComparison.OrdinalIgnoreCase));
        var driver = GpuDriverModules.FirstOrDefault(d => module.StartsWith(d.Prefix, StringComparison.OrdinalIgnoreCase));

        // Ordered from most specific evidence to least.
        if (r.Kind == CrashKind.SystemCrash || c.SystemEvents.Any(e => e.Source == "Microsoft-Windows-Kernel-Power" && Within(e, -60, 900)))
        {
            r.Kind = CrashKind.SystemCrash;
            Set(r, CrashClass.Hardware, Confidence.Medium, "The whole PC went down, not just the game");
            r.Findings.Add("Windows logged an unexpected reboot (Kernel-Power 41). A game cannot cause this by itself; power delivery, overclocks or drivers usually do.");
            Fix(r, "Remove overclocks and undervolts", "Reset CPU/GPU/RAM to stock (including XMP/EXPO for a test) and see if the reboots stop.");
            Fix(r, "Check power delivery", "Sudden reboots under game load often point at the PSU or a loose GPU power cable.");
        }
        else if (whea || code is "c000001d" or "c0000096")
        {
            Set(r, CrashClass.Hardware, whea ? Confidence.High : Confidence.Medium, "Hardware instability (CPU or memory)");
            if (whea) r.Findings.Add("Windows logged a WHEA hardware error near the time of the crash.");
            if (code == "c000001d") r.Findings.Add("Illegal-instruction faults in a game almost always mean an unstable CPU overclock/undervolt.");
            Fix(r, "Return CPU and RAM to stock settings", "Disable XMP/EXPO and any PBO/undervolt/Curve Optimizer offsets, then test again.");
            Fix(r, "Test memory", "Run Windows Memory Diagnostic or MemTest86 to rule out faulty RAM.");
            Fix(r, "Update BIOS/chipset", "Intel 13th/14th gen CPUs in particular need the latest BIOS microcode to avoid degradation crashes.");
        }
        else if (lowMem)
        {
            Set(r, CrashClass.LowMemory, Confidence.Medium, "The system ran out of memory");
            r.Findings.Add("Memory was nearly exhausted when the game crashed.");
            Fix(r, "Let Windows manage the page file", "System > About > Advanced system settings > Performance > Virtual memory: enable 'Automatically manage' on an SSD (at least 16 GB).");
            Fix(r, "Close memory-heavy apps", "Browsers with many tabs, video capture and other games compete with PoE2 for RAM.");
            Fix(r, "Lower texture quality", "Set Texture Quality one step lower in Options > Graphics to reduce memory use.");
        }
        else if (code == "c0000006" || diskErr)
        {
            Set(r, CrashClass.Storage, Confidence.Medium, "The game could not read its files from disk");
            r.Findings.Add(code == "c0000006"
                ? "Exception 0xc0000006 (in-page error) means Windows could not read part of the game from disk."
                : "The disk driver reported I/O errors around the time of the crash.");
            Fix(r, "Verify game files", $"Steam > Path of Exile 2 > Properties > Installed Files > Verify integrity (steam://validate/{GameLocator.SteamAppId}).");
            Fix(r, "Check the drive", "Run chkdsk and check the drive's SMART health. Avoid installing the game on USB or network drives.");
        }
        else if (overlay.Prefix is not null)
        {
            Set(r, CrashClass.Overlay, Confidence.High, $"Crash inside {overlay.Tool}, not the game");
            r.Findings.Add($"The faulting module {module} belongs to {overlay.Tool}, which injects into the game to draw or capture.");
            Fix(r, $"Disable {overlay.Tool} for PoE2", "Turn off its in-game overlay or capture hook for Path of Exile 2, or update it to the latest version.");
        }
        else if (driver.Prefix is not null || tdr)
        {
            var vendor = driver.Vendor ?? "GPU";
            Set(r, CrashClass.GpuDriver, driver.Prefix is not null ? Confidence.High : Confidence.Medium,
                tdr ? "The graphics driver timed out (TDR)" : $"Crash inside the {vendor} graphics driver");
            if (driver.Prefix is not null) r.Findings.Add($"The faulting module {module} is part of the {vendor} driver.");
            if (tdr) r.Findings.Add("Windows reset the graphics driver near the time of the crash. That happens when the GPU stops responding for ~2 seconds.");
            if (gpuHot)
            {
                r.Confidence = Confidence.High;
                r.Findings.Add($"The GPU was at its temperature limit just before this (peak {peakGpuTemp:0}°C, the driver was lowering clocks to cool it). " +
                               "A GPU running at its thermal limit is a common cause of driver timeouts.");
            }
            if (gpuPowerFault)
                r.Findings.Add("The card's own protection cut its clocks before the crash (hardware slowdown or power brake). That usually means a power delivery problem.");
            if (!gpuHot && !gpuPowerFault && gpuWindow.Count > 0)
                r.Findings.Add($"GPU temperature and power looked normal before the crash (peak {peakGpuTemp:0}°C, no slowdown), so overheating is unlikely here.");
            Fix(r, "Clean-install the graphics driver", "Install the latest driver with the 'clean install' option (or DDU in Safe Mode). If the problem began after a driver update, roll back one version.");
            Fix(r, $"Try the {otherRenderer} renderer", $"Options > Graphics > Renderer. You are using {renderer ?? "an unknown renderer"}; driver bugs are often renderer-specific.");
            Fix(r, "Remove GPU overclocks/undervolts", "Factory-overclocked cards sometimes need -50 to -100 MHz core to be stable in PoE2.");
            if (module.StartsWith("nvngx", StringComparison.OrdinalIgnoreCase) || module.StartsWith("_nvngx", StringComparison.OrdinalIgnoreCase))
                Fix(r, "Switch DLSS off", "The crash is in NVIDIA's DLSS module: set Upscaling to FSR or off and disable Frame Generation.");
        }
        else if (RuntimeModules.Any(m => module.Equals(m, StringComparison.OrdinalIgnoreCase)))
        {
            Set(r, CrashClass.GraphicsRuntime, Confidence.Medium, $"Crash in the Windows graphics runtime ({module})");
            r.Findings.Add($"{module} is the Windows graphics layer between the game and the driver. Hooks (ReShade, overlays) and driver faults commonly surface here.");
            if (c.GameFolderHookFiles.Count > 0)
                Fix(r, "Remove injected DLLs from the game folder", $"Found {string.Join(", ", c.GameFolderHookFiles)} next to the game. Move them out (ReShade and similar replace these).");
            Fix(r, $"Try the {otherRenderer} renderer", "Options > Graphics > Renderer.");
            Fix(r, "Update Windows and the graphics driver", "Runtime fixes ship through Windows Update and driver packages.");
        }
        else if (GameModules.Any(m => module.Equals(m, StringComparison.OrdinalIgnoreCase)))
        {
            ClassifyGameModuleCrash(c, r, duringLoad, otherRenderer);
        }
        else if (module.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase) || module.Equals("KERNELBASE.dll", StringComparison.OrdinalIgnoreCase)
                 || module.Equals("ucrtbase.dll", StringComparison.OrdinalIgnoreCase))
        {
            Set(r, CrashClass.GameClient, Confidence.Low, $"Unhandled error surfaced in {module}");
            r.Findings.Add($"{module} is a Windows system library: the real fault is usually in the code that called it (most often the game itself).");
            if (code == "c0000374") r.Findings.Add("Exception 0xc0000374 is heap corruption: a bug in the game or unstable RAM.");
            if (code == "e06d7363") r.Findings.Add("Exception 0xe06d7363 is an unhandled C++ exception thrown by the game.");
            r.SuggestReportToGgg = true;
            r.ReportReason = "Unhandled errors in system libraries are normally caused by the application. GGG can match the report ID/offset to their symbols.";
            Fix(r, "Verify game files", $"steam://validate/{GameLocator.SteamAppId}, or the standalone launcher's 'Check files'.");
            Fix(r, "Rule out RAM instability", "If crashes are random, test with XMP/EXPO off.");
        }
        else if (r.Kind == CrashKind.Hang)
        {
            Set(r, CrashClass.Unknown, Confidence.Low, "The game froze and was closed");
            if (duringLoad) r.Findings.Add("It froze while loading an area; this is usually shader compilation or slow disk reads.");
            Fix(r, "Wait out the first load after a patch", "PoE2 rebuilds its shader/pipeline cache after patches; the first few loads can stall for a long time.");
            Fix(r, "Add an antivirus exclusion", "Exclude the game folder and %APPDATA%\\Path of Exile 2 from real-time scanning.");
            Fix(r, "Move the game to an SSD", "Loads from a hard drive can stall long enough for Windows to call the game hung.");
        }
        else if (module.Length > 0)
        {
            Set(r, CrashClass.Unknown, Confidence.Low, $"Crash in third-party module {module}");
            r.Findings.Add($"{module} is neither part of the game nor of Windows. Find which program installed it and disable or update that program.");
        }
        else
        {
            Set(r, CrashClass.Unknown, Confidence.Low, "The game closed unexpectedly without a Windows crash record");
            r.Findings.Add("No crash or hang was recorded. Causes include: the process was killed (Task Manager, anti-cheat, another tool), a hard freeze, " +
                           "or Windows Error Reporting being disabled.");
            Fix(r, "Check Reliability Monitor", "Run 'perfmon /rel' for a timeline of crashes around this time.");
        }

        if (r.Classification != CrashClass.GpuDriver && gpuHot)
            r.Findings.Add($"The GPU was at its temperature limit when the game went down (peak {peakGpuTemp:0}°C, thermal slowdown active). " +
                           "Overheating more often causes driver resets than game crashes, but it is worth fixing either way.");
        if (r.Classification != CrashClass.GpuDriver && gpuPowerFault)
            r.Findings.Add("The GPU's hardware protection cut its clocks shortly before the crash (hardware slowdown or power brake), which points at power delivery.");
        // GPU fixes go first when the sensors show the card struggling: they are measured, not guessed.
        if (gpuPowerFault)
            FixFirst(r, "Check the GPU's power delivery", "Make sure every GPU power connector is fully seated (12VHPWR/12V-2x6 especially), use a separate PSU cable per connector, " +
                                                      "and check that the PSU is rated for the card. Hardware slowdown means the card's own protection tripped.");
        if (gpuHot)
            FixFirst(r, "Cool the GPU", "Clean dust from the card and case filters, improve case airflow, and use a more aggressive fan curve. " +
                                        "Capping the power limit at 80-90% costs little FPS and cuts heat a lot. On an older card, dried-out thermal paste or pads are common.");

        if (earlierTdr.Count > 0 && r.Classification != CrashClass.GpuDriver)
            r.Findings.Add($"The graphics driver also reset {(int)(crashTime - earlierTdr[^1].Time).TotalMinutes} min before this crash. " +
                           "A recovered GPU reset can leave the game unstable; if crashes keep following resets, treat it as a GPU problem.");

        var resets = c.RecentGpuResets.Where(e => e.Time <= crashTime.AddMinutes(1)).ToList();
        if (resets.Count >= 2)
        {
            r.Findings.Add($"Your graphics driver reset {resets.Count} times in the 7 days before this crash (latest {resets[^1].Time:MMM d HH:mm}). " +
                           "Repeated resets point to GPU instability, independent of the game.");
            Fix(r, "Stabilize the GPU", "Repeated driver resets usually come from a GPU overclock/undervolt, power spikes (check PSU and use separate PCIe cables per connector) " +
                                       "or a bad driver. Try stock clocks or a slight power limit (90%) and a clean driver install.");
        }

        if (duringLoad && r.Kind == CrashKind.Crash)
            r.Findings.Add("The log shows the game was loading a new area when it went down.");

        if (c.Dumps.Count == 0 && r.Kind == CrashKind.Crash)
            Fix(r, "Optional: keep crash dumps for GGG", "Windows can save a dump file when the game crashes, which GGG support may ask for. " +
                                                       "This is a Windows setting (HKLM\\SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting\\LocalDumps) that you would set yourself; the sidecar never changes it.");
    }

    private static void ClassifyGameModuleCrash(CrashContext c, CrashReport r, bool duringLoad, string otherRenderer)
    {
        var code = r.ExceptionCode ?? "";
        var sameBuild = c.RecentCrashes.Where(x => x.AppTimestamp == r.AppTimestamp && GameModules.Contains(x.Module, StringComparer.OrdinalIgnoreCase)).ToList();
        var distinctOffsets = sameBuild.Select(x => x.Offset).Distinct().Count();
        var olderBuildCrashes = c.RecentCrashes.Count(x => x.AppTimestamp != r.AppTimestamp);

        Set(r, CrashClass.GameClient, Confidence.Medium, code switch
        {
            "c0000005" => "Access violation inside the game client",
            "c0000409" => "The game client aborted itself (fail-fast)",
            "c00000fd" => "Stack overflow inside the game client",
            "80000003" => "The game hit an internal assertion",
            _ => $"Crash inside the game client ({r.ExceptionName})",
        });
        r.Findings.Add($"The fault is inside the game's own executable ({r.FaultingModule}) at offset {r.FaultOffset}, not in a driver or overlay.");

        if (sameBuild.Count >= 2)
        {
            r.Findings.Add($"This build of the game has crashed {sameBuild.Count} times in the last 7 days at {distinctOffsets} different code location(s).");
            if (olderBuildCrashes == 0 || sameBuild.Count >= 3)
                r.Findings.Add("Repeated crashes on the current build point to a game bug (possibly introduced by the latest patch) more than to your PC.");
        }

        // Faults at many different offsets suggest memory corruption (game bug or unstable hardware);
        // the same offset again and again is a specific, reproducible game bug.
        bool repeatedSameOffset = sameBuild.Count >= 2 && distinctOffsets == 1;
        if (repeatedSameOffset)
        {
            r.Confidence = Confidence.High;
            r.Findings.Add("Every crash on this build hit the same code location: a specific, reproducible bug.");
        }
        else if (distinctOffsets >= 3)
        {
            r.Findings.Add("Crashes at many different locations can also be a sign of unstable RAM/CPU settings; rule that out before blaming the game.");
        }

        r.SuggestReportToGgg = true;
        r.ReportReason = "The crash is inside Grinding Gear Games' code. The faulting offset and build timestamp let them find the exact line; "
                         + "client-side fixes below may avoid the crash but cannot remove the bug.";

        Fix(r, "Verify game files", $"Steam > Path of Exile 2 > Properties > Installed Files > Verify integrity (steam://validate/{GameLocator.SteamAppId}).");
        Fix(r, $"Try the {otherRenderer} renderer", "Options > Graphics > Renderer. Many client crashes only happen on one renderer.");
        if (c.Config?["engine_multithreading_mode"] is { } mt && !mt.Equals("disabled", StringComparison.OrdinalIgnoreCase))
            Fix(r, "Test with Engine Multithreading off", $"Options > Graphics > Engine Multithreading (currently '{mt}'). Slower, but avoids many race-condition crashes.");
        if (duringLoad || code == "c0000005")
            Fix(r, "Let the game rebuild its shader cache", "Close the game, then delete the ShaderCache* and Pipelines folders under %APPDATA%\\Path of Exile 2 and %LOCALAPPDATA%\\Path of Exile 2. The game recreates them (first loads will be slower).");
        if (c.Config?["upscale"] is { } up && !up.Equals("Bilinear", StringComparison.OrdinalIgnoreCase) && !up.Equals("off", StringComparison.OrdinalIgnoreCase))
            Fix(r, "Test without the upscaler / frame generation", $"Upscaling is set to '{up}'. Set it to Bilinear/off for a session to rule it out.");
        if (distinctOffsets >= 3)
            Fix(r, "Rule out unstable RAM/CPU", "Disable XMP/EXPO and undervolts for a play session; if crashes stop, the hardware settings were the cause.");
    }

    private static void AddGeneralRemediations(CrashContext c, CrashReport r)
    {
        foreach (var tool in c.OverlayTools)
            if (!r.Remediations.Any(x => x.Title.Contains(tool, StringComparison.OrdinalIgnoreCase)) && r.Classification != CrashClass.Overlay)
                Fix(r, $"Test without {tool}", $"{tool} hooks into games. Close it for one session to rule it out.");
        if (c.GameFolderHookFiles.Count > 0 && r.Classification != CrashClass.GraphicsRuntime)
            Fix(r, "Remove injected DLLs from the game folder", $"Found {string.Join(", ", c.GameFolderHookFiles)} next to the game executable.");
    }

    /// <summary>True when the last area generation in the log has no matching "[LOADING SCREEN] ... Duration" line.</summary>
    public static bool LooksLikeCrashDuringLoad(IReadOnlyList<string> tail)
    {
        for (int i = tail.Count - 1; i >= 0; i--)
        {
            var l = tail[i];
            if (l.Contains("[LOADING SCREEN]", StringComparison.Ordinal)) return false;
            if (l.Contains("] Generating level ", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static bool IsGpuReset(SystemEventInfo e) => e.Source is "Display" or "nvlddmkm" or "amdkmdag";

    private static void Set(CrashReport r, CrashClass cls, Confidence conf, string headline)
    {
        r.Classification = cls;
        r.Confidence = conf;
        r.Headline = headline;
    }

    private static void Fix(CrashReport r, string title, string detail)
    {
        if (!r.Remediations.Any(x => x.Title == title)) r.Remediations.Add(new Remediation(title, detail));
    }

    private static void FixFirst(CrashReport r, string title, string detail)
    {
        r.Remediations.RemoveAll(x => x.Title == title);
        r.Remediations.Insert(0, new Remediation(title, detail));
    }
}

public static class ExceptionCodes
{
    public static string Describe(string? code) => code?.ToLowerInvariant() switch
    {
        "c0000005" => "access violation",
        "c0000006" => "in-page error (disk read failed)",
        "c000001d" => "illegal instruction",
        "c0000096" => "privileged instruction",
        "c00000fd" => "stack overflow",
        "c0000017" => "out of memory",
        "c0000374" => "heap corruption",
        "c0000409" => "fail-fast / stack buffer overrun",
        "c0000420" => "assertion failure",
        "e06d7363" => "unhandled C++ exception",
        "80000003" => "breakpoint / assertion",
        "c000041d" => "fatal exception in a callback",
        "c0000142" => "DLL initialization failed",
        "c0000135" => "DLL not found",
        null => "unknown",
        var other => $"code 0x{other}",
    };
}
