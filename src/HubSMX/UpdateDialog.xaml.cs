using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HubSMX;

public partial class UpdateDialog : Window
{
    private static UpdateDialog _openWindow;
    public static UpdateDialog Current => _openWindow;
    private List<ReleaseInfo> _releases = new();
    private ReleaseInfo _selected;
    private string _latestVersion = "";
    private string _preferredVersion = "";
    private bool _loaded;
    private readonly DispatcherTimer _copyResetTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly Dictionary<string, (Button Button, Border Bar, TextBlock Text)> _items = new();

    public UpdateDialog()
    {
        InitializeComponent();
        try { UiScale.ApplyWindow(this, Root, 760, 540); } catch { }
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };
        _copyResetTimer.Tick += (_, __) =>
        {
            _copyResetTimer.Stop();
            try { BtnCopyLink.Content = "复制链接"; } catch { }
        };
        Loaded += async (_, __) =>
        {
            try { UiScale.ApplyWindow(this, Root, 760, 540); } catch { }
            await LoadReleasesAsync();
        };
        try { TxtVersionMeta.Text = $"当前版本 v{UpdateService.CurrentVersion}"; } catch { }
    }

    public static void Open(UpdateCheckResult result = null, string preferredVersion = null)
    {
        try
        {
            if (_openWindow != null)
            {
                _openWindow.ApplyInitial(result, preferredVersion);
                _openWindow.Activate();
                return;
            }
            var dlg = new UpdateDialog();
            dlg.ApplyInitial(result, preferredVersion);
            _openWindow = dlg;
            dlg.Closed += (_, __) => { if (ReferenceEquals(_openWindow, dlg)) _openWindow = null; };
            dlg.Show();
            dlg.Activate();
        }
        catch { }
    }

    private void ApplyInitial(UpdateCheckResult result, string preferredVersion)
    {
        var r = result ?? UpdateService.LastResult;
        _preferredVersion = preferredVersion ?? "";
        if (r != null)
        {
            _latestVersion = r.LatestVersion ?? "";
            if (r.Releases != null && r.Releases.Count > 0)
            {
                _releases = r.Releases;
                RenderVersionList();
                SelectPreferred();
            }
        }
    }

    private async System.Threading.Tasks.Task LoadReleasesAsync()
    {
        if (_loaded) return;
        _loaded = true;
        var r = UpdateService.LastResult;
        if (r != null) _latestVersion = r.LatestVersion ?? "";
        if (_releases.Count == 0)
        {
            try
            {
                var list = await UpdateService.GetReleasesAsync();
                _releases = list ?? new List<ReleaseInfo>();
                if (string.IsNullOrEmpty(_latestVersion))
                {
                    _latestVersion = UpdateService.LastResult?.LatestVersion ?? "";
                    if (string.IsNullOrEmpty(_latestVersion) && _releases.Count > 0)
                        _latestVersion = _releases[0].Version;
                }
                RenderVersionList();
                SelectPreferred();
            }
            catch (Exception ex)
            {
                TxtNotes.Text = "加载版本更新内容失败：" + ex.Message;
            }
        }
        else
        {
            SelectPreferred();
        }
    }

    private void SelectPreferred()
    {
        if (_releases.Count == 0)
        {
            TxtVersionTitle.Text = "版本更新内容";
            TxtVersionMeta.Text = $"当前版本 v{UpdateService.CurrentVersion}";
            string err = UpdateService.LastResult?.Error ?? "";
            TxtNotes.Text = string.IsNullOrWhiteSpace(err)
                ? "暂无版本更新记录，可点击下方按钮打开在线更新内容。"
                : "加载版本更新内容失败：" + err + "\n可点击下方按钮打开在线更新内容。";
            TxtFooterHint.Text = "";
            BtnOpenOnline.IsEnabled = true;
            UpdateSelectionButtons(false);
            return;
        }
        ReleaseInfo target = null;
        if (!string.IsNullOrEmpty(_preferredVersion))
            target = _releases.FirstOrDefault(x => string.Equals(x.Version, _preferredVersion, StringComparison.OrdinalIgnoreCase));
        if (target == null && !string.IsNullOrEmpty(_latestVersion))
            target = _releases.FirstOrDefault(x => string.Equals(x.Version, _latestVersion, StringComparison.OrdinalIgnoreCase));
        if (target == null) target = _releases[0];
        SelectRelease(target);
    }

    private void RenderVersionList()
    {
        VersionListPanel.Children.Clear();
        _items.Clear();
        if (_releases == null || _releases.Count == 0)
        {
            VersionListPanel.Children.Add(new TextBlock
            {
                Text = "暂无版本记录",
                FontSize = 10.5,
                Foreground = (Brush)FindResource("UpdDimB"),
                Margin = new Thickness(16, 10, 8, 0)
            });
            return;
        }
        foreach (var rel in _releases)
        {
            var btn = new Button
            {
                Style = (Style)FindResource("VersionItemBtn"),
                Tag = rel,
                Background = Brushes.Transparent
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var bar = new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.FromRgb(0x57, 0xA9, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Hidden
            };
            Grid.SetColumn(bar, 0);
            grid.Children.Add(bar);
            var txt = new TextBlock
            {
                Text = "v" + rel.Version,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(13, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0xA9, 0xB6, 0xC9))
            };
            Grid.SetColumn(txt, 1);
            grid.Children.Add(txt);
            btn.Content = grid;
            btn.Click += VersionItem_Click;
            VersionListPanel.Children.Add(btn);
            _items[rel.Version] = (btn, bar, txt);
        }
    }

    private void VersionItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is ReleaseInfo rel) SelectRelease(rel);
    }

    private void SelectRelease(ReleaseInfo rel)
    {
        if (rel == null) return;
        _selected = rel;
        foreach (var kv in _items)
        {
            bool selected = string.Equals(kv.Key, rel.Version, StringComparison.OrdinalIgnoreCase);
            var (btn, bar, txt) = kv.Value;
            btn.Background = selected
                ? new SolidColorBrush(Color.FromRgb(0x1A, 0x2A, 0x40))
                : Brushes.Transparent;
            bar.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
            txt.Foreground = selected
                ? new SolidColorBrush(Color.FromRgb(0xE9, 0xEE, 0xF6))
                : new SolidColorBrush(Color.FromRgb(0xA9, 0xB6, 0xC9));
            txt.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }

        bool isLatest = string.Equals(rel.Version, _latestVersion, StringComparison.OrdinalIgnoreCase);
        TxtVersionTitle.Text = (isLatest ? "最新版本 v" : "版本 v") + rel.Version;
        string date = string.IsNullOrEmpty(rel.PublishedDate) ? "未知" : rel.PublishedDate;
        TxtVersionMeta.Text = $"发布日期：{date} · {rel.Channel} 渠道 · 当前版本 v{UpdateService.CurrentVersion}";
        string notes = FormatNotes(rel.Body);
        TxtNotes.Text = string.IsNullOrEmpty(notes) ? "该版本没有填写更新说明。" : notes;
        TxtFooterHint.Text = isLatest ? "最新发布版本" : "历史发布版本";
        _copyResetTimer.Stop();
        BtnCopyLink.Content = "复制链接";
        UpdateSelectionButtons(true);
        NotesScroll.ScrollToHome();
    }

    private void UpdateSelectionButtons(bool hasSelection)
    {
        try
        {
            BtnDownload.IsEnabled = hasSelection;
            BtnCopyLink.IsEnabled = hasSelection;
        }
        catch { }
    }

    private static string ExtractSection(string text, params string[] headings)
    {
        var lines = text.Split('\n');
        int start = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            if (!t.StartsWith("#")) continue;
            foreach (string heading in headings)
            {
                if (t.Contains(heading)) { start = i + 1; break; }
            }
            if (start >= 0) break;
        }
        if (start < 0) return "";
        var sb = new StringBuilder();
        for (int i = start; i < lines.Length; i++)
        {
            string t = lines[i].TrimStart();
            if (t.StartsWith("#")) break;
            sb.Append(lines[i]).Append('\n');
        }
        return sb.ToString().Trim();
    }

    private static string FormatNotes(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        string s = body.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        string changes = ExtractSection(s, "本版改动", "更新内容", "更新日志", "更新说明");
        string src = string.IsNullOrWhiteSpace(changes) ? s : changes;
        var lines = src.Split('\n');
        var sb = new StringBuilder();
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            string t = line.Trim();
            if (t.Length == 0)
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n")) sb.Append('\n');
                continue;
            }
            if (t.StartsWith("---")) continue;
            if (t.StartsWith("SHA256", StringComparison.OrdinalIgnoreCase)) continue;
            while (t.StartsWith("#")) t = t.Substring(1).TrimStart();
            t = t.Replace("**", "").Replace("__", "").Replace("`", "");
            if (t.StartsWith("- ") || t.StartsWith("* ")) t = "• " + t.Substring(2).Trim();
            sb.Append(t).Append('\n');
        }
        return sb.ToString().Trim();
    }

    public void RenderToPng(string path)
    {
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX));
        int h = Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        rtb.Render(Root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        string url = !string.IsNullOrEmpty(_selected.DownloadUrl)
            ? _selected.DownloadUrl
            : !string.IsNullOrEmpty(_selected.ReleaseUrl) ? _selected.ReleaseUrl : UpdateService.ReleasesPageUrl;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void BtnCopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        string url = string.IsNullOrEmpty(_selected.ReleaseUrl) ? UpdateService.ReleasesPageUrl : _selected.ReleaseUrl;
        bool ok = false;
        for (int i = 0; i < 3 && !ok; i++)
        {
            try { Clipboard.SetDataObject(url, true); ok = true; }
            catch
            {
                try { Clipboard.SetText(url); ok = true; }
                catch { try { System.Threading.Thread.Sleep(40); } catch { } }
            }
        }
        _copyResetTimer.Stop();
        BtnCopyLink.Content = ok ? "已复制" : "复制失败";
        _copyResetTimer.Start();
    }

    private void BtnOpenOnline_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string url = _selected != null && !string.IsNullOrEmpty(_selected.ReleaseUrl)
                ? _selected.ReleaseUrl
                : UpdateService.ReleasesPageUrl;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }
}