using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AirTether.Models;
using AirTether.Services;
using Wpf.Ui.Controls;

namespace AirTether.Views;

public partial class SettingsWindow : FluentWindow
{
    private readonly AppSettings _settings;
    private readonly Action _onSettingsChanged;
    private bool _isInitializing;
    private bool _lastPeerConnected;
    private PeerCapabilities _lastPeerCaps = new();

    public SettingsWindow(AppSettings settings, Action onSettingsChanged)
    {
        InitializeComponent();
        _settings = settings;
        _onSettingsChanged = onSettingsChanged;

        ReloadFromSettings();
        WireImmediateHandlers();
    }

    public void ReloadFromSettings()
    {
        _isInitializing = true;
        try
        {
            ChkAutoReconnect.IsChecked = _settings.AutoReconnect;
            ChkAutoConnectWifi.IsChecked = _settings.AutoConnectHotspotWifi;
            TbFallbackSsid.Text = _settings.FallbackHotspotSsid;
            ChkShowNetworkTrayIcon.IsChecked = _settings.ShowNetworkTrayIcon;
            TbCustomNetworkText.Text = _settings.CustomNetworkText;
            ExpNetworkTrayIcon.IsExpanded = _settings.ShowNetworkTrayIcon;

            ChkOtpAutoCopy.IsChecked = _settings.EnableOtpAutoCopy;
            ChkNotifMirror.IsChecked = _settings.EnableNotificationMirror;
            ChkAutoOpenUrl.IsChecked = _settings.AutoOpenHandoffUrl;
            TbDownloadDirDisplay.Text = _settings.GetEffectiveDownloadDirectory();
            TbDownloadDirDisplay.ToolTip = TbDownloadDirDisplay.Text;
            ChkBatteryAlerts.IsChecked = _settings.EnableBatteryAlerts;
            NbLowBattery.Value = _settings.LowBatteryThreshold;
            ExpBatteryAlerts.IsExpanded = _settings.EnableBatteryAlerts;

            ChkProximityLock.IsChecked = _settings.EnableProximityLock;
            NbRssiThreshold.Value = _settings.ProximityRssiThreshold;
            NbLockDelay.Value = _settings.ProximityLockDelaySeconds;
            ExpProximityLock.IsExpanded = _settings.EnableProximityLock;

            ChkRunAtStartup.IsChecked = AppSettings.IsRunAtStartupEnabled();
            ChkExplorerContextMenu.IsChecked = _settings.EnableExplorerContextMenu;

            string pref = string.IsNullOrWhiteSpace(_settings.ThemePreference) ? "System" : _settings.ThemePreference;
            foreach (var item in CmbTheme.Items)
            {
                if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, pref, StringComparison.OrdinalIgnoreCase))
                {
                    CmbTheme.SelectedItem = cbi;
                    break;
                }
            }
            if (CmbTheme.SelectedItem is null && CmbTheme.Items.Count > 0)
            {
                CmbTheme.SelectedIndex = 0;
            }

