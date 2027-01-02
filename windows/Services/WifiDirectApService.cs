using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

namespace AirTether.Services;

public sealed record WifiDirectApInfo(string Ssid, string Passphrase, string LocalIp);

/// <summary>
/// Starts a non-admin Windows 10/11 Wi-Fi Direct Legacy SoftAP ("DIRECT-AT-AirTether")
/// via WinRT WiFiDirectAdvertisementPublisher so Android 10+ phones can silently join
/// without disconnecting either device's primary Wi-Fi or requiring Root/Shizuku.
/// Automatically keeps the AP warm for 60 seconds after transfers for zero-latency batching.
/// </summary>
public sealed class WifiDirectApService : IDisposable
{
    private const string DefaultSsid = "DIRECT-AT-AirTether";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly System.Threading.Timer _idleTimer;

    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectConnectionListener? _listener;
    private WifiDirectApInfo? _activeInfo;
    private volatile bool _disposed;

    public event Action<string>? StatusChanged;

    public bool IsActive =>
        !_disposed &&
        _activeInfo is not null &&
        _publisher?.Status == WiFiDirectAdvertisementPublisherStatus.Started;

    public WifiDirectApService()
    {
        _idleTimer = new System.Threading.Timer(_ =>
        {
            if (!_disposed)
            {
                AppLogger.Log("P2P", "Wi-Fi Direct 虚拟直连通道闲置 60 秒，自动关闭");
                Stop();
            }
        }, null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task<WifiDirectApInfo?> EnsureStartedAsync(CancellationToken ct = default)
    {
        if (_disposed) return null;

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeInfo is not null &&
                _publisher?.Status == WiFiDirectAdvertisementPublisherStatus.Started)
            {
                string? currentIp = FindWifiDirectLocalIp();
                if (!string.IsNullOrWhiteSpace(currentIp))
                {
                    _activeInfo = _activeInfo with { LocalIp = currentIp };
                }
                TouchKeepAliveLocked(60);
                return _activeInfo;
            }

            StopLocked();

            string passphrase = GeneratePassphrase(12);
            var publisher = new WiFiDirectAdvertisementPublisher();
            publisher.Advertisement.ListenStateDiscoverability =
                WiFiDirectAdvertisementListenStateDiscoverability.Normal;
            publisher.Advertisement.IsAutonomousGroupOwnerEnabled = true;
            publisher.Advertisement.LegacySettings.IsEnabled = true;
            publisher.Advertisement.LegacySettings.Ssid = DefaultSsid;
            publisher.Advertisement.LegacySettings.Passphrase = new PasswordCredential
            {
                Password = passphrase
            };

            var startedTcs = new TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            void OnStatusChanged(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
            {
                if (args.Status == WiFiDirectAdvertisementPublisherStatus.Started ||
                    args.Status == WiFiDirectAdvertisementPublisherStatus.Aborted ||
                    args.Status == WiFiDirectAdvertisementPublisherStatus.Stopped)
                {
                    startedTcs.TrySetResult(args.Status);
                }
            }

            publisher.StatusChanged += OnStatusChanged;

            var listener = new WiFiDirectConnectionListener();
            listener.ConnectionRequested += OnConnectionRequested;

            _publisher = publisher;
            _listener = listener;

            try
            {
                publisher.Start();
            }
            catch (Exception ex)
            {
                AppLogger.Log("P2P", $"启动 Wi-Fi Direct 虚拟 AP 异常: {ex.Message}");
                publisher.StatusChanged -= OnStatusChanged;
                StopLocked();
                return null;
            }

            WiFiDirectAdvertisementPublisherStatus status;
            if (publisher.Status == WiFiDirectAdvertisementPublisherStatus.Started)
            {
                status = WiFiDirectAdvertisementPublisherStatus.Started;
            }
            else
            {
                try
                {
                    status = await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                }
                catch
                {
                    status = publisher.Status;
                }
            }
            publisher.StatusChanged -= OnStatusChanged;

            if (status != WiFiDirectAdvertisementPublisherStatus.Started)
            {
                AppLogger.Log("P2P", $"Wi-Fi Direct 虚拟 AP 未就绪 (Status={status})");
                StopLocked();
                return null;
            }

            string? localIp = null;
            for (int i = 0; i < 16; i++)
            {
                ct.ThrowIfCancellationRequested();
                localIp = FindWifiDirectLocalIp();
                if (!string.IsNullOrWhiteSpace(localIp)) break;
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            localIp ??= "192.168.137.1";

            string actualSsid = string.IsNullOrWhiteSpace(publisher.Advertisement.LegacySettings.Ssid)
                ? DefaultSsid
                : publisher.Advertisement.LegacySettings.Ssid;

            _activeInfo = new WifiDirectApInfo(actualSsid, passphrase, localIp);
            TouchKeepAliveLocked(60);
            AppLogger.Log("P2P", $"Wi-Fi Direct 虚拟 AP 已启动: SSID={actualSsid}, IP={localIp}");
            StatusChanged?.Invoke("Wi-Fi Direct 无感直连通道已就绪");
            return _activeInfo;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Log("P2P", $"Wi-Fi Direct 启动失败: {ex.Message}");
            StopLocked();
            return null;
        }
        finally
        {
            try { _lock.Release(); } catch { }
        }
    }

    private void OnConnectionRequested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        // LegacySettings Autonomous GO allows WPA2 passphrase join directly without pairing UI;
        // keeping the listener subscribed ensures Windows maintains the SoftAP session cleanly.
        try
        {
            using var req = args.GetConnectionRequest();
            AppLogger.Log("P2P", $"收到 Wi-Fi Direct 连接请求: {req.DeviceInformation?.Name}");
        }
        catch
        {
            // Ignore
        }
    }

    public void TouchKeepAlive(int idleSeconds = 60)
    {
        if (_disposed) return;
        TouchKeepAliveLocked(idleSeconds);
    }

    private void TouchKeepAliveLocked(int idleSeconds)
    {
        if (_disposed) return;
        try
        {
            _idleTimer.Change(TimeSpan.FromSeconds(Math.Clamp(idleSeconds, 10, 300)), Timeout.InfiniteTimeSpan);
        }
        catch
        {
            // Ignore
        }
    }

    public void Stop()
    {
        if (!_lock.Wait(1000)) return;
        try
        {
            StopLocked();
        }
        finally
        {
            try { _lock.Release(); } catch { }
        }
    }

    private void StopLocked()
    {
        try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }

        if (_listener is not null)
        {
            try { _listener.ConnectionRequested -= OnConnectionRequested; } catch { }
            _listener = null;
        }

        if (_publisher is not null)
        {
            try
            {
                if (_publisher.Status == WiFiDirectAdvertisementPublisherStatus.Started)
                {
                    _publisher.Stop();
                }
            }
            catch
            {
                // Ignore
            }
            _publisher = null;
        }

        _activeInfo = null;
    }

    private static string? FindWifiDirectLocalIp()
    {
        string? fallback = null;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            bool isWifiDirect = desc.Contains("wi-fi direct") || desc.Contains("wifi direct") ||
                (desc.Contains("local area connection*") && ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
            if (!isWifiDirect) continue;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string ip = ua.Address.ToString();
                if (ip.StartsWith("192.168.137.", StringComparison.Ordinal))
                {
                    return ip;
                }
                if (ip.StartsWith("192.168.", StringComparison.Ordinal) ||
                    ip.StartsWith("10.", StringComparison.Ordinal) ||
                    ip.StartsWith("172.", StringComparison.Ordinal))
                {
                    fallback ??= ip;
                }
            }
        }
        return fallback;
    }

    private static string GeneratePassphrase(int length)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var result = new char[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = chars[bytes[i] % chars.Length];
        }
        return new string(result);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        try { _idleTimer.Dispose(); } catch { }
        Stop();
        try { _lock.Dispose(); } catch { }
    }
}
