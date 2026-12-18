using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PoE2Sidecar.App;

/// <summary>
/// "--snapshot &lt;folder&gt;": renders each tab to PNG from an off-screen, never-activated window, then exits.
/// Used to check the UI without stealing focus from the game.
/// </summary>
internal static class Snapshots
{
    public static async Task RenderAndExitAsync(MainWindow window, MainViewModel vm, string folder, Action exit)
    {
        Directory.CreateDirectory(folder);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Topmost = false;
        window.Left = -20000;
        window.Top = -20000;
        window.Show();

        // Wait for the log to be ingested and a couple of live samples.
        for (int i = 0; i < 90 && vm.HasBusyText; i++) await Task.Delay(1000);
        await Task.Delay(TimeSpan.FromSeconds(12));
        vm.InitialLoad();

        string[] names = ["crashes", "maps", "insights", "settings"];
        for (int tab = 0; tab < names.Length; tab++)
        {
            vm.SelectedTab = tab;
            await Task.Delay(800);
            window.UpdateLayout();
            Save(window, Path.Combine(folder, $"{tab + 1}-{names[tab]}.png"));
        }
        exit();
    }

    private static void Save(Window w, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(w);
        var bmp = new RenderTargetBitmap((int)(w.ActualWidth * dpi.DpiScaleX), (int)(w.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
