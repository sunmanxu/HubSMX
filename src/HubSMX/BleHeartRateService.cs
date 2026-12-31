using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace HubSMX;

/// <summary>
/// 读取小米手环等设备的蓝牙心率广播（标准 BLE Heart Rate Service 0x180D / Measurement 0x2A37）。
/// 设备端开启「心率广播」后即可连接，不需要小米账号和私有协议。断线后自动重新扫描连接。
/// </summary>
public sealed class BleHeartRateService : IDisposable
{
    private static readonly Guid HeartRateServiceUuid = new("0000180d-0000-1000-8000-00805f9b34fb");
    private static readonly Guid HeartRateMeasurementUuid = new("00002a37-0000-1000-8000-00805f9b34fb");

    private readonly object _lock = new();
    private BluetoothLEAdvertisementWatcher _watcher;
    private BluetoothLEDevice _device;
    private GattCharacteristic _hrChar;
    private bool _connecting;
    private bool _disposed;
    private int _bpm = -1;
    private ulong _lastAttemptAddress;
    private long _lastAttemptTicks;
    private volatile string _deviceName = "";
    private volatile string _status = "正在扫描手环心率广播…";
    private volatile string _filter = "";

    public int? Bpm
    {
        get
        {
            int v = Volatile.Read(ref _bpm);
            return v > 0 && v < 260 ? v : (int?)null;
        }
    }

    public string DeviceName => _deviceName;
    public string Status => _status;

