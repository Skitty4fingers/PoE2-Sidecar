using System.Drawing;
using System.Drawing.Drawing2D;
using WinForms = System.Windows.Forms;

namespace PoE2Sidecar.App;

/// <summary>System tray icon: the sidecar lives here while you play.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private Action? _balloonClick;

    public TrayIcon(Action show, Action exit)
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open PoE2 Sidecar", null, (_, _) => show());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _icon = new WinForms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "PoE2 Sidecar",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) show(); };
        _icon.BalloonTipClicked += (_, _) => _balloonClick?.Invoke();
    }

    public void Balloon(string title, string text, Action? onClick = null)
    {
        _balloonClick = onClick;
        _icon.ShowBalloonTip(6000, title, text, WinForms.ToolTipIcon.Info);
    }

    /// <summary>Draws the tray icon at runtime so the app needs no binary assets.</summary>
    public static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var ring = new Pen(Color.FromArgb(200, 161, 90), 3);
            using var fill = new SolidBrush(Color.FromArgb(31, 33, 39));
            g.FillEllipse(fill, 2, 2, 28, 28);
            g.DrawEllipse(ring, 3, 3, 26, 26);
            using var dot = new SolidBrush(Color.FromArgb(200, 161, 90));
            g.FillEllipse(dot, 12, 12, 8, 8);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
