using System.Text.Json;
using PoE2Sidecar.Core.Reporting;

namespace PoE2Sidecar.Core;

public sealed class SidecarSettings
{
    /// <summary>Path to Client.txt. Empty means auto-detect.</summary>
    public string? LogPath { get; set; }
    /// <summary>Ping the current instance server (ICMP, one small packet per sample).</summary>
    public bool PingInstanceServer { get; set; } = true;
    public int SampleIntervalSeconds { get; set; } = 5;
    /// <summary>Optional PresentMon executable for FPS; empty disables FPS capture.</summary>
    public string? PresentMonPath { get; set; }
    public bool AlwaysOnTop { get; set; }
    public bool StartMinimized { get; set; }
    public bool NotifyOnCrash { get; set; } = true;
    public bool IncludeDumpInReports { get; set; }
    public string FeedbackUrl { get; set; } = GggReportBuilder.DefaultFeedbackUrl;
    public string SupportEmail { get; set; } = GggReportBuilder.DefaultSupportEmail;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static SidecarSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<SidecarSettings>(File.ReadAllText(path), Json) ?? new SidecarSettings();
        }
        catch (Exception e) when (e is IOException or JsonException) { }
        return new SidecarSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}
