using PoE2Sidecar.Core.Crash;
using PoE2Sidecar.Core.Perf;
using PoE2Sidecar.Core.Storage;

namespace PoE2Sidecar.Tests;

public class GpuAndFrameTests
{
    private static GpuReading Nv(double temp, ulong reasons = 0, double power = 300) =>
        new("NVIDIA", "NVIDIA GeForce RTX 3090", temp, null, 95, power, 420, 1800, 9751, 70, null, 98, reasons);

    [Fact]
    public void Frame_stats_give_average_and_one_percent_low()
    {
        var frames = Enumerable.Repeat(10.0, 99).Append(40.0).ToList(); // 99 frames at 100 FPS, one 25 FPS hitch
        var (fps, low) = FrameStats.From(frames);
        Assert.Equal(1000.0 / frames.Average(), fps!.Value, 3);
        Assert.Equal(25, low!.Value, 3);
    }

    [Fact]
    public void Too_few_frames_give_no_fps()
    {
        Assert.Equal((null, null), FrameStats.From([16.6, 16.6]));
    }

    [Fact]
    public void Slowdown_reasons_are_described_in_plain_language()
    {
        var hot = Nv(89, GpuReading.SwThermalSlowdown | GpuReading.SwPowerCap);
        Assert.True(hot.ThermalThrottling);
        Assert.False(hot.HardwareSlowdown);
        Assert.Equal("thermal slowdown, power limit", hot.ThrottleText);
        Assert.Equal("89°C (slowdown at 95°C), 300 of 420 W, 1800 MHz, fan 70%; thermal slowdown, power limit", hot.Describe());

        Assert.False(Nv(70, 0x1 /* idle */).ThermalThrottling);
        Assert.Null(Nv(70, 0x1).ThrottleText);
        Assert.True(Nv(70, GpuReading.HwPowerBrake).HardwareSlowdown);
    }

    [Fact]
    public void Amd_hotspot_near_limit_counts_as_thermal_throttling()
    {
        var amd = new GpuReading("AMD", "AMD Radeon RX 7900 XTX", 80, 108, null, 340, null, 2500, 2500, null, 2100, 99, null);
        Assert.True(amd.ThermalThrottling);
        Assert.Equal("80°C (hotspot 108°C), 340 W, 2500 MHz, fan 2100 RPM", amd.Describe());
    }

    private static CrashContext TdrWithGpu(params (DateTime, GpuReading)[] readings)
    {
        var t = new DateTime(2026, 12, 17, 15, 1, 0);
        return new CrashContext
        {
            SessionKey = "1@2026-12-17T14:00:00",
            Pid = 1,
            SessionStart = t.AddHours(-1),
            LastLogTime = t,
            Renderer = "DirectX 12",
            Wer = new WerCrash(t, "PathOfExileSteam.exe", "6b236ff9", "nvwgf2umx.dll", "32.0.15.6094", "c0000005", "0x10", 1, null, "id"),
            GpuReadings = readings,
        };
    }

    [Fact]
    public void Hot_gpu_before_a_driver_crash_puts_cooling_first()
    {
        var t = new DateTime(2026, 12, 17, 15, 1, 0);
        var r = CrashAnalyzer.Analyze(TdrWithGpu((t.AddSeconds(-65), Nv(86)), (t.AddSeconds(-5), Nv(89, GpuReading.SwThermalSlowdown))));
        Assert.Equal(CrashClass.GpuDriver, r.Classification);
        Assert.Equal(Confidence.High, r.Confidence);
        Assert.Equal("Cool the GPU", r.Remediations[0].Title);
        Assert.Contains(r.Findings, f => f.Contains("temperature limit") && f.Contains("89°C"));
        Assert.Contains(r.Evidence, e => e.StartsWith("GPU sensors 5s before the crash") && e.Contains("thermal slowdown"));
    }

    [Fact]
    public void Normal_gpu_readings_rule_out_overheating()
    {
        var t = new DateTime(2026, 12, 17, 15, 1, 0);
        var r = CrashAnalyzer.Analyze(TdrWithGpu((t.AddSeconds(-5), Nv(68))));
        Assert.DoesNotContain(r.Remediations, x => x.Title == "Cool the GPU");
        Assert.Contains(r.Findings, f => f.Contains("looked normal") && f.Contains("68°C"));
    }

    [Fact]
    public void Power_brake_before_a_crash_points_at_power_delivery()
    {
        var t = new DateTime(2026, 12, 17, 15, 1, 0);
        var r = CrashAnalyzer.Analyze(TdrWithGpu((t.AddSeconds(-5), Nv(70, GpuReading.HwPowerBrake))));
        Assert.Equal("Check the GPU's power delivery", r.Remediations[0].Title);
    }

    [Fact]
    public void Readings_long_before_the_crash_are_ignored()
    {
        var t = new DateTime(2026, 12, 17, 15, 1, 0);
        var r = CrashAnalyzer.Analyze(TdrWithGpu((t.AddMinutes(-10), Nv(92, GpuReading.HwThermalSlowdown))));
        Assert.DoesNotContain(r.Remediations, x => x.Title == "Cool the GPU");
    }

    [Fact]
    public void Gpu_readings_round_trip_through_the_database()
    {
        var path = Path.Combine(Path.GetTempPath(), $"poe2sidecar-test-{Guid.NewGuid():N}.db");
        try
        {
            var t = new DateTime(2026, 12, 17, 15, 0, 0);
            using (var db = new SidecarDb(path))
            {
                db.InsertSample(new PerfSample(t, 7, null, 10, 8000, 97, 4500, 40, false, 144, 90, Nv(89, GpuReading.SwThermalSlowdown)));
                db.InsertSample(new PerfSample(t.AddSeconds(5), 7, null, 10, 8000, 97, 4500, 40, false, 144, 90)); // no GPU sensors
                db.InsertSample(new PerfSample(t, 8, null, 10, 8000, 97, 4500, 40, false, 144, 90, Nv(50)));      // another process
                var got = db.LoadGpuReadings(7, t.AddMinutes(-1), t.AddMinutes(1));
                var (time, g) = Assert.Single(got);
                Assert.Equal(t, time);
                Assert.Equal(Nv(89, GpuReading.SwThermalSlowdown), g);
            }
            using (var reopened = new SidecarDb(path)) Assert.Single(reopened.LoadGpuReadings(7, t.AddMinutes(-1), t.AddMinutes(1)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" }) File.Delete(f);
        }
    }

    [Fact]
    public void Old_databases_get_the_gpu_columns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"poe2sidecar-test-{Guid.NewGuid():N}.db");
        try
        {
            using (var cn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
            {
                cn.Open();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "CREATE TABLE samples(time TEXT, pid INTEGER, visit_key TEXT, cpu REAL, ws_mb REAL, gpu REAL, vram_mb REAL, " +
                                  "ping_ms REAL, ping_lost INTEGER, fps REAL, fps_low REAL)";
                cmd.ExecuteNonQuery();
            }
            using var db = new SidecarDb(path);
            var t = new DateTime(2026, 12, 17, 15, 0, 0);
            db.InsertSample(new PerfSample(t, 7, null, 10, 8000, 97, 4500, 40, false, 144, 90, Nv(80)));
            Assert.Single(db.LoadGpuReadings(7, t, t));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" }) File.Delete(f);
        }
    }
}
