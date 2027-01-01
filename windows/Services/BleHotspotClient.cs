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

    private sealed class PhoneConnectionSession
    {
        public required ulong Address { get; init; }
        public string DisplayName { get; set; } = "";
        public BluetoothLEDevice? Device { get; set; }
        public GattSession? GattSession { get; set; }
        public GattDeviceService? Service { get; set; }
        public GattCharacteristic? StatusChar { get; set; }
        public GattCharacteristic? CommandChar { get; set; }
        public GattCharacteristic? CallChar { get; set; }
        public GattCharacteristic? EventUpChar { get; set; }
        public GattCharacteristic? EventDownChar { get; set; }
        public BleFrameCodec FrameCodec { get; } = new();
        public SemaphoreSlim EventWriteLock { get; } = new(1, 1);
        public CancellationTokenSource? PollCts { get; set; }
        public DateTime LastStatusActivityUtc { get; set; } = DateTime.UtcNow;
        public HotspotStatus Status { get; set; } = new();
        public CallInfo Call { get; set; } = new();
        public int DisconnectHandling;
        public volatile bool Closed;
        public Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>? StatusHandler;
        public Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>? CallHandler;
        public Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>? EventUpHandler;
        public Windows.Foundation.TypedEventHandler<BluetoothLEDevice, object>? ConnectionStatusHandler;
        public Windows.Foundation.TypedEventHandler<GattSession, GattSessionStatusChangedEventArgs>? SessionStatusHandler;
    }

    private readonly AppSettings _settings;
    private readonly ConcurrentDictionary<ulong, DiscoveredBleDevice> _seenDevices = new();
    private readonly ConcurrentDictionary<ulong, PhoneConnectionSession> _sessions = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _scanLock = new();
    private readonly System.Threading.Timer _devicesUpdatedTimer;

    private BluetoothLEAdvertisementWatcher? _watcher;
    private ulong? _primaryAddress;
    private ulong? _connectingAddress;
    private string _connectingName = "";
    private CancellationTokenSource? _activeScanTimeoutCts;
    private CancellationTokenSource? _reconnectScanCts;

    private int _autoConnectInFlight;
    private int _consecutiveAutoReconnectFailures;
    private int _devicesUpdatePending;
    private int _pruneInFlight;
    private long _lastDevicesUpdatedTick;
    private long _lastSeenPruneTick;
    private DateTime _lastAutoConnectAttemptUtc = DateTime.MinValue;
    private DateTime _lastActiveProbeUtc = DateTime.MinValue;
    private bool _isBackgroundScan;
    private bool _isActiveProbeScan;
    private bool _userRequestedDisconnect;
    private volatile bool _disposed;

    public event Action? StateChanged;
    public event Action? DevicesUpdated;
    public event Action<CallInfo>? CallStateChanged;
    public event Action<string>? EventJsonReceived;
    public event Action<ulong, string, CallInfo>? DeviceCallStateChanged;
    public event Action<ulong, string, string>? DeviceEventJsonReceived;
    public event Action<ulong, string, HotspotStatus>? DeviceStatusChanged;
    public event Action<ulong>? DeviceDisconnected;
    public event Action<ulong, string, short>? TargetRssiObserved;
    public event Action<string>? MessageLogged;

    public int ConnectedDeviceCount => _sessions.Count;

    public BleConnectionState ConnectionState
    {
        get
        {
            if (!_sessions.IsEmpty) return BleConnectionState.Connected;
            if (_connectingAddress.HasValue) return BleConnectionState.Connecting;
            return BleConnectionState.Disconnected;
        }
    }

    public HotspotStatus CurrentStatus => GetPrimarySession()?.Status ?? new HotspotStatus();
    public CallInfo CurrentCall => GetPrimarySession()?.Call ?? new CallInfo();

    public string ConnectedDeviceName
    {
        get
        {
            var primary = GetPrimarySession();
            if (primary is not null) return primary.DisplayName;
            if (_connectingAddress.HasValue) return _connectingName;
            return "";
        }
    }

    public ulong? ConnectedDeviceAddress => GetPrimarySession()?.Address ?? _connectingAddress;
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

    private PhoneConnectionSession? GetPrimarySession()
    {
        ulong? addr = _primaryAddress;
        if (addr.HasValue && _sessions.TryGetValue(addr.Value, out var session))
        {
            return session;
        }
        return _sessions.Values.FirstOrDefault();
    }

    private PhoneConnectionSession? ResolveSession(ulong? targetAddress)
    {
        if (targetAddress.HasValue)
        {
            return _sessions.TryGetValue(targetAddress.Value, out var target) ? target : null;
        }
        return GetPrimarySession();
    }

    public IReadOnlyList<(ulong Address, string Name, HotspotStatus Status)> GetConnectedDevicesSnapshot()
    {
        return _sessions.Values
            .Select(s => (s.Address, s.DisplayName, s.Status))
            .ToList();
    }

    private bool HasReconnectTarget() =>
        _settings.LastDeviceAddress.HasValue || !string.IsNullOrWhiteSpace(_settings.LastDeviceName);

    public IReadOnlyList<DiscoveredBleDevice> GetTargetDevices()
    {
        var now = DateTime.UtcNow;
        PruneSeenDevicesIfNeeded(now, force: false);
        var cutoff = now.AddSeconds(-45);
        ulong? connectingAddr = _connectingAddress;
        string connectingName = _connectingName;
        ulong? lastAddr = _settings.LastDeviceAddress;
        string lastName = _settings.LastDeviceName;

        var results = new List<DiscoveredBleDevice>();
        var includedAddresses = new HashSet<ulong>();

        foreach (var d in _seenDevices.Values)
        {
            bool isConnected = _sessions.TryGetValue(d.Address, out var session);
            bool isConnecting = !isConnected && connectingAddr.HasValue && d.Address == connectingAddr.Value;
            bool isActive = isConnected || isConnecting;
            bool isRecentTarget = d.HasTargetService && d.LastSeen >= cutoff;
            if (!isActive && !isRecentTarget)
                continue;

            string resolvedName = d.Name;
            if (isConnected &&
                (string.IsNullOrWhiteSpace(resolvedName) || resolvedName == "未知设备") &&
                !string.IsNullOrWhiteSpace(session!.DisplayName))
            {
                resolvedName = session.DisplayName;
            }
            else if (isConnecting &&
                     (string.IsNullOrWhiteSpace(resolvedName) || resolvedName == "未知设备") &&
                     !string.IsNullOrWhiteSpace(connectingName))
            {
                resolvedName = connectingName;
            }

            bool hasRecentRssi = isActive
                ? (d.Rssi != 0 && d.LastSeen >= cutoff)
                : d.Rssi != 0;

            bool isLastPaired = (lastAddr.HasValue && d.Address == lastAddr.Value) ||
                (!string.IsNullOrWhiteSpace(lastName) &&
                 !string.IsNullOrWhiteSpace(resolvedName) &&
                 resolvedName != "未知设备" &&
                 string.Equals(resolvedName, lastName, StringComparison.OrdinalIgnoreCase));

            var itemState = isConnected
                ? BleConnectionState.Connected
                : (isConnecting ? BleConnectionState.Connecting : BleConnectionState.Disconnected);

            includedAddresses.Add(d.Address);
            results.Add(new DiscoveredBleDevice
            {
                Address = d.Address,
                FormattedAddress = d.FormattedAddress,
                Name = resolvedName,
                Rssi = d.Rssi,
                HasTargetService = d.HasTargetService || isActive,
                LastSeen = d.LastSeen,
                ItemConnectionState = itemState,
                IsLastPaired = isLastPaired,
                HasRecentRssi = hasRecentRssi
            });
        }

        foreach (var session in _sessions.Values)
        {
            if (includedAddresses.Contains(session.Address)) continue;
            includedAddresses.Add(session.Address);
            results.Add(new DiscoveredBleDevice
            {
                Address = session.Address,
                FormattedAddress = FormatMacAddress(session.Address),
                Name = string.IsNullOrWhiteSpace(session.DisplayName) ? "已连接手机" : session.DisplayName,
                HasTargetService = true,
                LastSeen = now,
                ItemConnectionState = BleConnectionState.Connected,
                IsLastPaired = lastAddr.HasValue && session.Address == lastAddr.Value,
                HasRecentRssi = false
            });
        }

        if (connectingAddr.HasValue && !includedAddresses.Contains(connectingAddr.Value))
        {
            results.Add(new DiscoveredBleDevice
            {
                Address = connectingAddr.Value,
                FormattedAddress = FormatMacAddress(connectingAddr.Value),
                Name = string.IsNullOrWhiteSpace(connectingName) ? "正在连接手机" : connectingName,
                HasTargetService = true,
                LastSeen = now,
                ItemConnectionState = BleConnectionState.Connecting,
                IsLastPaired = lastAddr.HasValue && connectingAddr.Value == lastAddr.Value,
                HasRecentRssi = false
            });
        }

        return results
            .OrderByDescending(d => d.ItemConnectionState != BleConnectionState.Disconnected)
            .ThenByDescending(d => d.IsLastPaired)
            .ThenByDescending(d => d.HasRecentRssi ? d.Rssi : short.MinValue)
            .ToList();
    }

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

    public void StartBackgroundReconnectScan()
    {
        if (_disposed || !_settings.AutoReconnect || _userRequestedDisconnect) return;
        if (!_sessions.IsEmpty || _connectingAddress.HasValue || !HasReconnectTarget()) return;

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

    private void TryStartBriefActiveProbeScan()
    {
        if (_disposed || !_settings.AutoReconnect || _userRequestedDisconnect) return;
        if (!_sessions.IsEmpty || _connectingAddress.HasValue) return;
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
                 _sessions.IsEmpty &&
                 !_connectingAddress.HasValue &&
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
                    _sessions.IsEmpty &&
                    !_connectingAddress.HasValue &&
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
                    else if (_settings.AutoReconnect && !_userRequestedDisconnect && _sessions.IsEmpty && !_disposed)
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
            _sessions.ContainsKey(addr) ||
            (_settings.LastDeviceAddress.HasValue && _settings.LastDeviceAddress.Value == addr);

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

        bool matchesConnectedName = hasLocalName && _sessions.Values.Any(s =>
            !string.IsNullOrWhiteSpace(s.DisplayName) &&
            string.Equals(localName, s.DisplayName, StringComparison.OrdinalIgnoreCase));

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
            !_sessions.IsEmpty ||
            _connectingAddress.HasValue)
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

            foreach (var kv in _seenDevices)
            {
                if (_sessions.ContainsKey(kv.Key) || _connectingAddress == kv.Key)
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
                    .Where(kv => !_sessions.ContainsKey(kv.Key) && _connectingAddress != kv.Key)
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
        PhoneConnectionSession? session = null;
        try
        {
            if (_sessions.ContainsKey(address))
            {
                _primaryAddress = address;
                StateChanged?.Invoke();
                return true;
            }

            // Multi-device support: do NOT disconnect other already-connected phones!
            string resolvedName = !string.IsNullOrWhiteSpace(displayName)
                ? displayName
                : (_seenDevices.TryGetValue(address, out var seen) ? seen.DisplayTitle : FormatMacAddress(address));

            session = new PhoneConnectionSession
            {
                Address = address,
                DisplayName = resolvedName
            };

            _connectingAddress = address;
            _connectingName = resolvedName;
            LastError = "";
            StateChanged?.Invoke();
            Log($"正在连接 {resolvedName}...");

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
            session.Device = dev;
            var capturedSession = session;
            session.ConnectionStatusHandler = (sender, _) =>
            {
                if (!capturedSession.Closed && sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
                {
                    TriggerUnexpectedDisconnect(capturedSession, $"设备连接断开 ({capturedSession.DisplayName})");
                }
            };
            dev.ConnectionStatusChanged += session.ConnectionStatusHandler;

            try
            {
                var gattSession = await GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                if (gattSession is not null)
                {
                    gattSession.MaintainConnection = true;
                    session.SessionStatusHandler = (_, args) =>
                    {
                        if (!capturedSession.Closed && args.Status == GattSessionStatus.Closed)
                        {
                            TriggerUnexpectedDisconnect(capturedSession, $"GATT 会话已关闭 ({capturedSession.DisplayName}: {args.Error})");
                        }
                    };
                    gattSession.SessionStatusChanged += session.SessionStatusHandler;
                    session.GattSession = gattSession;
                }
            }
            catch
            {
                // Non-fatal if GattSession fails
            }

            if (!string.IsNullOrWhiteSpace(dev.Name))
            {
                session.DisplayName = dev.Name;
                _connectingName = dev.Name;
                if (_seenDevices.TryGetValue(address, out var cachedEntry))
                {
                    cachedEntry.Name = dev.Name;
                }
            }

            // Preserve Uncached -> Cached fallback for Windows 11 + Intel BT + paired phones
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

            session.Service = servicesResult.Services[0];

            try
            {
                var openStatus = await session.Service.OpenAsync(GattSharingMode.SharedReadAndWrite)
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
                allCharsResult = await session.Service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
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
                allCharsResult = await session.Service.GetCharacteristicsAsync(BluetoothCacheMode.Cached)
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
                if (ch.Uuid == BleProtocol.StatusCharUuid) session.StatusChar = ch;
                else if (ch.Uuid == BleProtocol.CommandCharUuid) session.CommandChar = ch;
                else if (ch.Uuid == BleProtocol.CallCharUuid) session.CallChar = ch;
                else if (ch.Uuid == BleProtocol.EventUpCharUuid) session.EventUpChar = ch;
                else if (ch.Uuid == BleProtocol.EventDownCharUuid) session.EventDownChar = ch;
            }

            if (session.StatusChar is null || session.CommandChar is null)
            {
                throw new InvalidOperationException("核心 GATT 特征值不完整");
            }

            if (session.EventUpChar is null || session.EventDownChar is null)
            {
                Log($"提示：仅发现 {allCharsResult.Characteristics.Count} 个特征值（缺少互联事件通道），如已升级手机端可取消蓝牙配对后重连以刷新 Windows GATT 缓存");
            }

            session.StatusHandler = (_, args) => OnSessionStatusValueChanged(capturedSession, args.CharacteristicValue);
            session.StatusChar.ValueChanged += session.StatusHandler;
            var cccdStatus = await session.StatusChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.Notify)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            if (cccdStatus != GattCommunicationStatus.Success)
            {
                Log($"订阅状态通知警告: {cccdStatus}");
            }

            var readResult = await session.StatusChar.ReadValueAsync(BluetoothCacheMode.Uncached)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            if (readResult.Status != GattCommunicationStatus.Success)
            {
                await Task.Delay(300).ConfigureAwait(false);
                readResult = await session.StatusChar.ReadValueAsync(BluetoothCacheMode.Uncached)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            if (readResult.Status == GattCommunicationStatus.Success)
            {
                session.LastStatusActivityUtc = DateTime.UtcNow;
                ApplySessionStatusBuffer(session, readResult.Value);
            }

            if (session.CallChar is not null)
            {
                session.CallHandler = (_, args) => OnSessionCallValueChanged(capturedSession, args.CharacteristicValue);
                session.CallChar.ValueChanged += session.CallHandler;
                try
                {
                    await session.CallChar.WriteClientCharacteristicConfigurationDescriptorAsync(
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

            if (session.EventUpChar is not null)
            {
                session.EventUpHandler = (_, args) => OnSessionEventUpValueChanged(capturedSession, args.CharacteristicValue);
                session.EventUpChar.ValueChanged += session.EventUpHandler;
                try
                {
                    await session.EventUpChar.WriteClientCharacteristicConfigurationDescriptorAsync(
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

            _sessions[address] = session;
            _primaryAddress = address;
            _connectingAddress = null;
            _connectingName = "";
            Interlocked.Exchange(ref _consecutiveAutoReconnectFailures, 0);
            CancelScheduledReconnectScan();
            session.LastStatusActivityUtc = DateTime.UtcNow;
            _settings.LastDeviceAddress = address;
            _settings.LastDeviceName = session.DisplayName;
            _settings.Save();

            StartStatusKeepAlive(session);
            Log($"已连接 {session.DisplayName}（当前共 {_sessions.Count} 台设备）");
            DeviceStatusChanged?.Invoke(session.Address, session.DisplayName, session.Status);
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            if (_connectingAddress == address)
            {
                _connectingAddress = null;
                _connectingName = "";
            }
            if (!isAutoReconnect)
            {
                LastError = ex.Message;
            }
            Log($"连接失败 ({ex.GetType().Name} 0x{ex.HResult:X8}): {ex.Message}");
            if (session is not null)
            {
                await DisposeSessionAsync(session, skipRemoteUnsubscribe: true).ConfigureAwait(false);
            }
            StateChanged?.Invoke();
            if (_sessions.IsEmpty && _settings.AutoReconnect && !_userRequestedDisconnect && !_disposed)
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
            var allSessions = _sessions.Values.ToList();
            _sessions.Clear();
            _primaryAddress = null;
            _connectingAddress = null;
            _connectingName = "";

            foreach (var session in allSessions)
            {
                await DisposeSessionAsync(session, skipRemoteUnsubscribe: false).ConfigureAwait(false);
                DeviceDisconnected?.Invoke(session.Address);
            }

            CallStateChanged?.Invoke(new CallInfo());
            StateChanged?.Invoke();
            Log("已断开全部蓝牙连接");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task DisconnectDeviceAsync(ulong address)
    {
        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_sessions.TryRemove(address, out var session))
            {
                if (_primaryAddress == address)
                {
                    _primaryAddress = _sessions.Keys.FirstOrDefault();
                    if (_sessions.IsEmpty) _primaryAddress = null;
                }
                await DisposeSessionAsync(session, skipRemoteUnsubscribe: false).ConfigureAwait(false);
                DeviceDisconnected?.Invoke(address);
                if (_sessions.IsEmpty)
                {
                    CallStateChanged?.Invoke(new CallInfo());
                }
                StateChanged?.Invoke();
                Log($"已断开 {session.DisplayName}");
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private static async Task DisposeSessionAsync(PhoneConnectionSession session, bool skipRemoteUnsubscribe)
    {
        session.Closed = true;
        StopStatusKeepAlive(session);

        bool canWriteRemote = !skipRemoteUnsubscribe &&
            session.Device?.ConnectionStatus == BluetoothConnectionStatus.Connected;

        if (session.StatusChar is not null)
        {
            if (session.StatusHandler is not null)
            {
                session.StatusChar.ValueChanged -= session.StatusHandler;
                session.StatusHandler = null;
            }
            if (canWriteRemote)
            {
                try
                {
                    await session.StatusChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(700))
                        .ConfigureAwait(false);
                }
                catch { }
            }
            session.StatusChar = null;
        }

        if (session.CallChar is not null)
        {
            if (session.CallHandler is not null)
            {
                session.CallChar.ValueChanged -= session.CallHandler;
                session.CallHandler = null;
            }
            if (canWriteRemote)
            {
                try
                {
                    await session.CallChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(700))
                        .ConfigureAwait(false);
                }
                catch { }
            }
            session.CallChar = null;
        }

        if (session.EventUpChar is not null)
        {
            if (session.EventUpHandler is not null)
            {
                session.EventUpChar.ValueChanged -= session.EventUpHandler;
                session.EventUpHandler = null;
            }
            if (canWriteRemote)
            {
                try
                {
                    await session.EventUpChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None)
                        .AsTask()
                        .WaitAsync(TimeSpan.FromMilliseconds(700))
                        .ConfigureAwait(false);
                }
                catch { }
            }
            session.EventUpChar = null;
        }

        session.EventDownChar = null;
        session.CommandChar = null;
        session.Service?.Dispose();
        session.Service = null;

        if (session.GattSession is not null)
        {
            if (session.SessionStatusHandler is not null)
            {
                session.GattSession.SessionStatusChanged -= session.SessionStatusHandler;
                session.SessionStatusHandler = null;
            }
            session.GattSession.Dispose();
            session.GattSession = null;
        }

        if (session.Device is not null)
        {
            if (session.ConnectionStatusHandler is not null)
            {
                session.Device.ConnectionStatusChanged -= session.ConnectionStatusHandler;
                session.ConnectionStatusHandler = null;
            }
            session.Device.Dispose();
            session.Device = null;
        }

        try { session.EventWriteLock.Dispose(); } catch { }
    }

    private void TriggerUnexpectedDisconnect(PhoneConnectionSession session, string reason)
    {
        if (_disposed || _userRequestedDisconnect) return;
        if (Interlocked.CompareExchange(ref session.DisconnectHandling, 1, 0) != 0) return;

        Log(reason);
        _ = Task.Run(async () =>
        {
            try
            {
                ulong addr = session.Address;
                string name = session.DisplayName;

                await _connectLock.WaitAsync().ConfigureAwait(false);
                bool removed;
                bool becameEmpty;
                try
                {
                    removed = _sessions.TryRemove(addr, out _);
                    if (_primaryAddress == addr)
                    {
                        _primaryAddress = _sessions.IsEmpty ? null : _sessions.Keys.First();
                    }
                    await DisposeSessionAsync(session, skipRemoteUnsubscribe: true).ConfigureAwait(false);
                    becameEmpty = _sessions.IsEmpty;
                }
                finally
                {
                    _connectLock.Release();
                }

                if (removed)
                {
                    DeviceDisconnected?.Invoke(addr);
                    if (becameEmpty)
                    {
                        CallStateChanged?.Invoke(new CallInfo());
                    }
                    StateChanged?.Invoke();
                }

                if (becameEmpty && _settings.AutoReconnect && !_userRequestedDisconnect && !_disposed)
                {
                    await Task.Delay(800).ConfigureAwait(false);
                    if (!_sessions.IsEmpty || _disposed || _userRequestedDisconnect)
                        return;

                    bool attemptedDirectReconnect = false;
                    bool reconnected = false;
                    if (Interlocked.CompareExchange(ref _autoConnectInFlight, 1, 0) == 0)
                    {
                        attemptedDirectReconnect = true;
                        try
                        {
                            _lastAutoConnectAttemptUtc = DateTime.UtcNow;
                            reconnected = await ConnectAsync(addr, name, isAutoReconnect: true)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _autoConnectInFlight, 0);
                        }
                    }

                    if (!reconnected &&
                        !attemptedDirectReconnect &&
                        _sessions.IsEmpty &&
                        !_disposed &&
                        !_userRequestedDisconnect)
                    {
                        StartBackgroundReconnectScan();
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref session.DisconnectHandling, 0);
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
            catch { }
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
            catch { }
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
                    _sessions.IsEmpty &&
                    !_connectingAddress.HasValue &&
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

    private void StartStatusKeepAlive(PhoneConnectionSession session)
    {
        StopStatusKeepAlive(session);
        var cts = new CancellationTokenSource();
        session.PollCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            int consecutiveFailures = 0;
            while (!token.IsCancellationRequested && !session.Closed)
            {
                try
                {
                    await Task.Delay(6000, token).ConfigureAwait(false);
                    var ch = session.StatusChar;
                    if (ch is null || session.Closed)
                        continue;

                    if ((DateTime.UtcNow - session.LastStatusActivityUtc).TotalSeconds < 18.0)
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
                        session.LastStatusActivityUtc = DateTime.UtcNow;
                        if (ApplySessionStatusBuffer(session, res.Value))
                        {
                            DeviceStatusChanged?.Invoke(session.Address, session.DisplayName, session.Status);
                            if (IsPrimarySession(session))
                            {
                                StateChanged?.Invoke();
                            }
                        }
                    }
                    else
                    {
                        consecutiveFailures++;
                        if (consecutiveFailures >= 3)
                        {
                            TriggerUnexpectedDisconnect(session, $"GATT 心跳无响应 ({session.DisplayName}: {res.Status})");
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
                        TriggerUnexpectedDisconnect(session, $"GATT 心跳超时 ({session.DisplayName})");
                        break;
                    }
                }
            }
        }, token);
    }

    private static void StopStatusKeepAlive(PhoneConnectionSession session)
    {
        var cts = session.PollCts;
        session.PollCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
                cts.Dispose();
            }
            catch { }
        }
    }

    private bool IsPrimarySession(PhoneConnectionSession session) =>
        _primaryAddress == session.Address || (_primaryAddress is null && GetPrimarySession()?.Address == session.Address);

    private void OnSessionStatusValueChanged(PhoneConnectionSession session, IBuffer buffer)
    {
        if (session.Closed) return;
        session.LastStatusActivityUtc = DateTime.UtcNow;
        if (ApplySessionStatusBuffer(session, buffer))
        {
            DeviceStatusChanged?.Invoke(session.Address, session.DisplayName, session.Status);
            if (IsPrimarySession(session))
            {
                StateChanged?.Invoke();
            }
        }
    }

    private void OnSessionCallValueChanged(PhoneConnectionSession session, IBuffer buffer)
    {
        if (session.Closed) return;
        session.LastStatusActivityUtc = DateTime.UtcNow;
        var decoded = BleProtocol.DecodeCallInfo(buffer.ToArray());
        if (decoded is not null)
        {
            session.Call = decoded;
            DeviceCallStateChanged?.Invoke(session.Address, session.DisplayName, decoded);
            if (IsPrimarySession(session))
            {
                CallStateChanged?.Invoke(decoded);
            }
        }
    }

    private void OnSessionEventUpValueChanged(PhoneConnectionSession session, IBuffer buffer)
    {
        if (session.Closed) return;
        session.LastStatusActivityUtc = DateTime.UtcNow;
        var json = session.FrameCodec.FeedChunk(buffer.ToArray());
        if (!string.IsNullOrWhiteSpace(json))
        {
            DeviceEventJsonReceived?.Invoke(session.Address, session.DisplayName, json);
            if (IsPrimarySession(session))
            {
                EventJsonReceived?.Invoke(json);
            }
        }
    }

    public async Task<bool> SendEventJsonAsync(string json, ulong? targetAddress = null)
    {
        var session = ResolveSession(targetAddress);
        if (session is null || session.Closed || session.EventDownChar is null)
            return false;

        await session.EventWriteLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (session.Closed || session.EventDownChar is null) return false;
            int maxPdu = session.GattSession is not null ? Math.Clamp((int)session.GattSession.MaxPduSize - 3, 20, 200) : 20;
            var chunks = session.FrameCodec.Encode(json, maxPdu);
            if (chunks.Count == 0) return false;

            var writeOption = session.EventDownChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write)
                ? GattWriteOption.WriteWithResponse
                : GattWriteOption.WriteWithoutResponse;

            foreach (var chunk in chunks)
            {
                using var writer = new DataWriter();
                writer.WriteBytes(chunk);
                var res = await session.EventDownChar.WriteValueAsync(writer.DetachBuffer(), writeOption)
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
            session.LastStatusActivityUtc = DateTime.UtcNow;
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
            try { session.EventWriteLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static bool ApplySessionStatusBuffer(PhoneConnectionSession session, IBuffer buffer)
    {
        var decoded = BleProtocol.DecodeStatus(buffer.ToArray());
        if (decoded is not null && decoded != session.Status)
        {
            session.Status = decoded;
            return true;
        }
        return false;
    }

    public async Task<bool> SendCommandAsync(BleCommand command, ulong? targetAddress = null)
    {
        var session = ResolveSession(targetAddress);
        if (session is null || session.Closed || session.CommandChar is null)
            return false;

        try
        {
            using var writer = new DataWriter();
            writer.WriteByte((byte)command);
            var writeOption = session.CommandChar.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            var status = await session.CommandChar.WriteValueAsync(writer.DetachBuffer(), writeOption)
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
            session.LastStatusActivityUtc = DateTime.UtcNow;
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

        try
        {
            _devicesUpdatedTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _devicesUpdatedTimer.Dispose();
        }
        catch { }

        try
        {
            var all = _sessions.Values.ToList();
            _sessions.Clear();
            Task.Run(async () =>
            {
                foreach (var s in all)
                {
                    await DisposeSessionAsync(s, skipRemoteUnsubscribe: true).ConfigureAwait(false);
                }
            }).Wait(TimeSpan.FromMilliseconds(1500));
        }
        catch { }

        try { _connectLock.Dispose(); } catch { }
    }
}
