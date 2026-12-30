using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using HidSharp;
using Microsoft.Win32.SafeHandles;

namespace HubSMX;

public sealed class PeripheralInfo
{
    public string Key = "";
    public string Name = "";
    public string Kind = "其他";
    public string Connection = "USB";
    public string BatteryText = "—";
    public double? Battery;
    public bool Charging;
    public string Detail = "";
}

/// <summary>用户对外设显示名称/类型/连接方式的覆盖；空字符串表示沿用自动识别。</summary>
public sealed class PeripheralOverride
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Connection { get; set; } = "";
}

public sealed class PeripheralSnapshot
{
    public DateTime Time = DateTime.Now;
    public List<PeripheralInfo> Devices = new();
    public string Summary = "正在识别外设…";
}

/// <summary>
/// 自动识别外接键鼠 / 耳机 / 手柄等外设：连接方式来自 PnP 枚举，电量来自
/// Windows PnP 电量属性、罗技 HID++ 2.0、雷蛇特性报告和 XInput 电量档位。
/// </summary>
public sealed class PeripheralService : IDisposable
{
    private readonly object _lock = new();
    private PeripheralSnapshot _snap = new();
    private Thread _thread;
    private volatile bool _stop;
    private readonly ManualResetEventSlim _wake = new(false);

    public PeripheralSnapshot Current
    {
        get { lock (_lock) return _snap; }
    }

