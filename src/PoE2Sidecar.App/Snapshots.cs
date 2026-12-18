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
    public static async Task RenderAndExitAsync(MainWindow window, MainViewModel vm, string folder, Action exit, double scale = 0)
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
            Save(window, Path.Combine(folder, $"{tab + 1}-{names[tab]}.png"), scale);
        }
        exit();
    }

    /// <summary>Renders at the monitor's scale, or at <paramref name="scale"/> (e.g. 2 for crisp website images) when given.</summary>
    private static void Save(Window w, string path, double scale)
    {
        var dpi = VisualTreeHelper.GetDpi(w);
        double sx = scale > 0 ? scale : dpi.DpiScaleX, sy = scale > 0 ? scale : dpi.DpiScaleY;
        // Render the content, not the window: the window's size also counts its invisible resize border.
        var root = w.Content as FrameworkElement ?? (FrameworkElement)w;
        if (root is System.Windows.Controls.Panel { Background: null } panel) panel.Background = w.Background; // the window paints it otherwise
        root.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)Math.Round(root.ActualWidth * sx), (int)Math.Round(root.ActualHeight * sy),
            96 * sx, 96 * sy, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
