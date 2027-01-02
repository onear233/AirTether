using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AirTether.Models;

namespace AirTether.Services;

/// <summary>
/// AirDrop-like 3-tier bidirectional fast file transfer:
/// 1. Same-LAN fast HTTP direct probe (~0.2-0.5s)
/// 2A. BLE GATT inline transfer for <= 200 KB small files (zero Wi-Fi setup delay)
/// 2B. Windows Wi-Fi Direct Virtual AP + Android silent WifiP2pManager join (outbound HTTP GET/POST,
///     zero Windows Firewall prompt, neither device loses Wi-Fi, 60s idle keep-alive)
/// 3. Phone Hotspot fallback when Wi-Fi Direct is unavailable (e.g. wired desktop or older Android).
/// </summary>
public sealed class FileTransferService : IDisposable
{
    public const long BleInlineMaxBytes = 200L * 1024L;
    private const int BleInlineBlockBytes = 600;

    private sealed class IncomingBleInlineSession
    {
        public required string Id { get; init; }
        public required ulong SourceAddress { get; init; }
        public required string FileName { get; init; }
        public required long TotalSize { get; init; }
        public required int TotalBlocks { get; init; }
        public MemoryStream Buffer { get; } = new();
        public int ReceivedBlocks { get; set; }
    }

    private sealed record P2pPushReadyReply(bool Ok, string Ip, int Port, string Token, string Error);

    private readonly BleHotspotClient _client;
    private readonly AppSettings _settings;
    private readonly WifiAutoConnector _wifiConnector;
    private readonly WifiDirectApService _wifiDirectAp;
    private readonly IncomingCallNotifier _notifier;
    private readonly Func<string> _resolveTargetSsid;

    private readonly ConcurrentDictionary<string, IncomingBleInlineSession> _incomingBleSessions = new();
    private TcpListener? _activeListener;
    private CancellationTokenSource? _serveCts;
    private CancellationTokenSource? _transferCts;
    private TaskCompletionSource<string>? _outgoingCompletionTcs;
    private TaskCompletionSource<P2pPushReadyReply>? _p2pPushReadyTcs;
    private TaskCompletionSource<bool>? _bleInlineAckTcs;

    public event Action<string>? StatusChanged;
    public event Action<FileTransferProgress>? ProgressChanged;

    public FileTransferService(
        BleHotspotClient client,
        AppSettings settings,
        WifiAutoConnector wifiConnector,
        WifiDirectApService wifiDirectAp,
        IncomingCallNotifier notifier,
        Func<string> resolveTargetSsid)
    {
        _client = client;
        _settings = settings;
        _wifiConnector = wifiConnector;
        _wifiDirectAp = wifiDirectAp;
        _notifier = notifier;
        _resolveTargetSsid = resolveTargetSsid;
    }

    public void CancelActiveTransfer()
    {
        try { _transferCts?.Cancel(); } catch { }
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult("cancelled");
        Interlocked.Exchange(ref _p2pPushReadyTcs, null)?.TrySetResult(new P2pPushReadyReply(false, "", 0, "", "已取消"));
        Interlocked.Exchange(ref _bleInlineAckTcs, null)?.TrySetResult(false);
        StopServer();
        ProgressChanged?.Invoke(new FileTransferProgress(false));
        StatusChanged?.Invoke("已取消文件快传");
    }

    /// <summary>
    /// Handles Phone -> PC request to bring up Windows Wi-Fi Direct Virtual AP (Tier 2B).
    /// </summary>
    public void HandlePhoneP2pApRequest(ulong sourceAddress, string xferId)
    {
        _ = Task.Run(async () =>
        {
            StatusChanged?.Invoke("正在启动 Wi-Fi Direct 无感直连通道...");
            var ap = await _wifiDirectAp.EnsureStartedAsync().ConfigureAwait(false);
            string replyJson = ap is not null
                ? JsonSerializer.Serialize(new
                {
                    t = "p2p_ap",
                    id = xferId,
                    ok = true,
                    ssid = ap.Ssid,
                    pwd = ap.Passphrase,
                    ip = ap.LocalIp
                })
                : JsonSerializer.Serialize(new
                {
                    t = "p2p_ap",
                    id = xferId,
                    ok = false,
                    ssid = "",
                    pwd = "",
                    ip = ""
                });

            await _client.SendEventJsonAsync(replyJson, sourceAddress).ConfigureAwait(false);
        });
    }

