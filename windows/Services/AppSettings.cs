using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace AirTether.Services;

public sealed class AppSettings
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AirTether");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    public ulong? LastDeviceAddress { get; set; }
    public string LastDeviceName { get; set; } = "";
    public bool AutoReconnect { get; set; } = true;
    public bool AutoConnectHotspotWifi { get; set; } = true;
    public string FallbackHotspotSsid { get; set; } = "";
    public string CustomNetworkText { get; set; } = "";
    public bool ShowNetworkTrayIcon { get; set; } = true;
    public string ThemePreference { get; set; } = "System"; // "System", "Light", "Dark"
    public string DownloadDirectory { get; set; } = "";

    // Feature #2: Proximity auto-lock
    public bool EnableProximityLock { get; set; } = false;
    public int ProximityRssiThreshold { get; set; } = -80;
    public int ProximityLockDelaySeconds { get; set; } = 12;

    // Feature #4: Clipboard / URL handoff
    public bool AutoOpenHandoffUrl { get; set; } = false;

    // Feature #1 & #5: OTP auto-copy, battery alerts & notification mirror
    public bool EnableOtpAutoCopy { get; set; } = true;
    public bool EnableBatteryAlerts { get; set; } = true;
    public int LowBatteryThreshold { get; set; } = 20;
    public bool EnableNotificationMirror { get; set; } = true;

    // Explorer context menu: "使用AirTether发送到手机"
    public bool EnableExplorerContextMenu { get; set; } = true;

    public string GetEffectiveDownloadDirectory()
    {
        if (!string.IsNullOrWhiteSpace(DownloadDirectory))
        {
            return DownloadDirectory.Trim();
        }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "AirTether");
    }

    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "AirTether";
    private const string ContextMenuShellKeyPath = @"Software\Classes\*\shell\AirTetherSendToPhone";
    private const string ContextMenuLabel = "使用AirTether发送到手机";

    public static void SetExplorerContextMenu(bool enable)
    {
        try
        {
            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return;

                using var shellKey = Registry.CurrentUser.CreateSubKey(ContextMenuShellKeyPath, writable: true);
                if (shellKey is null) return;
                shellKey.SetValue(null, ContextMenuLabel);
                shellKey.SetValue("Icon", $"\"{exePath}\",0");

                using var cmdKey = shellKey.CreateSubKey("command", writable: true);
                cmdKey?.SetValue(null, $"\"{exePath}\" --send \"%1\"");
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(ContextMenuShellKeyPath, throwOnMissingSubKey: false);
            }
        }
        catch
        {
            // Ignore registry write failures
        }
    }

    public static bool IsRunAtStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
            return key?.GetValue(StartupValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetRunAtStartup(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(StartupRunKeyPath, writable: true);
            if (key is null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry write failures
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch
        {
            // Ignore corrupted settings
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors
        }
    }
}
