using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AirTether.Models;
using Windows.Devices.Bluetooth.Advertisement;

namespace AirTether.Services;

/// <summary>
/// Monitors BLE signal strength (RSSI via passive watcher) and unexpected disconnect
/// across connected phones to automatically lock Windows when the user walks away.
/// </summary>
public sealed class ProximityLockService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    private readonly BleHotspotClient _client;
    private readonly AppSettings _settings;
    private readonly System.Threading.Timer _timer;
    private readonly object _stateLock = new();

    private readonly ConcurrentDictionary<ulong, bool> _peerProxEnabled = new();
    private readonly ConcurrentDictionary<ulong, (short Rssi, DateTime Utc)> _rssiByDevice = new();

    private BluetoothLEAdvertisementWatcher? _passiveWatcher;
    private bool _timerRunning;
    private bool _armed;
    private DateTime? _outOfRangeSinceUtc;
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

    public void SetDeviceEnabled(ulong address, bool enabled)
    {
        _peerProxEnabled[address] = enabled;
        _outOfRangeSinceUtc = null;
        UpdateMonitoringState();
    }

    public void OnDeviceDisconnected(ulong address)
    {
        _rssiByDevice.TryRemove(address, out _);
    }

    private bool IsDeviceProxEnabled(ulong address)
    {
        return !_peerProxEnabled.TryGetValue(address, out var enabled) || enabled;
    }

    public void SimulateFarAway(short simulatedRssi = -98, ulong? sourceAddress = null)
    {
        if (sourceAddress.HasValue && !IsDeviceProxEnabled(sourceAddress.Value))
        {
            AppLogger.Log("PROX", $"已忽略来自 {BleHotspotClient.FormatMacAddress(sourceAddress.Value)} 的模拟远离信号（手机端已对该电脑关闭离远锁屏）");
            return;
        }

        if (sourceAddress.HasValue)
        {
            _rssiByDevice[sourceAddress.Value] = (simulatedRssi, DateTime.UtcNow);
        }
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
        if (_client.ConnectedDeviceCount > 0)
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

    private bool HasAnyEnabledConnectedDevice()
    {
        foreach (var d in _client.GetConnectedDevicesSnapshot())
        {
            if (IsDeviceProxEnabled(d.Address)) return true;
        }
        return false;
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
                _client.ConnectedDeviceCount > 0 &&
                HasAnyEnabledConnectedDevice() &&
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
        CheckAndRecordRssi(args.BluetoothAddress, args.Advertisement.LocalName, args.RawSignalStrengthInDBm);
    }

    private void CheckAndRecordRssi(ulong address, string? localName, short rssi)
    {
        var connected = _client.GetConnectedDevicesSnapshot();
        bool matchesConnected = connected.Any(d =>
            d.Address == address ||
            (!string.IsNullOrWhiteSpace(d.Name) &&
             !string.IsNullOrWhiteSpace(localName) &&
             string.Equals(d.Name, localName, StringComparison.OrdinalIgnoreCase)));
        bool matchesLast = _settings.LastDeviceAddress.HasValue &&
            address == _settings.LastDeviceAddress.Value;

        if (matchesConnected || matchesLast)
        {
            _rssiByDevice[address] = (rssi, DateTime.UtcNow);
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

        var connected = _client.GetConnectedDevicesSnapshot();
        var enabledConnected = connected.Where(d => IsDeviceProxEnabled(d.Address)).ToList();

        // If at least one phone is connected and ALL connected phones disabled proximity lock on Android, do not lock.
        if (connected.Count > 0 && enabledConnected.Count == 0)
        {
            _outOfRangeSinceUtc = null;
            return;
        }

        int threshold = Math.Clamp(_settings.ProximityRssiThreshold, -95, -55);
        int delaySec = Math.Clamp(_settings.ProximityLockDelaySeconds, 5, 60);
        var now = DateTime.UtcNow;

        bool awayByDisconnect = connected.Count == 0;
        bool hasFreshRssi = false;
        bool awayByWeakRssi = false;

        if (!awayByDisconnect)
        {
            // Keep unlocked as long as ANY enabled phone has a strong fresh signal (or no weak fresh signal).
            bool anyStrongOrUnknown = false;
            foreach (var d in enabledConnected)
            {
                if (_rssiByDevice.TryGetValue(d.Address, out var entry) && (now - entry.Utc).TotalSeconds <= 8)
                {
                    hasFreshRssi = true;
                    if (entry.Rssi >= threshold)
                    {
                        anyStrongOrUnknown = true;
                        break;
                    }
                }
                else
                {
                    anyStrongOrUnknown = true;
                }
            }
            awayByWeakRssi = hasFreshRssi && !anyStrongOrUnknown;
        }

        if (awayByDisconnect || awayByWeakRssi)
        {
            _outOfRangeSinceUtc ??= now;
            double elapsed = (now - _outOfRangeSinceUtc.Value).TotalSeconds;
            int requiredSec = awayByDisconnect && !hasFreshRssi ? Math.Max(delaySec, 15) : delaySec;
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