    public void OnPhoneP2pPushResponse(bool ok, string ip, int port, string token, string errorMsg)
    {
        Interlocked.Exchange(ref _p2pPushReadyTcs, null)?
            .TrySetResult(new P2pPushReadyReply(ok, ip, port, token, errorMsg));
    }

    public void OnPhoneNeedP2pUpgrade(ulong sourceAddress, string xferId)
    {
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult("upgrade");
    }

    /// <summary>
    /// Handles bidirectional Tier 2A BLE inline small-file frames (bx_s / bx_d / bx_e / bx_ack).
    /// </summary>
    public void HandleBleInlineEvent(ulong sourceAddress, string type, JsonElement root)
    {
        switch (type)
        {
            case "bx_s":
                {
                    string id = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                    string name = root.TryGetProperty("name", out var nmP) ? nmP.GetString() ?? "file.bin" : "file.bin";
                    long size = root.TryGetProperty("size", out var szP) ? szP.GetInt64() : 0;
                    int totalBlocks = root.TryGetProperty("n", out var nP) ? Math.Max(1, nP.GetInt32()) : 1;
                    if (string.IsNullOrWhiteSpace(id) || size > BleInlineMaxBytes) return;

                    string safeName = SanitizeFileName(name);
                    _incomingBleSessions[id] = new IncomingBleInlineSession
                    {
                        Id = id,
                        SourceAddress = sourceAddress,
                        FileName = safeName,
                        TotalSize = size,
                        TotalBlocks = totalBlocks
                    };
                    StatusChanged?.Invoke($"正在通过 BLE 直传接收小文件: {safeName} ({FormatFileSize(size)})...");
                    ProgressChanged?.Invoke(new FileTransferProgress(true, $"BLE 接收: {safeName}", "0%", 0, false));
                    break;
                }
            case "bx_d":
                {
                    string id = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                    string b64 = root.TryGetProperty("b", out var bP) ? bP.GetString() ?? "" : "";
                    if (!_incomingBleSessions.TryGetValue(id, out var sess)) return;

                    if (!string.IsNullOrEmpty(b64))
                    {
                        try
                        {
                            byte[] chunk = Convert.FromBase64String(b64);
                            sess.Buffer.Write(chunk, 0, chunk.Length);
                        }
                        catch
                        {
                            // Ignore malformed block
                        }
                    }
                    sess.ReceivedBlocks++;
                    double pct = Math.Clamp(sess.ReceivedBlocks * 100.0 / sess.TotalBlocks, 0, 100);
                    ProgressChanged?.Invoke(new FileTransferProgress(
                        true,
                        $"BLE 接收: {sess.FileName}",
                        $"{pct:F0}%  ·  {FormatFileSize(sess.Buffer.Length)} / {FormatFileSize(sess.TotalSize)}",
                        pct,
                        false));
                    break;
                }
            case "bx_e":
                {
                    string id = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                    if (!_incomingBleSessions.TryRemove(id, out var sess)) return;

                    _ = Task.Run(async () =>
                    {
                        bool ok = false;
                        string msg = "";
                        try
                        {
                            string downloadDir = _settings.GetEffectiveDownloadDirectory();
                            Directory.CreateDirectory(downloadDir);
                            string destPath = GetUniquePath(Path.Combine(downloadDir, sess.FileName));
                            await File.WriteAllBytesAsync(destPath, sess.Buffer.ToArray()).ConfigureAwait(false);
                            ok = true;
                            msg = downloadDir;

                            ProgressChanged?.Invoke(new FileTransferProgress(false));
                            StatusChanged?.Invoke($"已通过 BLE 接收小文件: {sess.FileName}");
                            _notifier.ShowFileTransferToast("文件接收完成 (BLE 直传)", $"{sess.FileName} 已保存到 {downloadDir}", downloadDir);
                        }
                        catch (Exception ex)
                        {
                            msg = ex.Message;
                            ProgressChanged?.Invoke(new FileTransferProgress(false));
                            StatusChanged?.Invoke($"BLE 接收文件失败: {ex.Message}");
                        }
                        finally
                        {
                            sess.Buffer.Dispose();
                        }

                        string ackJson = JsonSerializer.Serialize(new { t = "bx_ack", id, ok, msg });
                        await _client.SendEventJsonAsync(ackJson, sourceAddress).ConfigureAwait(false);
                    });
                    break;
                }
            case "bx_ack":
                {
                    bool ok = root.TryGetProperty("ok", out var okP) && okP.GetBoolean();
                    Interlocked.Exchange(ref _bleInlineAckTcs, null)?.TrySetResult(ok);
                    break;
                }
        }
    }