            UpdateDependentControlsState();
            UpdatePeerCapabilityHint(_lastPeerConnected, _lastPeerCaps);
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void WireImmediateHandlers()
    {
        ChkAutoReconnect.Checked += (_, _) => CommitChangesImmediate();
        ChkAutoReconnect.Unchecked += (_, _) => CommitChangesImmediate();

        ChkAutoConnectWifi.Checked += (_, _) => CommitChangesImmediate();
        ChkAutoConnectWifi.Unchecked += (_, _) => CommitChangesImmediate();

        TbFallbackSsid.TextChanged += (_, _) => CommitChangesImmediate();
        TbCustomNetworkText.TextChanged += (_, _) => CommitChangesImmediate();

        ChkShowNetworkTrayIcon.Checked += (_, _) =>
        {
            if (!_isInitializing) ExpNetworkTrayIcon.IsExpanded = true;
            UpdateDependentControlsState();
            CommitChangesImmediate();
        };
        ChkShowNetworkTrayIcon.Unchecked += (_, _) =>
        {
            UpdateDependentControlsState();
            CommitChangesImmediate();
        };

        ChkOtpAutoCopy.Checked += (_, _) =>
        {
            CommitChangesImmediate();
            UpdatePeerCapabilityHint(_lastPeerConnected, _lastPeerCaps);
        };
        ChkOtpAutoCopy.Unchecked += (_, _) =>
        {
            CommitChangesImmediate();
            UpdatePeerCapabilityHint(_lastPeerConnected, _lastPeerCaps);
        };

        ChkNotifMirror.Checked += (_, _) =>
        {
            CommitChangesImmediate();
            UpdatePeerCapabilityHint(_lastPeerConnected, _lastPeerCaps);
        };
        ChkNotifMirror.Unchecked += (_, _) =>
        {
            CommitChangesImmediate();
            UpdatePeerCapabilityHint(_lastPeerConnected, _lastPeerCaps);
        };

        ChkAutoOpenUrl.Checked += (_, _) => CommitChangesImmediate();
        ChkAutoOpenUrl.Unchecked += (_, _) => CommitChangesImmediate();

        ChkBatteryAlerts.Checked += (_, _) =>
        {
            if (!_isInitializing) ExpBatteryAlerts.IsExpanded = true;
            UpdateDependentControlsState();
            CommitChangesImmediate();
        };
        ChkBatteryAlerts.Unchecked += (_, _) =>
        {
            UpdateDependentControlsState();
            CommitChangesImmediate();
        };

        NbLowBattery.ValueChanged += (_, _) => CommitChangesImmediate();
        NbLowBattery.LostFocus += (_, _) => CommitChangesImmediate();

        ChkProximityLock.Checked += (_, _) =>
        {
            if (!_isInitializing) ExpProximityLock.IsExpanded = true;
            UpdateDependentControlsState();
            CommitChangesImmediate();
        };
        ChkProximityLock.Unchecked += (_, _) =>
        {
            UpdateDependentControlsState();
            CommitChangesImmediate();
        };

        NbRssiThreshold.ValueChanged += (_, _) => CommitChangesImmediate();
        NbRssiThreshold.LostFocus += (_, _) => CommitChangesImmediate();
        NbLockDelay.ValueChanged += (_, _) => CommitChangesImmediate();
        NbLockDelay.LostFocus += (_, _) => CommitChangesImmediate();

        ChkRunAtStartup.Checked += (_, _) =>
        {
            if (!_isInitializing) AppSettings.SetRunAtStartup(true);
        };
        ChkRunAtStartup.Unchecked += (_, _) =>
        {
            if (!_isInitializing) AppSettings.SetRunAtStartup(false);
        };

        ChkExplorerContextMenu.Checked += (_, _) => CommitChangesImmediate();
        ChkExplorerContextMenu.Unchecked += (_, _) => CommitChangesImmediate();

        CmbTheme.SelectionChanged += (_, _) => CommitChangesImmediate();
    }

    private void UpdateDependentControlsState()
    {
        bool netIconEnabled = ChkShowNetworkTrayIcon.IsChecked == true;
        RowCustomNetworkText.IsEnabled = netIconEnabled;
        TbCustomNetworkText.IsEnabled = netIconEnabled;

        bool batteryEnabled = ChkBatteryAlerts.IsChecked == true;
        RowLowBattery.IsEnabled = batteryEnabled;
        NbLowBattery.IsEnabled = batteryEnabled;

        bool proximityEnabled = ChkProximityLock.IsChecked == true;
        PanelProximityOptions.IsEnabled = proximityEnabled;
        NbRssiThreshold.IsEnabled = proximityEnabled;
        NbLockDelay.IsEnabled = proximityEnabled;
    }

