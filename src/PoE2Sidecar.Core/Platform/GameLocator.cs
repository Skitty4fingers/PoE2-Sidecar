using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PoE2Sidecar.Core.Platform;

/// <summary>Finds the PoE2 install and its log. Read-only: registry and file lookups only.</summary>
public static partial class GameLocator
{
    /// <summary>Executable names of the PoE2 client (Steam, standalone, Epic).</summary>
    public static readonly string[] ProcessNames =
        ["PathOfExileSteam", "PathOfExile", "PathOfExile_x64", "PathOfExile_x64Steam", "PathOfExileEGS", "PathOfExile_x64EGS"];

    public const string SteamAppId = "2694490";

    public static string? FindClientLog()
    {
        foreach (var dir in CandidateInstallDirs())
        {
            var log = Path.Combine(dir, "logs", "Client.txt");
            if (File.Exists(log)) return log;
        }
        return null;
    }

    public static IEnumerable<string> CandidateInstallDirs()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in SteamLibraries())
        {
            var d = Path.Combine(lib, "steamapps", "common", "Path of Exile 2");
            if (Directory.Exists(d) && seen.Add(d)) yield return d;
        }
        string[] fixedDirs =
        [
            @"C:\Program Files (x86)\Grinding Gear Games\Path of Exile 2",
            @"C:\Program Files\Grinding Gear Games\Path of Exile 2",
            @"C:\Program Files\Epic Games\PathOfExile2",
        ];
        foreach (var d in fixedDirs)
            if (Directory.Exists(d) && seen.Add(d)) yield return d;
    }

    [GeneratedRegex(@"""path""\s+""(?<p>[^""]+)""")]
    private static partial Regex VdfPathRx();

    private static IEnumerable<string> SteamLibraries()
    {
        var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                    ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
        if (string.IsNullOrEmpty(steam)) yield break;
        steam = steam.Replace('/', '\\');
        yield return steam;
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;
        string text;
        try { text = File.ReadAllText(vdf); } catch (IOException) { yield break; }
        foreach (Match m in VdfPathRx().Matches(text))
            yield return m.Groups["p"].Value.Replace(@"\\", @"\");
    }

    /// <summary>
    /// PIDs of running PoE2 clients. Uses the process list only: no handle to the game is opened.
    /// </summary>
    public static List<int> RunningGamePids()
    {
        var pids = new List<int>();
        foreach (var name in ProcessNames)
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(name); } catch (InvalidOperationException) { continue; }
            foreach (var p in procs)
            {
                pids.Add(p.Id);
                p.Dispose();
            }
        }
        return pids;
    }
}
