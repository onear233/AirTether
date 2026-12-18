using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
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
using TrayNotifyIcon = Wpf.Ui.Tray.Controls.NotifyIcon;

namespace AirTether;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\AirTetherTrayAppMutex";
    private const string ActivateEventName = "Global\\AirTetherShowFlyoutEvent";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitHandle;
    private AppSettings? _settings;
    private BleHotspotClient? _client;
    private IncomingCallNotifier? _callNotifier;
    private WifiAutoConnector? _wifiConnector;
    private ProximityLockService? _proximityLock;
    private BatteryAlertService? _batteryAlert;
    private FileTransferService? _fileTransfer;
    private FlyoutWindow? _flyout;
    private Window? _trayHostWindow;

    private TrayNotifyIcon? _signalNotifyIcon;
    private TrayNotifyIcon? _networkNotifyIcon;
    private string _lastSignalIconKey = "";
    private string _lastNetworkIconKey = "";
    private string _lastSignalTooltip = "";
    private string _lastNetworkTooltip = "";
    private bool _isLightTaskbar;

    private bool _lastKnownHotspotEnabled;
    private bool _pendingAutoConnect;
    private bool _isOpeningFromTray;
    private bool _cleanedUp;

    private const int VkLbutton = 0x01;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        FrameworkElement.LanguageProperty.OverrideMetadata(
            typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("zh-CN")));

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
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
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(_activateEvent, (_, _) =>
        {
            Dispatcher.BeginInvoke(() => _flyout?.ShowFlyout());
        }, null, -1, false);

        _isLightTaskbar = TrayIconRenderer.IsTaskbarLightTheme();
        ApplySystemTheme();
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

        _settings = AppSettings.Load();
        _client = new BleHotspotClient(_settings);
        _callNotifier = new IncomingCallNotifier(_client);
        _wifiConnector = new WifiAutoConnector();
        _proximityLock = new ProximityLockService(_client, _settings);
        _batteryAlert = new BatteryAlertService(_settings, _callNotifier);
        _fileTransfer = new FileTransferService(_client, _settings, _wifiConnector, _callNotifier, ResolveTargetSsid);

        _flyout = new FlyoutWindow(
            _client,
            _settings,
            ToggleHotspotFromUiAsync,
            SendClipboardToPhoneAsync,
            SendFileToPhoneFromPickerAsync,
            OpenSettingsDialog,
            ExitApplication);

        _wifiConnector.StatusChanged += msg => _flyout.SetWifiStatusMessage(msg);
        _proximityLock.StatusChanged += msg => _flyout.SetWifiStatusMessage(msg);
        _fileTransfer.StatusChanged += msg => _flyout.SetWifiStatusMessage(msg);

        SetupTrayIcons();

        _client.StateChanged += () => Dispatcher.BeginInvoke(OnClientStateChanged);
        _client.CallStateChanged += call => Dispatcher.BeginInvoke(() =>
            _callNotifier?.HandleCallState(call, _client?.ConnectedDeviceName ?? "手机"));
        _client.EventJsonReceived += json => Dispatcher.BeginInvoke(() => OnBleEventJsonReceived(json));

        UpdateTrayIcons(force: true);

        if (_settings.AutoReconnect &&
            (_settings.LastDeviceAddress.HasValue || !string.IsNullOrWhiteSpace(_settings.LastDeviceName)))
        {
            _client.StartBackgroundReconnectScan();
        }

        if (Debugger.IsAttached)
        {
            _flyout.ShowFlyout();
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            _isLightTaskbar = TrayIconRenderer.IsTaskbarLightTheme();
            ApplySystemTheme();
            _flyout?.RefreshUi();
            UpdateTrayIcons(force: true);
        });
    }

    private static void ApplySystemTheme()
    {
        bool isLight = TrayIconRenderer.IsAppLightTheme();
        ApplicationThemeManager.Apply(
            isLight ? ApplicationTheme.Light : ApplicationTheme.Dark,
            WindowBackdropType.Mica,
            true);
        ApplicationAccentColorManager.ApplySystemAccent();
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

    private void OnBleEventJsonReceived(string json)
    {
        if (_settings is null || _callNotifier is null || _fileTransfer is null || _client is null)
            return;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("t", out var tProp) ? tProp.GetString() ?? "" : "";
            string deviceName = string.IsNullOrWhiteSpace(_client.ConnectedDeviceName) ? "手机" : _client.ConnectedDeviceName;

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
                case "notif":
                    {
                        if (!_settings.EnableNotificationMirror) break;
                        string key = root.TryGetProperty("key", out var k) ? k.GetString() ?? "" : "";
                        string app = root.TryGetProperty("app", out var a) ? a.GetString() ?? "手机通知" : "手机通知";
                        string title = root.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "";
                        string body = root.TryGetProperty("text", out var bd) ? bd.GetString() ?? "" : "";
                        _callNotifier.ShowMirroredNotification(key, app, title, body, deviceName);
                        break;
                    }
                case "xfer_ready":
                    {
                        string ip = root.TryGetProperty("ip", out var ipP) ? ipP.GetString() ?? "" : "";
                        int port = root.TryGetProperty("port", out var ptP) ? ptP.GetInt32() : 0;
                        string token = root.TryGetProperty("token", out var tkP) ? tkP.GetString() ?? "" : "";
                        string name = root.TryGetProperty("name", out var nmP) ? nmP.GetString() ?? "file.bin" : "file.bin";
                        long size = root.TryGetProperty("size", out var szP) ? szP.GetInt64() : -1;
                        bool needHotspot = root.TryGetProperty("needHotspot", out var nhP) && nhP.GetBoolean();
                        if (!string.IsNullOrWhiteSpace(ip) && port > 0 && !string.IsNullOrWhiteSpace(token))
                        {
                            _fileTransfer.HandleIncomingTransferOffer(ip, port, token, name, size, needHotspot);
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

        _batteryAlert?.HandleStatus(_client.ConnectionState, _client.CurrentStatus, _client.ConnectedDeviceName);

        if (_client.ConnectionState != BleConnectionState.Connected)
        {
            _lastKnownHotspotEnabled = false;
            _pendingAutoConnect = false;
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

        var trayMenuFont = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        var signalMenu = new ContextMenu { FontFamily = trayMenuFont };
        signalMenu.Items.Add(CreateMenuItem("打开控制面板", SymbolRegular.Window20, (_, _) =>
            Dispatcher.BeginInvoke(() => _flyout?.ShowFlyout(), DispatcherPriority.Background)));
        signalMenu.Items.Add(CreateMenuItem("开关手机热点", SymbolRegular.Wifi120, async (_, _) =>
        {
            if (_client?.ConnectionState == BleConnectionState.Connected)
            {
                await ToggleHotspotFromUiAsync();
            }
            else
            {
                _flyout?.ShowFlyout();
            }
        }));
        signalMenu.Items.Add(CreateMenuItem("发送剪贴板到手机", SymbolRegular.ClipboardPaste20, async (_, _) => await SendClipboardToPhoneAsync()));
        signalMenu.Items.Add(CreateMenuItem("无网快传文件到手机...", SymbolRegular.Share20, async (_, _) => await SendFileToPhoneFromPickerAsync()));
        signalMenu.Items.Add(CreateMenuItem("设置...", SymbolRegular.Settings20, (_, _) => OpenSettingsDialog()));
        signalMenu.Items.Add(new Separator());
        signalMenu.Items.Add(CreateMenuItem("退出", SymbolRegular.ArrowExit20, (_, _) => ExitApplication()));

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

        var networkMenu = new ContextMenu { FontFamily = trayMenuFont };
        networkMenu.Items.Add(CreateMenuItem("自定义显示文本...", SymbolRegular.Edit20, (_, _) => OpenCustomNetworkTextDialog()));
        networkMenu.Items.Add(CreateMenuItem("恢复自动显示 (跟随手机)", SymbolRegular.ArrowReset20, (_, _) =>
        {
            if (_settings is null) return;
            _settings.CustomNetworkText = "";
            _settings.Save();
            UpdateTrayIcons(force: true);
        }));
        networkMenu.Items.Add(new Separator());
        networkMenu.Items.Add(CreateMenuItem("打开控制面板", SymbolRegular.Window20, (_, _) =>
            Dispatcher.BeginInvoke(() => _flyout?.ShowFlyout(), DispatcherPriority.Background)));
        networkMenu.Items.Add(CreateMenuItem("设置...", SymbolRegular.Settings20, (_, _) => OpenSettingsDialog()));
        networkMenu.Items.Add(CreateMenuItem("退出", SymbolRegular.ArrowExit20, (_, _) => ExitApplication()));

        _networkNotifyIcon = new TrayNotifyIcon
        {
            FocusOnLeftClick = false,
            MenuOnRightClick = true,
            Menu = networkMenu,
            TooltipText = "AirTether - 网络制式",
            Icon = TrayIconRenderer.RenderNetworkTextIcon(initialConn, initialStatus, _settings?.CustomNetworkText, isLightTaskbar)
        };
        _networkNotifyIcon.LeftClick += OnTrayIconLeftClick;
        _networkNotifyIcon.Register();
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
        var dlg = new SettingsWindow(_settings);
        if (dlg.ShowDialog() == true)
        {
            _client?.OnSettingsUpdated();
            _proximityLock?.OnSettingsUpdated();
            _batteryAlert?.Reset();
            UpdateTrayIcons(force: true);
        }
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

        _isOpeningFromTray = true;
        try
        {
            // Wpf.Ui.Tray fires LeftClick on WM_LBUTTONDOWN; wait for mouse-up so the taskbar/overflow tray releases focus first.
            for (int i = 0; i < 27 && (GetAsyncKeyState(VkLbutton) & 0x8000) != 0; i++)
            {
                await Task.Delay(15);
            }
            await Task.Delay(25);
            _flyout.ShowFlyout();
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
            string sigKey = $"{(int)connState}:{bars}:{hsEnabled}:{isLightTaskbar}";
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

        _proximityLock?.Dispose();
        _proximityLock = null;

        _wifiConnector?.Dispose();
        _wifiConnector = null;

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
