using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using AirTether.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace AirTether.Services;

public sealed class BleHotspotClient : IDisposable
{
    private const int ManualActiveScanDurationMs = 25_000;
    private const int BriefActiveProbeDurationMs = 5_000;
    private const int BriefActiveProbeCooldownSeconds = 20;
    private const int DevicesUpdatedThrottleMs = 750;
    private const int SeenDevicesPruneIntervalSeconds = 60;
    private const int SeenDevicesPruneCountThreshold = 100;
    private const int SeenDevicesMaxEntries = 128;
    private const int SeenDevicesMaxAgeSeconds = 120;
    private const int NonTargetMaxAgeSeconds = 30;

    private static readonly int[] AutoReconnectBackoffMs = [3000, 5000, 10000, 30000];

    private readonly AppSettings _settings;
    private readonly ConcurrentDictionary<ulong, DiscoveredBleDevice> _seenDevices = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _scanLock = new();
    private readonly System.Threading.Timer _devicesUpdatedTimer;

    private BluetoothLEAdvertisementWatcher? _watcher;
    private BluetoothLEDevice? _device;
    private GattSession? _gattSession;
    private GattDeviceService? _service;
    private GattCharacteristic? _statusChar;
    private GattCharacteristic? _commandChar;
    private GattCharacteristic? _callChar;
    private GattCharacteristic? _eventUpChar;
    private GattCharacteristic? _eventDownChar;
    private readonly BleFrameCodec _frameCodec = new();
    private readonly SemaphoreSlim _eventWriteLock = new(1, 1);
    private CancellationTokenSource? _pollCts;
    private CancellationTokenSource? _activeScanTimeoutCts;
    private CancellationTokenSource? _reconnectScanCts;

    private int _autoConnectInFlight;
    private int _disconnectHandling;
    private int _consecutiveAutoReconnectFailures;
    private int _devicesUpdatePending;
    private int _pruneInFlight;
    private long _lastDevicesUpdatedTick;
    private long _lastSeenPruneTick;
    private DateTime _lastAutoConnectAttemptUtc = DateTime.MinValue;
    private DateTime _lastActiveProbeUtc = DateTime.MinValue;
    private DateTime _lastStatusActivityUtc = DateTime.MinValue;
    private bool _isBackgroundScan;
    private bool _isActiveProbeScan;
    private bool _userRequestedDisconnect;
    private volatile bool _disposed;

    public event Action? StateChanged;
    public event Action? DevicesUpdated;
    public event Action<CallInfo>? CallStateChanged;
    public event Action<string>? EventJsonReceived;
    public event Action<ulong, string, short>? TargetRssiObserved;
    public event Action<string>? MessageLogged;

    public BleConnectionState ConnectionState { get; private set; } = BleConnectionState.Disconnected;
    public HotspotStatus CurrentStatus { get; private set; } = new();
    public CallInfo CurrentCall { get; private set; } = new();
    public string ConnectedDeviceName { get; private set; } = "";
    public ulong? ConnectedDeviceAddress { get; private set; }
    public bool WasUserDisconnected => _userRequestedDisconnect;
    public bool IsScanning { get; private set; }
    public bool IsBackgroundScanning { get; private set; }
    public string LastError { get; private set; } = "";

