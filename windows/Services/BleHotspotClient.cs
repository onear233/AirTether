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
    private readonly AppSettings _settings;
    private readonly ConcurrentDictionary<ulong, DiscoveredBleDevice> _seenDevices = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);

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

    private int _autoConnectInFlight;
    private int _disconnectHandling;
    private DateTime _lastAutoConnectAttemptUtc = DateTime.MinValue;
    private DateTime _lastStatusActivityUtc = DateTime.MinValue;
    private bool _userRequestedDisconnect;
    private bool _disposed;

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
    public string LastError { get; private set; } = "";

    public BleHotspotClient(AppSettings settings)
    {
        _settings = settings;
    }

    public IReadOnlyList<DiscoveredBleDevice> GetTargetDevices()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-45);
        return _seenDevices.Values
            .Where(d => d.HasTargetService && d.LastSeen >= cutoff)
            .OrderByDescending(d => d.Address == _settings.LastDeviceAddress)
            .ThenByDescending(d => d.Rssi)
            .ToList();
    }

    public void StartScan()
    {
        if (_disposed || IsScanning) return;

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
            LastError = "";
            Log("开始扫描 BLE 热点设备...");
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            LastError = $"无法启动蓝牙扫描: {ex.Message}";
            Log(LastError);
            StateChanged?.Invoke();
        }
    }

    public void StopScan()
    {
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
        if (IsScanning)
        {
            IsScanning = false;
            StateChanged?.Invoke();
        }
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        if (ReferenceEquals(_watcher, sender))
        {
            IsScanning = false;
            if (args.Error != BluetoothError.Success)
            {
                LastError = $"蓝牙扫描停止: {args.Error}";
            }
            StateChanged?.Invoke();
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        ulong addr = args.BluetoothAddress;
        var entry = _seenDevices.GetOrAdd(addr, _ => new DiscoveredBleDevice
        {
            Address = addr,
            FormattedAddress = FormatMacAddress(addr)
        });

        entry.Rssi = args.RawSignalStrengthInDBm;
        entry.LastSeen = DateTime.UtcNow;

        if (!string.IsNullOrWhiteSpace(args.Advertisement.LocalName))
        {
            entry.Name = args.Advertisement.LocalName;
        }

        if (args.Advertisement.ServiceUuids.Contains(BleProtocol.ServiceUuid))
        {
            entry.HasTargetService = true;
        }

        TargetRssiObserved?.Invoke(addr, entry.Name, entry.Rssi);

        if (!entry.HasTargetService) return;

        DevicesUpdated?.Invoke();

        if (!_settings.AutoReconnect ||
            _userRequestedDisconnect ||
            ConnectionState != BleConnectionState.Disconnected)
        {
            return;
        }

        bool matchesLastMac = _settings.LastDeviceAddress.HasValue && _settings.LastDeviceAddress.Value == addr;
        bool matchesLastName = !string.IsNullOrWhiteSpace(_settings.LastDeviceName) &&
            !string.IsNullOrWhiteSpace(entry.Name) &&
            string.Equals(entry.Name, _settings.LastDeviceName, StringComparison.OrdinalIgnoreCase);

        if (!matchesLastMac && !matchesLastName) return;

        if ((DateTime.UtcNow - _lastAutoConnectAttemptUtc).TotalSeconds < 3.0) return;
        if (Interlocked.CompareExchange(ref _autoConnectInFlight, 1, 0) != 0) return;

        _lastAutoConnectAttemptUtc = DateTime.UtcNow;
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

    public Task ConnectAsync(ulong address, string? displayName = null) =>
        ConnectAsync(address, displayName, isAutoReconnect: false);

    private async Task<bool> ConnectAsync(ulong address, string? displayName, bool isAutoReconnect)
    {
        if (_disposed) return false;
        if (!isAutoReconnect)
        {
            _userRequestedDisconnect = false;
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

            var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(address)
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
            }

            var servicesResult = await dev.GetGattServicesForUuidAsync(
                    BleProtocol.ServiceUuid,
                    BluetoothCacheMode.Uncached)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(9))
                .ConfigureAwait(false);

            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                throw new InvalidOperationException($"未找到热点 GATT 服务 ({servicesResult.Status})");
            }

            _service = servicesResult.Services[0];

            // Single-sweep characteristic discovery (1 ATT round-trip instead of 4 separate uncached sweeps)
            var allCharsResult = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(8))
                .ConfigureAwait(false);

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
            Log($"连接失败: {ex.Message}");
            await DisconnectInternalAsync(skipRemoteUnsubscribe: true).ConfigureAwait(false);
            if (!isAutoReconnect && _settings.AutoReconnect && !_userRequestedDisconnect && !_disposed)
            {
                ScheduleReconnectScan(1500);
            }
            return false;
        }
        finally
        {
            _connectLock.Release();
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

                    // Fast path: try direct link-layer reconnect to known address before active scan
                    bool reconnected = false;
                    if (lastAddr.HasValue && Interlocked.CompareExchange(ref _autoConnectInFlight, 1, 0) == 0)
                    {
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

                    // Fallback: start active scan (handles RPA MAC address rotation by DeviceName + ServiceUuid)
                    if (!reconnected && ConnectionState == BleConnectionState.Disconnected && !_disposed && !_userRequestedDisconnect)
                    {
                        StartScan();
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _disconnectHandling, 0);
            }
        });
    }

    private void ScheduleReconnectScan(int delayMs)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
            if (!_disposed && !_userRequestedDisconnect && ConnectionState == BleConnectionState.Disconnected)
            {
                StartScan();
            }
        });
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
                var writer = new DataWriter();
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
            var writer = new DataWriter();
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
        StopScan();
        DisconnectInternalAsync(skipRemoteUnsubscribe: true).GetAwaiter().GetResult();
        _connectLock.Dispose();
        _eventWriteLock.Dispose();
    }
}
