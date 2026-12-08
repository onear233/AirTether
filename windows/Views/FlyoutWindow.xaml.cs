using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AirTether.Models;
using AirTether.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AirTether.Views;

public partial class FlyoutWindow : FluentWindow
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private readonly BleHotspotClient _client;
    private readonly AppSettings _settings;
    private readonly Func<Task> _toggleHotspotAsync;
    private readonly Func<Task> _sendClipboardAsync;
    private readonly Func<Task> _sendFileAsync;
    private readonly Action _openSettingsAction;
    private readonly Action _exitAction;
    private DateTime _lastShownUtc = DateTime.MinValue;

    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);

    public FlyoutWindow(
        BleHotspotClient client,
        AppSettings settings,
        Func<Task> toggleHotspotAsync,
        Func<Task> sendClipboardAsync,
        Func<Task> sendFileAsync,
        Action openSettingsAction,
        Action exitAction)
    {
        InitializeComponent();
        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
        SourceInitialized += (_, _) => ApplyWin11RoundedCorners();

        _client = client;
        _settings = settings;
        _toggleHotspotAsync = toggleHotspotAsync;
        _sendClipboardAsync = sendClipboardAsync;
        _sendFileAsync = sendFileAsync;
        _openSettingsAction = openSettingsAction;
        _exitAction = exitAction;

        Deactivated += (_, _) =>
        {
            if ((DateTime.UtcNow - _lastShownUtc).TotalMilliseconds < 280)
            {
                Dispatcher.BeginInvoke(BringToForeground, DispatcherPriority.Input);
                return;
            }
            LastHiddenUtc = DateTime.UtcNow;
            Hide();
        };

        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                PositionAboveTaskbar();
            }
        };

        _client.StateChanged += () => Dispatcher.BeginInvoke(RefreshUi);
        _client.DevicesUpdated += () => Dispatcher.BeginInvoke(RefreshDeviceList);

        RefreshUi();
        RefreshDeviceList();
    }

    private void ApplyWin11RoundedCorners()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    public void SetWifiStatusMessage(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            TbWifiStatus.Text = message;
            TbWifiStatus.ToolTip = string.IsNullOrWhiteSpace(message) ? null : message;
        });
    }

    public void ShowFlyout()
    {
        _lastShownUtc = DateTime.UtcNow;
        RefreshUi();
        RefreshDeviceList();
        if (!IsVisible)
        {
            PositionAboveTaskbar();
            Show();
            ApplyWin11RoundedCorners();
            UpdateLayout();
            PositionAboveTaskbar();
        }
        else
        {
            PositionAboveTaskbar();
        }
        BringToForeground();
    }

    private void BringToForeground()
    {
        if (!IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
        Activate();
    }

    public void PositionAboveTaskbar()
    {
        var workArea = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 440;

        Left = workArea.Right - w - 12;
        Top = workArea.Bottom - h - 12;
    }

    public void RefreshUi()
    {
        var conn = _client.ConnectionState;
        var st = _client.CurrentStatus;
        bool connected = conn == BleConnectionState.Connected;

        var primaryTextBrush = ResolveBrush("TextFillColorPrimaryBrush", System.Windows.Media.Brushes.White);
        var secondaryTextBrush = ResolveBrush("TextFillColorSecondaryBrush", System.Windows.Media.Brushes.LightGray);
        var cardBgBrush = ResolveBrush("CardBackgroundFillColorDefaultBrush", new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2D, 0x2D, 0x2D)));
        var cardStrokeBrush = ResolveBrush("ControlStrokeColorDefaultBrush", new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255)));
        var subtleSecondaryBrush = ResolveBrush("SubtleFillColorSecondaryBrush", new SolidColorBrush(System.Windows.Media.Color.FromArgb(30, 255, 255, 255)));
        var accentPrimaryBrush = ResolveBrush("SystemAccentColorPrimaryBrush", new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x78, 0xD4)));
        var accentSecondaryBrush = ResolveBrush("SystemAccentColorSecondaryBrush", new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x5A, 0x9E)));
        var textOnAccentBrush = ResolveBrush("TextOnAccentFillColorPrimaryBrush", System.Windows.Media.Brushes.White);
        var dimBarBrush = ResolveBrush("ControlStrongFillColorDisabledBrush", new SolidColorBrush(System.Windows.Media.Color.FromArgb(68, 255, 255, 255)));
        var onAccentSubtleBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(48, 255, 255, 255));

        // Top-left status badge: centered phone icon when disconnected; network tag + 4 signal bars when connected
        IconDisconnectedBadge.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        GridSignalBadge.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;

        int activeBars = connected ? Math.Clamp(st.SignalBars, 0, 4) : 0;
        Border[] bars = [Bar1, Bar2, Bar3, Bar4];
        for (int i = 0; i < bars.Length; i++)
        {
            bars[i].Background = i < activeBars ? primaryTextBrush : dimBarBrush;
        }
        TbNetTag.Text = connected ? st.MicroNetworkTag : "";

        // Header text
        TbDeviceName.Text = conn switch
        {
            BleConnectionState.Connected => string.IsNullOrWhiteSpace(_client.ConnectedDeviceName) ? "已连接手机" : _client.ConnectedDeviceName,
            BleConnectionState.Connecting => $"正在连接 {_client.ConnectedDeviceName}...",
            _ => "未连接手机"
        };

        TbSubStatus.Text = conn switch
        {
            BleConnectionState.Connected => $"网络: {st.NetworkLabel}  ·  信号: {st.SignalBars}/4",
            BleConnectionState.Connecting => "正在建立 BLE GATT 连接...",
            _ => _client.IsScanning ? "正在扫描附近的手机 BLE 服务..." : "点击“扫描设备”以连接手机"
        };

        if (connected && st.BatteryPercent >= 0)
        {
            IconBattery.Symbol = st.IsCharging ? SymbolRegular.BatteryCharge20 : SymbolRegular.Battery520;
            TbBattery.Text = st.IsCharging ? $"充电 {st.BatteryPercent}%" : $"{st.BatteryPercent}%";
            BdBattery.Visibility = Visibility.Visible;
        }
        else
        {
            BdBattery.Visibility = Visibility.Collapsed;
        }

        string displaySsid = !string.IsNullOrWhiteSpace(st.Ssid)
            ? st.Ssid
            : _settings.FallbackHotspotSsid;

        // Hotspot Tile & Quick Actions
        BtnHotspotTile.IsEnabled = connected;
        BtnSendClipboard.IsEnabled = connected;
        BtnSendFile.IsEnabled = connected;

        if (!connected)
        {
            ApplyHotspotTileStyle(cardBgBrush, cardStrokeBrush, subtleSecondaryBrush, primaryTextBrush, secondaryTextBrush, subtleSecondaryBrush, secondaryTextBrush);
            ProgressHotspot.Visibility = Visibility.Collapsed;
            TbHotspotSubtitle.Text = "未连接手机";
            TbHotspotStatePill.Text = "不可用";
        }
        else if (st.IsTransitioning)
        {
            ApplyHotspotTileStyle(accentSecondaryBrush, accentSecondaryBrush, onAccentSubtleBrush, textOnAccentBrush, textOnAccentBrush, onAccentSubtleBrush, textOnAccentBrush);
            ProgressHotspot.Visibility = Visibility.Visible;
            ProgressHotspot.Foreground = textOnAccentBrush;
            TbHotspotSubtitle.Text = "正在切换热点状态...";
            TbHotspotStatePill.Text = "切换中";
        }
        else if (st.HotspotEnabled)
        {
            ApplyHotspotTileStyle(accentPrimaryBrush, accentPrimaryBrush, onAccentSubtleBrush, textOnAccentBrush, textOnAccentBrush, onAccentSubtleBrush, textOnAccentBrush);
            ProgressHotspot.Visibility = Visibility.Collapsed;
            TbHotspotSubtitle.Text = string.IsNullOrWhiteSpace(displaySsid) ? "已开启" : $"已开启 · {displaySsid}";
            TbHotspotStatePill.Text = "已开启";
        }
        else
        {
            ApplyHotspotTileStyle(cardBgBrush, cardStrokeBrush, subtleSecondaryBrush, primaryTextBrush, secondaryTextBrush, subtleSecondaryBrush, secondaryTextBrush);
            ProgressHotspot.Visibility = Visibility.Collapsed;
            TbHotspotSubtitle.Text = string.IsNullOrWhiteSpace(displaySsid) ? "已关闭 · 点击开启" : $"已关闭 · {displaySsid}";
            TbHotspotStatePill.Text = "已关闭";
        }

        // Scan / Disconnect buttons & empty-state consistency
        bool scanning = _client.IsScanning;
        IconScan.Visibility = scanning ? Visibility.Collapsed : Visibility.Visible;
        RingScan.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        TbScanLabel.Text = scanning ? "停止扫描" : "扫描设备";
        BtnDisconnect.Visibility = conn != BleConnectionState.Disconnected ? Visibility.Visible : Visibility.Collapsed;

        UpdateEmptyDevicesState(LvDevices.Items.Count);

        // Footer note
        if (!string.IsNullOrWhiteSpace(_client.LastError))
        {
            TbFooterNote.Text = _client.LastError;
            BdFooterNote.Visibility = Visibility.Visible;
        }
        else
        {
            BdFooterNote.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyHotspotTileStyle(
        System.Windows.Media.Brush background,
        System.Windows.Media.Brush border,
        System.Windows.Media.Brush iconBadgeBackground,
        System.Windows.Media.Brush titleForeground,
        System.Windows.Media.Brush subtitleForeground,
        System.Windows.Media.Brush pillBackground,
        System.Windows.Media.Brush pillForeground)
    {
        BtnHotspotTile.Background = background;
        BtnHotspotTile.BorderBrush = border;
        BdHotspotIcon.Background = iconBadgeBackground;
        IconHotspotTile.Foreground = titleForeground;
        TbHotspotTitle.Foreground = titleForeground;
        TbHotspotSubtitle.Foreground = subtitleForeground;
        BdHotspotPill.Background = pillBackground;
        TbHotspotStatePill.Foreground = pillForeground;
    }

    private System.Windows.Media.Brush ResolveBrush(string resourceKey, System.Windows.Media.Brush fallback)
    {
        return TryFindResource(resourceKey) as System.Windows.Media.Brush ?? fallback;
    }

    public void RefreshDeviceList()
    {
        var devices = _client.GetTargetDevices();
        LvDevices.ItemsSource = devices;
        UpdateEmptyDevicesState(devices.Count);
    }

    private void UpdateEmptyDevicesState(int deviceCount)
    {
        bool empty = deviceCount == 0;
        SpEmptyDevices.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!empty) return;

        bool scanning = _client.IsScanning;
        RingEmptyScan.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        TbEmptyDevices.Text = scanning
            ? "正在搜索附近的手机 BLE 服务..."
            : "暂无发现设备，请点击“扫描设备”并确保手机端已开启 BLE 服务";
    }

    private async void BtnHotspotTile_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected) return;
        BtnHotspotTile.IsEnabled = false;
        await _toggleHotspotAsync();
        BtnHotspotTile.IsEnabled = _client.ConnectionState == BleConnectionState.Connected;
    }

    private async void BtnSendClipboard_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected) return;
        await _sendClipboardAsync();
    }

    private async void BtnSendFile_Click(object sender, RoutedEventArgs e)
    {
        if (_client.ConnectionState != BleConnectionState.Connected) return;
        Hide();
        await _sendFileAsync();
    }

    private void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (_client.IsScanning)
        {
            _client.StopScan();
        }
        else
        {
            _client.StartScan();
        }
    }

    private async void BtnDisconnect_Click(object sender, RoutedEventArgs e)
    {
        await _client.DisconnectAsync();
    }

    private async void BtnConnectItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: DiscoveredBleDevice dev })
        {
            await _client.ConnectAsync(dev.Address, dev.DisplayTitle);
        }
    }

    private async void LvDevices_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (LvDevices.SelectedItem is DiscoveredBleDevice dev)
        {
            await _client.ConnectAsync(dev.Address, dev.DisplayTitle);
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        _openSettingsAction();
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e)
    {
        _exitAction();
    }
}
