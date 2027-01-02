package com.bthotspot.android.transfer

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import com.bthotspot.android.ble.ServiceStateHolder
import com.bthotspot.android.ble.TransferUiState
import com.bthotspot.android.hotspot.HotspotController
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedReader
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.InputStream
import java.io.InputStreamReader
import java.io.OutputStream
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.URL
import java.util.UUID

class FileTransferManager(
    private val context: Context,
    private val hotspotController: HotspotController
) {
    companion object {
        const val BLE_INLINE_MAX_BYTES = 200L * 1024L
        const val BLE_INLINE_BLOCK_BYTES = 600
    }

    private val appContext = context.applicationContext

    @Volatile
    private var activeServer: ServerSocket? = null

    @Volatile
    private var activeUploadServer: ServerSocket? = null

    @Volatile
    private var autoEnabledHotspotForTransfer = false

    data class OutgoingTransfer(
        val id: String,
        val ip: String,
        val port: Int,
        val token: String,
        val fileName: String,
        val fileSize: Long,
        val needHotspot: Boolean,
        val isP2p: Boolean = false
    ) {
        fun toJson(): String = JSONObject().apply {
            put("t", "xfer_ready")
            put("id", id)
            put("ip", ip)
            put("port", port)
            put("token", token)
            put("name", fileName)
            put("size", fileSize)
            put("needHotspot", needHotspot)
            put("p2p", isP2p)
        }.toString()
    }

    fun readSmallFileBytes(uri: Uri, maxBytes: Long = BLE_INLINE_MAX_BYTES): ByteArray? {
        return runCatching {
            appContext.contentResolver.openInputStream(uri)?.use { input ->
                val out = ByteArrayOutputStream()
                val buf = ByteArray(8192)
                var total = 0L
                while (true) {
                    val read = input.read(buf)
                    if (read <= 0) break
                    total += read
                    if (total > maxBytes) return null
                    out.write(buf, 0, read)
                }
                out.toByteArray()
            }
        }.getOrNull()
    }

    fun saveBytesToDownloads(fileName: String, data: ByteArray): String {
        val safeName = sanitizeFileName(fileName)
        return saveStreamToDownloads(
            safeName,
            BufferedInputStream(ByteArrayInputStream(data)),
            data.size.toLong()
        )
    }

    /**
     * Prepares a local HTTP server to serve [uri] to Windows PC.
     * - When [preferredBindIp] is supplied (e.g. p2p-wlan0-0 IP), binds explicitly on that interface.
     * - When [allowAutoHotspot] is false and no local LAN IP is available, returns null cleanly so
     *   the caller can route to BLE inline (<=200KB) or Windows Wi-Fi Direct AP first.
     */
    suspend fun startOutgoingFile(
        uri: Uri,
        preferredBindIp: String? = null,
        allowAutoHotspot: Boolean = true,
        xferId: String = UUID.randomUUID().toString().replace("-", "").take(8)
    ): OutgoingTransfer? = withContext(Dispatchers.IO) {
        stopServer()

        val (fileName, fileSize) = queryFileMeta(uri)
        val token = UUID.randomUUID().toString().replace("-", "").take(10)

        val ip: String
        val needHotspot: Boolean
        val isP2p: Boolean

        if (!preferredBindIp.isNullOrBlank()) {
            ip = preferredBindIp
            needHotspot = false
            isP2p = true
        } else {
            var (hsOn, _) = hotspotController.getHotspotState()
            var localIp = findPreferredLocalIp(preferHotspot = hsOn)
            var wantHotspot = hsOn

            if (!hsOn && localIp == null) {
                if (!allowAutoHotspot || !hotspotController.isHotspotControlAvailable()) {
                    return@withContext null
                }
                ServiceStateHolder.addLog("无网快传：自动开启手机热点（兜底模式）...")
                ServiceStateHolder.setTransferState(
                    TransferUiState(active = true, title = "准备发送: $fileName", detail = "正在开启热点...", indeterminate = true)
                )
                val res = hotspotController.setHotspotEnabled(true)
                if (res.success) {
                    autoEnabledHotspotForTransfer = true
                    wantHotspot = true
                    hsOn = true
                    hotspotController.refreshAutoSsid()
                    repeat(8) {
                        delay(500)
                        localIp = findPreferredLocalIp(preferHotspot = true)
                        if (localIp != null) return@repeat
                    }
                }
            }

            ip = localIp ?: if (allowAutoHotspot && hsOn) "192.168.43.1" else return@withContext null
            needHotspot = wantHotspot
            isP2p = false
        }

        val server = runCatching {
            if (isP2p) {
                ServerSocket(0, 50, InetAddress.getByName(ip))
            } else {
                ServerSocket(0)
            }
        }.getOrNull() ?: return@withContext null

        server.soTimeout = 120_000
        activeServer = server
        val port = server.localPort

        val channelLabel = when {
            isP2p -> "Wi-Fi Direct"
            needHotspot -> "便携热点"
            else -> "局域网"
        }
        ServiceStateHolder.addLog("快传服务已就绪 [$channelLabel]: http://$ip:$port ($fileName)")
        ServiceStateHolder.setTransferState(
            TransferUiState(active = true, title = "发送: $fileName", detail = "等待电脑接收 ($channelLabel)...", indeterminate = true)
        )

        Thread {
            serveLoop(server, uri, token, fileName, fileSize)
        }.apply {
            isDaemon = true
            start()
        }

        OutgoingTransfer(xferId, ip, port, token, fileName, fileSize, needHotspot, isP2p)
    }

    /**
     * Starts an ephemeral HTTP POST upload receiver bound explicitly to [bindIp] (p2p-wlan0-0)
     * so Windows can push files with an outbound HTTP POST (zero Windows Firewall prompt,
     * zero Android dual-NIC routing issues).
     */
    fun startIncomingUploadReceiver(
        bindIp: String,
        fileName: String,
        expectedSize: Long,
        token: String,
        onFinished: (Boolean, String) -> Unit
    ): Int? {
        stopUploadServer()
        val safeName = sanitizeFileName(fileName)
        val server = runCatching {
            ServerSocket(0, 50, InetAddress.getByName(bindIp))
        }.getOrNull() ?: return null

        server.soTimeout = 90_000
        activeUploadServer = server
        val port = server.localPort

        ServiceStateHolder.addLog("Wi-Fi Direct 接收通道已就绪: http://$bindIp:$port ($safeName)")
        ServiceStateHolder.setTransferState(
            TransferUiState(active = true, title = "正在接收: $safeName", detail = "等待电脑推送...", indeterminate = true)
        )

        Thread {
            var completed = false
            var resultMsg = "等待电脑上传超时"
            try {
                val deadline = System.currentTimeMillis() + 90_000L
                while (!server.isClosed && !completed && System.currentTimeMillis() < deadline) {
                    val socket = try {
                        server.accept()
                    } catch (_: Throwable) {
                        break
                    }
                    socket.use { s ->
                        s.soTimeout = 30_000
                        val rawIn = BufferedInputStream(s.getInputStream(), 32 * 1024)
                        val out = s.getOutputStream()

                        val requestLine = readHttpLine(rawIn) ?: return@use
                        var contentLength = expectedSize
                        while (true) {
                            val headerLine = readHttpLine(rawIn) ?: break
                            if (headerLine.isEmpty()) break
                            val colonIdx = headerLine.indexOf(':')
                            if (colonIdx > 0) {
                                val k = headerLine.substring(0, colonIdx).trim()
                                val v = headerLine.substring(colonIdx + 1).trim()
                                if (k.equals("Content-Length", ignoreCase = true)) {
                                    v.toLongOrNull()?.let { contentLength = it }
                                }
                            }
                        }

                        if (!requestLine.contains("token=$token")) {
                            val resp = "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                            out.write(resp.toByteArray(Charsets.UTF_8))
                            out.flush()
                            return@use
                        }

                        val bodyStream = if (contentLength >= 0) {
                            BoundedInputStream(rawIn, contentLength)
                        } else {
                            rawIn
                        }
                        val savedPath = saveStreamToDownloads(
                            safeName,
                            BufferedInputStream(bodyStream, 32 * 1024),
                            contentLength
                        )

                        val resp = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"
                        out.write(resp.toByteArray(Charsets.UTF_8))
                        out.flush()

                        completed = true
                        resultMsg = savedPath
                    }
                }
            } catch (t: Throwable) {
                resultMsg = t.message ?: t.javaClass.simpleName
            } finally {
                runCatching { server.close() }
                if (activeUploadServer === server) {
                    activeUploadServer = null
                }
                ServiceStateHolder.setTransferState(TransferUiState(active = false))
                if (completed) {
                    ServiceStateHolder.addLog("已通过 Wi-Fi Direct 保存电脑文件: $resultMsg")
                } else {
                    ServiceStateHolder.addLog("Wi-Fi Direct 接收电脑文件失败: $resultMsg")
                }
                onFinished(completed, resultMsg)
            }
        }.apply {
            isDaemon = true
            start()
        }

        return port
    }

    private fun readHttpLine(input: InputStream): String? {
        val baos = ByteArrayOutputStream(128)
        var sawAny = false
        while (true) {
            val b = input.read()
            if (b == -1) {
                return if (sawAny) baos.toString("UTF-8") else null
            }
            sawAny = true
            if (b == '\n'.code) break
            if (b != '\r'.code) {
                baos.write(b)
            }
        }
        return baos.toString("UTF-8")
    }

    private class BoundedInputStream(
        private val delegate: InputStream,
        private var remaining: Long
    ) : InputStream() {
        override fun read(): Int {
            if (remaining <= 0L) return -1
            val b = delegate.read()
            if (b >= 0) remaining--
            return b
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            if (remaining <= 0L) return -1
            val toRead = minOf(len.toLong(), remaining).toInt()
            val read = delegate.read(b, off, toRead)
            if (read > 0) remaining -= read
            return read
        }

        override fun close() {
            // Do not close underlying socket stream until HTTP 200 response is flushed
        }
    }

    private fun serveLoop(
        server: ServerSocket,
        uri: Uri,
        expectedToken: String,
        fileName: String,
        fileSize: Long
    ) {
        try {
            val deadline = System.currentTimeMillis() + 120_000L
            while (!server.isClosed && System.currentTimeMillis() < deadline) {
                val socket = try {
                    server.accept()
                } catch (_: Throwable) {
                    break
                }
                socket.use { s ->
                    s.soTimeout = 30_000
                    val reader = BufferedReader(InputStreamReader(s.getInputStream()))
                    val requestLine = reader.readLine() ?: return@use
                    while (true) {
                        val line = reader.readLine() ?: break
                        if (line.isEmpty()) break
                    }

                    val out = s.getOutputStream()
                    if (!requestLine.contains("token=$expectedToken")) {
                        val resp = "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        out.write(resp.toByteArray())
                        out.flush()
                        return@use
                    }

                    val input = appContext.contentResolver.openInputStream(uri)
                    if (input == null) {
                        val resp = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        out.write(resp.toByteArray())
                        out.flush()
                        return@use
                    }

                    val header = buildString {
                        append("HTTP/1.1 200 OK\r\n")
                        append("Content-Type: application/octet-stream\r\n")
                        if (fileSize >= 0) {
                            append("Content-Length: $fileSize\r\n")
                        }
                        append("Connection: close\r\n\r\n")
                    }
                    out.write(header.toByteArray(Charsets.UTF_8))

                    input.use { stream ->
                        val buf = ByteArray(32 * 1024)
                        var totalSent = 0L
                        var lastReportMs = 0L
                        while (true) {
                            val read = stream.read(buf)
                            if (read <= 0) break
                            out.write(buf, 0, read)
                            totalSent += read
                            val nowMs = System.currentTimeMillis()
                            if (nowMs - lastReportMs >= 120L) {
                                lastReportMs = nowMs
                                if (fileSize > 0) {
                                    val pct = ((totalSent * 100L) / fileSize).toInt().coerceIn(0, 100)
                                    ServiceStateHolder.setTransferState(
                                        TransferUiState(active = true, title = "正在发送: $fileName", detail = "$pct%", progress = pct, indeterminate = false)
                                    )
                                } else {
                                    ServiceStateHolder.setTransferState(
                                        TransferUiState(active = true, title = "正在发送: $fileName", detail = formatBytes(totalSent), indeterminate = true)
                                    )
                                }
                            }
                        }
                    }
                    out.flush()
                    ServiceStateHolder.setTransferState(TransferUiState(active = false))
                    ServiceStateHolder.addLog("文件已发送到电脑: $fileName")
                }
            }
        } catch (_: Throwable) {
            // Closed or timed out
        } finally {
            runCatching { server.close() }
        }
    }

    /**
     * Downloads a file hosted by Windows PC into Download/AirTether/<fileName>.
     */
    suspend fun downloadIncomingFile(
        ip: String,
        port: Int,
        token: String,
        fileName: String,
        maxAttempts: Int = 2,
        connectTimeoutMs: Int = 2500,
        retryDelayMs: Long = 650L
    ): Pair<Boolean, String> = withContext(Dispatchers.IO) {
        val safeName = sanitizeFileName(fileName)
        val urlStr = "http://$ip:$port/file?token=$token"
        ServiceStateHolder.addLog("尝试局域网接收电脑文件: $safeName ($ip:$port)")
        ServiceStateHolder.setTransferState(
            TransferUiState(active = true, title = "正在接收: $safeName", detail = "连接电脑中...", indeterminate = true)
        )

        var lastErr = "无法连接到电脑"
        for (attempt in 1..maxAttempts.coerceAtLeast(1)) {
            try {
                val conn = (URL(urlStr).openConnection() as HttpURLConnection).apply {
                    connectTimeout = connectTimeoutMs
                    readTimeout = 30000
                    requestMethod = "GET"
                }
                if (conn.responseCode == 200) {
                    val expectedLen = conn.contentLengthLong
                    val savedPath = saveStreamToDownloads(safeName, BufferedInputStream(conn.inputStream), expectedLen)
                    conn.disconnect()
                    ServiceStateHolder.setTransferState(TransferUiState(active = false))
                    ServiceStateHolder.addLog("已保存电脑文件: $savedPath")
                    return@withContext true to savedPath
                } else {
                    lastErr = "HTTP ${conn.responseCode}"
                    conn.disconnect()
                }
            } catch (t: Throwable) {
                lastErr = t.message ?: t.javaClass.simpleName
            }
            if (attempt < maxAttempts) {
                delay(retryDelayMs)
            }
        }
        ServiceStateHolder.setTransferState(TransferUiState(active = false))
        ServiceStateHolder.addLog("局域网接收未连上 ($lastErr)")
        false to lastErr
    }

    private fun sanitizeFileName(fileName: String): String {
        return fileName.replace(Regex("""[\\/:*?"<>|]"""), "_").ifBlank { "airtether_file.bin" }
    }

    private fun saveStreamToDownloads(fileName: String, input: BufferedInputStream, expectedSize: Long): String {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, fileName)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/AirTether")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = appContext.contentResolver
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
            if (uri != null) {
                resolver.openOutputStream(uri)?.use { out ->
                    copyStream(input, out, fileName, expectedSize)
                }
                values.clear()
                values.put(MediaStore.Downloads.IS_PENDING, 0)
                resolver.update(uri, values, null, null)
                return "Download/AirTether/$fileName"
            }
        }

        val dir = File(
            Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
            "AirTether"
        )
        if (!dir.exists()) dir.mkdirs()
        val dest = File(dir, fileName)
        FileOutputStream(dest).use { out ->
            copyStream(input, out, fileName, expectedSize)
        }
        return dest.absolutePath
    }

    private fun copyStream(input: BufferedInputStream, output: OutputStream, fileName: String, expectedSize: Long) {
        input.use { src ->
            val buf = ByteArray(32 * 1024)
            var totalRead = 0L
            var lastReportMs = 0L
            while (true) {
                val read = src.read(buf)
                if (read <= 0) break
                output.write(buf, 0, read)
                totalRead += read
                val nowMs = System.currentTimeMillis()
                if (nowMs - lastReportMs >= 120L) {
                    lastReportMs = nowMs
                    if (expectedSize > 0) {
                        val pct = ((totalRead * 100L) / expectedSize).toInt().coerceIn(0, 100)
                        ServiceStateHolder.setTransferState(
                            TransferUiState(active = true, title = "正在接收: $fileName", detail = "$pct%", progress = pct, indeterminate = false)
                        )
                    } else {
                        ServiceStateHolder.setTransferState(
                            TransferUiState(active = true, title = "正在接收: $fileName", detail = formatBytes(totalRead), indeterminate = true)
                        )
                    }
                }
            }
            output.flush()
        }
    }

    private fun formatBytes(bytes: Long): String {
        if (bytes < 1024) return "$bytes B"
        if (bytes < 1024 * 1024) return String.format("%.1f KB", bytes / 1024.0)
        return String.format("%.2f MB", bytes / (1024.0 * 1024.0))
    }

    suspend fun onTransferCompletedByPc(hasMoreQueued: Boolean = false) {
        stopServer()
        if (!hasMoreQueued && autoEnabledHotspotForTransfer) {
            autoEnabledHotspotForTransfer = false
            ServiceStateHolder.addLog("快传完成，自动关闭临时热点")
            hotspotController.setHotspotEnabled(false)
        }
    }

    suspend fun finishBatchCleanup() {
        stopServer()
        if (autoEnabledHotspotForTransfer) {
            autoEnabledHotspotForTransfer = false
            ServiceStateHolder.addLog("批量快传完成，自动关闭临时热点")
            hotspotController.setHotspotEnabled(false)
        }
    }

    fun stopServer() {
        runCatching { activeServer?.close() }
        activeServer = null
        ServiceStateHolder.setTransferState(TransferUiState(active = false))
    }

    fun stopUploadServer() {
        runCatching { activeUploadServer?.close() }
        activeUploadServer = null
    }

    fun queryFileMeta(uri: Uri): Pair<String, Long> {
        var name = ""
        var size = -1L
        if (uri.scheme == "file" && !uri.path.isNullOrBlank()) {
            val f = File(uri.path!!)
            if (f.exists()) {
                name = f.name
                size = f.length()
            }
        }
        if (name.isBlank() || size < 0) {
            runCatching {
                appContext.contentResolver.query(uri, null, null, null, null)?.use { c ->
                    if (c.moveToFirst()) {
                        val nameIdx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                        val sizeIdx = c.getColumnIndex(OpenableColumns.SIZE)
                        if (nameIdx >= 0 && name.isBlank()) name = c.getString(nameIdx)?.trim().orEmpty()
                        if (sizeIdx >= 0 && !c.isNull(sizeIdx) && size < 0) size = c.getLong(sizeIdx)
                    }
                }
            }
        }
        if (name.isBlank()) {
            name = uri.lastPathSegment?.substringAfterLast('/')?.trim().orEmpty()
        }
        if (name.isBlank()) {
            name = "airtether_${System.currentTimeMillis()}"
        }
        if (!name.contains('.')) {
            val mime = runCatching { appContext.contentResolver.getType(uri) }.getOrNull()
            val ext = if (!mime.isNullOrBlank()) MimeTypeMap.getSingleton().getExtensionFromMimeType(mime) else null
            if (!ext.isNullOrBlank()) {
                name = "$name.$ext"
            }
        }
        return name to size
    }

    private fun findPreferredLocalIp(preferHotspot: Boolean): String? {
        val candidates = mutableListOf<Pair<String, String>>()
        val ignoredPrefixes = listOf("rmnet", "ccmni", "pdp", "tun", "ppp", "dummy", "v4-", "clat", "lo", "ims", "p2p")
        runCatching {
            val ifaces = NetworkInterface.getNetworkInterfaces() ?: return null
            for (iface in ifaces) {
                if (!iface.isUp || iface.isLoopback) continue
                val ifaceName = iface.name.lowercase()
                if (ignoredPrefixes.any { ifaceName.startsWith(it) }) continue
                val isLanOrAp = ifaceName.contains("wlan") ||
                    ifaceName.contains("ap") ||
                    ifaceName.contains("swlan") ||
                    ifaceName.contains("rndis") ||
                    ifaceName.contains("eth") ||
                    ifaceName.contains("ncm")
                if (!isLanOrAp) continue

                for (addr in iface.inetAddresses) {
                    if (addr is Inet4Address && !addr.isLoopbackAddress) {
                        val ip = addr.hostAddress ?: continue
                        if (ip.startsWith("192.168.") || ip.startsWith("10.") || ip.startsWith("172.")) {
                            candidates.add(ifaceName to ip)
                        }
                    }
                }
            }
        }
        if (candidates.isEmpty()) return null
        if (preferHotspot) {
            candidates.firstOrNull { (name, ip) ->
                name.contains("ap") || name.contains("softap") || name.contains("wlan2") ||
                    name.contains("swlan") || ip.startsWith("192.168.43.")
            }?.let { return it.second }
        }
        candidates.firstOrNull { (name, _) -> name.startsWith("wlan") }?.let { return it.second }
        return candidates.first().second
    }
}