    public PeripheralService()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "HubSMX.Peripherals" };
        _thread.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            try
            {
                var snap = Refresh();
                lock (_lock) _snap = snap;
            }
            catch { }
            try { _wake.Wait(12000); _wake.Reset(); } catch { }
            if (_stop) break;
        }
    }

    public void RefreshNow()
    {
        try { _wake.Set(); } catch { }
    }

    // ====================== 设备模型 ======================

    private sealed class PnpNode
    {
        public string Instance = "";
        public string Class = "";
        public string Enumerator = "";
        public string Name = "";
        public string RawName = "";
        public string Hwid = "";
        public int Vid, Pid;
        public double? Battery;
    }

    private sealed class PnpGroup
    {
        public string Name = "";
        public string Kind = "";
        public string Connection = "";
        public double? Battery;
        public bool Charging;
        public readonly List<PnpNode> Nodes = new();
    }

    private sealed class HidBat
    {
        public int Vid;
        public int Pid;
        public int Slot;
        public double? Percent;
        public bool Charging;
    }

    private sealed class HidProtocolSpec
    {
        public string Name = "";
        public int Vid;
        public int UsagePage;
        public int ReportId;
        public byte[] Payload = Array.Empty<byte>();
        public int Length;
        public int LevelOffset;
        public int WaitMs = 120;
        public int Scale = 1;
        public int? ChargingOffset;
        public bool ChargingNonZero = true;
        public int? VoltageOffset;
        public bool VoltageBe;
        public int? LevelMax;
        public int LevelMin;
        public string Mode = "feature";
        public (int Offset, int Value)[] Expect = Array.Empty<(int, int)>();
        public int Retries = 2;
    }

    private sealed class ExternalInfo
    {
        public string Name;
        public string Connection;
        public double? Battery;
        public bool Charging;
    }

    private static readonly HashSet<int> LogitechReceivers = new()
    {
        0xC548, 0xC52B, 0xC532, 0xC52F, 0xC518, 0xC51A, 0xC51B, 0xC521, 0xC525, 0xC526,
        0xC52E, 0xC531, 0xC534, 0xC535, 0xC537, 0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541,
        0xC545, 0xC547, 0xC54D, 0xC54F
    };

    private static readonly HashSet<int> PeripheralVendorIds = new()
    {
        0x046D, 0x1532, 0x0DB0, 0x258A, 0x373E, 0x3151, 0x1A2C, 0x320F, 0x1B1C, 0x1038,
        0x0951, 0x0B05, 0x04D9, 0x05AC, 0x054C, 0x057E, 0x0F0D, 0x2DC8, 0x1EA8, 0x11FF,
        0x05E1, 0x0C76, 0x1395, 0x1915, 0x25A7, 0x3554, 0x0BDA
    };

    // ====================== 外设型号库 + 通用 HID 电量协议 ======================
    // 型号库与协议模板参考并移植自 Xueluoa1/ai-periph-monitor (MIT License)：
    // Copyright (c) 2026 雪落a (B站: 雪落a77); Copyright (c) 2026 yszyszysz233
    // https://github.com/Xueluoa1/ai-periph-monitor
    // 设备型号/VID-PID 对照表位于 Assets/peripheral_models.json。

    private static readonly Dictionary<int, string> ModelCatalog = LoadModelCatalog();
    private static readonly HashSet<int> CatalogVids = new(ModelCatalog.Keys.Select(k => k >> 16));

    private static int ParseHexInt(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return int.TryParse(s, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : 0;
    }

    private static Dictionary<int, string> LoadModelCatalog()
    {
        var map = new Dictionary<int, string>();
        try
        {
            using var stream = typeof(PeripheralService).Assembly
                .GetManifestResourceStream("HubSMX.peripheral_models.json");
            if (stream == null) return map;
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("models", out var models)) return map;
            foreach (var item in models.EnumerateArray())
            {
                if (!item.TryGetProperty("vid", out var v) || !item.TryGetProperty("pid", out var p) ||
                    !item.TryGetProperty("name", out var n)) continue;
                int vid = ParseHexInt(v.GetString());
                int pid = ParseHexInt(p.GetString());
                string name = n.GetString()?.Trim();
                if (vid > 0 && pid > 0 && !string.IsNullOrWhiteSpace(name))
                    map[(vid << 16) | (pid & 0xFFFF)] = name;
            }
        }
        catch { }
        return map;
    }

    private static string LookupModelName(int vid, int pid)
    {
        if (vid <= 0 || pid <= 0) return null;
        return ModelCatalog.TryGetValue((vid << 16) | (pid & 0xFFFF), out string name) ? name : null;
    }

    private static readonly List<HidProtocolSpec> GenericHidProtocols = new()
    {
        // 1. ATK / VXE / VGN 无线鼠标（Nordic 54L15，64B Output，协议 2A）
        new HidProtocolSpec
        {
            Name = "ATK/VXE 54L15 协议2", Vid = 0x373B, UsagePage = 0xFF05, ReportId = 0x08,
            Payload = new byte[] { 0x7D, 0x72, 0x02, 0x00, 0x01, 0x07, 0x01 },
            Length = 64, LevelOffset = 7, LevelMax = 100, Mode = "output",
            Expect = new[] { (1, 0x72), (5, 0x07) }, Retries = 3, WaitMs = 100
        },
        new HidProtocolSpec
        {
            Name = "ATK/VXE 52840 17B", Vid = 0x373B, UsagePage = 0xFF02, ReportId = 0x08,
            Payload = new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x49 },
            Length = 17, LevelOffset = 6, LevelMax = 100, ChargingOffset = 7, VoltageOffset = 8, VoltageBe = true,
            Mode = "output", Expect = new[] { (1, 0x04) }, Retries = 3, WaitMs = 100
        },
        new HidProtocolSpec
        {
            Name = "ATK 8K 54L15 64B", Vid = 0x373B, UsagePage = 0xFF02, ReportId = 0x08,
            Payload = new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x49 },
            Length = 64, LevelOffset = 6, LevelMax = 100, ChargingOffset = 7, VoltageOffset = 8, VoltageBe = true,
            Mode = "output", Expect = new[] { (1, 0x04) }, Retries = 3, WaitMs = 100
        },
        // 2. Compx 0x3554 通用方案（VXE / VGN / Pulsar / Scyrox / 造品 / Waizowl / Dareu）
        new HidProtocolSpec
        {
            Name = "Compx 17B", Vid = 0x3554, UsagePage = 0xFF02, ReportId = 0x08,
            Payload = new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x49 },
            Length = 17, LevelOffset = 6, LevelMax = 100, ChargingOffset = 7, VoltageOffset = 8, VoltageBe = true,
            Mode = "output", Expect = new[] { (1, 0x04) }, Retries = 3, WaitMs = 100
        },
        new HidProtocolSpec
        {
            Name = "Compx 64B", Vid = 0x3554, UsagePage = 0xFF02, ReportId = 0x08,
            Payload = new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x49 },
            Length = 64, LevelOffset = 6, LevelMax = 100, ChargingOffset = 7, VoltageOffset = 8, VoltageBe = true,
            Mode = "output", Expect = new[] { (1, 0x04) }, Retries = 3, WaitMs = 100
        },
        // 3. Lamzu / WLmouse
        new HidProtocolSpec
        {
            Name = "Lamzu", Vid = 0x373E, UsagePage = 0xFFFF, ReportId = 0x00,
            Payload = new byte[] { 0x00, 0x02, 0x02, 0x00, 0x83 },
            Length = 64, LevelOffset = 7, LevelMax = 100, ChargingOffset = 6,
            Mode = "feature", Expect = new[] { (0, 0xA1), (2, 0x02), (5, 0x83) }, Retries = 3, WaitMs = 120
        },
        new HidProtocolSpec
        {
            Name = "WLmouse", Vid = 0x342D, UsagePage = 0xFFFF, ReportId = 0x00,
            Payload = new byte[] { 0x00, 0x02, 0x02, 0x00, 0x83 },
            Length = 64, LevelOffset = 7, LevelMax = 100, ChargingOffset = 6,
            Mode = "feature", Expect = new[] { (0, 0xA1), (2, 0x02), (5, 0x83) }, Retries = 3, WaitMs = 120
        },
        // 4. Rapoo 雷柏 VT 系列
        new HidProtocolSpec
        {
            Name = "Rapoo VT 0x07", Vid = 0x24AE, UsagePage = 0xFF00, ReportId = 0x07,
            Payload = new byte[] { 0x00, 0x04 },
            Length = 16, LevelOffset = 3, LevelMax = 100, LevelMin = 1, ChargingOffset = 5,
            Mode = "output", Retries = 3, WaitMs = 120
        },
        new HidProtocolSpec
        {
            Name = "Rapoo VT 0x00", Vid = 0x24AE, UsagePage = 0xFF00, ReportId = 0x00,
            Payload = new byte[] { 0x07, 0x00, 0x04 },
            Length = 17, LevelOffset = 4, LevelMax = 100, LevelMin = 1, ChargingOffset = 5,
            Mode = "output", Retries = 3, WaitMs = 120
        },
        // 5. Endgame Gear / VAXEE / Nordic 公版
        new HidProtocolSpec
        {
            Name = "Endgame Gear", Vid = 0x3367, UsagePage = 0xFF01, ReportId = 0xA1,
            Payload = new byte[] { 0xB4 }, Length = 64, LevelOffset = 16, VoltageOffset = 17,
            Mode = "feature", Expect = new[] { (1, 0x01) }, Retries = 3, WaitMs = 350
        },
        new HidProtocolSpec
        {
            Name = "VAXEE/ZYGEN", Vid = 0x3057, UsagePage = 0xFF05, ReportId = 0x0E,
            Payload = new byte[] { 0xA5, 0x0B, 0x01, 0x01 }, Length = 64, LevelOffset = 5,
            Scale = 5, LevelMax = 20, Mode = "feature", Retries = 3, WaitMs = 120
        },
        new HidProtocolSpec
        {
            Name = "Nordic nRF 2.4G", Vid = 0x1915, UsagePage = 0xFFA0, ReportId = 0x05,
            Payload = new byte[] { 0x15, 0x00, 0x00, 0x01 }, Length = 32, LevelOffset = 9,
            Mode = "feature", Retries = 3, WaitMs = 90
        }
    };

    private static readonly string[] ExcludeWords =
    {
        "符合 HID", "HID-compliant", "HID Keyboard Device", "USB 输入设备", "USB Input Device",
        "USB 复合设备", "USB Composite", "虚拟 HID", "Virtual HID", "Microsoft", "蓝牙",
        "Bluetooth", "Enumerator", "枚举器", "Intel", "AMD", "NVIDIA", "Realtek", "High Definition",
        "Root Hub", "根集线器", "集线器", "Generic USB Hub", "ACPI", "PCI", "Motherboard", "主板",
        "SMBus", "GPIO", "I2C", "UMBus", "Gaming Device", "Xbox", "XInput", "Consumer Control",
        "System Controller", "系统控制器", "Vendor-defined", "供应商定义", "用户控制", "HID Button",
        "按钮", "Button", "Touchpad", "Precision Touchpad", "触摸板", "摄像头", "Webcam", "Camera",
        "读卡器", "Card Reader", "Wi-Fi", "WLAN", "Wireless Lan", "Ethernet", "Network", "网络",
        "Digital Output", "扬声器", "Speakers", "音频设备", "Audio Device", "蓝牙音频", "Bluetooth Audio",
        "Headset Earphone", "Headset Handsfree", "Hands-Free", "AG Audio", "立体声", "Stereo Mix",
        "麦克风阵列", "Microphone Array", "Internal", "内置", "HID VHF", "VHF"
    };

    private static readonly string[] PeripheralWords =
    {
        "mouse", "keyboard", "headset", "headphone", "earphone", "controller", "gamepad", "receiver",
        "无线", "接收器", "鼠标", "键盘", "耳机", "手柄", "耳麦", "麦克风", "microphone", "seiren",
        "speaker", "扬声器",
        "razer", "logitech", "罗技", "雷蛇", "hyperx", "steelseries", "corsair", "g913", "g915",
        "gpw", "g pro", "viper", "orochi", "deathadder", "airpods", "sony", "bose", "sennheiser"
    };

    // 罗技 HID 产品名常带一长串营销后缀（G913 WIRELESS RGB MECHANICAL GAMING KEYBOARD），
    // 界面显示只保留型号部分，和装了 G HUB 的机器保持一致。
    private static string ShortenLogitechName(string name)
    {
        string n = (name ?? "").Trim();
        if (n.Length == 0) return n;
        string u = n.ToUpperInvariant();
        foreach (var suffix in new[] { " WIRELESS", " LIGHTSPEED", " GAMING KEYBOARD", " GAMING MOUSE", " MECHANICAL" })
        {
            int cut = u.IndexOf(suffix, StringComparison.Ordinal);
            if (cut > 0) { n = n.Substring(0, cut).Trim(); break; }
        }
        return n;
    }

    private static bool IsGenericName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        string n = name.Trim();
        if (n.Length < 2) return true;
        foreach (var w in ExcludeWords)
            if (n.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (Regex.IsMatch(n, @"^(USB|HID|Bluetooth)\s", RegexOptions.IgnoreCase)) return true;
        return false;
    }

    private static bool LooksPeripheral(string name)
    {
        string n = (name ?? "").ToLowerInvariant();
        foreach (var w in PeripheralWords)
            if (n.Contains(w)) return true;
        return false;
    }

    // ====================== 刷新主流程 ======================

    private PeripheralSnapshot Refresh()
    {
        var all = EnumeratePnp();
        var groups = BuildGroups(all);

        // 罗技 HID++ 2.0 / 雷蛇特性报告 / 通用厂商 HID 协议 / XInput 外设电量
        var logiBats = new List<HidBat>();
        var razerBats = new List<HidBat>();
        var genericBats = new List<HidBat>();
        try { logiBats.AddRange(QueryLogitechBatteries()); } catch { }
        try { razerBats.AddRange(QueryRazerBatteries(groups)); } catch { }
        try { genericBats.AddRange(QueryGenericBatteries()); } catch { }

        var result = new List<PeripheralInfo>();
        int logiGroupCount = groups.Count(g => g.Nodes.Any(n => n.Vid == 0x046D));

        foreach (var g in groups)
        {
            double? bat = g.Battery;
            bool charging = g.Charging;
            string conn = g.Connection;
            int vid = g.Nodes.Count > 0 ? g.Nodes[0].Vid : 0;
            int pid = g.Nodes.Count > 0 ? g.Nodes[0].Pid : 0;
            if (vid == 0x046D)
            {
                // 先按 VID/PID 精确匹配。同一接收器上挂了多个设备时会产生多个槽位电池，
                // 无法确定槽位归属的情况下宁可显示未知，也不要把别的设备电量套过来。
                var exact = logiBats.Where(b => g.Nodes.Any(nd => nd.Pid == b.Pid)).ToList();
                HidBat hb = exact.Count == 1 ? exact[0] : null;
                if (hb == null && logiBats.Count == 1 && logiGroupCount == 1) hb = logiBats[0];
                if (hb != null && hb.Percent.HasValue)
                {
                    bat = hb.Percent;
                    charging = hb.Charging;
                    if (conn == "USB" && !hb.Charging) conn = "2.4G";
                }
            }
            else if (vid == 0x1532)
            {
                var hb = razerBats.FirstOrDefault(b => g.Nodes.Any(nd => nd.Pid == b.Pid));
                if (hb != null && hb.Percent.HasValue)
                {
                    bat = hb.Percent;
                    charging = hb.Charging;
                    // 雷蛇 2.4G 接收器在 PnP 里也表现为 USB 复合设备；能读到电池报告且未充电时，
                    // 说明鼠标/键盘是通过无线接收器连接的，不能按 PnP 枚举误判成“USB / 有线供电”。
                    if (conn == "USB" && !hb.Charging) conn = "2.4G";
                }
            }
            else
            {
                var hb = genericBats.FirstOrDefault(b =>
                    b.Vid == vid && g.Nodes.Any(nd => nd.Pid == b.Pid));
                if (hb != null && hb.Percent.HasValue)
                {
                    bat = hb.Percent;
                    charging = hb.Charging;
                    if (conn == "USB" && !hb.Charging) conn = "2.4G";
                }
            }
            if ((!bat.HasValue || bat.Value < 0) && g.Nodes.Any(n => n.Battery.HasValue))
            {
                var nb = g.Nodes.FirstOrDefault(n => n.Battery.HasValue);
                if (nb != null) bat = nb.Battery;
            }
            // 没有电池属性的有线设备：明确显示有线供电
            string batteryText;
            if (bat.HasValue)
            {
                int pct = (int)Math.Round(Math.Clamp(bat.Value, 0, 100), MidpointRounding.AwayFromZero);
                batteryText = charging ? $"{pct}% 充电中" : $"{pct}%";
            }
            else if (conn == "USB" || conn == "音频")
                batteryText = "有线供电";
            else
                batteryText = "电量未知";

            result.Add(new PeripheralInfo
            {
                Key = (vid.ToString("X4") + ":" + pid.ToString("X4") + ":" + g.Name).ToLowerInvariant(),
                Name = g.Name,
                Kind = g.Kind,
                Connection = conn,
                Battery = bat,
                Charging = charging,
                BatteryText = batteryText
            });
        }

        // XInput 手柄（补充 PnP 不容易识别的手柄，带去重）
        try
        {
            foreach (var x in QueryXInput())
            {
                if (result.Any(r => r.Name.IndexOf(x.Name, StringComparison.OrdinalIgnoreCase) >= 0
                    || (r.Kind == "手柄" && x.Name.Contains(r.Name, StringComparison.OrdinalIgnoreCase)))) continue;
                result.Add(x);
            }
        }
        catch { }

        // 排序：带准确电量的往前，其次连接方式；稳定展示
        result = result
            .GroupBy(r => StripBtSuffix(r.Name).Trim().ToLowerInvariant())
            .Select(gp => gp.OrderByDescending(x => x.Battery.HasValue).First())
            .OrderByDescending(x => x.Battery.HasValue)
            .ThenBy(x => x.Name)
            .Take(8)
            .ToList();

        return new PeripheralSnapshot
        {
            Time = DateTime.Now,
            Devices = result,
            Summary = result.Count == 0 ? "未检测到外接键鼠 / 耳机 / 手柄" : $"已识别 {result.Count} 个外设"
        };
    }

    private List<PnpGroup> BuildGroups(List<PnpNode> nodes)
    {
        var list = new List<PnpGroup>();
        foreach (var n in nodes)
        {
            string cls = n.Class;
            bool isAudioEp = cls.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase);
            string model = !isAudioEp && n.Vid > 0 ? LookupModelName(n.Vid, n.Pid) : null;
            string displayName = !string.IsNullOrWhiteSpace(model) ? model : n.Name;
            if (string.IsNullOrWhiteSpace(displayName)) continue;
            if (model == null && IsGenericName(displayName)) continue;
            bool include = false;
            if (cls.Equals("Mouse", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Keyboard", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("HIDClass", StringComparison.OrdinalIgnoreCase))
                include = true;
            else if (cls.Equals("USB", StringComparison.OrdinalIgnoreCase))
                include = PeripheralVendorIds.Contains(n.Vid) || CatalogVids.Contains(n.Vid) || LooksPeripheral(n.RawName) || LooksPeripheral(n.Hwid) || LooksPeripheral(displayName);
            else if (cls.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
                include = n.RawName.Length > 2;
            else if (cls.Equals("System", StringComparison.OrdinalIgnoreCase))
                include = n.Battery.HasValue && IsBluetoothNode(n);
            else if (isAudioEp)
                include = LooksPeripheral(n.RawName);
            if (!include) continue;
            // 音频端点里的虚拟设备、显示器音频等不展示（清理后名称仍可能残留品牌词）
            if (cls.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase))
            {
                string ln = n.Name.ToLowerInvariant();
                if (ln.Contains("realtek") || ln.Contains("digital") || ln.Contains("nvidia") ||
                    ln.Contains("hdmi") || ln.Contains("display") || ln.Contains("amd") ||
                    ln.Contains("high definition") || ln.Contains("usb audio") && ln.Contains("trond")) continue;
            }
            string conn = DetectConnection(n);
            string kind = DetectKind(n, cls, model);
            string name = model ?? (isAudioEp ? CleanName(n.RawName, true) : n.Name);
            if (string.IsNullOrWhiteSpace(name)) continue;

            // 合并同名同型号（例如罗技 G913 同时出现有线节点和接收器节点）
            var gp = list.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            bool created = false;
            if (gp == null)
            {
                gp = new PnpGroup { Name = name, Kind = kind, Connection = conn };
                created = true;
            }
            else
            {
                gp.Connection = BetterConnection(gp.Connection, conn);
                if (gp.Kind == "其他" && kind != "其他") gp.Kind = kind;
                else if (gp.Kind == "音频" && kind == "麦克风") gp.Kind = "麦克风";
            }
            gp.Nodes.Add(n);
            if (n.Battery.HasValue && (!gp.Battery.HasValue || n.Battery > gp.Battery)) gp.Battery = n.Battery;
            if (created) list.Add(gp);
        }
        return list;
    }

    private static string CleanName(string name, bool audioEndpoint = false)
    {
        string raw = (name ?? "").Trim();
        string n = Regex.Replace(raw, @"^\d+\s*-\s*", "").Trim();

        if (audioEndpoint)
        {
            // 蓝牙耳机/麦克风通常显示为 “Headphones (WH-1000XM5 Stereo)”、
            // “Headset (WH-1000XM5 Hands-Free AG Audio)” 或 “耳机 (XX 立体声)”。
            // 把括号里的真实型号提出来，并去掉 Stereo / Hands-Free AG Audio 等协议后缀，
            // 这样音频端点、Bluetooth 节点和 System 电量节点才能合并成同一个设备。
            var m = Regex.Match(n, @"\(([^)]+)\)");
            if (m.Success)
            {
                string inside = StripBtSuffix(Regex.Replace(m.Groups[1].Value.Trim(), @"^\d+\s*-\s*", "").Trim());
                string before = n.Substring(0, m.Index).Trim();
                bool genericPrefix = string.IsNullOrWhiteSpace(before) ||
                    Regex.IsMatch(before, @"^(headphones?|headset|earphones?|earbuds?|speakers?|microphone|麦克风|耳机|耳麦|扬声器|headset\s+earphone|headset\s+handsfree|hands[- ]?free|communications?|通信|立体声|stereo)$", RegexOptions.IgnoreCase);
                if (genericPrefix && !string.IsNullOrWhiteSpace(inside)) return inside;
            }
            string ln = n.ToLowerInvariant();
            if (ln == "microphone" || ln == "microphone array" || ln == "headphones" || ln == "headset" ||
                ln == "speakers" || ln == "speaker" || ln == "line in" || ln == "stereo mix" ||
                ln.StartsWith("microphone ") || ln.StartsWith("headphones ") || ln.StartsWith("speakers "))
                return "";
        }

        int idx = n.IndexOf(" (", StringComparison.Ordinal);
        if (idx > 3) n = n.Substring(0, idx).Trim();
        return StripBtSuffix(n);
    }

    private static string StripBtSuffix(string s)
    {
        string n = (s ?? "").Trim();
        for (int i = 0; i < 4; i++)
        {
            string prev = n;
            n = Regex.Replace(n,
                @"\s*[-–—]?\s*(Hands[- ]?Free(\s+AG)?(\s+Audio)?|AG\s*Audio|Stereo|Mono|Headphones?|Headset|Earphones?|Earbuds?|Bluetooth|BT|Avrcp(\s*传输)?|AVCTP(\s*传输)?|A2DP|HFP|传输)\s*$",
                "", RegexOptions.IgnoreCase).Trim();
            n = Regex.Replace(n, @"\s*[-–—]?\s*(立体声|免提|蓝牙|耳机|耳麦)\s*$", "").Trim();
            n = Regex.Replace(n,
                @"\s*\((Hands[- ]?Free(\s+AG)?(\s+Audio)?|AG\s*Audio|Stereo|Mono|Headphones?|Headset|Bluetooth|Avrcp(\s*传输)?|立体声|免提|蓝牙|耳机|耳麦)\)\s*$",
                "", RegexOptions.IgnoreCase).Trim();
            if (n == prev) break;
        }
        return n;
    }

    private static bool IsBluetoothNode(PnpNode n)
    {
        string s = ((n.Enumerator ?? "") + " " + (n.Instance ?? "") + " " + (n.Hwid ?? "") + " " + (n.RawName ?? "") + " " + (n.Name ?? "")).ToLowerInvariant();
        return s.Contains("bth") || s.Contains("bluetooth") || s.Contains("蓝牙");
    }

    private static string BetterConnection(string a, string b)
    {
        int Rank(string c) => c == "2.4G" ? 3 : c == "蓝牙" ? 2 : c == "USB" ? 1 : 0;
        return Rank(b) > Rank(a) ? b : a;
    }

    private static string DetectConnection(PnpNode n)
    {
        string all = ((n.Instance ?? "") + " " + (n.Hwid ?? "") + " " + (n.Name ?? "") + " " + (n.RawName ?? "") + " " + (n.Enumerator ?? "")).ToLowerInvariant();
        if (n.Enumerator.StartsWith("BTH", StringComparison.OrdinalIgnoreCase) ||
            n.Class.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
            all.Contains("bthenum") || all.Contains("bthle") || all.Contains("bluetooth"))
            return "蓝牙";
        if (LogitechReceivers.Contains(n.Pid) || all.Contains("receiver") || all.Contains("接收器") ||
            all.Contains("2.4g") || all.Contains("lightspeed") || all.Contains("unifying") ||
            all.Contains("bolt") || all.Contains("dongle") || all.Contains("wireless") || all.Contains("无线"))
            return "2.4G";
        if (n.Class.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase)) return "音频";
        return "USB";
    }

    private static string DetectKind(PnpNode n, string cls, string model = null)
    {
        string s = ((model ?? "") + " " + (n.RawName ?? "") + " " + (n.Name ?? "") + " " + (n.Hwid ?? "")).ToLowerInvariant();
        if (Regex.IsMatch(s, @"mouse|鼠标|orochi|viper|deathadder|gpw|g pro|vxe|atk|vgn|dragonfly|lamzu|兰族|pulsar|scyrox|wlmouse|万灵|mchose|迈丛|rapoo|雷柏|aula|狼蛛|endgame|xm2w|op1w|vaxee|zygen|ninjutso|waizowl|zaopin|dareu|razer.*v2"))
            if (!Regex.IsMatch(s, @"keyboard|键盘|g913|g915|g512|g610|g810|k99|rainy75|infi75")) return "鼠标";
        if (Regex.IsMatch(s, @"keyboard|键盘|g913|g915|g512|g610|g810|k99|rainy75|infi75")) return "键盘";
        // 音频端点 InstanceId 中 {0.0.1.xxx} 为采集设备（麦克风），{0.0.0.xxx} 为播放设备；
        // 再结合名称识别 USB 麦克风（如 Razer Seiren 等名称不含 Microphone 的设备）。
        bool isMicName = Regex.IsMatch(s, @"microphone|麦克风|话筒|seiren|\bmic\b");
        // Bose 大鲨/小鲨等真无线耳机常被用户改名（如 XU大鲨），名称里没有“耳机”字样，按型号别名识别为音频。
        if (Regex.IsMatch(s, @"bose|大鲨|小鲨|quietcomfort|soundsport|soundlink")) return "音频";
        bool isCaptureEndpoint = cls.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase) &&
                                 (n.Instance ?? "").IndexOf("{0.0.1", StringComparison.OrdinalIgnoreCase) >= 0;
        if (isMicName || isCaptureEndpoint) return "麦克风";
        // 只有名称明确是耳机/耳麦时才标成音频；泛泛的 Audio / 未知音频端点归“其他”，避免误猜成耳机。
        if (Regex.IsMatch(s, @"headset|headphone|earphone|耳机|耳麦|airpods|speaker|扬声器")) return "音频";
        if (cls.Equals("Mouse", StringComparison.OrdinalIgnoreCase)) return "鼠标";
        if (cls.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)) return "键盘";
        return "其他";
    }

    // ====================== SetupAPI PnP ======================

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(IntPtr ClassGuid, string Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData,
        StringBuilder DeviceInstanceId, int DeviceInstanceIdSize, out int RequiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property, out uint PropertyRegDataType, byte[] PropertyBuffer, int PropertyBufferSize, out int RequiredSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDevicePropertyW")]
    private static extern bool SetupDiGetDeviceProperty(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData,
        ref DEVPROPKEY PropertyKey, out uint PropertyType, byte[] PropertyBuffer, int PropertyBufferSize,
        out int RequiredSize, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    private static string GetRegString(IntPtr set, ref SP_DEVINFO_DATA data, uint prop)
    {
        byte[] buf = new byte[2048];
        if (!SetupDiGetDeviceRegistryProperty(set, ref data, prop, out _, buf, buf.Length, out int req) || req < 2)
            return "";
        string s = Encoding.Unicode.GetString(buf, 0, Math.Min(req, buf.Length)).TrimEnd('\0');
        int z = s.IndexOf('\0');
        if (z >= 0) s = s.Substring(0, z);
        return s.Trim();
    }

    private static double? GetBatteryProp(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var key = new DEVPROPKEY { fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), pid = 2 };
        byte[] buf = new byte[64];
        if (!SetupDiGetDeviceProperty(set, ref data, ref key, out uint type, buf, buf.Length, out int req, 0))
            return null;
        if (req <= 0) return null;
        try
        {
            double? val = null;
            if (type == 7 && req >= 4) val = BitConverter.ToUInt32(buf, 0);
            else if (type == 6 && req >= 4) val = BitConverter.ToInt32(buf, 0);
            else if (type == 5 && req >= 2) val = BitConverter.ToUInt16(buf, 0);
            else if (type == 3 && req >= 1) val = buf[0];
            else if (type == 0x12)
            {
                string s = Encoding.Unicode.GetString(buf, 0, Math.Min(req, buf.Length)).TrimEnd('\0');
                if (double.TryParse(s, out double dv)) val = dv;
            }
            if (val.HasValue && val.Value >= 0 && val.Value <= 100) return val;
        }
        catch { }
        return null;
    }

    private static void ParseVidPid(string hwid, out int vid, out int pid)
    {
        vid = 0; pid = 0;
        if (string.IsNullOrEmpty(hwid)) return;
        var m = Regex.Match(hwid, @"VID_([0-9A-Fa-f]{4}).*?PID_([0-9A-Fa-f]{4})");
        if (!m.Success) m = Regex.Match(hwid, @"PID_([0-9A-Fa-f]{4}).*?VID_([0-9A-Fa-f]{4})");
        if (!m.Success) return;
        int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out vid);
        int.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out pid);
        if (m.Groups[1].Value.Length == 4 && hwid.IndexOf("PID_", StringComparison.OrdinalIgnoreCase) < hwid.IndexOf("VID_", StringComparison.OrdinalIgnoreCase))
        {
            // 罕见顺序，交换回来
            (vid, pid) = (pid, vid);
        }
    }

    private static List<PnpNode> EnumeratePnp()
    {
        var list = new List<PnpNode>();
        // 部分机器没装罗技 G HUB 等驱动套件时，Windows 设备管理器只给出
        // “HID Keyboard Device / USB Composite Device” 这类通用名称；
        // 但 HID 设备描述符里仍带有真实产品名（如 G913 ...）。按 VID/PID 建索引做兜底。
        var hidProductNames = new Dictionary<(int, int), string>();
        try
        {
            foreach (var d in DeviceList.Local.GetHidDevices())
            {
                if (d.VendorID != 0x046D || d.ProductID == 0) continue;
                string pn = "";
                try { pn = d.GetProductName() ?? ""; } catch { }
                pn = ShortenLogitechName(CleanName(pn));
                if (string.IsNullOrWhiteSpace(pn) || IsGenericName(pn)) continue;
                hidProductNames.TryAdd(((int)d.VendorID, (int)d.ProductID), pn);
            }
        }
        catch { }
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, 0x00000002 | 0x00000004);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return list;
        try
        {
            var did = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref did); i++)
            {
                var sb = new StringBuilder(600);
                if (!SetupDiGetDeviceInstanceId(set, ref did, sb, sb.Capacity, out _)) continue;
                string instance = sb.ToString();
                string cls = GetRegString(set, ref did, 0x07);
                bool isSystemClass = cls.Equals("System", StringComparison.OrdinalIgnoreCase);
                if (cls != "Mouse" && cls != "Keyboard" && cls != "HIDClass" && cls != "USB" &&
                    cls != "Bluetooth" && cls != "AudioEndpoint" && !isSystemClass) continue;

                string hwid = GetRegString(set, ref did, 0x01);
                string enumerator = GetRegString(set, ref did, 0x16);
                if (string.IsNullOrEmpty(enumerator))
                    enumerator = instance.Split('\\')[0];
                string btProbe = ((instance ?? "") + " " + (hwid ?? "") + " " + (enumerator ?? "")).ToLowerInvariant();
                bool btNode = btProbe.Contains("bth") || btProbe.Contains("bluetooth") || btProbe.Contains("蓝牙");
                // System 类里确实有蓝牙耳机的电量节点（如 “WH-1000XM5 Hands-Free AG”），
                // 但同时也包含大量无关系统设备；只处理蓝牙相关节点。
                if (isSystemClass && !btNode) continue;

                double? battery = GetBatteryProp(set, ref did);
                if (isSystemClass && !battery.HasValue) continue;

                string friendly = GetRegString(set, ref did, 0x0C);
                string desc = GetRegString(set, ref did, 0x00);
                string rawName = !string.IsNullOrWhiteSpace(friendly) ? friendly : desc;
                if (string.IsNullOrWhiteSpace(rawName)) continue;

                ParseVidPid(hwid + " " + instance, out int vid, out int pid);

                // 先清理协议后缀/括号里的型号，再判断是不是通用名称；
                // 否则像 “Headset (WH-1000XM5 Hands-Free AG Audio)” 会因为包含 Hands-Free 被误过滤。
                bool audioEp = cls.Equals("AudioEndpoint", StringComparison.OrdinalIgnoreCase);
                string name = CleanName(rawName, audioEp);
                if ((string.IsNullOrWhiteSpace(name) || IsGenericName(name)) &&
                    hidProductNames.TryGetValue((vid, pid), out string productName))
                {
                    rawName = productName;
                    name = CleanName(rawName, audioEp);
                }
                if (string.IsNullOrWhiteSpace(name) || IsGenericName(name)) continue;

                list.Add(new PnpNode
                {
                    Instance = instance,
                    Class = cls,
                    Enumerator = enumerator,
                    Name = name,
                    RawName = rawName,
                    Hwid = hwid,
                    Vid = vid,
                    Pid = pid,
                    Battery = battery
                });
            }
        }
        catch { }
        finally { try { SetupDiDestroyDeviceInfoList(set); } catch { } }
        return list;
    }

    // ====================== 罗技 HID++ 2.0 ======================

    private static readonly int[] VoltageCurveMv = { 4186, 4067, 3989, 3922, 3859, 3811, 3778, 3751, 3717, 3671, 3646, 3579, 3500 };
    private static readonly int[] VoltageCurvePct = { 100, 90, 80, 70, 60, 50, 40, 30, 20, 10, 5, 2, 0 };

    private static double VoltageToPercent(int mv)
    {
        if (mv >= VoltageCurveMv[0]) return 100;
        for (int i = 0; i < VoltageCurveMv.Length - 1; i++)
        {
            if (mv >= VoltageCurveMv[i + 1])
            {
                double span = VoltageCurveMv[i] - VoltageCurveMv[i + 1];
                double k = span <= 0 ? 0 : (mv - VoltageCurveMv[i + 1]) / span;
                return VoltageCurvePct[i + 1] + (VoltageCurvePct[i] - VoltageCurvePct[i + 1]) * k;
            }
        }
        return 0;
    }

    private static bool HppReplyMatches(byte[] buf, byte slot, byte featureIdx, byte fn)
    {
        return buf[0] == 0x11 && buf[1] == slot &&
               (buf[2] == featureIdx && (buf[3] & 0xF0) == (byte)(fn << 4) || buf[2] == 0xFF);
    }

    private static byte[] HppExchange(HidStream s, byte slot, byte featureIdx, byte fn, int readLen)
    {
        var req = new byte[20];
        req[0] = 0x11;
        req[1] = slot;
        req[2] = featureIdx;
        req[3] = (byte)((fn << 4) | 0x0A);
        try
        {
            s.Write(req);
            var buf = new byte[Math.Max(20, readLen)];
            for (int tries = 0; tries < 2; tries++)
            {
                int n = s.Read(buf);
                if (n <= 0) continue;
                if (!HppReplyMatches(buf, slot, featureIdx, fn)) continue;
                if (buf[2] == 0xFF) return null; // HID++ error reply
                return buf;
            }
        }
        catch { }
        return null;
    }

    private static bool HppPing(HidStream s, byte slot)
    {
        var req = new byte[20];
        req[0] = 0x11;
        req[1] = slot;
        req[2] = 0x00;
        req[3] = 0x1A;
        try
        {
            s.Write(req);
            var buf = new byte[20];
            for (int tries = 0; tries < 2; tries++)
            {
                int n = s.Read(buf);
                if (n <= 0) continue;
                if (buf[0] != 0x11 || buf[1] != slot) continue;
                if (buf[2] == 0xFF) return false;
                return buf[2] == 0x00;
            }
        }
        catch { }
        return false;
    }

    private static int HppFeatureIndex(HidStream s, byte slot, ushort feature)
    {
        var req = new byte[20];
        req[0] = 0x11;
        req[1] = slot;
        req[2] = 0x00;
        req[3] = 0x0A;
        req[4] = (byte)(feature >> 8);
        req[5] = (byte)(feature & 0xFF);
        try
        {
            s.Write(req);
            var buf = new byte[20];
            for (int tries = 0; tries < 2; tries++)
            {
                int n = s.Read(buf);
                if (n <= 0 || !HppReplyMatches(buf, slot, 0x00, 0)) continue;
                if (buf[2] == 0xFF) return 0;
                byte idx = buf[4];
                return idx is > 0 and < 0x40 ? idx : 0;
            }
        }
        catch { }
        return 0;
    }

    private static List<HidBat> QueryLogitechBatteries()
    {
        var results = new List<HidBat>();
        var devices = DeviceList.Local.GetHidDevices()
            .Where(d => d.VendorID == 0x046D && d.MaxInputReportLength >= 20 && d.MaxOutputReportLength >= 20)
            .GroupBy(d => d.ProductID)
            .Select(g => g.First());
        foreach (var dev in devices)
        {
            int pid = dev.ProductID;
            if (!dev.TryOpen(out HidStream s)) continue;
            try
            {
                s.WriteTimeout = 220;
                s.ReadTimeout = 160;
                var slots = LogitechReceivers.Contains(pid) ? new byte[] { 1, 2, 3, 4, 5, 6 } : new byte[] { 0xFF };
                foreach (byte slot in slots)
                {
                    try
                    {
                        if (!HppPing(s, slot)) continue;
                        int idxU = HppFeatureIndex(s, slot, 0x1004);
                        int idxS = HppFeatureIndex(s, slot, 0x1000);
                        int idxV = HppFeatureIndex(s, slot, 0x1001);
                        if (idxU > 0)
                        {
                            var r = HppExchange(s, slot, (byte)idxU, 1, 20);
                            if (r != null && r.Length > 6)
                            {
                                double pct = r[4];
                                bool charging = r[6] == 1 || r[6] == 2 || (r[6] == 3 && r.Length > 7 && r[7] == 1);
                                results.Add(new HidBat { Pid = pid, Slot = slot, Percent = pct, Charging = charging });
                                break;
                            }
                        }
                        if (idxS > 0)
                        {
                            var r = HppExchange(s, slot, (byte)idxS, 0, 20);
                            if (r != null && r.Length > 6)
                            {
                                double pct = r[4];
                                bool charging = r[6] >= 1 && r[6] <= 3;
                                results.Add(new HidBat { Pid = pid, Slot = slot, Percent = pct, Charging = charging });
                                break;
                            }
                        }
                        if (idxV > 0)
                        {
                            var r = HppExchange(s, slot, (byte)idxV, 0, 20);
                            if (r != null && r.Length > 6)
                            {
                                int mv = (r[4] << 8) | r[5];
                                if (mv >= 2800 && mv <= 4500)
                                {
                                    bool charging = (r[6] & 0x80) != 0;
                                    results.Add(new HidBat { Pid = pid, Slot = slot, Percent = VoltageToPercent(mv), Charging = charging });
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally { try { s.Dispose(); } catch { } }
        }
        return results;
    }

    // ====================== 雷蛇特性报告 ======================

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_SetFeature(SafeFileHandle hDevice, IntPtr reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetFeature(SafeFileHandle hDevice, IntPtr reportBuffer, int reportBufferLength);

    private static SafeFileHandle OpenRazerFeatureHandle(string path)
    {
        // 雷蛇 Synapse 占用设备时，HidSharp 的 Open() 会因拿不到读权限而失败；
        // 但 HidD_SetFeature / HidD_GetFeature 只需共享的写权限句柄（部分驱动支持零权限句柄）。
        foreach (uint access in new uint[] { 0x40000000, 0 })
        {
            try
            {
                var h = CreateFileW(path, access, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h != null && !h.IsInvalid) return h;
                try { h?.Dispose(); } catch { }
            }
            catch { }
        }
        return null;
    }

    private static byte[] BuildRazerBatteryCommand(byte tid, byte cmdId)
    {
        var msg = new byte[90];
        msg[1] = tid;
        msg[5] = 0x02;
        msg[6] = 0x07;
        msg[7] = cmdId;
        byte crc = 0;
        for (int i = 2; i < 88; i++) crc ^= msg[i];
        msg[88] = crc;
        var pkt = new byte[91];
        pkt[0] = 0;
        Buffer.BlockCopy(msg, 0, pkt, 1, 90);
        return pkt;
    }

    private static byte[] ExchangeRazerFeature(HidStream s, byte tid, byte cmdId)
    {
        try
        {
            s.SetFeature(BuildRazerBatteryCommand(tid, cmdId));
            Thread.Sleep(80);
            var resp = new byte[91];
            s.GetFeature(resp);
            return resp;
        }
        catch { return null; }
    }

    private static byte[] ExchangeRazerFeature(SafeFileHandle h, byte tid, byte cmdId)
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            var pkt = BuildRazerBatteryCommand(tid, cmdId);
            p = Marshal.AllocHGlobal(91);
            Marshal.Copy(pkt, 0, p, 91);
            if (!HidD_SetFeature(h, p, 91)) return null;
            Thread.Sleep(80);
            Marshal.Copy(new byte[91], 0, p, 91);
            if (!HidD_GetFeature(h, p, 91)) return null;
            var resp = new byte[91];
            Marshal.Copy(p, resp, 0, 91);
            return resp;
        }
        catch { return null; }
        finally { if (p != IntPtr.Zero) try { Marshal.FreeHGlobal(p); } catch { } }
    }

    private static bool TryParseRazerBattery(byte[] resp, byte cmdId, out double pct, out bool charging)
    {
        pct = 0;
        charging = false;
        if (resp == null || resp.Length < 90) return false;
        int off = resp.Length >= 91 && resp[0] == 0x00 && resp[1] == 0x02 ? 1 : 0;
        if (resp.Length - off < 90) return false;
        if (resp[off] != 0x02) return false; // 0x02 = OK，0x01 忙碌，0x04 超时 / 无响应
        if (resp[off + 6] != 0x07 || resp[off + 7] != cmdId) return false;
        // 雷蛇 GET_BATTERY_LEVEL 返回的是 0~255 的原始电量等级，不是 0~100 百分比。
        // 需要按 Synapse 的显示口径换算成百分比（向下取整），否则 58 会直接显示成 58%，实际约 22%。
        int rawLevel = resp[off + 9];
        if (rawLevel < 0 || rawLevel > 255) return false;
        pct = Math.Floor(rawLevel * 100.0 / 255.0);
        charging = resp[off + 8] == 0x01;
        return true;
    }

    private static List<HidBat> QueryRazerBatteries(List<PnpGroup> groups)
    {
        var results = new List<HidBat>();
        // 不能只查“已判定为无线”的设备：2.4G 接收器在 PnP 中也是 USB 复合设备，
        // 先查电池报告，再用“有电池且未充电”反推无线连接。
        var pids = new HashSet<int>();
        foreach (var g in groups)
        {
            if (g.Kind == "音频" || g.Kind == "麦克风" || g.Connection == "音频") continue;
            foreach (var n in g.Nodes)
                if (n.Vid == 0x1532 && n.Pid != 0) pids.Add(n.Pid);
        }
        if (pids.Count == 0) return results;

        foreach (var dev in DeviceList.Local.GetHidDevices()
            .Where(d => d.VendorID == 0x1532 && pids.Contains(d.ProductID) && d.MaxFeatureReportLength >= 91))
        {
            HidStream s = null;
            SafeFileHandle h = null;
            try
            {
                if (!dev.TryOpen(out s))
                    h = OpenRazerFeatureHandle(dev.DevicePath);
                if (s == null && (h == null || h.IsInvalid)) continue;

                foreach (byte[] cmd in new[] { new byte[] { 0x1F, 0x80 }, new byte[] { 0x3F, 0x80 }, new byte[] { 0xFF, 0x80 } })
                {
                    var resp = s != null
                        ? ExchangeRazerFeature(s, cmd[0], cmd[1])
                        : ExchangeRazerFeature(h, cmd[0], cmd[1]);
                    if (resp != null && TryParseRazerBattery(resp, cmd[1], out double pct, out bool charging))
                    {
                        results.Add(new HidBat { Pid = dev.ProductID, Slot = 0, Percent = pct, Charging = charging });
                        break;
                    }
                }
            }
            catch { }
            finally
            {
                try { s?.Dispose(); } catch { }
                try { h?.Dispose(); } catch { }
            }
        }
        return results;
    }

    // ====================== 通用厂商 HID 电量协议 ======================

    private static HashSet<int> ReadUsagePages(HidDevice dev)
    {
        var pages = new HashSet<int>();
        try
        {
            var b = dev.GetRawReportDescriptor();
            if (b == null) return pages;
            int i = 0;
            while (i < b.Length)
            {
                byte prefix = b[i];
                if (prefix == 0xFE)
                {
                    if (i + 2 >= b.Length) break;
                    int dataSize = b[i + 1];
                    i += 3 + dataSize;
                    continue;
                }
                int sizeCode = prefix & 0x03;
                int size = sizeCode == 3 ? 4 : sizeCode;
                if ((prefix & 0xFC) == 0x04) // Global: Usage Page
                {
                    int val = 0;
                    for (int k = 0; k < size && i + 1 + k < b.Length; k++)
                        val |= b[i + 1 + k] << (8 * k);
                    pages.Add(val);
                }
                i += 1 + size;
            }
        }
        catch { }
        return pages;
    }

    private static bool MatchesProtocolExpect(HidProtocolSpec spec, byte[] report)
    {
        if (report == null || report.Length == 0) return false;
        foreach (var (off, val) in spec.Expect)
            if (off < 0 || off >= report.Length || report[off] != val) return false;
        return true;
    }

    private static bool TryDecodeProtocol(HidProtocolSpec spec, byte[] report, out double pct, out bool charging)
    {
        pct = 0;
        charging = false;
        if (!MatchesProtocolExpect(spec, report)) return false;
        if (report.Length <= spec.LevelOffset) return false;
        int raw = report[spec.LevelOffset];
        if (spec.LevelMax.HasValue && raw > spec.LevelMax.Value) return false;
        if (raw < spec.LevelMin) return false;
        pct = Math.Clamp(raw * (double)spec.Scale, 0, 100);
        if (spec.ChargingOffset.HasValue && report.Length > spec.ChargingOffset.Value)
        {
            bool nz = report[spec.ChargingOffset.Value] != 0;
            charging = spec.ChargingNonZero ? nz : !nz;
        }
        return true;
    }

    private static byte[] RawFeatureExchange(SafeFileHandle h, byte[] body, int waitMs, int respLen)
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            p = Marshal.AllocHGlobal(respLen);
            Marshal.Copy(body, 0, p, Math.Min(body.Length, respLen));
            if (!HidD_SetFeature(h, p, respLen)) return null;
            Thread.Sleep(waitMs);
            Marshal.Copy(new byte[respLen], 0, p, respLen);
            if (!HidD_GetFeature(h, p, respLen)) return null;
            var resp = new byte[respLen];
            Marshal.Copy(p, resp, 0, respLen);
            return resp;
        }
        catch { return null; }
        finally { if (p != IntPtr.Zero) try { Marshal.FreeHGlobal(p); } catch { } }
    }

    private static HidBat TryReadHidProtocol(HidDevice dev, HidProtocolSpec spec)
    {
        HidStream s = null;
        SafeFileHandle fh = null;
        try
        {
            if (!dev.TryOpen(out s))
            {
                if (spec.Mode == "feature") fh = OpenRazerFeatureHandle(dev.DevicePath);
                if (fh == null || fh.IsInvalid) return null;
            }
            for (int attempt = 0; attempt < Math.Max(1, spec.Retries); attempt++)
            {
                byte[] body = new byte[Math.Max(1, spec.Length)];
                body[0] = (byte)spec.ReportId;
                if (spec.Payload.Length > 0)
                    Array.Copy(spec.Payload, 0, body, 1, Math.Min(spec.Payload.Length, body.Length - 1));
                byte[] report = null;
                if (spec.Mode == "feature")
                {
                    if (s != null)
                    {
                        try
                        {
                            s.WriteTimeout = 350;
                            s.ReadTimeout = 350;
                            s.SetFeature(body);
                            Thread.Sleep(spec.WaitMs);
                            var resp = new byte[body.Length];
                            s.GetFeature(resp);
                            report = resp;
                        }
                        catch { report = null; }
                    }
                    if (report == null && fh != null && !fh.IsInvalid)
                        report = RawFeatureExchange(fh, body, spec.WaitMs, body.Length);
                }
                else
                {
                    if (s == null) return null;
                    try
                    {
                        s.WriteTimeout = 300;
                        s.ReadTimeout = 150;
                        s.Write(body);
                        Thread.Sleep(spec.WaitMs);
                        long deadline = Environment.TickCount64 + 600;
                        while (Environment.TickCount64 < deadline)
                        {
                            var resp = new byte[Math.Max(body.Length, dev.MaxInputReportLength)];
                            int n;
                            try { n = s.Read(resp, 0, resp.Length); }
                            catch (TimeoutException) { continue; }
                            catch { break; }
                            if (n <= 0) continue;
                            if (n < resp.Length) Array.Resize(ref resp, n);
                            report = resp;
                            if (MatchesProtocolExpect(spec, report)) break;
                        }
                    }
                    catch { report = null; }
                }
                if (report != null && TryDecodeProtocol(spec, report, out double pct, out bool charging))
                    return new HidBat { Vid = dev.VendorID, Pid = dev.ProductID, Percent = pct, Charging = charging };
            }
        }
        catch { }
        finally
        {
            try { s?.Dispose(); } catch { }
            try { fh?.Dispose(); } catch { }
        }
        return null;
    }

    private static List<HidBat> QueryGenericBatteries()
    {
        var results = new List<HidBat>();
        var vids = new HashSet<int>(GenericHidProtocols.Select(p => p.Vid));
        if (vids.Count == 0) return results;
        foreach (var dev in DeviceList.Local.GetHidDevices())
        {
            int vid = dev.VendorID, pid = dev.ProductID;
            if (!vids.Contains(vid) || pid == 0) continue;
            if (results.Any(r => r.Vid == vid && r.Pid == pid)) continue;
            var pages = ReadUsagePages(dev);
            foreach (var spec in GenericHidProtocols.Where(p => p.Vid == vid))
            {
                if (pages.Count > 0 && !pages.Contains(spec.UsagePage)) continue;
                if (spec.Mode == "feature" && dev.MaxFeatureReportLength > 0 && dev.MaxFeatureReportLength < spec.Length) continue;
                if (spec.Mode == "output" && dev.MaxOutputReportLength > 0 && dev.MaxOutputReportLength < spec.Length) continue;
                var bat = TryReadHidProtocol(dev, spec);
                if (bat != null)
                {
                    results.Add(bat);
                    break;
                }
            }
        }
        return results;
    }

    // ====================== XInput 手柄 ======================

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint dwPacketNumber;
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputBattery
    {
        public byte BatteryType;
        public byte BatteryLevel;
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetBatteryInformation(uint dwUserIndex, byte devType, out XInputBattery pBatteryInformation);

    private static List<PeripheralInfo> QueryXInput()
    {
        var list = new List<PeripheralInfo>();
        try
        {
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out _) != 0) continue;
                XInputGetBatteryInformation(i, 0, out var bat);
                if (bat.BatteryType == 0) continue;
                bool wired = bat.BatteryType == 1;
                // XInput 只给低/中/满三档，没有真实百分比；不再编造 5/30/65/100 这种假数值。
                double? pct = null;
                string batteryText;
                if (wired) batteryText = "有线供电";
                else batteryText = bat.BatteryLevel switch
                {
                    0 => "电量未知",
                    1 => "低电量",
                    2 => "中电量",
                    3 => "满电",
                    _ => "电量未知"
                };
                list.Add(new PeripheralInfo
                {
                    Key = "xinput:" + i,
                    Name = $"Xbox 手柄 #{i + 1}",
                    Kind = "手柄",
                    Connection = wired ? "USB" : "无线",
                    Battery = pct,
                    BatteryText = batteryText
                });
            }
        }
        catch { }
        return list;
    }

    public void Dispose()
    {
        _stop = true;
        try { _wake.Set(); } catch { }
        try { if (_thread != null && _thread.IsAlive) _thread.Join(800); } catch { }
        try { _wake.Dispose(); } catch { }
    }
}