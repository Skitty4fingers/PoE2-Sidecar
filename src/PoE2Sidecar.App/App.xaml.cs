using System.Diagnostics;
using System.Windows;
using PoE2Sidecar.Core;
using PoE2Sidecar.Core.Crash;

namespace PoE2Sidecar.App;

public partial class App : Application
{
    private Mutex? _single;
    private SidecarEngine? _engine;
    private TrayIcon? _tray;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var snapDir = ArgValue(e.Args, "--snapshot");

        // Snapshot mode is a headless UI check: it may run next to a normal instance, so it skips the
        // single-instance check and never shows a tray icon or a dialog.
        if (snapDir is null)
        {
            _single = new Mutex(true, @"Local\PoE2Sidecar.SingleInstance", out var first);
            if (!first)
            {
                MessageBox.Show("PoE2 Sidecar is already running. Look for its icon in the system tray.", "PoE2 Sidecar");
                Shutdown();
                return;
            }
        }

        // Stay out of the game's way: lowest practical CPU priority, and no elevation (see app.manifest).
        using (var me = Process.GetCurrentProcess()) me.PriorityClass = ProcessPriorityClass.BelowNormal;

        var dataDir = DataDirFromArgs(e.Args)
                      ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoE2Sidecar");
        _engine = new SidecarEngine(dataDir) { WatchGame = !e.Args.Contains("--no-game") };

        var vm = new MainViewModel(_engine, Dispatcher);
        _window = new MainWindow(vm, _engine);
        if (snapDir is not null)
        {
            _engine.Start();
            _ = Snapshots.RenderAndExitAsync(_window, vm, snapDir, ExitApp,
                double.TryParse(ArgValue(e.Args, "--snapshot-scale"), System.Globalization.CultureInfo.InvariantCulture, out var sc) ? sc : 0);
            return;
        }

        _tray = new TrayIcon(ShowWindow, ExitApp);
        _engine.CrashDetected += report => Dispatcher.BeginInvoke(() => OnCrashDetected(report));
        _engine.Start();

        if (!_engine.Settings.StartMinimized) ShowWindow();
        else _tray.Balloon("PoE2 Sidecar", "Watching Path of Exile 2 from the tray.");
    }

    private void OnCrashDetected(CrashReport report)
    {
        _window?.ViewModel.SelectCrash(report.SessionKey);
        _tray?.Balloon("PoE2 crash analyzed", report.Headline + (report.SuggestReportToGgg ? " — worth reporting to GGG." : ""), ShowWindow);
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApp()
    {
        _window?.SavePlacement();
        _tray?.Dispose();
        _engine?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _single?.Dispose();
        base.OnExit(e);
    }

    private static string? DataDirFromArgs(string[] args) => ArgValue(args, "--data");

    private static string? ArgValue(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}
