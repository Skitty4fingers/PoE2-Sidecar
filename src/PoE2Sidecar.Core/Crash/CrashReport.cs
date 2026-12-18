using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoE2Sidecar.Core.Crash;

public enum CrashKind { Crash, Hang, SystemCrash, UnexplainedExit }

public enum CrashClass
{
    Unknown,
    GameClient,       // fault inside the game's own code
    GpuDriver,
    GraphicsRuntime,  // d3d12/dxgi/vulkan loader
    Overlay,          // third-party code injected into the game
    Hardware,         // WHEA, illegal instruction, kernel-power
    LowMemory,
    Storage,
    ServerOrNetwork,
}

public enum Confidence { Low, Medium, High }

public sealed record Remediation(string Title, string Detail);

public sealed class CrashReport
{
    public required string SessionKey { get; init; }
    public int Pid { get; init; }
    public DateTime Time { get; init; }
    public DateTime SessionStart { get; init; }
    public string? AreaName { get; init; }
    public string? Gateway { get; init; }
    public string? ClientVersion { get; init; }
    public string? Renderer { get; init; }
    public string? GpuAdapter { get; init; }

    public CrashKind Kind { get; set; }
    public string? ExceptionCode { get; set; }
    public string? ExceptionName { get; set; }
    public string? FaultingModule { get; set; }
    public string? FaultOffset { get; set; }
    public string? AppTimestamp { get; set; }
    public string? DumpPath { get; set; }
    public string? WerReportId { get; set; }

    public CrashClass Classification { get; set; }
    public Confidence Confidence { get; set; }
    public bool SuggestReportToGgg { get; set; }
    public string? ReportReason { get; set; }
    public string Headline { get; set; } = "";
    public List<string> Findings { get; init; } = new();
    public List<Remediation> Remediations { get; init; } = new();
    public List<string> Evidence { get; init; } = new();
    public List<string> LogTail { get; init; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static CrashReport? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<CrashReport>(json, Json); }
        catch (JsonException) { return null; }
    }
}
