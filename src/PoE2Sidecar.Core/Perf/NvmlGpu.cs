using System.Runtime.InteropServices;

namespace PoE2Sidecar.Core.Perf;

/// <summary>
/// NVIDIA sensors through NVML (nvml.dll, installed with the GeForce driver). Only "get" functions are used.
/// </summary>
internal sealed unsafe class NvmlGpu : IGpuSensors
{
    private const int Ok = 0;
    private readonly IntPtr _lib;
    private readonly IntPtr[] _devices;
    private readonly string?[] _names;
    private readonly double?[] _slowdown;

    private readonly delegate* unmanaged[Cdecl]<int> _shutdown;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, int, uint*, int> _temperature;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, uint*, int> _power, _powerLimit, _fan;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, int, uint*, int> _clock;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, ulong*, int> _reasons;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, uint*, int> _utilization; // nvmlUtilization_t { uint gpu, memory }

    public string Vendor => "NVIDIA";

    private NvmlGpu(IntPtr lib, IntPtr[] devices)
    {
        _lib = lib;
        _devices = devices;
        _shutdown = (delegate* unmanaged[Cdecl]<int>)Fn("nvmlShutdown");
        _temperature = (delegate* unmanaged[Cdecl]<IntPtr, int, uint*, int>)Fn("nvmlDeviceGetTemperature");
        _power = (delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)Fn("nvmlDeviceGetPowerUsage");
        _powerLimit = (delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)Fn("nvmlDeviceGetEnforcedPowerLimit");
        _fan = (delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)Fn("nvmlDeviceGetFanSpeed");
        _clock = (delegate* unmanaged[Cdecl]<IntPtr, int, uint*, int>)Fn("nvmlDeviceGetClockInfo");
        void* reasons = Fn("nvmlDeviceGetCurrentClocksEventReasons"); // newer name of the same call
        if (reasons == null) reasons = Fn("nvmlDeviceGetCurrentClocksThrottleReasons");
        _reasons = (delegate* unmanaged[Cdecl]<IntPtr, ulong*, int>)reasons;
        _utilization = (delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)Fn("nvmlDeviceGetUtilizationRates");

        var getName = (delegate* unmanaged[Cdecl]<IntPtr, byte*, uint, int>)Fn("nvmlDeviceGetName");
        var getThreshold = (delegate* unmanaged[Cdecl]<IntPtr, int, uint*, int>)Fn("nvmlDeviceGetTemperatureThreshold");
        _names = new string?[devices.Length];
        _slowdown = new double?[devices.Length];
        var buf = stackalloc byte[96];
        for (int i = 0; i < devices.Length; i++)
        {
            if (getName != null && getName(devices[i], buf, 96) == Ok) _names[i] = GpuSensors.Utf8(buf);
            uint t;
            if (getThreshold != null && getThreshold(devices[i], 1 /* NVML_TEMPERATURE_THRESHOLD_SLOWDOWN */, &t) == Ok && t is > 0 and < 150)
                _slowdown[i] = t;
        }
    }

    private void* Fn(string name) => NativeLibrary.TryGetExport(_lib, name, out var p) ? (void*)p : null;

    public static NvmlGpu? TryOpen()
    {
        IntPtr lib;
        var nvsmi = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll");
        if (!NativeLibrary.TryLoad("nvml.dll", typeof(NvmlGpu).Assembly, DllImportSearchPath.System32, out lib)
            && !NativeLibrary.TryLoad(nvsmi, out lib))
            return null;

        void* Get(string n) => NativeLibrary.TryGetExport(lib, n, out var p) ? (void*)p : null;
        var init = (delegate* unmanaged[Cdecl]<int>)Get("nvmlInit_v2");
        var count = (delegate* unmanaged[Cdecl]<uint*, int>)Get("nvmlDeviceGetCount_v2");
        var byIndex = (delegate* unmanaged[Cdecl]<uint, IntPtr*, int>)Get("nvmlDeviceGetHandleByIndex_v2");
        var shutdown = (delegate* unmanaged[Cdecl]<int>)Get("nvmlShutdown");
        if (init == null || count == null || byIndex == null || init() != Ok)
        {
            NativeLibrary.Free(lib);
            return null;
        }
        uint n;
        var devices = new List<IntPtr>();
        if (count(&n) == Ok)
            for (uint i = 0; i < n; i++)
            {
                IntPtr d;
                if (byIndex(i, &d) == Ok) devices.Add(d);
            }
        if (devices.Count == 0)
        {
            if (shutdown != null) shutdown();
            NativeLibrary.Free(lib);
            return null;
        }
        return new NvmlGpu(lib, devices.ToArray());
    }

    public GpuReading? Read()
    {
        // With several NVIDIA cards, report the busiest one: that is the one rendering the game.
        int best = 0;
        double? bestUse = null;
        for (int i = 0; i < _devices.Length; i++)
        {
            var u = Utilization(_devices[i]);
            if (u is double v && (bestUse is null || v > bestUse)) { best = i; bestUse = v; }
        }
        var d = _devices[best];
        uint temp, mw, limit, gfx, mem, fan;
        ulong reasons;
        return new GpuReading(
            Vendor, _names[best],
            _temperature != null && _temperature(d, 0 /* NVML_TEMPERATURE_GPU */, &temp) == Ok ? temp : null,
            null,
            _slowdown[best],
            _power != null && _power(d, &mw) == Ok ? mw / 1000.0 : null,
            _powerLimit != null && _powerLimit(d, &limit) == Ok ? limit / 1000.0 : null,
            _clock != null && _clock(d, 0 /* NVML_CLOCK_GRAPHICS */, &gfx) == Ok ? (int)gfx : null,
            _clock != null && _clock(d, 2 /* NVML_CLOCK_MEM */, &mem) == Ok ? (int)mem : null,
            _fan != null && _fan(d, &fan) == Ok ? (int)fan : null,
            null,
            bestUse,
            _reasons != null && _reasons(d, &reasons) == Ok ? reasons : null);
    }

    private double? Utilization(IntPtr d)
    {
        if (_utilization == null) return null;
        var u = stackalloc uint[2];
        return _utilization(d, u) == Ok ? u[0] : null;
    }

    public void Dispose()
    {
        if (_shutdown != null) _shutdown();
        NativeLibrary.Free(_lib);
    }
}
