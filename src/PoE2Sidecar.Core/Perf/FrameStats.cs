namespace PoE2Sidecar.Core.Perf;

public static class FrameStats
{
    /// <summary>Average FPS and 1% low FPS from frame times in milliseconds; null when there are too few frames.</summary>
    public static (double? Fps, double? Low1) From(IReadOnlyList<double> frameMs)
    {
        var ft = frameMs.Where(ms => ms > 0 && ms < 5000).ToArray();
        if (ft.Length < 5) return (null, null);
        var avg = ft.Average();
        Array.Sort(ft);
        var worst = ft[Math.Min(ft.Length - 1, (int)Math.Floor(ft.Length * 0.99))];
        return (1000.0 / avg, 1000.0 / worst);
    }
}
