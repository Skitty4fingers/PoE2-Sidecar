namespace PoE2Sidecar.Core.Platform;

/// <summary>Read-only view of poe2_production_Config.ini. The sidecar never writes it.</summary>
public sealed class ClientConfig
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public string? Path { get; private init; }

    public string? this[string key] => _values.TryGetValue(key, out var v) ? v : null;

    public static ClientConfig Load(string? settingsDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(settingsDirectory))
            candidates.Add(System.IO.Path.Combine(settingsDirectory, "poe2_production_Config.ini"));
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        candidates.Add(System.IO.Path.Combine(docs, "My Games", "Path of Exile 2", "poe2_production_Config.ini"));

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            var cfg = new ClientConfig { Path = path };
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var rd = new StreamReader(fs);
                while (rd.ReadLine() is { } line)
                {
                    var i = line.IndexOf('=');
                    if (i <= 0 || line.StartsWith('[')) continue;
                    cfg._values[line[..i].Trim()] = line[(i + 1)..].Trim();
                }
            }
            catch (IOException) { continue; }
            return cfg;
        }
        return new ClientConfig();
    }

    public bool IsLoaded => Path is not null;

    /// <summary>The graphics settings most relevant to stability, for reports.</summary>
    public IEnumerable<string> StabilityRelevant()
    {
        string[] keys =
        [
            "renderer_type", "engine_multithreading_mode", "vsync", "vsync_mode", "upscale", "upscale_quality",
            "frame_generation", "use_dynamic_resolution", "dynamic_resolution_fps", "texture_quality",
            "shadow_type", "global_illumination_detail", "fullscreen", "borderless_windowed_fullscreen",
        ];
        foreach (var k in keys)
            if (this[k] is { } v) yield return $"{k}={v}";
    }
}
