using System.Diagnostics;
using System.Windows;
using PoE2Sidecar.Core;
using PoE2Sidecar.Core.Reporting;

namespace PoE2Sidecar.App;

/// <summary>Shows a prepared report for review. The user decides whether and where to send it.</summary>
public partial class ReportWindow : Window
{
    private readonly ReportPackage _pkg;
    private readonly SidecarSettings _settings;

    public ReportWindow(ReportPackage pkg, SidecarSettings settings)
    {
        InitializeComponent();
        _pkg = pkg;
        _settings = settings;
        TitleText.Text = pkg.Title;
        BodyText.Text = pkg.Body;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(BodyText.Text);
        // Keep the user's edits with the report on disk too.
        System.IO.File.WriteAllText(System.IO.Path.Combine(_pkg.Folder, "report.md"), BodyText.Text);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start("explorer.exe", $"/select,\"{_pkg.ZipPath}\"");

    private void OpenForum_Click(object sender, RoutedEventArgs e) => OpenUrl(_settings.FeedbackUrl);

    private void Email_Click(object sender, RoutedEventArgs e)
    {
        // Only the subject goes into the mailto link; the body is on the clipboard and the zip is attached by the user.
        Clipboard.SetText(BodyText.Text);
        var subject = Uri.EscapeDataString(_pkg.Title);
        OpenUrl($"mailto:{_settings.SupportEmail}?subject={subject}");
        MessageBox.Show(this, "The report text is on the clipboard. Paste it into the email and attach:\n\n" + _pkg.ZipPath,
            "Email GGG support");
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
