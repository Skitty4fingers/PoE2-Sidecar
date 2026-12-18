using PoE2Sidecar.Core.Perf;
using Xunit.Abstractions;

namespace PoE2Sidecar.Tests;

/// <summary>Reads the real GPU's sensors. Runs only with POE2_SIDECAR_SMOKE=1, since CI machines have no GPU driver.</summary>
public class GpuSensorsSmokeTest(ITestOutputHelper output)
{
    [Fact]
    public void Reads_gpu_sensors_through_the_driver()
    {
        if (Environment.GetEnvironmentVariable("POE2_SIDECAR_SMOKE") != "1") return;
        using var s = GpuSensors.Open();
        Assert.NotNull(s);
        var r = s!.Read();
        Assert.NotNull(r);
        output.WriteLine($"{r!.Vendor} {r.Name}: {r.Describe()} | usage {r.UsagePercent}% mem {r.MemClockMhz} MHz throttle 0x{r.ThrottleReasons:x}");
        Assert.InRange(r.TempC ?? -1, 1, 130);
    }

    [Fact]
    public void Frame_capture_reports_missing_permission_instead_of_throwing()
    {
        if (Environment.GetEnvironmentVariable("POE2_SIDECAR_SMOKE") != "1") return;
        using var f = new EtwFrameCapture();
        bool ok = f.Start(Environment.ProcessId);
        output.WriteLine($"started={ok} needsPermission={f.NeedsPermission} error={f.LastError}");
        Assert.True(ok || f.LastError is not null);
    }
}
