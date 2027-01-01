using AirTether.Models;

namespace AirTether.Services;

/// <summary>
/// Tracks phone battery level &amp; charging state per connected device to fire one-shot
/// Windows native notifications on low battery and full charge (100%).
/// </summary>
public sealed class BatteryAlertService
{
    private sealed class DeviceBatteryState
    {
        public bool LowAlertSent;
        public bool FullAlertSent;
        public bool PeerAlertsEnabled = true;
    }

    private readonly AppSettings _settings;
    private readonly IncomingCallNotifier _notifier;
    private readonly Dictionary<ulong, DeviceBatteryState> _states = new();

    public BatteryAlertService(AppSettings settings, IncomingCallNotifier notifier)
    {
        _settings = settings;
        _notifier = notifier;
    }

    public void Reset()
    {
        foreach (var st in _states.Values)
        {
            st.LowAlertSent = false;
            st.FullAlertSent = false;
        }
    }

    public void ResetDevice(ulong address)
    {
        _states.Remove(address);
    }

    public void SetDeviceEnabled(ulong address, bool enabled)
    {
        if (!_states.TryGetValue(address, out var st))
        {
            st = new DeviceBatteryState();
            _states[address] = st;
        }
        st.PeerAlertsEnabled = enabled;
        if (!enabled)
        {
            st.LowAlertSent = false;
            st.FullAlertSent = false;
        }
    }

    public void HandleStatus(BleConnectionState connectionState, HotspotStatus status, string deviceName)
    {
        if (connectionState != BleConnectionState.Connected)
        {
            Reset();
            return;
        }
        HandleDeviceStatus(0, status, deviceName);
    }

    public void HandleDeviceStatus(ulong address, HotspotStatus status, string deviceName)
    {
        if (!_settings.EnableBatteryAlerts) return;

        if (!_states.TryGetValue(address, out var st))
        {
            st = new DeviceBatteryState();
            _states[address] = st;
        }
        if (!st.PeerAlertsEnabled) return;

        int pct = status.BatteryPercent;
        if (pct < 0 || pct > 100) return;

        int lowThreshold = Math.Clamp(_settings.LowBatteryThreshold, 5, 50);

        if (!status.IsCharging && pct <= lowThreshold)
        {
            if (!st.LowAlertSent)
            {
                st.LowAlertSent = true;
                _notifier.ShowBatteryAlert(
                    $"手机电量低 ({pct}%)",
                    "请及时为手机充电，避免连接中断",
                    deviceName);
            }
        }
        else if (status.IsCharging || pct >= lowThreshold + 5)
        {
            st.LowAlertSent = false;
        }

        if (status.IsCharging && pct >= 100)
        {
            if (!st.FullAlertSent)
            {
                st.FullAlertSent = true;
                _notifier.ShowBatteryAlert(
                    "手机已充满电 (100%)",
                    "可以拔下充电器以保护电池健康",
                    deviceName);
            }
        }
        else if (!status.IsCharging || pct <= 97)
        {
            st.FullAlertSent = false;
        }
    }
}
