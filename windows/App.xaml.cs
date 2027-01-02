using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using AirTether.Models;
using AirTether.Services;
using AirTether.Tray;
using AirTether.Views;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Markup;
using TrayNotifyIcon = Wpf.Ui.Tray.Controls.NotifyIcon;

namespace AirTether;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\AirTetherTrayAppMutex";
    private const string ActivateEventName = "Global\\AirTetherShowFlyoutEvent";
    private static readonly string IpcPipeName = $"AirTetherIpcPipe_{Environment.UserName}";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitHandle;
    private CancellationTokenSource? _ipcCts;
    private readonly Queue<string> _pendingShellSendQueue = new();
    private DateTime _pendingShellSendUtc = DateTime.MinValue;
    private bool _isDrainingShellSendQueue;
    private AppSettings? _settings;
    private BleHotspotClient? _client;
    private IncomingCallNotifier? _callNotifier;
    private WifiAutoConnector? _wifiConnector;
    private WifiDirectApService? _wifiDirectAp;
    private ProximityLockService? _proximityLock;
    private BatteryAlertService? _batteryAlert;
    private FileTransferService? _fileTransfer;
    private FlyoutWindow? _flyout;
    private SettingsWindow? _settingsWindow;
    private Window? _trayHostWindow;
    private PeerCapabilities _peerCaps = new();
    private readonly Dictionary<ulong, PeerCapabilities> _peerCapsByDevice = new();

    private TrayNotifyIcon? _signalNotifyIcon;
    private TrayNotifyIcon? _networkNotifyIcon;
    private string _lastSignalIconKey = "";
    private string _lastNetworkIconKey = "";
    private string _lastSignalTooltip = "";
    private string _lastNetworkTooltip = "";
    private bool _isLightTaskbar;

    private bool _lastKnownHotspotEnabled;
    private bool _pendingAutoConnect;
    private bool _isFindingPhone;
    private bool _isOpeningFromTray;
    private bool _cleanedUp;
    private Wpf.Ui.Controls.MenuItem? _findPhoneMenuItem;
    private Wpf.Ui.Controls.MenuItem? _findPhoneNetMenuItem;

    private const int VkLbutton = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("zh-CN")));

        var sendFileArgs = ParseSendFileArgs(e.Args);

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            if (sendFileArgs.Count > 0)
            {
                SendIpcCommands(sendFileArgs.Select(path => $"SEND_FILE:{path}"));
            }
            else
            {
                try
                {
                    using var evt = EventWaitHandle.OpenExisting(ActivateEventName);
                    evt.Set();
                }
                catch
                {
                    // Ignore if event is unavailable
                }
            }
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(_activateEvent, (_, _) =>
        {
            Dispatcher.BeginInvoke(() => _flyout?.ShowFlyout());
        }, null, -1, false);
        StartIpcServer();

        _settings = AppSettings.Load();
        AppSettings.SetExplorerContextMenu(_settings.EnableExplorerContextMenu);
        _isLightTaskbar = TrayIconRenderer.IsTaskbarLightTheme();
        ApplyConfiguredTheme();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // WPF-UI.Tray requires MainWindow to have an active PresentationSource during Register().
        _trayHostWindow = new Window
        {
            Style = new Style(typeof(Window)),
            Width = 1,
            Height = 1,
            Left = -32000,
            Top = -32000,
            Opacity = 0,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.ToolWindow,
            ResizeMode = ResizeMode.NoResize
        };
        MainWindow = _trayHostWindow;
        _trayHostWindow.Show();
        _trayHostWindow.Hide();

        _client = new BleHotspotClient(_settings);
        _client.MessageLogged += msg => AppLogger.Log("BLE", msg);
        AppLogger.Log("APP", $"AirTether 启动 (v1.4.0), LastDevice={_settings.LastDeviceName} ({_settings.LastDeviceAddress})");
        _callNotifier = new IncomingCallNotifier(_client);
        _wifiConnector = new WifiAutoConnector();
        _wifiDirectAp = new WifiDirectApService();
        _proximityLock = new ProximityLockService(_client, _settings);
        _batteryAlert = new BatteryAlertService(_settings, _callNotifier);
        _fileTransfer = new FileTransferService(_client, _settings, _wifiConnector, _wifiDirectAp, _callNotifier, ResolveTargetSsid);

        _flyout = new FlyoutWindow(
            _client,
            _settings,
            ToggleHotspotFromUiAsync,
            SendClipboardToPhoneAsync,
            SendFileToPhoneFromPickerAsync,
            SendDroppedFileToPhoneAsync,
            () => _fileTransfer.CancelActiveTransfer(),
            ToggleFindPhoneAsync,
            OpenSettingsDialog,
            ExitApplication);
        _flyout.ApplyTaskbarTheme(_isLightTaskbar);

        _wifiConnector.StatusChanged += msg =>
        {
            AppLogger.Log("WIFI", msg);
            _flyout.SetWifiStatusMessage(msg);
        };
        _wifiDirectAp.StatusChanged += msg =>
        {
            AppLogger.Log("P2P", msg);
            _flyout.SetWifiStatusMessage(msg);
        };
        _proximityLock.StatusChanged += msg =>
        {
            AppLogger.Log("PROX", msg);
            _flyout.SetWifiStatusMessage(msg);
        };
        _fileTransfer.StatusChanged += msg =>
        {
            AppLogger.Log("XFER", msg);
            _flyout.SetWifiStatusMessage(msg);
        };
        _fileTransfer.ProgressChanged += prog => _flyout.SetTransferProgress(prog);

        SetupTrayIcons();

        _client.StateChanged += () => Dispatcher.BeginInvoke(OnClientStateChanged);
        _client.DeviceCallStateChanged += (addr, name, call) => Dispatcher.BeginInvoke(() =>
            _callNotifier?.HandleCallState(call, string.IsNullOrWhiteSpace(name) ? "手机" : name, addr));
        _client.DeviceEventJsonReceived += (addr, name, json) => Dispatcher.BeginInvoke(() =>
            OnBleEventJsonReceived(addr, name, json));
        _client.DeviceStatusChanged += (addr, name, status) => Dispatcher.BeginInvoke(() =>
            _batteryAlert?.HandleDeviceStatus(addr, status, string.IsNullOrWhiteSpace(name) ? "手机" : name));
        _client.DeviceDisconnected += addr => Dispatcher.BeginInvoke(() =>
        {
            _peerCapsByDevice.Remove(addr);
            _batteryAlert?.ResetDevice(addr);
            _proximityLock?.OnDeviceDisconnected(addr);
        });

        UpdateTrayIcons(force: true);

        if (_settings.AutoReconnect &&
            (_settings.LastDeviceAddress.HasValue || !string.IsNullOrWhiteSpace(_settings.LastDeviceName)))
        {
            _client.StartBackgroundReconnectScan();
        }

        if (sendFileArgs.Count > 0)
        {
            foreach (string filePath in sendFileArgs)
            {
                EnqueueFileSendFromShell(filePath);
            }
        }

        if (Debugger.IsAttached)
        {
            _flyout.ShowFlyout();
        }
    }

    private static List<string> ParseSendFileArgs(string[] args)
    {
        var files = new List<string>();
        if (args is null || args.Length == 0) return files;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--send", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string candidate = args[++i].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    files.Add(Path.GetFullPath(candidate));
                }
            }
            else if (!arg.StartsWith("-", StringComparison.Ordinal) && File.Exists(arg.Trim().Trim('"')))
            {
                files.Add(Path.GetFullPath(arg.Trim().Trim('"')));
            }
        }
        return files;
    }

    private static void SendIpcCommands(IEnumerable<string> commands)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", IpcPipeName, PipeDirection.Out);
            client.Connect(2500);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            foreach (string cmd in commands)
            {
                writer.WriteLine(cmd);
            }
        }
        catch
        {
            // Ignore IPC failures when primary instance is shutting down
        }
    }

    private void StartIpcServer()
    {
        _ipcCts = new CancellationTokenSource();
        var ct = _ipcCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        IpcPipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    while (!ct.IsCancellationRequested)
                    {
                        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (line is null) break;
                        if (line.StartsWith("SEND_FILE:", StringComparison.Ordinal))
                        {
                            string filePath = line["SEND_FILE:".Length..].Trim();
                            if (!string.IsNullOrWhiteSpace(filePath))
                            {
                                _ = Dispatcher.BeginInvoke(() => EnqueueFileSendFromShell(filePath));
                            }
                        }
                        else if (string.Equals(line, "SHOW_FLYOUT", StringComparison.Ordinal))
                        {
                            _ = Dispatcher.BeginInvoke(() => _flyout?.ShowFlyout());
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }, ct);
    }

    private void EnqueueFileSendFromShell(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        _pendingShellSendQueue.Enqueue(filePath);
        _pendingShellSendUtc = DateTime.UtcNow;

        if (_client?.ConnectionState == BleConnectionState.Connected)
        {
            _ = DrainPendingShellSendQueueAsync();
            return;
        }

        string fileName = Path.GetFileName(filePath);
        _flyout?.ShowFlyout();
        _flyout?.SetWifiStatusMessage($"未连接手机，连接后将自动发送: {fileName}");
        _callNotifier?.ShowFileTransferToast("等待连接手机", $"请先连接手机，连接后将自动发送 {fileName}");
        if (_client is not null && !_client.IsScanning && _client.ConnectionState == BleConnectionState.Disconnected)
        {
            _client.StartScan();
        }
    }

    private async Task DrainPendingShellSendQueueAsync()
    {
        if (_isDrainingShellSendQueue || _client is null || _fileTransfer is null)
            return;

        _isDrainingShellSendQueue = true;
        try
        {
            while (_pendingShellSendQueue.Count > 0 && _client.ConnectionState == BleConnectionState.Connected)
            {
                string nextPath = _pendingShellSendQueue.Dequeue();
                if (!File.Exists(nextPath)) continue;
                await _fileTransfer.SendFileToPhoneAsync(nextPath, waitForCompletion: true);
            }
        }
        finally
        {
            _isDrainingShellSendQueue = false;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            _isLightTaskbar = TrayIconRenderer.IsTaskbarLightTheme();
            ApplyConfiguredTheme();
            _flyout?.RefreshUi();
            UpdateTrayIcons(force: true);
        });
    }

    private void ApplyConfiguredTheme()
    {
        string pref = _settings?.ThemePreference ?? "System";
        bool isLight = pref switch
        {
            "Light" => true,
            "Dark" => false,
            _ => TrayIconRenderer.IsAppLightTheme()
        };
        ApplicationThemeManager.Apply(
            isLight ? ApplicationTheme.Light : ApplicationTheme.Dark,
            WindowBackdropType.Mica,
            true);
        ApplicationAccentColorManager.ApplySystemAccent();

        // Keep tray flyout and tray context menus matched to the Windows taskbar theme.
        _flyout?.ApplyTaskbarTheme(_isLightTaskbar);
        ApplyTrayContextMenuTheme(_signalNotifyIcon?.Menu, _isLightTaskbar);
        ApplyTrayContextMenuTheme(_networkNotifyIcon?.Menu, _isLightTaskbar);
    }

    private static void ApplyTrayContextMenuTheme(ContextMenu? menu, bool isLightTaskbar)
    {
        if (menu is null) return;
        var merged = menu.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (merged[i] is ThemesDictionary)
            {
                merged.RemoveAt(i);
            }
        }
        merged.Insert(0, new ThemesDictionary
        {
            Theme = isLightTaskbar ? ApplicationTheme.Light : ApplicationTheme.Dark
        });
    }

    private async Task SendClipboardToPhoneAsync()
    {
        if (_client is null || _client.ConnectionState != BleConnectionState.Connected)
            return;

        string text = "";
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                text = System.Windows.Clipboard.GetText().Trim();
            }
        }
        catch
        {
            // Ignore clipboard lock errors
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            _flyout?.SetWifiStatusMessage("电脑剪贴板为空");
            return;
        }

        if (text.Length > 1200)
        {
            text = text[..1200];
        }

        bool isUrl = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        string json = JsonSerializer.Serialize(new { t = "clip", text, open = isUrl });
        bool ok = await _client.SendEventJsonAsync(json);
        _flyout?.SetWifiStatusMessage(ok ? "已将剪贴板推送到手机" : "剪贴板推送失败");
    }

    private async Task SendFileToPhoneFromPickerAsync()
    {
        if (_client is null || _fileTransfer is null || _client.ConnectionState != BleConnectionState.Connected)
            return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要快传到手机的文件",
            Multiselect = false
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            await _fileTransfer.SendFileToPhoneAsync(dialog.FileName);
        }
    }

    private async Task SendDroppedFileToPhoneAsync(string filePath)
    {
        if (_client is null || _fileTransfer is null || _client.ConnectionState != BleConnectionState.Connected)
            return;
        if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
            return;

        await _fileTransfer.SendFileToPhoneAsync(filePath);
    }

    private async Task ToggleFindPhoneAsync()
    {
        if (_client is null || _client.ConnectionState != BleConnectionState.Connected)
            return;

        bool nextRinging = !_isFindingPhone;
        bool ok = await _client.SendCommandAsync(
            nextRinging ? BleCommand.FindPhoneStart : BleCommand.FindPhoneStop);
        if (ok)
        {
            _isFindingPhone = nextRinging;
            _flyout?.SetFindPhoneState(_isFindingPhone);
            UpdateFindPhoneMenuItem();
            _flyout?.SetWifiStatusMessage(_isFindingPhone ? "已触发手机响铃寻机（再次点击停止）" : "已停止手机响铃");
        }
        else
        {
            _flyout?.SetWifiStatusMessage("发送寻机指令失败");
        }
    }

    private void UpdateFindPhoneMenuItem()
    {
        string header = _isFindingPhone ? "停止找手机响铃" : "寻找我的手机";
        if (_findPhoneMenuItem is not null)
        {
            _findPhoneMenuItem.Header = header;
        }
        if (_findPhoneNetMenuItem is not null)
        {
            _findPhoneNetMenuItem.Header = header;
        }
    }

    private void OnBleEventJsonReceived(ulong sourceAddress, string sourceDeviceName, string json)
    {
        if (_settings is null || _callNotifier is null || _fileTransfer is null || _client is null)
            return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("t", out var tProp) ? tProp.GetString() ?? "" : "";
            string deviceName = string.IsNullOrWhiteSpace(sourceDeviceName) ? "手机" : sourceDeviceName;

            switch (type)
            {
                case "clip":
                    {
                        string text = root.TryGetProperty("text", out var txt) ? txt.GetString() ?? "" : "";
                        bool open = root.TryGetProperty("open", out var op) && op.GetBoolean();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            try
                            {
                                System.Windows.Clipboard.SetText(text);
                            }
                            catch
                            {
                                // Ignore clipboard lock
                            }
                            bool isUrl = text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

                            if (isUrl && (open || _settings.AutoOpenHandoffUrl))
                            {
                                try
                                {
                                    Process.Start(new ProcessStartInfo(text) { UseShellExecute = true });
                                }
                                catch
                                {
                                    // Ignore
                                }
                            }
                            _callNotifier.ShowClipboardToast(text, isUrl, deviceName);
                            _flyout?.SetWifiStatusMessage("已同步手机剪贴板");
                        }
                        break;
                    }
                case "otp":
                    {
                        if (!_settings.EnableOtpAutoCopy) break;
                        string code = root.TryGetProperty("code", out var cProp) ? cProp.GetString() ?? "" : "";
                        string app = root.TryGetProperty("app", out var aProp) ? aProp.GetString() ?? "短信/通知" : "短信/通知";
                        string preview = root.TryGetProperty("preview", out var pProp) ? pProp.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(code))
                        {
                            try
                            {
                                System.Windows.Clipboard.SetText(code);
                            }
                            catch
                            {
                                // Ignore clipboard lock errors
                            }
                            _callNotifier.ShowOtpToast(code, app, preview, deviceName, recopyCode =>
                                Dispatcher.BeginInvoke(() =>
                                {
                                    try
                                    {
                                        System.Windows.Clipboard.SetText(recopyCode);
                                        _flyout?.SetWifiStatusMessage($"已再次复制验证码: {recopyCode}");
                                    }
                                    catch
                                    {
                                        // Ignore clipboard lock errors
                                    }
                                }));
                            _flyout?.SetWifiStatusMessage($"已自动复制验证码: {code}");
                        }
                        break;
                    }
                case "find_state":
                    {
                        bool ringing = root.TryGetProperty("ringing", out var rProp) && rProp.GetBoolean();
                        if (_client.ConnectedDeviceAddress == sourceAddress)
                        {
                            _isFindingPhone = ringing;
                            _flyout?.SetFindPhoneState(ringing);
                            UpdateFindPhoneMenuItem();
                        }
                        _flyout?.SetWifiStatusMessage(ringing ? $"{deviceName} 正在响铃寻机中..." : $"{deviceName} 已停止响铃");
                        break;
                    }
                case "notif":
                    {
                        if (!_settings.EnableNotificationMirror) break;
                        string key = root.TryGetProperty("key", out var k) ? k.GetString() ?? "" : "";
                        string app = root.TryGetProperty("app", out var a) ? a.GetString() ?? "手机通知" : "手机通知";
                        string title = root.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "";
                        string body = root.TryGetProperty("text", out var bd) ? bd.GetString() ?? "" : "";
                        _callNotifier.ShowMirroredNotification(key, app, title, body, deviceName, sourceAddress);
                        break;
                    }
                case "xfer_ready":
                    {
                        string xferId = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                        string ip = root.TryGetProperty("ip", out var ipP) ? ipP.GetString() ?? "" : "";
                        int port = root.TryGetProperty("port", out var ptP) ? ptP.GetInt32() : 0;
                        string token = root.TryGetProperty("token", out var tkP) ? tkP.GetString() ?? "" : "";
                        string name = root.TryGetProperty("name", out var nmP) ? nmP.GetString() ?? "file.bin" : "file.bin";
                        long size = root.TryGetProperty("size", out var szP) ? szP.GetInt64() : -1;
                        bool needHotspot = root.TryGetProperty("needHotspot", out var nhP) && nhP.GetBoolean();
                        bool isP2p = root.TryGetProperty("p2p", out var p2pP) && p2pP.GetBoolean();
                        if (!string.IsNullOrWhiteSpace(ip) && port > 0 && !string.IsNullOrWhiteSpace(token))
                        {
                            string? sourceSsid = _client.GetConnectedDevicesSnapshot()
                                .FirstOrDefault(d => d.Address == sourceAddress).Status?.Ssid;
                            _fileTransfer.HandleIncomingTransferOffer(ip, port, token, name, size, needHotspot, sourceAddress, sourceSsid, isP2p, xferId);
                        }
                        break;
                    }
                case "xfer_done":
                    {
                        bool ok = root.TryGetProperty("ok", out var okP) && okP.GetBoolean();
                        string msg = root.TryGetProperty("msg", out var mP) ? mP.GetString() ?? "" : "";
                        _fileTransfer.OnPhoneTransferAck(ok, msg);
                        break;
                    }
                case "xfer_need_p2p":
                    {
                        string id = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                        _fileTransfer.OnPhoneNeedP2pUpgrade(sourceAddress, id);
                        break;
                    }
                case "p2p_req":
                    {
                        string id = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                        _fileTransfer.HandlePhoneP2pApRequest(sourceAddress, id);
                        break;
                    }
                case "p2p_push_ready":
                    {
                        string ip = root.TryGetProperty("ip", out var ipP) ? ipP.GetString() ?? "" : "";
                        int port = root.TryGetProperty("port", out var ptP) ? ptP.GetInt32() : 0;
                        string token = root.TryGetProperty("token", out var tkP) ? tkP.GetString() ?? "" : "";
                        _fileTransfer.OnPhoneP2pPushResponse(true, ip, port, token, "");
                        break;
                    }
                case "p2p_push_failed":
                    {
                        string msg = root.TryGetProperty("msg", out var mP) ? mP.GetString() ?? "" : "";
                        _fileTransfer.OnPhoneP2pPushResponse(false, "", 0, "", msg);
                        break;
                    }
                case "bx_s":
                case "bx_d":
                case "bx_e":
                case "bx_ack":
                    {
                        _fileTransfer.HandleBleInlineEvent(sourceAddress, type, root);
                        break;
                    }
                case "dev_far_away":
                    {
                        short simRssi = root.TryGetProperty("rssi", out var rp) ? (short)rp.GetInt32() : (short)-98;
                        _proximityLock?.SimulateFarAway(simRssi, sourceAddress);
                        _callNotifier.ShowFileTransferToast(
                            "模拟手机已走远",
                            _settings.EnableProximityLock
                                ? $"已收到 {deviceName} 远离信号 ({simRssi} dBm)，即将触发锁屏"
                                : $"已收到 {deviceName} 远离信号 ({simRssi} dBm)，如需锁屏请在设置中开启离开自动锁屏");
                        break;
                    }
                case "peer_caps":
                    {
                        bool notifMirror = !root.TryGetProperty("notifMirror", out var nmP) || nmP.GetBoolean();
                        bool notifAccess = !root.TryGetProperty("notifAccess", out var naP) || naP.GetBoolean();
                        bool otpSync = !root.TryGetProperty("otpSync", out var osP) || osP.GetBoolean();
                        bool proxLock = !root.TryGetProperty("proxLock", out var plP) || plP.GetBoolean();
                        bool batteryAlerts = !root.TryGetProperty("batteryAlerts", out var baP) || baP.GetBoolean();
                        var caps = new PeerCapabilities(
                            Known: true,
                            NotificationMirrorEnabled: notifMirror,
                            NotificationAccessGranted: notifAccess,
                            OtpSyncEnabled: otpSync,
                            ProximityLockEnabled: proxLock,
                            BatteryAlertsEnabled: batteryAlerts);
                        _peerCapsByDevice[sourceAddress] = caps;
                        _proximityLock?.SetDeviceEnabled(sourceAddress, proxLock);
                        _batteryAlert?.SetDeviceEnabled(sourceAddress, batteryAlerts);
                        if (_client.ConnectedDeviceAddress == sourceAddress)
                        {
                            _peerCaps = caps;
                            _settingsWindow?.UpdatePeerCapabilityHint(
                                _client.ConnectionState == BleConnectionState.Connected,
                                _peerCaps);
                        }
                        if ((_settings.EnableNotificationMirror || _settings.EnableOtpAutoCopy) && !notifAccess)
                        {
                            _flyout?.SetWifiStatusMessage($"提示：{deviceName} 尚未开启通知使用权");
                        }
                        break;
                    }
            }
        }
        catch
        {
            // Ignore malformed event JSON
        }
    }

    private async Task ToggleHotspotFromUiAsync()
    {
        if (_client is null || _settings is null || _client.ConnectionState != BleConnectionState.Connected)
            return;

        if (_client.CurrentStatus.IsBasicMode)
        {
            _flyout?.SetWifiStatusMessage("手机端运行于基础模式下，无法远程开关热点");
            return;
        }

        bool turningOn = !_client.CurrentStatus.HotspotEnabled;
        if (turningOn && _settings.AutoConnectHotspotWifi)
        {
            _pendingAutoConnect = true;
            string ssid = ResolveTargetSsid();
            if (!string.IsNullOrWhiteSpace(ssid))
            {
                _wifiConnector?.TriggerConnect(ssid);
            }
        }
        else if (!turningOn)
        {
            _pendingAutoConnect = false;
            _wifiConnector?.CancelPending();
            _flyout?.SetWifiStatusMessage("");
        }

        await _client.SendCommandAsync(turningOn ? BleCommand.HotspotOn : BleCommand.HotspotOff);
    }

    private void OnClientStateChanged()
    {
        UpdateTrayIcons();

        if (_client is null || _settings is null) return;

        if (_client.ConnectionState != BleConnectionState.Connected)
        {
            _batteryAlert?.Reset();
            _lastKnownHotspotEnabled = false;
            _pendingAutoConnect = false;
            _peerCaps = new PeerCapabilities();
            _peerCapsByDevice.Clear();
            _settingsWindow?.UpdatePeerCapabilityHint(false, _peerCaps);
            if (_isFindingPhone)
            {
                _isFindingPhone = false;
                _flyout?.SetFindPhoneState(false);
                UpdateFindPhoneMenuItem();
            }
            return;
        }

        var st = _client.CurrentStatus;
        bool becameEnabled = st.HotspotEnabled && !st.IsTransitioning && !_lastKnownHotspotEnabled;
        if ((becameEnabled || (_pendingAutoConnect && st.HotspotEnabled && !st.IsTransitioning)) &&
            _settings.AutoConnectHotspotWifi)
        {
            _pendingAutoConnect = false;
            string ssid = ResolveTargetSsid();
            _wifiConnector?.TriggerConnect(ssid);
        }
        else if (!st.HotspotEnabled && !st.IsTransitioning && !_pendingAutoConnect)
        {
            _wifiConnector?.CancelPending();
        }

        if (!st.IsTransitioning)
        {
            _lastKnownHotspotEnabled = st.HotspotEnabled;
        }

        if (_pendingShellSendQueue.Count > 0)
        {
            if ((DateTime.UtcNow - _pendingShellSendUtc) <= TimeSpan.FromMinutes(2))
            {
                _ = DrainPendingShellSendQueueAsync();
            }
            else
            {
                _pendingShellSendQueue.Clear();
            }
        }
    }

    private string ResolveTargetSsid()
    {
        if (_settings is not null && !string.IsNullOrWhiteSpace(_settings.FallbackHotspotSsid))
        {
            return _settings.FallbackHotspotSsid.Trim();
        }
        return _client?.CurrentStatus.Ssid.Trim() ?? "";
    }

    private void SetupTrayIcons()
    {
        bool isLightTaskbar = _isLightTaskbar;
        var initialStatus = _client?.CurrentStatus ?? new HotspotStatus();
        var initialConn = _client?.ConnectionState ?? BleConnectionState.Disconnected;

        var signalMenu = BuildTrayContextMenu(out _findPhoneMenuItem);
        _signalNotifyIcon = new TrayNotifyIcon
        {
            FocusOnLeftClick = false,
            MenuOnRightClick = true,
            Menu = signalMenu,
            TooltipText = "AirTether - 信号",
            Icon = TrayIconRenderer.RenderSignalIcon(initialConn, initialStatus, isLightTaskbar)
        };
        _signalNotifyIcon.LeftClick += OnTrayIconLeftClick;
        _signalNotifyIcon.Register();

        SyncNetworkTrayIconRegistration();
    }

    private void SyncNetworkTrayIconRegistration()
    {
        if (_settings?.ShowNetworkTrayIcon == true)
        {
            if (_networkNotifyIcon is null)
            {
                bool isLightTaskbar = _isLightTaskbar;
                var status = _client?.CurrentStatus ?? new HotspotStatus();
                var conn = _client?.ConnectionState ?? BleConnectionState.Disconnected;
                var networkMenu = BuildTrayContextMenu(out _findPhoneNetMenuItem);

                _networkNotifyIcon = new TrayNotifyIcon
                {
                    FocusOnLeftClick = false,
                    MenuOnRightClick = true,
                    Menu = networkMenu,
                    TooltipText = "AirTether - 网络制式",
                    Icon = TrayIconRenderer.RenderNetworkTextIcon(conn, status, _settings.CustomNetworkText, isLightTaskbar)
                };
                _networkNotifyIcon.LeftClick += OnTrayIconLeftClick;
                _networkNotifyIcon.Register();
                _lastNetworkIconKey = "";
                UpdateFindPhoneMenuItem();
            }
        }
        else if (_networkNotifyIcon is not null)
        {
            DisposeNotifyIcon(ref _networkNotifyIcon);
            _findPhoneNetMenuItem = null;
            _lastNetworkIconKey = "";
            _lastNetworkTooltip = "";
        }
    }

    private ContextMenu BuildTrayContextMenu(out Wpf.Ui.Controls.MenuItem findPhoneItem)
    {
        var trayMenuFont = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        var menu = new ContextMenu { FontFamily = trayMenuFont };
        ApplyTrayContextMenuTheme(menu, _isLightTaskbar);
        menu.Items.Add(CreateMenuItem("打开控制面板", SymbolRegular.Window20, (_, _) =>
            Dispatcher.BeginInvoke(() => _flyout?.ShowFlyout(), DispatcherPriority.Background)));
        menu.Items.Add(CreateMenuItem("开关手机热点", SymbolRegular.Wifi120, async (_, _) =>
        {
            if (_client?.ConnectionState == BleConnectionState.Connected)
            {
                if (_client.CurrentStatus.IsBasicMode)
                {
                    _flyout?.SetWifiStatusMessage("手机端运行于基础模式下，无法远程开关热点");
                    _flyout?.ShowFlyout();
                }
                else
                {
                    await ToggleHotspotFromUiAsync();
                }
            }
            else
            {
                _flyout?.ShowFlyout();
            }
        }));
        menu.Items.Add(CreateMenuItem("发送剪贴板到手机", SymbolRegular.ClipboardPaste20, async (_, _) => await SendClipboardToPhoneAsync()));
        menu.Items.Add(CreateMenuItem("无网快传文件到手机...", SymbolRegular.Share20, async (_, _) => await SendFileToPhoneFromPickerAsync()));
        findPhoneItem = CreateMenuItem(_isFindingPhone ? "停止找手机响铃" : "寻找我的手机", SymbolRegular.Alert20, async (_, _) => await ToggleFindPhoneAsync());
        menu.Items.Add(findPhoneItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("自定义网络图标文本...", SymbolRegular.Edit20, (_, _) => OpenCustomNetworkTextDialog()));
        menu.Items.Add(CreateMenuItem("恢复自动网络文本", SymbolRegular.ArrowReset20, (_, _) =>
        {
            if (_settings is null) return;
            _settings.CustomNetworkText = "";
            _settings.Save();
            UpdateTrayIcons(force: true);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateMenuItem("设置...", SymbolRegular.Settings20, (_, _) => OpenSettingsDialog()));
        menu.Items.Add(CreateMenuItem("退出", SymbolRegular.ArrowExit20, (_, _) => ExitApplication()));
        return menu;
    }

    private static Wpf.Ui.Controls.MenuItem CreateMenuItem(string header, SymbolRegular symbol, RoutedEventHandler onClick)
    {
        var item = new Wpf.Ui.Controls.MenuItem
        {
            Header = header,
            Icon = new SymbolIcon(symbol)
        };
        item.Click += onClick;
        return item;
    }

    private void OpenSettingsDialog()
    {
        if (_settings is null) return;
        _flyout?.HideFlyout();

        if (_settingsWindow is not null)
        {
            _settingsWindow.ReloadFromSettings();
            _settingsWindow.UpdatePeerCapabilityHint(
                _client?.ConnectionState == BleConnectionState.Connected,
                _peerCaps);
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }
            _settingsWindow.Show();
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings, OnSettingsAppliedImmediately);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.UpdatePeerCapabilityHint(
            _client?.ConnectionState == BleConnectionState.Connected,
            _peerCaps);
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void OnSettingsAppliedImmediately()
    {
        ApplyConfiguredTheme();
        _client?.OnSettingsUpdated();
        _proximityLock?.OnSettingsUpdated();
        _batteryAlert?.Reset();
        SyncNetworkTrayIconRegistration();
        UpdateTrayIcons(force: true);
        _flyout?.RefreshUi();
    }

    private async void OnTrayIconLeftClick([NotNull] TrayNotifyIcon sender, RoutedEventArgs args)
    {
        if (_flyout is null) return;

        if (_flyout.IsVisible)
        {
            _flyout.HideFlyout();
            return;
        }

        if ((DateTime.UtcNow - _flyout.LastHiddenUtc).TotalMilliseconds <= 280 || _isOpeningFromTray)
        {
            return;
        }

        System.Drawing.Point? anchorPx = GetCursorPos(out var pt)
            ? new System.Drawing.Point(pt.X, pt.Y)
            : null;

        _isOpeningFromTray = true;
        try
        {
            // Wpf.Ui.Tray fires LeftClick on WM_LBUTTONDOWN; wait for mouse-up so the taskbar/overflow tray releases focus first.
            for (int i = 0; i < 27 && (GetAsyncKeyState(VkLbutton) & 0x8000) != 0; i++)
            {
                await Task.Delay(15);
            }
            await Task.Delay(25);
            _flyout.ShowFlyout(anchorPx);
        }
        finally
        {
            _isOpeningFromTray = false;
        }
    }

    private void OpenCustomNetworkTextDialog()
    {
        if (_settings is null) return;
        var dlg = new CustomTextWindow(_settings.CustomNetworkText);
        if (dlg.ShowDialog() == true)
        {
            _settings.CustomNetworkText = dlg.ResultText;
            _settings.Save();
            _settingsWindow?.ReloadFromSettings();
            UpdateTrayIcons(force: true);
        }
    }

    private void UpdateTrayIcons(bool force = false)
    {
        if (_client is null || _settings is null) return;

        bool isLightTaskbar = _isLightTaskbar;
        var connState = _client.ConnectionState;
        var st = _client.CurrentStatus;

        if (_signalNotifyIcon is not null)
        {
            int bars = connState == BleConnectionState.Connected ? Math.Clamp(st.SignalBars, 0, 4) : 0;
            bool hsEnabled = connState == BleConnectionState.Connected && st.HotspotEnabled;
            bool noService = st.NetworkType == NetworkType.None;
            string sigKey = $"{(int)connState}:{bars}:{hsEnabled}:{noService}:{isLightTaskbar}";
            if (force || sigKey != _lastSignalIconKey)
            {
                _lastSignalIconKey = sigKey;
                _signalNotifyIcon.Icon = TrayIconRenderer.RenderSignalIcon(connState, st, isLightTaskbar);
            }
        }

        if (_networkNotifyIcon is not null)
        {
            string custom = _settings.CustomNetworkText.Trim();
            string netKey = $"{(int)connState}:{(int)st.NetworkType}:{custom}:{isLightTaskbar}";
            if (force || netKey != _lastNetworkIconKey)
            {
                _lastNetworkIconKey = netKey;
                _networkNotifyIcon.Icon = TrayIconRenderer.RenderNetworkTextIcon(connState, st, custom, isLightTaskbar);
            }
        }

        string tooltip;
        if (connState == BleConnectionState.Connected)
        {
            string hs = st.HotspotEnabled ? "热点已开" : "热点已关";
            string bat = st.BatteryPercent >= 0
                ? (st.IsCharging ? $" · 充电{st.BatteryPercent}%" : $" · 电量{st.BatteryPercent}%")
                : "";
            tooltip = $"{_client.ConnectedDeviceName}\n{st.NetworkLabel} ({st.SignalBars}/4) · {hs}{bat}";
        }
        else if (connState == BleConnectionState.Connecting)
        {
            tooltip = $"正在连接 {_client.ConnectedDeviceName}...";
        }
        else
        {
            tooltip = "AirTether - 未连接手机";
        }

        string clamped = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        if (_signalNotifyIcon is not null && (force || clamped != _lastSignalTooltip))
        {
            _lastSignalTooltip = clamped;
            _signalNotifyIcon.TooltipText = clamped;
        }
        if (_networkNotifyIcon is not null)
        {
            string netTip = string.IsNullOrWhiteSpace(_settings.CustomNetworkText)
                ? clamped
                : $"自定义: {_settings.CustomNetworkText}\n{clamped}";
            string clampedNetTip = netTip.Length > 63 ? netTip[..63] : netTip;
            if (force || clampedNetTip != _lastNetworkTooltip)
            {
                _lastNetworkTooltip = clampedNetTip;
                _networkNotifyIcon.TooltipText = clampedNetTip;
            }
        }
    }

    private void ExitApplication()
    {
        CleanupResources();
        Shutdown();
    }

    private void CleanupResources()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        DisposeNotifyIcon(ref _signalNotifyIcon);
        DisposeNotifyIcon(ref _networkNotifyIcon);

        try { _trayHostWindow?.Close(); } catch { }
        _trayHostWindow = null;

        _fileTransfer?.Dispose();
        _fileTransfer = null;

        _wifiDirectAp?.Dispose();
        _wifiDirectAp = null;

        try { _ipcCts?.Cancel(); } catch { }
        try { _ipcCts?.Dispose(); } catch { }
        _ipcCts = null;

        _proximityLock?.Dispose();
        _proximityLock = null;

        _wifiConnector?.Dispose();
        _wifiConnector = null;

        try { _settingsWindow?.Close(); } catch { }
        _settingsWindow = null;

        try { _flyout?.Close(); } catch { }
        _flyout = null;

        _client?.Dispose();
        _client = null;

        if (_activateWaitHandle is not null)
        {
            try
            {
                _activateWaitHandle.Unregister(null);
            }
            catch
            {
                // Ignore
            }
            _activateWaitHandle = null;
        }

        if (_activateEvent is not null)
        {
            try
            {
                _activateEvent.Dispose();
            }
            catch
            {
                // Ignore
            }
            _activateEvent = null;
        }

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if not owned
            }
            try
            {
                _singleInstanceMutex.Dispose();
            }
            catch
            {
                // Ignore
            }
            _singleInstanceMutex = null;
        }
    }

    private static void DisposeNotifyIcon(ref TrayNotifyIcon? notifyIcon)
    {
        if (notifyIcon is not null)
        {
            try
            {
                notifyIcon.Unregister();
            }
            catch
            {
                // Ignore shell unregister errors on shutdown
            }
            notifyIcon.Dispose();
            notifyIcon = null;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupResources();
        base.OnExit(e);
    }
}
