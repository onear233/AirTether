using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AirTether.Models;

namespace AirTether.Services;

/// <summary>
/// AirDrop-like bidirectional fast file transfer orchestrated via BLE handshake
/// and executed over local Hotspot / Wi-Fi LAN HTTP (no admin privileges required).
/// </summary>
public sealed class FileTransferService : IDisposable
{
    private readonly BleHotspotClient _client;
    private readonly AppSettings _settings;
    private readonly WifiAutoConnector _wifiConnector;
    private readonly IncomingCallNotifier _notifier;
    private readonly Func<string> _resolveTargetSsid;

    private TcpListener? _activeListener;
    private CancellationTokenSource? _serveCts;
    private CancellationTokenSource? _transferCts;
    private TaskCompletionSource<bool>? _outgoingCompletionTcs;

    public event Action<string>? StatusChanged;
    public event Action<FileTransferProgress>? ProgressChanged;

    public FileTransferService(
        BleHotspotClient client,
        AppSettings settings,
        WifiAutoConnector wifiConnector,
        IncomingCallNotifier notifier,
        Func<string> resolveTargetSsid)
    {
        _client = client;
        _settings = settings;
        _wifiConnector = wifiConnector;
        _notifier = notifier;
        _resolveTargetSsid = resolveTargetSsid;
    }

    public void CancelActiveTransfer()
    {
        try { _transferCts?.Cancel(); } catch { }
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult(false);
        StopServer();
        ProgressChanged?.Invoke(new FileTransferProgress(false));
        StatusChanged?.Invoke("已取消文件快传");
    }

