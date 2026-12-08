using System.Windows;
using AirTether.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace AirTether.Views;

public partial class SettingsWindow : FluentWindow
{
    private readonly AppSettings _settings;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
        _settings = settings;

        ChkAutoReconnect.IsChecked = _settings.AutoReconnect;
        ChkAutoConnectWifi.IsChecked = _settings.AutoConnectHotspotWifi;
        TbFallbackSsid.Text = _settings.FallbackHotspotSsid;
        TbCustomNetworkText.Text = _settings.CustomNetworkText;

        ChkNotifMirror.IsChecked = _settings.EnableNotificationMirror;
        ChkAutoOpenUrl.IsChecked = _settings.AutoOpenHandoffUrl;
        ChkBatteryAlerts.IsChecked = _settings.EnableBatteryAlerts;
        NbLowBattery.Value = _settings.LowBatteryThreshold;

        ChkProximityLock.IsChecked = _settings.EnableProximityLock;
        NbRssiThreshold.Value = _settings.ProximityRssiThreshold;
        NbLockDelay.Value = _settings.ProximityLockDelaySeconds;

        ChkBatteryAlerts.Checked += (_, _) => UpdateDependentControlsState();
        ChkBatteryAlerts.Unchecked += (_, _) => UpdateDependentControlsState();
        ChkProximityLock.Checked += (_, _) => UpdateDependentControlsState();
        ChkProximityLock.Unchecked += (_, _) => UpdateDependentControlsState();

        UpdateDependentControlsState();
    }

    private void UpdateDependentControlsState()
    {
        bool batteryEnabled = ChkBatteryAlerts.IsChecked == true;
        CardLowBattery.IsEnabled = batteryEnabled;
        NbLowBattery.IsEnabled = batteryEnabled;

        bool proximityEnabled = ChkProximityLock.IsChecked == true;
        CardRssiThreshold.IsEnabled = proximityEnabled;
        NbRssiThreshold.IsEnabled = proximityEnabled;
        CardLockDelay.IsEnabled = proximityEnabled;
        NbLockDelay.IsEnabled = proximityEnabled;
    }

    private static int ReadIntFromNumberBox(NumberBox numberBox, int fallback, int min, int max)
    {
        if (int.TryParse(numberBox.Text?.Trim(), out int parsed))
        {
            return Math.Clamp(parsed, min, max);
        }
        if (numberBox.Value.HasValue)
        {
            return Math.Clamp((int)Math.Round(numberBox.Value.Value), min, max);
        }
        return Math.Clamp(fallback, min, max);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoReconnect = ChkAutoReconnect.IsChecked == true;
        _settings.AutoConnectHotspotWifi = ChkAutoConnectWifi.IsChecked == true;
        _settings.FallbackHotspotSsid = TbFallbackSsid.Text.Trim();
        _settings.CustomNetworkText = TbCustomNetworkText.Text.Trim();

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

        _settings.Save();

        DialogResult = true;
        Close();
    }
}