    public void UpdatePeerCapabilityHint(bool isConnected, PeerCapabilities caps)
    {
        _lastPeerConnected = isConnected;
        _lastPeerCaps = caps;

        if (isConnected && caps.Known)
        {
            if ((_settings.EnableNotificationMirror || _settings.EnableOtpAutoCopy) && !caps.NotificationAccessGranted)
            {
                InfoBarPeerCaps.Message = "手机端尚未授予“通知使用权”，通知镜像与验证码秒传暂无法生效，请在手机端设置页开启。";
                InfoBarPeerCaps.IsOpen = true;
                return;
            }
            if (_settings.EnableNotificationMirror && !caps.NotificationMirrorEnabled)
            {
                InfoBarPeerCaps.Message = "手机端已关闭“通知镜像到电脑”开关，如需同步通知请在手机端开启。";
                InfoBarPeerCaps.IsOpen = true;
                return;
            }
            if (_settings.EnableOtpAutoCopy && !caps.OtpSyncEnabled)
            {
                InfoBarPeerCaps.Message = "手机端已关闭“验证码秒传”开关，如需自动复制验证码请在手机端开启。";
                InfoBarPeerCaps.IsOpen = true;
                return;
            }
        }

        InfoBarPeerCaps.IsOpen = false;
    }

    private static int ReadIntFromNumberBox(NumberBox numberBox, int fallback, int min, int max)
    {
        if (numberBox.Value.HasValue && !double.IsNaN(numberBox.Value.Value))
        {
            return Math.Clamp((int)Math.Round(numberBox.Value.Value), min, max);
        }
        if (int.TryParse(numberBox.Text?.Trim(), out int parsed))
        {
            return Math.Clamp(parsed, min, max);
        }
        return Math.Clamp(fallback, min, max);
    }

    private void CommitChangesImmediate()
    {
        if (_isInitializing) return;

        _settings.AutoReconnect = ChkAutoReconnect.IsChecked == true;
        _settings.AutoConnectHotspotWifi = ChkAutoConnectWifi.IsChecked == true;
        _settings.FallbackHotspotSsid = TbFallbackSsid.Text.Trim();
        _settings.ShowNetworkTrayIcon = ChkShowNetworkTrayIcon.IsChecked == true;
        _settings.CustomNetworkText = TbCustomNetworkText.Text.Trim();

        _settings.EnableOtpAutoCopy = ChkOtpAutoCopy.IsChecked == true;
        _settings.EnableNotificationMirror = ChkNotifMirror.IsChecked == true;
        _settings.AutoOpenHandoffUrl = ChkAutoOpenUrl.IsChecked == true;
        _settings.EnableBatteryAlerts = ChkBatteryAlerts.IsChecked == true;
        _settings.LowBatteryThreshold = ReadIntFromNumberBox(
            NbLowBattery, _settings.LowBatteryThreshold, 5, 50);

        _settings.EnableProximityLock = ChkProximityLock.IsChecked == true;
        _settings.ProximityRssiThreshold = ReadIntFromNumberBox(
            NbRssiThreshold, _settings.ProximityRssiThreshold, -95, -55);
        _settings.ProximityLockDelaySeconds = ReadIntFromNumberBox(
            NbLockDelay, _settings.ProximityLockDelaySeconds, 5, 60);
        _settings.EnableExplorerContextMenu = ChkExplorerContextMenu.IsChecked == true;
        AppSettings.SetExplorerContextMenu(_settings.EnableExplorerContextMenu);

        if (CmbTheme.SelectedItem is ComboBoxItem cbi && cbi.Tag is string tag)
        {
            _settings.ThemePreference = tag;
        }

        _settings.Save();
        _onSettingsChanged();
    }

    private void BtnBrowseDownloadDir_Click(object sender, RoutedEventArgs e)
    {
        string currentDir = _settings.GetEffectiveDownloadDirectory();
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择无网快传接收保存目录",
            InitialDirectory = Directory.Exists(currentDir) ? currentDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.DownloadDirectory = dlg.FolderName.Trim();
            TbDownloadDirDisplay.Text = _settings.GetEffectiveDownloadDirectory();
            TbDownloadDirDisplay.ToolTip = TbDownloadDirDisplay.Text;
            _settings.Save();
            _onSettingsChanged();
        }
    }

    private void BtnOpenDownloadDir_Click(object sender, RoutedEventArgs e)
    {
        string dir = _settings.GetEffectiveDownloadDirectory();
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch
        {
            // Ignore explorer launch errors
        }
    }
}
