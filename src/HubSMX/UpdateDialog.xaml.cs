using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace HubSMX;

public partial class UpdateDialog : Window
{
    private static bool _open;
    private string _url = UpdateService.ReleasesPageUrl;

    public UpdateDialog()
    {
        InitializeComponent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };
    }

    public static void ShowUpdate(UpdateCheckResult r)
    {
        if (r == null || !r.UpdateAvailable || _open) return;
        try
        {
            var dlg = new UpdateDialog();
            dlg._url = string.IsNullOrEmpty(r.ReleaseUrl) ? UpdateService.ReleasesPageUrl : r.ReleaseUrl;
            dlg.TxtHeadline.Text = $"发现新版本 v{r.LatestVersion}";
            dlg.TxtSub.Text = $"当前版本 v{r.CurrentVersion} · 建议更新后再使用";
            string notes = FormatNotes(r.ReleaseNotes);
            if (!string.IsNullOrEmpty(notes))
            {
                dlg.TxtNotes.Text = notes;
                dlg.NotesBorder.Visibility = Visibility.Visible;
            }
            else
            {
                dlg.NotesBorder.Visibility = Visibility.Collapsed;
            }
            _open = true;
            dlg.Closed += (_, __) => _open = false;
            dlg.Show();
            dlg.Activate();
        }
        catch
        {
            _open = false;
        }
    }

    private static string FormatNotes(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        string s = body.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        var lines = s.Split('\n');
        var sb = new System.Text.StringBuilder();
        foreach (var raw in lines)
        {
            string line = raw.TrimEnd();
            string t = line.Trim();
            if (t.Length == 0)
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n")) sb.Append('\n');
                continue;
            }
            while (t.StartsWith("#")) t = t.Substring(1).TrimStart();
            t = t.Replace("**", "").Replace("__", "");
            if (t.StartsWith("- ") || t.StartsWith("* ")) t = "• " + t.Substring(2).Trim();
            sb.Append(t).Append('\n');
        }
        string result = sb.ToString().Trim();
        if (result.Length > 1200) result = result.Substring(0, 1200).TrimEnd() + "…";
        return result;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnLater_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string url = string.IsNullOrEmpty(_url) ? UpdateService.ReleasesPageUrl : _url;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
        Close();
    }
}