    /// <summary>设置手环名称或地址尾号筛选关键字；留空自动识别。保存后断开当前连接并重新扫描。</summary>
    public void SetDeviceFilter(string filter)
    {
        filter = (filter ?? "").Trim();
        BluetoothLEDevice toDispose = null;
        lock (_lock)
        {
            _filter = filter;
            if (_device != null)
            {
                toDispose = _device;
                try { _device.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
                _device = null;
                _hrChar = null;
                _deviceName = "";
                Volatile.Write(ref _bpm, -1);
            }
            _lastAttemptAddress = 0;
            _lastAttemptTicks = 0;
            _status = string.IsNullOrEmpty(filter) ? "正在扫描手环心率广播…" : $"正在扫描手环：{filter}";
        }
        try { toDispose?.Dispose(); } catch { }
    }

    public void Start()
    {
        lock (_lock) { _disposed = false; }
        Task.Run(StartWatcher);
    }

    private void StartWatcher()
    {
        try
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (_watcher == null)
                {
                    var watcher = new BluetoothLEAdvertisementWatcher
                    {
                        ScanningMode = BluetoothLEScanningMode.Active
                    };
                    watcher.Received += OnAdvertisementReceived;
                    watcher.Stopped += OnWatcherStopped;
                    _watcher = watcher;
                }
                _watcher.Start();
            }
        }
        catch (Exception ex)
        {
            _status = "蓝牙不可用：" + ex.Message;
            LogUtil.WriteErrorDedup("band", ex.Message);
        }
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        if (_disposed) return;
        _status = "扫描停止，正在重试…";
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1800).ConfigureAwait(false);
                if (_disposed) return;
                lock (_lock)
                {
                    if (_disposed || _watcher == null) return;
                    try { _watcher.Start(); } catch { }
                }
            }
            catch { }
        });
    }

    private static bool IsTargetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Smart Band", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Mi Band", StringComparison.OrdinalIgnoreCase)
            || name.Contains("小米手环", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Redmi Band", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Amazfit", StringComparison.OrdinalIgnoreCase);
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        try
        {
            string name = args.Advertisement.LocalName ?? "";
            bool hasHrs = false;
            foreach (var uuid in args.Advertisement.ServiceUuids)
            {
                if (uuid == HeartRateServiceUuid) { hasHrs = true; break; }
            }
            if (!IsTargetName(name) && !hasHrs) return;
            string filter = _filter;
            ulong addr = args.BluetoothAddress;
            if (!string.IsNullOrEmpty(filter))
            {
                string addrHex = addr.ToString("X12");
                bool nameMatch = !string.IsNullOrEmpty(name) && name.Contains(filter, StringComparison.OrdinalIgnoreCase);
                bool addrMatch = addrHex.Contains(filter, StringComparison.OrdinalIgnoreCase);
                if (!nameMatch && !addrMatch) return;
            }

            lock (_lock)
            {
                if (_disposed || _connecting || _device != null) return;
                long now = Environment.TickCount64;
                if (addr == _lastAttemptAddress && now - _lastAttemptTicks < 3000) return;
                _lastAttemptAddress = addr;
                _lastAttemptTicks = now;
                _connecting = true;
                _status = "发现手环，正在连接…";
            }
            string fallbackName = name;
            _ = Task.Run(() => ConnectAsync(addr, fallbackName));
        }
        catch { }
    }

    private async Task ConnectAsync(ulong address, string fallbackName)
    {
        BluetoothLEDevice dev = null;
        GattCharacteristic found = null;
        try
        {
            dev = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            if (dev == null)
            {
                _status = "无法创建蓝牙设备";
                return;
            }
            var svcRes = await dev.GetGattServicesForUuidAsync(HeartRateServiceUuid, BluetoothCacheMode.Uncached);
            if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services == null)
            {
                _status = "未找到心率服务（请确认手环已开启心率广播）";
                return;
            }
            foreach (var svc in svcRes.Services)
            {
                var chRes = await svc.GetCharacteristicsForUuidAsync(HeartRateMeasurementUuid, BluetoothCacheMode.Uncached);
                if (chRes.Status == GattCommunicationStatus.Success && chRes.Characteristics != null && chRes.Characteristics.Count > 0)
                {
                    found = chRes.Characteristics[0];
                    break;
                }
            }
            if (found == null)
            {
                _status = "未找到心率测量特征";
                return;
            }
            found.ValueChanged += OnHeartRateValueChanged;
            var cccd = await found.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);
            if (cccd != GattCommunicationStatus.Success)
            {
                _status = "订阅心率通知失败：" + cccd;
                try { found.ValueChanged -= OnHeartRateValueChanged; } catch { }
                found = null;
                return;
            }
            dev.ConnectionStatusChanged += OnConnectionStatusChanged;
            lock (_lock)
            {
                if (_disposed)
                {
                    try { dev.Dispose(); } catch { }
                    return;
                }
                _device = dev;
                _hrChar = found;
                _deviceName = string.IsNullOrWhiteSpace(dev.Name) ? fallbackName : dev.Name;
                _status = "已连接，等待心率数据…";
                dev = null; // 交给字段持有
                found = null;
            }
            _status = "已连接：" + DeviceName;
        }
        catch (Exception ex)
        {
            _status = "连接失败：" + ex.Message;
            LogUtil.WriteErrorDedup("band", ex.Message);
        }
        finally
        {
            try { if (found != null) found.ValueChanged -= OnHeartRateValueChanged; } catch { }
            try { dev?.Dispose(); } catch { }
            lock (_lock) { _connecting = false; }
        }
    }

    private void OnHeartRateValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            var buffer = args.CharacteristicValue;
            if (buffer == null || buffer.Length < 2) return;
            var bytes = new byte[buffer.Length];
            using (var reader = DataReader.FromBuffer(buffer))
                reader.ReadBytes(bytes);
            int bpm;
            if ((bytes[0] & 0x01) != 0)
            {
                if (bytes.Length < 3) return;
                bpm = bytes[1] | (bytes[2] << 8);
            }
            else bpm = bytes[1];
            if (bpm > 0 && bpm < 260)
            {
                Volatile.Write(ref _bpm, bpm);
            }
        }
        catch { }
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        try
        {
            if (sender.ConnectionStatus != BluetoothConnectionStatus.Disconnected) return;
            BluetoothLEDevice toDispose = null;
            lock (_lock)
            {
                if (!ReferenceEquals(_device, sender)) return;
                toDispose = _device;
                _device = null;
                _hrChar = null;
                _deviceName = "";
                Volatile.Write(ref _bpm, -1);
                _lastAttemptTicks = 0;
                _status = "手环连接断开，等待重连…";
            }
            try { sender.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
            try { toDispose?.Dispose(); } catch { }
        }
        catch { }
    }

    public void Dispose()
    {
        BluetoothLEDevice dev;
        BluetoothLEAdvertisementWatcher watcher;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            dev = _device;
            watcher = _watcher;
            _device = null;
            _hrChar = null;
            _watcher = null;
            Volatile.Write(ref _bpm, -1);
        }
        try { watcher?.Stop(); } catch { }
        try { if (dev != null) dev.ConnectionStatusChanged -= OnConnectionStatusChanged; } catch { }
        try { dev?.Dispose(); } catch { }
    }
}