    /// <summary>
    /// Direction A: Phone -> PC fast transfer triggered by BLE "xfer_ready" event.
    /// </summary>
    public void HandleIncomingTransferOffer(
        string ip,
        int port,
        string token,
        string fileName,
        long fileSize,
        bool needHotspot,
        ulong? sourceAddress = null,
        string? sourceSsid = null)
    {
        try { _transferCts?.Cancel(); } catch { }
        try { _transferCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _transferCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            string safeName = SanitizeFileName(fileName);
            string downloadDir = _settings.GetEffectiveDownloadDirectory();
            Directory.CreateDirectory(downloadDir);
            string destPath = GetUniquePath(Path.Combine(downloadDir, safeName));

            string sizeText = FormatFileSize(fileSize);
            StatusChanged?.Invoke($"正在接收手机文件: {safeName} ({sizeText})...");
            ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在接收: {safeName}", "正在连接手机传输通道...", 0, true));
            _notifier.ShowFileTransferToast("正在接收手机文件", $"{safeName} ({sizeText})");

            string url = $"http://{ip}:{port}/file?token={token}";
            bool wifiConnectTriggered = false;

            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

            try
            {
                for (int attempt = 1; attempt <= 12; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        reqCts.CancelAfter(TimeSpan.FromSeconds(15));
                        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, reqCts.Token).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            long expectedLen = resp.Content.Headers.ContentLength ?? fileSize;
                            await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            await using var fileStream = File.Create(destPath);

                            byte[] buffer = new byte[32 * 1024];
                            long totalRead = 0;
                            var sw = Stopwatch.StartNew();
                            long lastReportMs = -200;

                            while (true)
                            {
                                int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                                if (read <= 0) break;
                                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                                totalRead += read;

                                long elapsedMs = sw.ElapsedMilliseconds;
                                if (elapsedMs - lastReportMs >= 100)
                                {
                                    lastReportMs = elapsedMs;
                                    double speedMb = elapsedMs > 0 ? (totalRead / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0;
                                    double pct = expectedLen > 0 ? Math.Clamp(totalRead * 100.0 / expectedLen, 0, 100) : 0;
                                    string detail = expectedLen > 0
                                        ? $"{pct:F0}%  ·  {FormatFileSize(totalRead)} / {FormatFileSize(expectedLen)}  ·  {speedMb:F1} MB/s"
                                        : $"{FormatFileSize(totalRead)}  ·  {speedMb:F1} MB/s";
                                    ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在接收: {safeName}", detail, pct, expectedLen <= 0));
                                }
                            }
                            await fileStream.FlushAsync(ct).ConfigureAwait(false);

                            ProgressChanged?.Invoke(new FileTransferProgress(false));
                            StatusChanged?.Invoke($"已接收文件: {safeName}");
                            _notifier.ShowFileTransferToast("文件接收完成", $"{safeName} 已保存到 {downloadDir}", downloadDir);
                            await _client.SendEventJsonAsync(JsonSerializer.Serialize(new { t = "xfer_done", ok = true }), sourceAddress).ConfigureAwait(false);
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // If unreachable on first failure, auto-connect to phone's Wi-Fi hotspot
                        if (!wifiConnectTriggered && (needHotspot || _settings.AutoConnectHotspotWifi))
                        {
                            wifiConnectTriggered = true;
                            string ssid = !string.IsNullOrWhiteSpace(sourceSsid) ? sourceSsid.Trim() : _resolveTargetSsid();
                            if (!string.IsNullOrWhiteSpace(ssid))
                            {
                                StatusChanged?.Invoke($"正在通过热点 {ssid} 建立高速传输通道...");
                                ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在接收: {safeName}", $"1/2 正在连接热点 {ssid}...", 0, true));
                                _wifiConnector.TriggerConnect(ssid);
                            }
                        }
                    }

                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }

                ProgressChanged?.Invoke(new FileTransferProgress(false));
                StatusChanged?.Invoke($"接收文件失败: {safeName}（无法连接手机传输端口）");
                _notifier.ShowFileTransferToast("文件接收失败", $"无法连接到手机 ({ip}:{port})，请确认已连接同一网络或手机热点");
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                ProgressChanged?.Invoke(new FileTransferProgress(false));
            }
        });
    }

    /// <summary>
    /// Direction B: PC -> Phone fast transfer.
    /// Starts an ephemeral local HTTP server, ensures Hotspot/LAN connectivity, and sends BLE handshake.
    /// </summary>
    public async Task<bool> SendFileToPhoneAsync(string filePath, bool waitForCompletion = false)
    {
        if (!File.Exists(filePath) || _client.ConnectionState != BleConnectionState.Connected)
            return false;

        StopServer();
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult(false);

        var fileInfo = new FileInfo(filePath);
        string fileName = fileInfo.Name;
        long fileSize = fileInfo.Length;
        string token = Guid.NewGuid().ToString("N")[..10];

        try { _transferCts?.Cancel(); } catch { }
        try { _transferCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _transferCts = cts;
        var ct = cts.Token;

        // Prefer existing Wi-Fi LAN IP if available; otherwise auto-open hotspot & connect PC (unless phone is in Basic Mode)
        var (localIp, hasWifiIp) = FindPreferredLocalIp();
        if ((!hasWifiIp || string.IsNullOrWhiteSpace(localIp)) &&
            !_client.CurrentStatus.HotspotEnabled &&
            !_client.CurrentStatus.IsBasicMode)
        {
            StatusChanged?.Invoke("无网快传：正在开启手机热点并连接...");
            ProgressChanged?.Invoke(new FileTransferProgress(true, $"准备发送: {fileName}", "1/2 正在开启手机热点并连接...", 0, true));
            await _client.SendCommandAsync(BleCommand.HotspotOn).ConfigureAwait(false);
            string ssid = _resolveTargetSsid();
            if (!string.IsNullOrWhiteSpace(ssid))
            {
                _wifiConnector.TriggerConnect(ssid);
            }

            try
            {
                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    var (refreshedIp, refreshedWifi) = FindPreferredLocalIp();
                    if (refreshedWifi && !string.IsNullOrWhiteSpace(refreshedIp))
                    {
                        localIp = refreshedIp;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ProgressChanged?.Invoke(new FileTransferProgress(false));
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(localIp))
        {
            ProgressChanged?.Invoke(new FileTransferProgress(false));
            StatusChanged?.Invoke("快传失败：未找到可用的局域网或热点 IP");
            _notifier.ShowFileTransferToast("快传启动失败", "电脑未连接到 Wi-Fi 或手机热点");
            return false;
        }

        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _activeListener = listener;
        _serveCts = cts;
        var completionTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _outgoingCompletionTcs = completionTcs;

        _ = Task.Run(() => ServeFileLoopAsync(listener, filePath, fileName, fileSize, token, ct), ct);

        StatusChanged?.Invoke($"正在发送文件到手机: {fileName} ({FormatFileSize(fileSize)})...");
        ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在发送: {fileName}", $"等待手机接收 ({FormatFileSize(fileSize)})...", 0, true));
        string handshakeJson = JsonSerializer.Serialize(new
        {
            t = "xfer_pull_start",
            ip = localIp,
            port,
            token,
            name = fileName,
            size = fileSize
        });

        bool sent = await _client.SendEventJsonAsync(handshakeJson).ConfigureAwait(false);
        if (!sent)
        {
            Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult(false);
            StopServer();
            ProgressChanged?.Invoke(new FileTransferProgress(false));
            StatusChanged?.Invoke("发送快传指令失败");
            return false;
        }

        if (!waitForCompletion)
            return true;

        try
        {
            using var reg = ct.Register(() => completionTcs.TrySetResult(false));
            return await completionTcs.Task.ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    public void OnPhoneTransferAck(bool ok, string message)
    {
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult(ok);
        StopServer();
        ProgressChanged?.Invoke(new FileTransferProgress(false));
        if (ok)
        {
            StatusChanged?.Invoke($"文件已发送到手机 ({message})");
            _notifier.ShowFileTransferToast("文件发送成功", $"手机已保存: {message}");
        }
        else
        {
            StatusChanged?.Invoke($"手机接收文件失败: {message}");
            _notifier.ShowFileTransferToast("文件发送失败", message);
        }
    }

    private async Task ServeFileLoopAsync(
        TcpListener listener,
        string filePath,
        string fileName,
        long fileSize,
        string expectedToken,
        CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                using (client)
                await using (var stream = client.GetStream())
                {
                    client.ReceiveTimeout = 10000;
                    client.SendTimeout = 30000;

                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string? requestLine = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(requestLine)) continue;

                    while (true)
                    {
                        string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(line)) break;
                    }

                    if (!requestLine.Contains($"token={expectedToken}", StringComparison.Ordinal))
                    {
                        byte[] forbidden = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(forbidden, token).ConfigureAwait(false);
                        continue;
                    }

                    string header =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/octet-stream\r\n" +
                        $"Content-Length: {fileSize}\r\n" +
                        "Connection: close\r\n\r\n";
                    byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, token).ConfigureAwait(false);

                    await using var fs = File.OpenRead(filePath);
                    byte[] buf = new byte[32 * 1024];
                    long totalSent = 0;
                    var sw = Stopwatch.StartNew();
                    long lastReportMs = -200;

                    while (true)
                    {
                        int read = await fs.ReadAsync(buf, token).ConfigureAwait(false);
                        if (read <= 0) break;
                        await stream.WriteAsync(buf.AsMemory(0, read), token).ConfigureAwait(false);
                        totalSent += read;

                        long elapsedMs = sw.ElapsedMilliseconds;
                        if (elapsedMs - lastReportMs >= 100)
                        {
                            lastReportMs = elapsedMs;
                            double speedMb = elapsedMs > 0 ? (totalSent / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0;
                            double pct = fileSize > 0 ? Math.Clamp(totalSent * 100.0 / fileSize, 0, 100) : 0;
                            string detail = fileSize > 0
                                ? $"{pct:F0}%  ·  {FormatFileSize(totalSent)} / {FormatFileSize(fileSize)}  ·  {speedMb:F1} MB/s"
                                : $"{FormatFileSize(totalSent)}  ·  {speedMb:F1} MB/s";
                            ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在发送: {fileName}", detail, pct, fileSize <= 0));
                        }
                    }
                    await stream.FlushAsync(token).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Cancelled or stopped
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    public void StopServer()
    {
        try { _serveCts?.Cancel(); } catch { }
        try { _serveCts?.Dispose(); } catch { }
        _serveCts = null;

        try { _activeListener?.Stop(); } catch { }
        _activeListener = null;
    }

    private static (string? ip, bool isWifi) FindPreferredLocalIp()
    {
        var candidates = new List<(bool isWifi, string ip)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                continue;

            string desc = (ni.Description + " " + ni.Name).ToLowerInvariant();
            if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("vbox") ||
                desc.Contains("wsl") || desc.Contains("hyper-v"))
                continue;

            bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            var ipProps = ni.GetIPProperties();
            foreach (var ua in ipProps.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                string ip = ua.Address.ToString();
                if (ip.StartsWith("192.168.") || ip.StartsWith("10.") || ip.StartsWith("172."))
                {
                    candidates.Add((isWifi, ip));
                }
            }
        }
        if (candidates.Count == 0) return (null, false);
        var wifi = candidates.FirstOrDefault(c => c.isWifi);
        return !string.IsNullOrEmpty(wifi.ip) ? (wifi.ip, true) : (candidates[0].ip, false);
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return $"airtether_{DateTime.Now:yyyyMMdd_HHmmss}.bin";
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }
        return name;
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 0) return "未知大小";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult(false);
        try { _transferCts?.Cancel(); } catch { }
        try { _transferCts?.Dispose(); } catch { }
        _transferCts = null;
        StopServer();
    }
}