    /// <summary>
    /// Direction A: Phone -> PC fast transfer triggered by BLE "xfer_ready" event.
    /// - For Tier 1 LAN offers (p2p=false, needHotspot=false), probes quickly (2 attempts); if unreachable,
    ///   signals "xfer_need_p2p" so phone seamlessly upgrades to BLE inline (<=200KB) or Wi-Fi Direct AP.
    /// - For Tier 2B P2P offers (p2p=true), downloads directly from Android's p2p-wlan0-0 HTTP server
    ///   and refreshes the 60s Wi-Fi Direct keep-alive timer.
    /// </summary>
    public void HandleIncomingTransferOffer(
        string ip,
        int port,
        string token,
        string fileName,
        long fileSize,
        bool needHotspot,
        ulong? sourceAddress = null,
        string? sourceSsid = null,
        bool isP2p = false,
        string? xferId = null)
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
            string channelTag = isP2p ? "Wi-Fi Direct" : (needHotspot ? "便携热点" : "局域网");
            StatusChanged?.Invoke($"正在接收手机文件 [{channelTag}]: {safeName} ({sizeText})...");
            ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在接收: {safeName}", $"连接手机传输通道 ({channelTag})...", 0, true));
            if (isP2p || needHotspot)
            {
                _notifier.ShowFileTransferToast("正在接收手机文件", $"{safeName} ({sizeText})");
            }

            string url = $"http://{ip}:{port}/file?token={token}";
            bool wifiConnectTriggered = false;
            bool isQuickLanProbe = !isP2p && !needHotspot;
            int maxAttempts = isQuickLanProbe ? 2 : (isP2p ? 8 : 12);
            int reqTimeoutSec = isQuickLanProbe ? 3 : 10;
            int retryDelayMs = isQuickLanProbe ? 500 : (isP2p ? 750 : 2000);

            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

            try
            {
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        reqCts.CancelAfter(TimeSpan.FromSeconds(reqTimeoutSec));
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

                            if (isP2p)
                            {
                                _wifiDirectAp.TouchKeepAlive(60);
                            }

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
                        if (needHotspot && !wifiConnectTriggered)
                        {
                            wifiConnectTriggered = true;
                            string ssid = !string.IsNullOrWhiteSpace(sourceSsid) ? sourceSsid.Trim() : _resolveTargetSsid();
                            if (!string.IsNullOrWhiteSpace(ssid))
                            {
                                StatusChanged?.Invoke($"正在通过热点 {ssid} 建立传输通道...");
                                ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在接收: {safeName}", $"正在连接热点 {ssid}...", 0, true));
                                _wifiConnector.TriggerConnect(ssid);
                            }
                        }
                    }

