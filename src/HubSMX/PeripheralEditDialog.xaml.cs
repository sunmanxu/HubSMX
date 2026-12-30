using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HubSMX;

public partial class PeripheralEditDialog : Window
{
    private static readonly (string Value, string Label)[] KindOptions =
    {
        ("鼠标", "鼠标"),
        ("键盘", "键盘"),
        ("麦克风", "麦克"),
        ("音频", "耳机/音频"),
        ("手柄", "手柄"),
        ("其他", "其他")
    };

    private static readonly (string Value, string Label)[] ConnOptions =
    {
        ("USB", "USB"),
        ("2.4G", "2.4G"),
        ("蓝牙", "蓝牙"),
        ("音频", "音频"),
        ("无线", "无线"),
        ("其他", "其他")
    };

    private static readonly Brush ChipOnBg = new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x5C));
    private static readonly Brush ChipOnFg = new SolidColorBrush(Color.FromRgb(0x57, 0xA9, 0xFF));
    private static readonly Brush ChipOffBg = new SolidColorBrush(Color.FromRgb(0x18, 0x21, 0x2E));
    private static readonly Brush ChipOffFg = new SolidColorBrush(Color.FromRgb(0x87, 0x95, 0xA8));

    private readonly PeripheralInfo _auto;
    private string _kind;
    private string _conn;

    public string EditedName => EdName.Text ?? "";
    public string EditedKind => _kind ?? "";
    public string EditedConnection => _conn ?? "";
    public bool RestoreDefaultRequested { get; private set; }

    public PeripheralEditDialog(PeripheralInfo auto, PeripheralOverride ov)
    {
        InitializeComponent();
        try { UiScale.ApplyWindow(this, Root, 420); } catch { }
        _auto = auto ?? new PeripheralInfo();
        ov ??= new PeripheralOverride();

        string autoKind = string.IsNullOrWhiteSpace(_auto.Kind) ? "其他" : _auto.Kind.Trim();
        if (autoKind == "外设") autoKind = "其他";
        string autoConn = string.IsNullOrWhiteSpace(_auto.Connection) ? "USB" : _auto.Connection.Trim();
        string autoName = string.IsNullOrWhiteSpace(_auto.Name) ? "外设" : _auto.Name.Trim();

        string autoKindDisplay = autoKind == "麦克风" ? "麦克" : autoKind;
        TxtAutoInfo.Text = $"{autoName} · {autoKindDisplay} · {autoConn}";
        EdName.Text = !string.IsNullOrWhiteSpace(ov.Name) ? ov.Name.Trim() : autoName;
        TxtNameHint.Text = "留空使用原始名称：" + autoName;
        _kind = !string.IsNullOrWhiteSpace(ov.Kind) ? ov.Kind.Trim() : autoKind;
        _conn = !string.IsNullOrWhiteSpace(ov.Connection) ? ov.Connection.Trim() : autoConn;

        BuildChips(TypePanel, KindOptions, _kind, v => { _kind = v; });
        BuildChips(ConnPanel, ConnOptions, _conn, v => { _conn = v; });
        RefreshChipStyles(TypePanel, _kind);
        RefreshChipStyles(ConnPanel, _conn);

        Loaded += (_, _) =>
        {
            try { UiScale.ApplyWindow(this, Root, 420); } catch { }
            try
            {
                EdName.Focus();
                EdName.CaretIndex = EdName.Text.Length;
            }
            catch { }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
            }
        };
    }

    private void BuildChips(WrapPanel host, (string Value, string Label)[] options, string selected, Action<string> onPick)
    {
        host.Children.Clear();
        foreach (var opt in options)
        {
            var btn = new Button
            {
                Style = (Style)FindResource("PdChipBtn"),
                Content = opt.Label,
                Tag = opt.Value,
                Margin = new Thickness(0, 0, 5, 5)
            };
            btn.Click += (_, _) =>
            {
                onPick(opt.Value);
                RefreshChipStyles(host, opt.Value);
            };
            host.Children.Add(btn);
        }
    }

    private static void RefreshChipStyles(WrapPanel host, string selected)
    {
        foreach (var child in host.Children)
        {
            if (child is not Button b) continue;
            bool on = string.Equals(b.Tag as string, selected, StringComparison.Ordinal);
            b.Background = on ? ChipOnBg : ChipOffBg;
            b.Foreground = on ? ChipOnFg : ChipOffFg;
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        RestoreDefaultRequested = false;
        DialogResult = true;
    }

    private void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        RestoreDefaultRequested = true;
        DialogResult = true;
    }
}