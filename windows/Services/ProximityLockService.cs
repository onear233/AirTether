using System.Runtime.InteropServices;
using AirTether.Models;
using Windows.Devices.Bluetooth.Advertisement;

namespace AirTether.Services;

/// <summary>
/// Monitors BLE signal strength (RSSI via passive watcher) and unexpected disconnect
/// to automatically lock Windows when the user walks away with their phone.
/// </summary>
public sealed class ProximityLockService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    private readonly BleHotspotClient _client;
    private readonly AppSettings _settings;
    private readonly System.Threading.Timer _timer;
    private readonly object _stateLock = new();

    private BluetoothLEAdvertisementWatcher? _passiveWatcher;
    private bool _timerRunning;
    private bool _armed;
    private DateTime? _outOfRangeSinceUtc;
    private short? _latestRssi;
    private DateTime _latestRssiUtc = DateTime.MinValue;
    private volatile bool _disposed;

    public event Action<string>? StatusChanged;

    public ProximityLockService(BleHotspotClient client, AppSettings settings)
    {
        _client = client;
        _settings = settings;
        _client.StateChanged += OnClientStateChanged;
        _client.TargetRssiObserved += OnClientRssiObserved;
        _timer = new System.Threading.Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
        UpdateMonitoringState();
    }

    public void OnSettingsUpdated()
    {
        _outOfRangeSinceUtc = null;
        UpdateMonitoringState();
    }

    public void SimulateFarAway(short simulatedRssi = -98)
    {
        _latestRssi = simulatedRssi;
        _latestRssiUtc = DateTime.UtcNow;
        AppLogger.Log("PROX", $"收到手机端模拟远离信号 ({simulatedRssi} dBm), EnableProximityLock={_settings.EnableProximityLock}");
        if (_settings.EnableProximityLock)
        {
            _armed = false;
            _outOfRangeSinceUtc = null;
            UpdateMonitoringState();
            StatusChanged?.Invoke("模拟远离：正在锁定电脑...");
            _ = Task.Run(async () =>
            {
                await Task.Delay(1200).ConfigureAwait(false);
                LockWorkStation();
            });
        }
        else
        {
            StatusChanged?.Invoke($"收到手机模拟远离信号 ({simulatedRssi} dBm，未开启离开自动锁屏)");
        }
    }

    private void OnClientStateChanged()
    {
        if (_client.ConnectionState == BleConnectionState.Connected)
        {
            _armed = true;
            _outOfRangeSinceUtc = null;
        }
        else if (_client.WasUserDisconnected)
        {
            _armed = false;
            _outOfRangeSinceUtc = null;
        }
        UpdateMonitoringState();
    }

    private void UpdateMonitoringState()
    {
        lock (_stateLock)
        {
            if (_disposed) return;

            bool shouldRunTimer = _settings.EnableProximityLock &&
                _armed &&
                !_client.WasUserDisconnected;

            if (shouldRunTimer && !_timerRunning)
            {
                _timer.Change(2000, 2000);
                _timerRunning = true;
            }
            else if (!shouldRunTimer && _timerRunning)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _timerRunning = false;
            }

            bool shouldWatch = _settings.EnableProximityLock &&
                _client.ConnectionState == BleConnectionState.Connected &&
                !_client.IsScanning &&
                !_client.IsBackgroundScanning;

            if (shouldWatch && _passiveWatcher is null)
            {
                try
                {
                    var w = new BluetoothLEAdvertisementWatcher
                    {
                        ScanningMode = BluetoothLEScanningMode.Passive
                    };
                    w.AdvertisementFilter.Advertisement.ServiceUuids.Add(BleProtocol.ServiceUuid);
                    w.Received += OnPassiveAdvertisement;
                    w.Start();
                    _passiveWatcher = w;
                }
                catch
                {
                    // Non-fatal if adapter rejects concurrent passive watcher
                }
            }
            else if (!shouldWatch && _passiveWatcher is not null)
            {
                StopPassiveWatcherLocked();
            }
        }
    }

    private void StopPassiveWatcherLocked()
    {
        var w = _passiveWatcher;
        _passiveWatcher = null;
        if (w is not null)
        {
            w.Received -= OnPassiveAdvertisement;
            try
            {
                w.Stop();
            }
            catch
            {
                // Ignore
            }
        }
    }

    private void OnClientRssiObserved(ulong addr, string name, short rssi)
    {
        if (!_settings.EnableProximityLock) return;
        CheckAndRecordRssi(addr, name, rssi);
    }

    private void OnPassiveAdvertisement(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (_disposed || !_settings.EnableProximityLock) return;

        ulong address = args.BluetoothAddress;
        short rssi = args.RawSignalStrengthInDBm;
        bool matchesAddress = (_client.ConnectedDeviceAddress.HasValue && address == _client.ConnectedDeviceAddress.Value) ||
            (_settings.LastDeviceAddress.HasValue && address == _settings.LastDeviceAddress.Value);

        if (matchesAddress)
        {
            _latestRssi = rssi;
            _latestRssiUtc = DateTime.UtcNow;
            return;
        }

        string localName = args.Advertisement.LocalName;
        if (!string.IsNullOrWhiteSpace(localName))
        {
            CheckAndRecordRssi(address, localName, rssi);
        }
    }

    private void CheckAndRecordRssi(ulong address, string? localName, short rssi)
    {
        bool matchesAddress = _client.ConnectedDeviceAddress.HasValue &&
            address == _client.ConnectedDeviceAddress.Value;
        bool matchesLast = _settings.LastDeviceAddress.HasValue &&
            address == _settings.LastDeviceAddress.Value;
        bool matchesName = !string.IsNullOrWhiteSpace(_client.ConnectedDeviceName) &&
            !string.IsNullOrWhiteSpace(localName) &&
            string.Equals(localName, _client.ConnectedDeviceName, StringComparison.OrdinalIgnoreCase);

        if (matchesAddress || matchesLast || matchesName)
        {
            _latestRssi = rssi;
            _latestRssiUtc = DateTime.UtcNow;
        }
    }

    private void OnTick(object? state)
    {
        if (_disposed || !_settings.EnableProximityLock || !_armed)
        {
            _outOfRangeSinceUtc = null;
            UpdateMonitoringState();
            return;
        }

        if (_client.WasUserDisconnected)
        {
            _armed = false;
            _outOfRangeSinceUtc = null;
            UpdateMonitoringState();
            return;
        }

        int threshold = Math.Clamp(_settings.ProximityRssiThreshold, -95, -55);
        int delaySec = Math.Clamp(_settings.ProximityLockDelaySeconds, 5, 60);

        bool awayByDisconnect = _client.ConnectionState != BleConnectionState.Connected;
        bool hasFreshRssi = _latestRssi.HasValue && (DateTime.UtcNow - _latestRssiUtc).TotalSeconds <= 8;
        bool awayByWeakRssi = hasFreshRssi && _latestRssi!.Value < threshold;

        if (awayByDisconnect || awayByWeakRssi)
        {
            _outOfRangeSinceUtc ??= DateTime.UtcNow;
            double elapsed = (DateTime.UtcNow - _outOfRangeSinceUtc.Value).TotalSeconds;
            int requiredSec = awayByDisconnect && !awayByWeakRssi ? Math.Max(delaySec, 15) : delaySec;
            if (elapsed >= requiredSec)
            {
                _armed = false;
                _outOfRangeSinceUtc = null;
                UpdateMonitoringState();
                StatusChanged?.Invoke("检测到手机已离开，已自动锁屏");
                LockWorkStation();
            }
        }
        else
        {
            _outOfRangeSinceUtc = null;
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _timerRunning = false;
            _client.StateChanged -= OnClientStateChanged;
            _client.TargetRssiObserved -= OnClientRssiObserved;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _timer.Dispose();
            StopPassiveWatcherLocked();
        }
    }
}