    public BleHotspotClient(AppSettings settings)
    {
        _settings = settings;
        _lastSeenPruneTick = Environment.TickCount64;
        _devicesUpdatedTimer = new System.Threading.Timer(OnDevicesUpdatedTimerTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    private bool HasReconnectTarget() =>
        _settings.LastDeviceAddress.HasValue || !string.IsNullOrWhiteSpace(_settings.LastDeviceName);

    public IReadOnlyList<DiscoveredBleDevice> GetTargetDevices()
    {
        var now = DateTime.UtcNow;
        PruneSeenDevicesIfNeeded(now, force: false);
        var cutoff = now.AddSeconds(-45);
        var connState = ConnectionState;
        ulong? connAddr = ConnectedDeviceAddress;
        string connName = ConnectedDeviceName;
        ulong? lastAddr = _settings.LastDeviceAddress;
        string lastName = _settings.LastDeviceName;

        var results = new List<DiscoveredBleDevice>();
        foreach (var d in _seenDevices.Values)
        {
            bool isActive = connAddr.HasValue &&
                d.Address == connAddr.Value &&
                connState != BleConnectionState.Disconnected;
            bool isRecentTarget = d.HasTargetService && d.LastSeen >= cutoff;
            if (!isActive && !isRecentTarget)
                continue;

            string resolvedName = d.Name;
            if (isActive &&
                (string.IsNullOrWhiteSpace(resolvedName) || resolvedName == "未知设备") &&
                !string.IsNullOrWhiteSpace(connName))
            {
                resolvedName = connName;
            }

            bool hasRecentRssi = isActive
                ? (d.Rssi != 0 && d.LastSeen >= cutoff)
                : d.Rssi != 0;

            bool isLastPaired = (lastAddr.HasValue && d.Address == lastAddr.Value) ||
                (!string.IsNullOrWhiteSpace(lastName) &&
                 !string.IsNullOrWhiteSpace(resolvedName) &&
                 resolvedName != "未知设备" &&
                 string.Equals(resolvedName, lastName, StringComparison.OrdinalIgnoreCase));

            results.Add(new DiscoveredBleDevice
            {
                Address = d.Address,
                FormattedAddress = d.FormattedAddress,
                Name = resolvedName,
                Rssi = d.Rssi,
                HasTargetService = d.HasTargetService || isActive,
                LastSeen = d.LastSeen,
                ItemConnectionState = isActive ? connState : BleConnectionState.Disconnected,
                IsLastPaired = isLastPaired,
                HasRecentRssi = hasRecentRssi
            });
        }

        if (connState != BleConnectionState.Disconnected &&
            connAddr.HasValue &&
            results.All(r => r.Address != connAddr.Value))
        {
            results.Add(new DiscoveredBleDevice
            {
                Address = connAddr.Value,
                FormattedAddress = FormatMacAddress(connAddr.Value),
                Name = string.IsNullOrWhiteSpace(connName) ? "已连接手机" : connName,
                HasTargetService = true,
                LastSeen = now,
                ItemConnectionState = connState,
                IsLastPaired = true,
                HasRecentRssi = false
            });
        }

        return results
            .OrderByDescending(d => d.ItemConnectionState != BleConnectionState.Disconnected)
            .ThenByDescending(d => d.IsLastPaired)
            .ThenByDescending(d => d.HasRecentRssi ? d.Rssi : short.MinValue)
            .ToList();
    }

    /// <summary>
    /// Starts a timed manual Active scan (25s) to discover nearby devices and read ScanResponse names.
    /// When the timeout expires, automatically stops or falls back to low-power background passive reconnect.
    /// </summary>
    public void StartScan()
    {
        if (_disposed) return;

        Interlocked.Exchange(ref _consecutiveAutoReconnectFailures, 0);
        CancelScheduledReconnectScan();

        bool started = false;
        string? errorMsg = null;

        lock (_scanLock)
        {
            if (_disposed || IsScanning) return;

            StopWatcherInternalLocked();

            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };
                watcher.Received += OnAdvertisementReceived;
                watcher.Stopped += OnWatcherStopped;
                watcher.Start();

                _watcher = watcher;
                IsScanning = true;
                IsBackgroundScanning = false;
                _isBackgroundScan = false;
                _isActiveProbeScan = false;
                LastError = "";
                started = true;
                ScheduleActiveScanTimeoutLocked(ManualActiveScanDurationMs, isBriefProbe: false);
            }
            catch (Exception ex)
            {
                errorMsg = $"无法启动蓝牙扫描: {ex.Message}";
                LastError = errorMsg;
            }
        }

        if (started)
        {
            Log("开始扫描 BLE 热点设备...");
            StateChanged?.Invoke();
        }
        else if (errorMsg is not null)
        {
            Log(errorMsg);
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Starts a low-power Passive BLE scan filtered by AirTether ServiceUuid for background auto-reconnect.
    /// </summary>
    public void StartBackgroundReconnectScan()
    {
        if (_disposed || !_settings.AutoReconnect || _userRequestedDisconnect) return;
        if (ConnectionState != BleConnectionState.Disconnected || !HasReconnectTarget()) return;

        bool started = false;
        string? errorMsg = null;

        lock (_scanLock)
        {
            if (_disposed || IsScanning || (_isBackgroundScan && !_isActiveProbeScan && _watcher is not null))
                return;

            StopWatcherInternalLocked();

            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Passive
                };
                watcher.AdvertisementFilter.Advertisement.ServiceUuids.Add(BleProtocol.ServiceUuid);
                watcher.Received += OnAdvertisementReceived;
                watcher.Stopped += OnWatcherStopped;
                watcher.Start();

                _watcher = watcher;
                IsScanning = false;
                IsBackgroundScanning = true;
                _isBackgroundScan = true;
                _isActiveProbeScan = false;
                started = true;
            }
            catch (Exception ex)
            {
                errorMsg = $"后台自动重连监听启动失败: {ex.Message}";
            }
        }

        if (started)
        {
            Log("已进入低功耗后台自动重连监听...");
            StateChanged?.Invoke();
        }
        else if (errorMsg is not null)
        {
            Log(errorMsg);
            ScheduleReconnectScan(AutoReconnectBackoffMs[^1]);
        }
    }

