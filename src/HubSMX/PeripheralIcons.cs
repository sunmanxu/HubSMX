using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HubSMX;

/// <summary>
/// 外设类型图标：使用 Material Design Icons (MDI) 的现成设备类型图标，
/// 内嵌资源随程序集发布，避免运行时依赖外部文件；品牌 Logo 不再显示在列表中。
/// </summary>
internal static class PeripheralIcons
{
    private static readonly Dictionary<string, Geometry> GeometryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();
    private static readonly Regex PathDataRegex = new("<path[^>]*\\sd=\"([^\"]+)\"", RegexOptions.Compiled);

    private static Geometry LoadGeometry(string key)
    {
        lock (CacheLock)
        {
            if (GeometryCache.TryGetValue(key, out Geometry cached)) return cached;
        }
        string resourceName = "HubSMX.Icons." + key + ".svg";
        Geometry geometry = Geometry.Empty;
        try
        {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                string svg = reader.ReadToEnd();
                Match m = PathDataRegex.Match(svg);
                if (m.Success)
                {
                    geometry = Geometry.Parse(m.Groups[1].Value);
                    if (geometry.CanFreeze) geometry.Freeze();
                }
            }
        }
        catch { geometry = Geometry.Empty; }
        lock (CacheLock) GeometryCache[key] = geometry;
        return geometry;
    }

    public static string DetectBrand(string text)
    {
        string s = (text ?? "").ToLowerInvariant();
        if (ContainsAny(s, "razer", "雷蛇", "orochi", "viper", "deathadder", "seiren", "blackwidow", "kraken")) return "razer";
        if (ContainsAny(s, "logitech", "罗技", "g913", "g915", "g512", "g610", "g810", "g502", "g304", "g pro", "gpw")) return "logitech";
        if (ContainsAny(s, "dji", "大疆")) return "dji";
        if (ContainsAny(s, "apple", "airpods")) return "apple";
        // Bose / 索尼 / 森海塞尔等的官方标志是横向文字标，缩到列表里只有一条细线，辨识度差；
        // 这些音频设备统一回退到现成的头戴耳机图标。
        return null;
    }

    private static bool ContainsAny(string s, params string[] words)
    {
        foreach (string w in words)
            if (s.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string KindKey(string kind)
    {
        return (kind ?? "") switch
        {
            "键盘" => "kind-keyboard",
            "鼠标" => "kind-mouse",
            "麦克风" => "kind-microphone",
            "麦克" => "kind-microphone",
            "音频" => "kind-headphones",
            _ => "kind-devices"
        };
    }

    private static FrameworkElement CreateViewbox(string key, double size, Brush brush)
    {
        Geometry geometry = LoadGeometry(key);
        if (geometry.Bounds.IsEmpty) return null;
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new System.Windows.Shapes.Path { Data = geometry, Fill = brush });
        return new Viewbox
        {
            Width = size,
            Height = size,
            Child = canvas,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }

    /// <summary>设备类型图标：固定使用键盘 / 鼠标 / 麦克风 / 耳机等通用图标</summary>
    public static FrameworkElement CreateKind(string kind)
    {
        Brush brush = new SolidColorBrush(Color.FromRgb(0x87, 0x97, 0xAD));
        brush.Freeze();
        FrameworkElement icon = CreateViewbox(KindKey(kind), 15, brush) ?? new Border { Width = 15, Height = 15 };
        icon.Margin = new Thickness(0, 0, 4, 0);
        return icon;
    }

    }