                    if (attempt < maxAttempts)
                    {
                        await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
                    }
                }

                // Tier 1 LAN probe failed -> immediately tell phone to upgrade to BLE inline / Wi-Fi Direct!
                if (isQuickLanProbe)
                {
                    AppLogger.Log("XFER", $"局域网直连未通 ({ip}:{port})，通知手机升级为无网直连/BLE 通道");
                    StatusChanged?.Invoke($"局域网不可达，正在切换直连通道接收 {safeName}...");
                    ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在接收: {safeName}", "切换直连通道中...", 0, true));
                    string upgradeJson = JsonSerializer.Serialize(new { t = "xfer_need_p2p", id = xferId ?? "" });
                    await _client.SendEventJsonAsync(upgradeJson, sourceAddress).ConfigureAwait(false);
                    return;
                }

                ProgressChanged?.Invoke(new FileTransferProgress(false));
                StatusChanged?.Invoke($"接收文件失败: {safeName}（无法连接手机传输端口）");
                _notifier.ShowFileTransferToast("文件接收失败", $"无法连接到手机 ({ip}:{port})，请确认手机与电脑网络状态");
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                ProgressChanged?.Invoke(new FileTransferProgress(false));
            }
        });
    }

    /// <summary>
    /// Direction B: PC -> Phone 3-tier smart transfer:
    /// - Warm Wi-Fi Direct AP -> instant outbound HTTP POST (0ms setup)
    /// - Tier 1: Same-LAN quick HTTP pull probe
    /// - Tier 2A: <= 200 KB BLE GATT inline direct transfer
    /// - Tier 2B: Windows Wi-Fi Direct Virtual AP + outbound HTTP POST to Android p2p-wlan0-0 (firewall-free!)
    /// - Tier 3: Phone Hotspot fallback (when Shizuku/Root available)
    /// </summary>
    public async Task<bool> SendFileToPhoneAsync(string filePath, bool waitForCompletion = false)
    {
        if (!File.Exists(filePath) || _client.ConnectionState != BleConnectionState.Connected)
            return false;

        StopServer();
        Interlocked.Exchange(ref _outgoingCompletionTcs, null)?.TrySetResult("cancelled");
        Interlocked.Exchange(ref _p2pPushReadyTcs, null)?.TrySetResult(new P2pPushReadyReply(false, "", 0, "", "cancelled"));
        Interlocked.Exchange(ref _bleInlineAckTcs, null)?.TrySetResult(false);

        var fileInfo = new FileInfo(filePath);
        string fileName = fileInfo.Name;
        long fileSize = fileInfo.Length;
        ulong? targetAddress = _client.ConnectedDeviceAddress;

        try { _transferCts?.Cancel(); } catch { }
        try { _transferCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _transferCts = cts;
        var ct = cts.Token;

        // Fast Path: if Wi-Fi Direct Virtual AP is ALREADY warm (within 60s keep-alive), push directly!
        if (_wifiDirectAp.IsActive)
        {
            bool warmOk = await SendViaWifiDirectPushAsync(filePath, fileName, fileSize, targetAddress, ct).ConfigureAwait(false);
            if (warmOk) return true;
        }

        // Tier 1: Same-LAN quick HTTP pull probe (when PC has a normal LAN IP)
        var (localIp, _) = FindPreferredLocalIp();
        if (!string.IsNullOrWhiteSpace(localIp))
        {
            string lanRes = await TrySendViaLanPullAsync(filePath, fileName, fileSize, localIp, allowUpgrade: true, targetAddress, ct).ConfigureAwait(false);
            if (lanRes == "ok") return true;
            if (lanRes == "cancelled" || ct.IsCancellationRequested) return false;
            // lanRes == "upgrade" or "fail" -> fall through to Tier 2A / 2B / 3
        }

        // Tier 2A: <= 200 KB BLE GATT direct transfer (zero Wi-Fi setup delay)
        if (fileSize <= BleInlineMaxBytes)
        {
            bool bleOk = await SendSmallFileViaBleAsync(filePath, fileName, fileSize, targetAddress, ct).ConfigureAwait(false);
            if (bleOk) return true;
            if (ct.IsCancellationRequested) return false;
        }

        // Tier 2B: Windows Wi-Fi Direct Virtual AP + outbound HTTP POST to Android p2p-wlan0-0
        bool p2pOk = await SendViaWifiDirectPushAsync(filePath, fileName, fileSize, targetAddress, ct).ConfigureAwait(false);
        if (p2pOk) return true;
        if (ct.IsCancellationRequested) return false;

        // Tier 3: Phone Hotspot fallback (only if phone supports hotspot control)
        if (!_client.CurrentStatus.IsBasicMode)
        {
            if (!_client.CurrentStatus.HotspotEnabled)
            {
                StatusChanged?.Invoke("正在开启手机热点作为兜底传输通道...");
                ProgressChanged?.Invoke(new FileTransferProgress(true, $"准备发送: {fileName}", "正在开启手机热点并连接...", 0, true));
                await _client.SendCommandAsync(BleCommand.HotspotOn, targetAddress).ConfigureAwait(false);
            }

            string ssid = _resolveTargetSsid();
            if (!string.IsNullOrWhiteSpace(ssid))
            {
                _wifiConnector.TriggerConnect(ssid);
            }

            string? hsIp = null;
            try
            {
                for (int i = 0; i < 12; i++)
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    var (refreshedIp, refreshedWifi) = FindPreferredLocalIp();
                    if (refreshedWifi && !string.IsNullOrWhiteSpace(refreshedIp))
                    {
                        hsIp = refreshedIp;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ProgressChanged?.Invoke(new FileTransferProgress(false));
                return false;
            }

            if (!string.IsNullOrWhiteSpace(hsIp))
            {
                string hsRes = await TrySendViaLanPullAsync(filePath, fileName, fileSize, hsIp, allowUpgrade: false, targetAddress, ct).ConfigureAwait(false);
                if (hsRes == "ok") return true;
            }
        }

        ProgressChanged?.Invoke(new FileTransferProgress(false));
        StatusChanged?.Invoke($"发送文件失败: {fileName}（所有直连通道均不可用）");
        _notifier.ShowFileTransferToast("文件发送失败", $"无法与手机建立传输通道 ({fileName})");
        return false;
    }

    private async Task<bool> SendSmallFileViaBleAsync(
        string filePath,
        string fileName,
        long fileSize,
        ulong? targetAddress,
        CancellationToken ct)
    {
        try
        {
            byte[] data = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            string id = Guid.NewGuid().ToString("N")[..8];
            int totalBlocks = Math.Max(1, (data.Length + BleInlineBlockBytes - 1) / BleInlineBlockBytes);

            StatusChanged?.Invoke($"小文件 ({FormatFileSize(fileSize)}) 通过 BLE 直传发送: {fileName}...");
            ProgressChanged?.Invoke(new FileTransferProgress(true, $"BLE 直传: {fileName}", "0%", 0, false));

            string startJson = JsonSerializer.Serialize(new
            {
                t = "bx_s",
                id,
                name = fileName,
                size = data.Length,
                n = totalBlocks
            });
            if (!await _client.SendEventJsonAsync(startJson, targetAddress).ConfigureAwait(false))
                return false;

            var ackTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bleInlineAckTcs = ackTcs;

            for (int i = 0; i < totalBlocks; i++)
            {
                ct.ThrowIfCancellationRequested();
                int offset = i * BleInlineBlockBytes;
                int len = Math.Min(BleInlineBlockBytes, data.Length - offset);
                string b64 = len > 0 ? Convert.ToBase64String(data, offset, len) : "";
                string blockJson = JsonSerializer.Serialize(new { t = "bx_d", id, i, b = b64 });
                if (!await _client.SendEventJsonAsync(blockJson, targetAddress).ConfigureAwait(false))
                {
                    return false;
                }
                double pct = Math.Clamp((i + 1) * 100.0 / totalBlocks, 0, 100);
                ProgressChanged?.Invoke(new FileTransferProgress(
                    true,
                    $"BLE 直传: {fileName}",
                    $"{pct:F0}%  ·  {FormatFileSize(offset + len)} / {FormatFileSize(data.Length)}",
                    pct,
                    false));
            }

            string endJson = JsonSerializer.Serialize(new { t = "bx_e", id });
            await _client.SendEventJsonAsync(endJson, targetAddress).ConfigureAwait(false);

            bool ok;
            try
            {
                ok = await ackTcs.Task.WaitAsync(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
            }
            catch
            {
                ok = false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _bleInlineAckTcs, null, ackTcs);
            }

            ProgressChanged?.Invoke(new FileTransferProgress(false));
            if (ok)
            {
                StatusChanged?.Invoke($"已通过 BLE 发送小文件到手机: {fileName}");
                _notifier.ShowFileTransferToast("文件发送成功 (BLE 直传)", $"手机已保存: {fileName}");
            }
            return ok;
        }
        catch (OperationCanceledException)
        {
            ProgressChanged?.Invoke(new FileTransferProgress(false));
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Log("XFER", $"BLE 直传小文件异常: {ex.Message}");
            ProgressChanged?.Invoke(new FileTransferProgress(false));
            return false;
        }
    }

    private async Task<bool> SendViaWifiDirectPushAsync(
        string filePath,
        string fileName,
        long fileSize,
        ulong? targetAddress,
        CancellationToken ct)
    {
        StatusChanged?.Invoke($"正在通过 Wi-Fi Direct 建立无感直连通道 ({fileName})...");
        ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在发送: {fileName}", "1/2 启动 Wi-Fi Direct 直连通道...", 0, true));

        var ap = await _wifiDirectAp.EnsureStartedAsync(ct).ConfigureAwait(false);
        if (ap is null)
        {
            AppLogger.Log("XFER", "Wi-Fi Direct 虚拟 AP 不可用（可能无无线网卡），准备尝试其他通道");
            return false;
        }

        string id = Guid.NewGuid().ToString("N")[..8];
        string token = Guid.NewGuid().ToString("N")[..10];
        var readyTcs = new TaskCompletionSource<P2pPushReadyReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _p2pPushReadyTcs = readyTcs;

        string pushReqJson = JsonSerializer.Serialize(new
        {
            t = "p2p_push_req",
            id,
            ssid = ap.Ssid,
            pwd = ap.Passphrase,
            goIp = ap.LocalIp,
            name = fileName,
            size = fileSize,
            token
        });

        ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在发送: {fileName}", "2/2 等待手机静默接入直连通道...", 0, true));
        bool sent = await _client.SendEventJsonAsync(pushReqJson, targetAddress).ConfigureAwait(false);
        if (!sent)
        {
            Interlocked.CompareExchange(ref _p2pPushReadyTcs, null, readyTcs);
            return false;
        }

        P2pPushReadyReply? reply;
        try
        {
            reply = await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(18), ct).ConfigureAwait(false);
        }
        catch
        {
            reply = null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _p2pPushReadyTcs, null, readyTcs);
        }

        if (reply is null || !reply.Ok || string.IsNullOrWhiteSpace(reply.Ip) || reply.Port <= 0)
        {
            AppLogger.Log("XFER", $"手机未完成 Wi-Fi Direct 入组: {reply?.Error ?? "超时"}");
            return false;
        }

        string uploadUrl = $"http://{reply.Ip}:{reply.Port}/upload?token={reply.Token}";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var content = new ProgressFileContent(filePath, fileName, fileSize, (sentBytes, speedMb, pct) =>
                {
                    string detail = fileSize > 0
                        ? $"{pct:F0}%  ·  {FormatFileSize(sentBytes)} / {FormatFileSize(fileSize)}  ·  {speedMb:F1} MB/s"
                        : $"{FormatFileSize(sentBytes)}  ·  {speedMb:F1} MB/s";
                    ProgressChanged?.Invoke(new FileTransferProgress(true, $"直传发送: {fileName}", detail, pct, fileSize <= 0));
                });
                using var resp = await http.PostAsync(uploadUrl, content, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    _wifiDirectAp.TouchKeepAlive(60);
                    ProgressChanged?.Invoke(new FileTransferProgress(false));
                    StatusChanged?.Invoke($"已通过 Wi-Fi Direct 发送文件到手机: {fileName}");
                    _notifier.ShowFileTransferToast("文件发送成功 (Wi-Fi Direct)", $"手机已保存: {fileName}");
                    return true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ProgressChanged?.Invoke(new FileTransferProgress(false));
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Log("XFER", $"Wi-Fi Direct POST 第 {attempt} 次尝试失败: {ex.Message}");
            }

            if (attempt < 5)
            {
                await Task.Delay(700, ct).ConfigureAwait(false);
            }
        }

        ProgressChanged?.Invoke(new FileTransferProgress(false));
        return false;
    }

    private async Task<string> TrySendViaLanPullAsync(
        string filePath,
        string fileName,
        long fileSize,
        string localIp,
        bool allowUpgrade,
        ulong? targetAddress,
        CancellationToken ct)
    {
        StopServer();
        string id = Guid.NewGuid().ToString("N")[..8];
        string token = Guid.NewGuid().ToString("N")[..10];

        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _activeListener = listener;
        _serveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var completionTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _outgoingCompletionTcs = completionTcs;

        _ = Task.Run(() => ServeFileLoopAsync(listener, filePath, fileName, fileSize, token, _serveCts.Token), _serveCts.Token);

        StatusChanged?.Invoke($"正在发送文件到手机: {fileName} ({FormatFileSize(fileSize)})...");
        ProgressChanged?.Invoke(new FileTransferProgress(true, $"正在发送: {fileName}", $"等待手机接收 ({FormatFileSize(fileSize)})...", 0, true));

        string handshakeJson = JsonSerializer.Serialize(new
        {
            t = "xfer_pull_start",
            id,
            ip = localIp,
            port,
            token,
            name = fileName,
            size = fileSize,
            upgrade = allowUpgrade
        });

        bool sent = await _client.SendEventJsonAsync(handshakeJson, targetAddress).ConfigureAwait(false);
        if (!sent)
        {
            Interlocked.CompareExchange(ref _outgoingCompletionTcs, null, completionTcs);
            StopServer();
            return "fail";
        }

        try
        {
            int waitSec = allowUpgrade ? 12 : 90;
            string res = await completionTcs.Task.WaitAsync(TimeSpan.FromSeconds(waitSec), ct).ConfigureAwait(false);
            StopServer();
            return res;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StopServer();
            return "cancelled";
        }
        catch
        {
            Interlocked.CompareExchange(ref _outgoingCompletionTcs, null, completionTcs);
            StopServer();
            return allowUpgrade ? "upgrade" : "fail";
        }
    }

    public void OnPhoneTransferAck(bool ok, string message)
    {
        var tcs = Interlocked.Exchange(ref _outgoingCompletionTcs, null);
        StopServer();
        if (tcs is not null)
        {
            tcs.TrySetResult(ok ? "ok" : "fail");
        }
        ProgressChanged?.Invoke(new FileTransferProgress(false));
        if (ok)
        {
            StatusChanged?.Invoke($"文件已发送到手机 ({message})");
            _notifier.ShowFileTransferToast("文件发送成功", $"手机已保存: {message}");
        }
        else if (!string.IsNullOrWhiteSpace(message))
        {
            StatusChanged?.Invoke($"手机接收文件失败: {message}");
            _notifier.ShowFileTransferToast("文件发送失败", message);
        }
    }

    private sealed class ProgressFileContent : HttpContent
    {
        private readonly string _filePath;
        private readonly long _fileSize;
        private readonly Action<long, double, double> _onProgress;

        public ProgressFileContent(string filePath, string fileName, long fileSize, Action<long, double, double> onProgress)
        {
            _filePath = filePath;
            _fileSize = fileSize;
            _onProgress = onProgress;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            Headers.ContentLength = fileSize;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var fs = File.OpenRead(_filePath);
            byte[] buf = new byte[32 * 1024];
            long totalSent = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = -200;

            while (true)
            {
                int read = await fs.ReadAsync(buf).ConfigureAwait(false);
                if (read <= 0) break;
                await stream.WriteAsync(buf.AsMemory(0, read)).ConfigureAwait(false);
                totalSent += read;

                long elapsedMs = sw.ElapsedMilliseconds;
                if (elapsedMs - lastReportMs >= 100)
                {
                    lastReportMs = elapsedMs;
                    double speedMb = elapsedMs > 0 ? (totalSent / (1024.0 * 1024.0)) / (elapsedMs / 1000.0) : 0;
                    double pct = _fileSize > 0 ? Math.Clamp(totalSent * 100.0 / _fileSize, 0, 100) : 0;
                    _onProgress(totalSent, speedMb, pct);
                }
            }
            await stream.FlushAsync().ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _fileSize;
            return _fileSize >= 0;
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
                desc.Contains("wsl") || desc.Contains("hyper-v") || desc.Contains("wi-fi direct"))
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
        CancelActiveTransfer();
        foreach (var sess in _incomingBleSessions.Values)
        {
            try { sess.Buffer.Dispose(); } catch { }
        }
        _incomingBleSessions.Clear();
        try { _transferCts?.Dispose(); } catch { }
        _transferCts = null;
    }
}