    /// <summary>
    /// Runs a brief 5-second Active probe when a target ServiceUuid packet arrives from an unknown MAC
    /// (e.g. after Android RPA MAC rotation) so we can read LocalName from ScanResponse and auto-reconnect.
    /// </summary>
    private void TryStartBriefActiveProbeScan()
    {
        if (_disposed || !_settings.AutoReconnect || _userRequestedDisconnect) return;
        if (ConnectionState != BleConnectionState.Disconnected) return;
        if ((DateTime.UtcNow - _lastActiveProbeUtc).TotalSeconds < BriefActiveProbeCooldownSeconds) return;

        lock (_scanLock)
        {
            if (_disposed || IsScanning || _isActiveProbeScan) return;
            if ((DateTime.UtcNow - _lastActiveProbeUtc).TotalSeconds < BriefActiveProbeCooldownSeconds) return;

            _lastActiveProbeUtc = DateTime.UtcNow;
            StopWatcherInternalLocked();

            try
            {
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };
                watcher.Received += OnAdvertisementReceived;
                watcher.Stopped += OnWatcherStopped;
                watcher.Start();

                _watcher = watcher;
                IsScanning = false;
                IsBackgroundScanning = true;
                _isBackgroundScan = true;
                _isActiveProbeScan = true;
                ScheduleActiveScanTimeoutLocked(BriefActiveProbeDurationMs, isBriefProbe: true);
            }
            catch
            {
                // Fall back to passive scan on failure
                IsBackgroundScanning = false;
                _isBackgroundScan = false;
                _isActiveProbeScan = false;
                ScheduleReconnectScan(5000);
            }
        }
    }

    public void OnSettingsUpdated()
    {
        if (_disposed) return;

        if (!_settings.AutoReconnect)
        {
            CancelScheduledReconnectScan();
            bool shouldNotify = false;
            lock (_scanLock)
            {
                if (!IsScanning && IsBackgroundScanning)
                {
                    StopWatcherInternalLocked();
                    IsBackgroundScanning = false;
                    _isBackgroundScan = false;
                    _isActiveProbeScan = false;
                    shouldNotify = true;
                }
            }
            if (shouldNotify)
            {
                StateChanged?.Invoke();
            }
        }
        else if (!_userRequestedDisconnect &&
                 ConnectionState == BleConnectionState.Disconnected &&
                 !IsScanning &&
                 !IsBackgroundScanning &&
                 HasReconnectTarget())
        {
            StartBackgroundReconnectScan();
        }
    }

    public void StopScan()
    {
        CancelScheduledReconnectScan();

        bool stateChanged;
        lock (_scanLock)
        {
            bool wasActive = IsScanning || IsBackgroundScanning || _watcher is not null;
            StopWatcherInternalLocked();
            IsScanning = false;
            IsBackgroundScanning = false;
            _isBackgroundScan = false;
            _isActiveProbeScan = false;
            stateChanged = wasActive;
        }

        if (stateChanged)
        {
            StateChanged?.Invoke();
        }
    }

    private void StopWatcherInternalLocked()
    {
        CancelActiveScanTimeoutLocked();

        var watcher = _watcher;
        _watcher = null;
        if (watcher is not null)
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stopped -= OnWatcherStopped;
            try
            {
                watcher.Stop();
            }
            catch
            {
                // Ignore
            }
        }
    }

    private void ScheduleActiveScanTimeoutLocked(int durationMs, bool isBriefProbe)
    {
        CancelActiveScanTimeoutLocked();
        var cts = new CancellationTokenSource();
        _activeScanTimeoutCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(durationMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (token.IsCancellationRequested || _disposed) return;

            bool shouldNotify = false;
            bool shouldResumePassive = false;

            lock (_scanLock)
            {
                if (!ReferenceEquals(_activeScanTimeoutCts, cts)) return;
                if (isBriefProbe && !_isActiveProbeScan) return;
                if (!isBriefProbe && !IsScanning) return;

                StopWatcherInternalLocked();
                IsScanning = false;
                IsBackgroundScanning = false;
                _isBackgroundScan = false;
                _isActiveProbeScan = false;
                shouldNotify = true;

                shouldResumePassive = _settings.AutoReconnect &&
                    !_userRequestedDisconnect &&
                    ConnectionState == BleConnectionState.Disconnected &&
                    HasReconnectTarget();
            }

            if (shouldResumePassive)
            {
                StartBackgroundReconnectScan();
            }
            else if (shouldNotify)
            {
                Log("主动扫描已自动结束");
                StateChanged?.Invoke();
            }
        }, token);
    }

    private void CancelActiveScanTimeoutLocked()
    {
        var cts = _activeScanTimeoutCts;
        _activeScanTimeoutCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
                // Ignore
            }
        }
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        bool shouldNotify = false;
        bool shouldRetryBackground = false;

        lock (_scanLock)
        {
            if (ReferenceEquals(_watcher, sender))
            {
                bool wasBackground = _isBackgroundScan;
                _watcher = null;
                CancelActiveScanTimeoutLocked();
                IsScanning = false;
                IsBackgroundScanning = false;
                _isBackgroundScan = false;
                _isActiveProbeScan = false;

                if (args.Error != BluetoothError.Success)
                {
                    if (!wasBackground)
                    {
                        LastError = $"蓝牙扫描停止: {args.Error}";
                    }
                    else if (_settings.AutoReconnect && !_userRequestedDisconnect && ConnectionState == BleConnectionState.Disconnected && !_disposed)
                    {
                        shouldRetryBackground = true;
                    }
                }
                shouldNotify = true;
            }
        }

        if (shouldRetryBackground)
        {
            ScheduleReconnectScan(15_000);
        }

        if (shouldNotify)
        {
            StateChanged?.Invoke();
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        if (_disposed) return;

        ulong addr = args.BluetoothAddress;
        short rssi = args.RawSignalStrengthInDBm;
        var adv = args.Advertisement;
        bool hasServiceUuid = adv.ServiceUuids.Contains(BleProtocol.ServiceUuid);
        string localName = adv.LocalName ?? "";
        bool hasLocalName = !string.IsNullOrWhiteSpace(localName);

        bool isKnownAddr = _seenDevices.ContainsKey(addr);
        bool isKnownTargetAddr =
            (ConnectedDeviceAddress.HasValue && ConnectedDeviceAddress.Value == addr) ||
            (_settings.LastDeviceAddress.HasValue && _settings.LastDeviceAddress.Value == addr);

        // Ignore anonymous unrelated advertisements completely to prevent _seenDevices bloat and CPU waste
        if (!hasServiceUuid && !hasLocalName && !isKnownAddr && !isKnownTargetAddr)
        {
            return;
        }

        var now = DateTime.UtcNow;
        bool isNewEntry = false;
        var entry = _seenDevices.GetOrAdd(addr, _ =>
        {
            isNewEntry = true;
            return new DiscoveredBleDevice
            {
                Address = addr,
                AddressType = args.BluetoothAddressType,
                FormattedAddress = FormatMacAddress(addr)
            };
        });

        if (args.BluetoothAddressType != BluetoothAddressType.Unspecified)
        {
            entry.AddressType = args.BluetoothAddressType;
        }

        bool wasTarget = entry.HasTargetService;
        short previousRssi = entry.Rssi;
        string previousName = entry.Name;

        entry.Rssi = rssi;
        entry.LastSeen = now;

        if (hasLocalName)
        {
            entry.Name = localName;
        }

        if (hasServiceUuid)
        {
            entry.HasTargetService = true;
        }

        PruneSeenDevicesIfNeeded(now, force: false);

        bool matchesConnectedName = !string.IsNullOrWhiteSpace(ConnectedDeviceName) &&
            hasLocalName &&
            string.Equals(localName, ConnectedDeviceName, StringComparison.OrdinalIgnoreCase);

        if (entry.HasTargetService || isKnownTargetAddr || matchesConnectedName)
        {
            TargetRssiObserved?.Invoke(addr, entry.Name, entry.Rssi);
        }

        if (!entry.HasTargetService) return;

        bool meaningfulChange = isNewEntry ||
            !wasTarget ||
            !string.Equals(previousName, entry.Name, StringComparison.Ordinal) ||
            Math.Abs(previousRssi - rssi) >= 3;

        if (meaningfulChange)
        {
            NotifyDevicesUpdatedThrottled();
        }

        if (!_settings.AutoReconnect ||
            _userRequestedDisconnect ||
            ConnectionState != BleConnectionState.Disconnected)
        {
            return;
        }

        bool hasResolvedName = !string.IsNullOrWhiteSpace(entry.Name) && entry.Name != "未知设备";
        bool matchesLastMac = _settings.LastDeviceAddress.HasValue && _settings.LastDeviceAddress.Value == addr;
        bool matchesLastName = !string.IsNullOrWhiteSpace(_settings.LastDeviceName) &&
            hasResolvedName &&
            string.Equals(entry.Name, _settings.LastDeviceName, StringComparison.OrdinalIgnoreCase);

        if (!matchesLastMac && !matchesLastName)
        {
            // Passive filtered scan received our ServiceUuid from an unfamiliar MAC (e.g. Android RPA MAC rotation);
            // briefly probe with Active scan to fetch ScanResponse LocalName so name-based reconnect can trigger.
            if (_isBackgroundScan &&
                !_isActiveProbeScan &&
                !hasResolvedName &&
                !string.IsNullOrWhiteSpace(_settings.LastDeviceName))
            {
                TryStartBriefActiveProbeScan();
            }
            return;
        }

        if ((now - _lastAutoConnectAttemptUtc).TotalSeconds < 3.0) return;
        if (Interlocked.CompareExchange(ref _autoConnectInFlight, 1, 0) != 0) return;

        _lastAutoConnectAttemptUtc = now;
        string targetName = entry.DisplayTitle;
        _ = Task.Run(async () =>
        {
            try
            {
                await ConnectAsync(addr, targetName, isAutoReconnect: true).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _autoConnectInFlight, 0);
            }
        });
    }

    private void NotifyDevicesUpdatedThrottled()
    {
        if (_disposed) return;

        long nowTick = Environment.TickCount64;
        long lastTick = Interlocked.Read(ref _lastDevicesUpdatedTick);
        long elapsed = nowTick - lastTick;

        if (elapsed >= DevicesUpdatedThrottleMs)
        {
            if (Interlocked.CompareExchange(ref _lastDevicesUpdatedTick, nowTick, lastTick) == lastTick)
            {
                Interlocked.Exchange(ref _devicesUpdatePending, 0);
                DevicesUpdated?.Invoke();
                return;
            }
        }

        if (Interlocked.CompareExchange(ref _devicesUpdatePending, 1, 0) == 0)
        {
            int delayMs = (int)Math.Clamp(DevicesUpdatedThrottleMs - elapsed, 50, DevicesUpdatedThrottleMs);
            try
            {
                _devicesUpdatedTimer.Change(delayMs, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                // Ignore during shutdown
            }
        }
    }

    private void OnDevicesUpdatedTimerTick(object? state)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _devicesUpdatePending, 0) == 0) return;

        Interlocked.Exchange(ref _lastDevicesUpdatedTick, Environment.TickCount64);
        DevicesUpdated?.Invoke();
    }

    private void PruneSeenDevicesIfNeeded(DateTime nowUtc, bool force)
    {
        long nowTick = Environment.TickCount64;
        long lastTick = Interlocked.Read(ref _lastSeenPruneTick);
        bool intervalElapsed = (nowTick - lastTick) >= SeenDevicesPruneIntervalSeconds * 1000L;
        bool countExceeded = _seenDevices.Count > SeenDevicesPruneCountThreshold;

        if (!force && !intervalElapsed && !countExceeded) return;
        if (Interlocked.CompareExchange(ref _pruneInFlight, 1, 0) != 0) return;

        try
        {
            Interlocked.Exchange(ref _lastSeenPruneTick, nowTick);

            ulong? activeAddr = ConnectionState != BleConnectionState.Disconnected ? ConnectedDeviceAddress : null;
            foreach (var kv in _seenDevices)
            {
                if (activeAddr.HasValue && kv.Key == activeAddr.Value)
                    continue;

                double ageSec = (nowUtc - kv.Value.LastSeen).TotalSeconds;
                if (ageSec > SeenDevicesMaxAgeSeconds ||
                    (!kv.Value.HasTargetService && ageSec > NonTargetMaxAgeSeconds))
                {
                    _seenDevices.TryRemove(kv.Key, out _);
                }
            }

            if (_seenDevices.Count > SeenDevicesMaxEntries)
            {
                int toRemove = _seenDevices.Count - SeenDevicesMaxEntries;
                var victims = _seenDevices
                    .Where(kv => !activeAddr.HasValue || kv.Key != activeAddr.Value)
                    .OrderBy(kv => kv.Value.HasTargetService)
                    .ThenBy(kv => kv.Value.LastSeen)
                    .Take(toRemove)
                    .Select(kv => kv.Key)
                    .ToList();

                foreach (ulong key in victims)
                {
                    _seenDevices.TryRemove(key, out _);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pruneInFlight, 0);
        }
    }

    public Task ConnectAsync(ulong address, string? displayName = null) =>
        ConnectAsync(address, displayName, isAutoReconnect: false);

    private async Task<bool> ConnectAsync(ulong address, string? displayName, bool isAutoReconnect)
    {
        if (_disposed) return false;
        if (!isAutoReconnect)
        {
            _userRequestedDisconnect = false;
            Interlocked.Exchange(ref _consecutiveAutoReconnectFailures, 0);
        }
        else if (_userRequestedDisconnect)
        {
            return false;
        }

        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ConnectionState == BleConnectionState.Connected && ConnectedDeviceAddress == address)
                return true;

            await DisconnectInternalAsync(skipRemoteUnsubscribe: true).ConfigureAwait(false);

            ConnectionState = BleConnectionState.Connecting;
            ConnectedDeviceAddress = address;
            ConnectedDeviceName = !string.IsNullOrWhiteSpace(displayName)
                ? displayName
                : (_seenDevices.TryGetValue(address, out var seen) ? seen.DisplayTitle : FormatMacAddress(address));
            LastError = "";
            StateChanged?.Invoke();
            Log($"正在连接 {ConnectedDeviceName}...");

            // Stop active scanning during connection handshake to avoid 2.4GHz radio contention
            StopScan();

            BluetoothAddressType? knownAddrType = _seenDevices.TryGetValue(address, out var knownDev) &&
                knownDev.AddressType != BluetoothAddressType.Unspecified
                ? knownDev.AddressType
                : null;

            BluetoothLEDevice? dev = null;
            if (knownAddrType.HasValue)
            {
                try
                {
                    dev = await BluetoothLEDevice.FromBluetoothAddressAsync(address, knownAddrType.Value)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(8))
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log($"FromBluetoothAddressAsync({knownAddrType.Value}) 失败，回退默认模式: {ex.Message}");
                }
            }
            dev ??= await BluetoothLEDevice.FromBluetoothAddressAsync(address)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(8))
                .ConfigureAwait(false);
            if (dev is null)
            {
                throw new InvalidOperationException("无法创建 BluetoothLEDevice 实例");
            }
            _device = dev;
            _device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;

            try
            {
                _gattSession = await GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                if (_gattSession is not null)
                {
                    _gattSession.MaintainConnection = true;
                    _gattSession.SessionStatusChanged += OnGattSessionStatusChanged;
                }
            }
            catch
            {
                // Non-fatal if GattSession fails
            }

            if (!string.IsNullOrWhiteSpace(dev.Name))
            {
                ConnectedDeviceName = dev.Name;
                if (_seenDevices.TryGetValue(address, out var cachedEntry))
                {
                    cachedEntry.Name = dev.Name;
                }
            }

            GattDeviceServicesResult? servicesResult = null;
            try
            {
                servicesResult = await dev.GetGattServicesForUuidAsync(
                        BleProtocol.ServiceUuid,
                        BluetoothCacheMode.Uncached)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(9))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Uncached GATT 服务发现异常 (0x{ex.HResult:X8}): {ex.Message}，尝试回退 Cached 模式");
            }

            if (servicesResult is null ||
                servicesResult.Status != GattCommunicationStatus.Success ||
                servicesResult.Services.Count == 0)
            {
                Log($"Uncached GATT 服务未就绪 ({servicesResult?.Status.ToString() ?? "Exception"})，尝试 Cached 服务发现");
                servicesResult = await dev.GetGattServicesForUuidAsync(
                        BleProtocol.ServiceUuid,
                        BluetoothCacheMode.Cached)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(6))
                    .ConfigureAwait(false);
            }

            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                throw new InvalidOperationException($"未找到热点 GATT 服务 ({servicesResult.Status})");
            }

            _service = servicesResult.Services[0];

            try
            {
                var openStatus = await _service.OpenAsync(GattSharingMode.SharedReadAndWrite)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(4))
                    .ConfigureAwait(false);
                if (openStatus != GattOpenStatus.Success && openStatus != GattOpenStatus.AlreadyOpened)
                {
                    Log($"GATT 服务共享打开状态: {openStatus}");
                }
            }
            catch (Exception ex)
            {
                Log($"GATT 服务 OpenAsync 提示: {ex.Message}");
            }

            // Single-sweep characteristic discovery with Cached fallback:
            // On Windows 11 with Intel BT + paired Android/Huawei phones, Uncached characteristic discovery
            // frequently throws COMException (0x80070016) or returns AccessDenied while Cached succeeds.
            GattCharacteristicsResult? allCharsResult = null;
            try
            {
                allCharsResult = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(8))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Uncached 特征值发现异常 (0x{ex.HResult:X8}): {ex.Message}，回退 Cached 模式");
            }

            if (allCharsResult is null ||
                allCharsResult.Status != GattCommunicationStatus.Success ||
                allCharsResult.Characteristics.Count == 0)
            {
                Log($"Uncached 特征值列表未成功 ({allCharsResult?.Status.ToString() ?? "Exception"})，回退 Cached 特征值发现");
                allCharsResult = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Cached)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(6))
                    .ConfigureAwait(false);
            }

            if (allCharsResult.Status != GattCommunicationStatus.Success || allCharsResult.Characteristics.Count == 0)
            {
                throw new InvalidOperationException($"GATT 特征列表读取失败 ({allCharsResult.Status})");
            }

            foreach (var ch in allCharsResult.Characteristics)
            {
                if (ch.Uuid == BleProtocol.StatusCharUuid) _statusChar = ch;
                else if (ch.Uuid == BleProtocol.CommandCharUuid) _commandChar = ch;
                else if (ch.Uuid == BleProtocol.CallCharUuid) _callChar = ch;
                else if (ch.Uuid == BleProtocol.EventUpCharUuid) _eventUpChar = ch;
                else if (ch.Uuid == BleProtocol.EventDownCharUuid) _eventDownChar = ch;
            }

            if (_statusChar is null || _commandChar is null)
            {
                throw new InvalidOperationException("核心 GATT 特征值不完整");
            }

            if (_eventUpChar is null || _eventDownChar is null)
            {
                Log($"提示：仅发现 {allCharsResult.Characteristics.Count} 个特征值（缺少互联事件通道），如已升级手机端可取消蓝牙配对后重连以刷新 Windows GATT 缓存");
            }

            _statusChar.ValueChanged += OnStatusCharacteristicValueChanged;
            var cccdStatus = await _statusChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            if (cccdStatus != GattCommunicationStatus.Success)
            {
                Log($"订阅状态通知警告: {cccdStatus}");
            }

            var readResult = await _statusChar.ReadValueAsync(BluetoothCacheMode.Uncached)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            if (readResult.Status != GattCommunicationStatus.Success)
            {
                await Task.Delay(300).ConfigureAwait(false);
                readResult = await _statusChar.ReadValueAsync(BluetoothCacheMode.Uncached)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            if (readResult.Status == GattCommunicationStatus.Success)
            {
                _lastStatusActivityUtc = DateTime.UtcNow;
                ApplyStatusBuffer(readResult.Value);
            }

            if (_callChar is not null)
            {
                _callChar.ValueChanged += OnCallCharacteristicValueChanged;
                try
                {
                    await _callChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.Notify)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(4))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Non-fatal
                }
            }

            if (_eventUpChar is not null)
            {
                _eventUpChar.ValueChanged += OnEventUpCharacteristicValueChanged;
                try
                {
                    await _eventUpChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.Notify)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(4))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Non-fatal
                }
            }

            ConnectionState = BleConnectionState.Connected;
            Interlocked.Exchange(ref _consecutiveAutoReconnectFailures, 0);
            CancelScheduledReconnectScan();
            _lastStatusActivityUtc = DateTime.UtcNow;
            _settings.LastDeviceAddress = address;
            _settings.LastDeviceName = ConnectedDeviceName;
            _settings.Save();

            StartStatusKeepAlive();
            Log($"已连接 {ConnectedDeviceName}");
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            if (!isAutoReconnect)
            {
                LastError = ex.Message;
            }
            Log($"连接失败 ({ex.GetType().Name} 0x{ex.HResult:X8}): {ex.Message}");
            await DisconnectInternalAsync(skipRemoteUnsubscribe: true).ConfigureAwait(false);
            if (_settings.AutoReconnect && !_userRequestedDisconnect && !_disposed)
            {
                int delayMs;
                if (isAutoReconnect)
                {
                    int attempt = Interlocked.Increment(ref _consecutiveAutoReconnectFailures);
                    int idx = Math.Clamp(attempt - 1, 0, AutoReconnectBackoffMs.Length - 1);
                    delayMs = AutoReconnectBackoffMs[idx];
                }
                else
                {
                    Interlocked.Exchange(ref _consecutiveAutoReconnectFailures, 0);
                    delayMs = 1500;
                }
                ScheduleReconnectScan(delayMs);
            }
            return false;
        }
        finally
        {
            try
            {
                _connectLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposed during shutdown
            }
        }
    }

    public async Task DisconnectAsync()
    {
        _userRequestedDisconnect = true;
        StopScan();
        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectInternalAsync(skipRemoteUnsubscribe: false).ConfigureAwait(false);
            Log("已断开蓝牙连接");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task DisconnectInternalAsync(bool skipRemoteUnsubscribe)
    {
        StopStatusKeepAlive();

        bool canWriteRemote = !skipRemoteUnsubscribe &&
            _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;

        if (_statusChar is not null)
        {
            _statusChar.ValueChanged -= OnStatusCharacteristicValueChanged;
            if (canWriteRemote)
            {
                try
                {
                    await _statusChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(700))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
            _statusChar = null;
        }

        if (_callChar is not null)
        {
            _callChar.ValueChanged -= OnCallCharacteristicValueChanged;
            if (canWriteRemote)
            {
                try
                {
                    await _callChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(700))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
            _callChar = null;
        }

        if (_eventUpChar is not null)
        {
            _eventUpChar.ValueChanged -= OnEventUpCharacteristicValueChanged;
            if (canWriteRemote)
            {
                try
                {
                    await _eventUpChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(700))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
            _eventUpChar = null;
        }

        _eventDownChar = null;
        _commandChar = null;
        _service?.Dispose();
        _service = null;

        if (_gattSession is not null)
        {
            _gattSession.SessionStatusChanged -= OnGattSessionStatusChanged;
            _gattSession.Dispose();
            _gattSession = null;
        }

        if (_device is not null)
        {
            _device.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
            _device.Dispose();
            _device = null;
        }

        ConnectionState = BleConnectionState.Disconnected;
        ConnectedDeviceAddress = null;
        CurrentStatus = new HotspotStatus();
        CurrentCall = new CallInfo();
        CallStateChanged?.Invoke(CurrentCall);
        StateChanged?.Invoke();
    }

    private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected &&
            ConnectionState == BleConnectionState.Connected)
        {
            TriggerUnexpectedDisconnect("设备连接断开");
        }
    }

    private void OnGattSessionStatusChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        if (args.Status == GattSessionStatus.Closed &&
            ConnectionState == BleConnectionState.Connected)
        {
            TriggerUnexpectedDisconnect($"GATT 会话已关闭 ({args.Error})");
        }
    }

    private void TriggerUnexpectedDisconnect(string reason)
    {
        if (_disposed || _userRequestedDisconnect) return;
        if (Interlocked.CompareExchange(ref _disconnectHandling, 1, 0) != 0) return;

        Log(reason);
        _ = Task.Run(async () =>
        {
            try
            {
                ulong? lastAddr = _settings.LastDeviceAddress;
                string lastName = _settings.LastDeviceName;

                await _connectLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (ConnectionState == BleConnectionState.Connected)
                    {
                        // Instant dead-link cleanup (0ms, no hanging CCCD writes over dead link)
                        await DisconnectInternalAsync(skipRemoteUnsubscribe: true).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _connectLock.Release();
                }

                if (_settings.AutoReconnect && !_userRequestedDisconnect && !_disposed)
                {
                    await Task.Delay(800).ConfigureAwait(false);
                    if (ConnectionState != BleConnectionState.Disconnected || _disposed || _userRequestedDisconnect)
                        return;

                    // Fast path: try direct link-layer reconnect to known address before passive scan
                    bool attemptedDirectReconnect = false;
                    bool reconnected = false;
                    if (lastAddr.HasValue && Interlocked.CompareExchange(ref _autoConnectInFlight, 1, 0) == 0)
                    {
                        attemptedDirectReconnect = true;
                        try
                        {
                            _lastAutoConnectAttemptUtc = DateTime.UtcNow;
                            reconnected = await ConnectAsync(lastAddr.Value, lastName, isAutoReconnect: true)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _autoConnectInFlight, 0);
                        }
                    }

                    // If direct reconnect wasn't attempted (no known address or already in flight),
                    // start low-power passive background reconnect scan directly.
                    // Note: when attemptedDirectReconnect failed, ConnectAsync already scheduled backoff scan.
                    if (!reconnected &&
                        !attemptedDirectReconnect &&
                        ConnectionState == BleConnectionState.Disconnected &&
                        !_disposed &&
                        !_userRequestedDisconnect)
                    {
                        StartBackgroundReconnectScan();
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _disconnectHandling, 0);
            }
        });
    }

    private void CancelScheduledReconnectScan()
    {
        var cts = Interlocked.Exchange(ref _reconnectScanCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch
            {
                // Ignore
            }
        }
    }

    private void ScheduleReconnectScan(int delayMs)
    {
        if (_disposed || _userRequestedDisconnect || !_settings.AutoReconnect) return;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _reconnectScanCts, cts);
        if (prev is not null)
        {
            try
            {
                prev.Cancel();
                prev.Dispose();
            }
            catch
            {
                // Ignore
            }
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested &&
                    !_disposed &&
                    !_userRequestedDisconnect &&
                    _settings.AutoReconnect &&
                    ConnectionState == BleConnectionState.Disconnected &&
                    !IsScanning)
                {
                    StartBackgroundReconnectScan();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled intentionally
            }
        }, token);
    }

    /// <summary>
    /// Low-overhead link health check &amp; keep-alive:
    /// Relies on GATT Notifications and issues a bounded-timeout Read every 18s of idle
    /// to prevent Windows USB Bluetooth selective suspend / idle supervision drop.
    /// </summary>
    private void StartStatusKeepAlive()
    {
        StopStatusKeepAlive();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            int consecutiveFailures = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(6000, token).ConfigureAwait(false);
                    var ch = _statusChar;
                    if (ch is null || ConnectionState != BleConnectionState.Connected)
                        continue;

                    if ((DateTime.UtcNow - _lastStatusActivityUtc).TotalSeconds < 18.0)
                    {
                        consecutiveFailures = 0;
                        continue;
                    }

                    var res = await ch.ReadValueAsync(BluetoothCacheMode.Uncached)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(5), token)
                        .ConfigureAwait(false);

                    if (res.Status == GattCommunicationStatus.Success)
                    {
                        consecutiveFailures = 0;
                        _lastStatusActivityUtc = DateTime.UtcNow;
                        var decoded = BleProtocol.DecodeStatus(res.Value.ToArray());
                        if (decoded is not null && decoded != CurrentStatus)
                        {
                            CurrentStatus = decoded;
                            StateChanged?.Invoke();
                        }
                    }
                    else
                    {
                        consecutiveFailures++;
                        if (consecutiveFailures >= 3)
                        {
                            TriggerUnexpectedDisconnect($"GATT 心跳无响应 ({res.Status})");
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= 3)
                    {
                        TriggerUnexpectedDisconnect("GATT 心跳超时");
                        break;
                    }
                }
            }
        }, token);
    }

    private void StopStatusKeepAlive()
    {
        try
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
        }
        catch
        {
            // Ignore
        }
        _pollCts = null;
    }

    private void OnStatusCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        _lastStatusActivityUtc = DateTime.UtcNow;
        if (ApplyStatusBuffer(args.CharacteristicValue))
        {
            StateChanged?.Invoke();
        }
    }

    private void OnCallCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        _lastStatusActivityUtc = DateTime.UtcNow;
        var bytes = args.CharacteristicValue.ToArray();
        var decoded = BleProtocol.DecodeCallInfo(bytes);
        if (decoded is not null)
        {
            CurrentCall = decoded;
            CallStateChanged?.Invoke(decoded);
        }
    }

    private void OnEventUpCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        _lastStatusActivityUtc = DateTime.UtcNow;
        var json = _frameCodec.FeedChunk(args.CharacteristicValue.ToArray());
        if (!string.IsNullOrWhiteSpace(json))
        {
            EventJsonReceived?.Invoke(json);
        }
    }

    public async Task<bool> SendEventJsonAsync(string json)
    {
        if (ConnectionState != BleConnectionState.Connected || _eventDownChar is null)
            return false;

        await _eventWriteLock.WaitAsync().ConfigureAwait(false);
        try
        {
            int maxPdu = _gattSession is not null ? Math.Clamp((int)_gattSession.MaxPduSize - 3, 20, 200) : 20;
            var chunks = _frameCodec.Encode(json, maxPdu);
            if (chunks.Count == 0) return false;

            var writeOption = _eventDownChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write)
                ? GattWriteOption.WriteWithResponse
                : GattWriteOption.WriteWithoutResponse;

            foreach (var chunk in chunks)
            {
                using var writer = new DataWriter();
                writer.WriteBytes(chunk);
                var res = await _eventDownChar.WriteValueAsync(writer.DetachBuffer(), writeOption)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                if (res != GattCommunicationStatus.Success)
                {
                    LastError = $"互联事件发送失败: {res}";
                    Log(LastError);
                    return false;
                }
                if (chunks.Count > 1)
                {
                    await Task.Delay(20).ConfigureAwait(false);
                }
            }
            _lastStatusActivityUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"互联事件异常: {ex.Message}";
            Log(LastError);
            return false;
        }
        finally
        {
            _eventWriteLock.Release();
        }
    }

    private bool ApplyStatusBuffer(IBuffer buffer)
    {
        var bytes = buffer.ToArray();
        var decoded = BleProtocol.DecodeStatus(bytes);
        if (decoded is not null && decoded != CurrentStatus)
        {
            CurrentStatus = decoded;
            return true;
        }
        return false;
    }

    public async Task<bool> SendCommandAsync(BleCommand command)
    {
        if (ConnectionState != BleConnectionState.Connected || _commandChar is null)
            return false;

        try
        {
            using var writer = new DataWriter();
            writer.WriteByte((byte)command);
            var writeOption = _commandChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            var status = await _commandChar.WriteValueAsync(writer.DetachBuffer(), writeOption)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            if (status != GattCommunicationStatus.Success)
            {
                LastError = $"指令发送失败: {status}";
                Log(LastError);
                StateChanged?.Invoke();
                return false;
            }
            _lastStatusActivityUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"指令异常: {ex.Message}";
            Log(LastError);
            StateChanged?.Invoke();
            return false;
        }
    }

    private void Log(string message) => MessageLogged?.Invoke(message);

    public static string FormatMacAddress(ulong address)
    {
        var bytes = BitConverter.GetBytes(address);
        return $"{bytes[5]:X2}:{bytes[4]:X2}:{bytes[3]:X2}:{bytes[2]:X2}:{bytes[1]:X2}:{bytes[0]:X2}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancelScheduledReconnectScan();
        StopScan();
        StopStatusKeepAlive();

        try
        {
            _devicesUpdatedTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _devicesUpdatedTimer.Dispose();
        }
        catch
        {
            // Ignore
        }

        // Run cleanup on a ThreadPool thread with bounded timeout to avoid UI-thread deadlock on exit
        try
        {
            Task.Run(() => DisconnectInternalAsync(skipRemoteUnsubscribe: true))
                .Wait(TimeSpan.FromMilliseconds(1500));
        }
        catch
        {
            // Ignore shutdown timeouts/errors
        }

        try { _connectLock.Dispose(); } catch { }
        try { _eventWriteLock.Dispose(); } catch { }
    }
}
