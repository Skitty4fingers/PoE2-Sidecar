using System.Runtime.InteropServices;

namespace PoE2Sidecar.Core.Perf;

/// <summary>
/// AMD sensors through ADLX (amdadlx64.dll, installed with the Adrenalin driver), using its C interface.
/// Only performance-monitoring "get" methods are called; nothing is tuned or changed.
/// Vtable slots follow SDK/Include/ISystem.h, ICollections.h and IPerformanceMonitoring.h of ADLX 2.0.
/// </summary>
internal sealed unsafe class AdlxGpu : IGpuSensors
{
    private const int Ok = 0;
    // IADLXInterface: 0 Acquire, 1 Release, 2 QueryInterface.
    private const int SlotRelease = 1;
    private const int SystemGetGpus = 1, SystemGetPerformanceMonitoringServices = 9;
    private const int ListSize = 3, GpuListAt = 11;
    private const int GpuType = 5, GpuName = 7; // ADLX_GPU_TYPE: 1 integrated, 2 discrete
    private const int PerfGetCurrentGpuMetrics = 18;
    private const int MetricUsage = 4, MetricClock = 5, MetricVramClock = 6, MetricTemp = 7, MetricHotspot = 8,
        MetricPower = 9, MetricBoardPower = 10, MetricFanRpm = 11;

    private readonly IntPtr _lib;
    private readonly IntPtr _perf;
    private readonly IntPtr[] _gpus;
    private readonly string?[] _names;
    private readonly delegate* unmanaged[Cdecl]<int> _terminate;
    private bool _disposed;

    public string Vendor => "AMD";

    private AdlxGpu(IntPtr lib, IntPtr perf, IntPtr[] gpus, string?[] names, delegate* unmanaged[Cdecl]<int> terminate)
    {
        _lib = lib;
        _perf = perf;
        _gpus = gpus;
        _names = names;
        _terminate = terminate;
    }

    private static void* Slot(IntPtr obj, int index) => (*(void***)obj)[index];

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(obj, SlotRelease))(obj);
    }

    public static AdlxGpu? TryOpen()
    {
        if (!NativeLibrary.TryLoad("amdadlx64.dll", typeof(AdlxGpu).Assembly, DllImportSearchPath.System32, out var lib))
            return null;
        void* Get(string n) => NativeLibrary.TryGetExport(lib, n, out var p) ? (void*)p : null;
        var queryVersion = (delegate* unmanaged[Cdecl]<ulong*, int>)Get("ADLXQueryFullVersion");
        var initialize = (delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)Get("ADLXInitialize");
        var terminate = (delegate* unmanaged[Cdecl]<int>)Get("ADLXTerminate");
        ulong version;
        IntPtr system;
        if (queryVersion == null || initialize == null || terminate == null
            || queryVersion(&version) != Ok || initialize(version, &system) != Ok || system == IntPtr.Zero)
        {
            NativeLibrary.Free(lib);
            return null;
        }

        var gpus = new List<IntPtr>();
        var names = new List<string?>();
        IntPtr list = IntPtr.Zero, perf = IntPtr.Zero;
        try
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(system, SystemGetGpus))(system, &list) != Ok || list == IntPtr.Zero)
                return Fail(lib, list, perf, gpus, terminate);
            uint n = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(list, ListSize))(list);
            var discrete = new List<(IntPtr Gpu, string? Name)>();
            var other = new List<(IntPtr Gpu, string? Name)>();
            for (uint i = 0; i < n && i < 16; i++)
            {
                IntPtr gpu;
                if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(list, GpuListAt))(list, i, &gpu) != Ok || gpu == IntPtr.Zero)
                    continue;
                byte* name = null;
                ((delegate* unmanaged[Stdcall]<IntPtr, byte**, int>)Slot(gpu, GpuName))(gpu, &name);
                int type = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(gpu, GpuType))(gpu, &type);
                (type == 2 ? discrete : other).Add((gpu, GpuSensors.Utf8(name)));
            }
            foreach (var g in discrete.Concat(other)) { gpus.Add(g.Gpu); names.Add(g.Name); }
            Release(list);
            list = IntPtr.Zero;
            if (gpus.Count == 0) return Fail(lib, list, perf, gpus, terminate);

            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(system, SystemGetPerformanceMonitoringServices))(system, &perf) != Ok
                || perf == IntPtr.Zero)
                return Fail(lib, list, perf, gpus, terminate);
            return new AdlxGpu(lib, perf, gpus.ToArray(), names.ToArray(), terminate);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return Fail(lib, list, perf, gpus, terminate);
        }
    }

    private static AdlxGpu? Fail(IntPtr lib, IntPtr list, IntPtr perf, List<IntPtr> gpus, delegate* unmanaged[Cdecl]<int> terminate)
    {
        // Every interface must be released before ADLXTerminate, and before the DLL is unloaded.
        Release(list);
        Release(perf);
        foreach (var g in gpus) Release(g);
        terminate();
        NativeLibrary.Free(lib);
        return null;
    }

    public GpuReading? Read()
    {
        if (_disposed) return null;
        // The first discrete GPU is the one the game renders on in nearly every desktop.
        var gpu = _gpus[0];
        IntPtr metrics;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(_perf, PerfGetCurrentGpuMetrics))(_perf, gpu, &metrics) != Ok
            || metrics == IntPtr.Zero)
            return null;
        var m = metrics;
        try
        {
            var power = D(m, MetricBoardPower) is double tbp && tbp > 0 ? tbp : D(m, MetricPower);
            return new GpuReading(Vendor, _names[0], D(m, MetricTemp), D(m, MetricHotspot), null, power, null,
                I(m, MetricClock), I(m, MetricVramClock), null, I(m, MetricFanRpm), D(m, MetricUsage), null);
        }
        finally { Release(m); }
    }

    private static double? D(IntPtr metrics, int slot)
    {
        double v;
        return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)Slot(metrics, slot))(metrics, &v) == Ok && !double.IsNaN(v) ? v : null;
    }

    private static int? I(IntPtr metrics, int slot)
    {
        int v;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(metrics, slot))(metrics, &v) == Ok ? v : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release(_perf);
        foreach (var g in _gpus) Release(g);
        _terminate();
        NativeLibrary.Free(_lib);
    }
}
