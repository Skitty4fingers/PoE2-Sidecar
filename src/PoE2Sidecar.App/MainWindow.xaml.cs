using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using PoE2Sidecar.Core;

namespace PoE2Sidecar.App;

public partial class MainWindow : Window
{
    private readonly SidecarEngine _engine;

    public MainWindow(MainViewModel vm, SidecarEngine engine)
    {
        InitializeComponent();
        ViewModel = vm;
        _engine = engine;
        DataContext = vm;
        Topmost = engine.Settings.AlwaysOnTop;
        RestorePlacement();
        Loaded += (_, _) => vm.InitialLoad();
    }

    public MainViewModel ViewModel { get; }

    private void RestorePlacement()
    {
        var s = _engine.Settings;
        var wa = SystemParameters.WorkArea;
        if (s.WindowLeft is double l && s.WindowTop is double t &&
            l >= SystemParameters.VirtualScreenLeft && t >= SystemParameters.VirtualScreenTop &&
            l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50 &&
            t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50)
        {
            Left = l;
            Top = t;
        }
        else
        {
            // Bottom-right corner of the primary screen, out of the way.
            Left = wa.Right - Width - 16;
            Top = wa.Bottom - Height - 16;
        }
    }

    public void SavePlacement()
    {
        _engine.Settings.WindowLeft = Left;
        _engine.Settings.WindowTop = Top;
        _engine.SaveSettings();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => HideToTray();
    private void Close_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void HideToTray()
    {
        SavePlacement();
        Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window (Alt+F4) keeps the sidecar running in the tray; exit from the tray menu.
        e.Cancel = true;
        HideToTray();
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = _engine.Settings.AlwaysOnTop;
        _engine.SaveSettings();
    }

    private void BrowseLog_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PoE2 client log|Client.txt|Text files|*.txt", Title = "Locate Path of Exile 2 logs\\Client.txt" };
        if (dlg.ShowDialog(this) == true)
        {
            _engine.Settings.LogPath = dlg.FileName;
            RefreshSettingsBindings();
        }
    }

    private void BrowsePresentMon_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "PresentMon|PresentMon*.exe|Programs|*.exe", Title = "Locate PresentMon" };
        if (dlg.ShowDialog(this) == true)
        {
            _engine.Settings.PresentMonPath = dlg.FileName;
            RefreshSettingsBindings();
        }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        Topmost = _engine.Settings.AlwaysOnTop;
        ViewModel.SaveSettings();
    }

    private void RefreshSettingsBindings()
    {
        // Settings is a plain object without change notifications: rebind to show the new values.
        DataContext = null;
        DataContext = ViewModel;
    }
}
