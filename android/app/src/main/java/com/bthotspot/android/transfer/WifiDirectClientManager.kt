package com.bthotspot.android.transfer

import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pManager
import android.os.Build
import android.os.Looper
import androidx.core.content.ContextCompat
import com.bthotspot.android.ble.ServiceStateHolder
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.net.Inet4Address
import java.net.NetworkInterface

/**
 * Joins a Windows Wi-Fi Direct Legacy SoftAP ("DIRECT-xx-...") silently via Android 10+
 * [WifiP2pManager] + [WifiP2pConfig.Builder] on the p2p virtual interface without
 * disconnecting the phone's primary Wi-Fi or requiring Root/Shizuku.
 * Keeps the P2P link warm for 65 seconds after transfers for zero-latency batching.
 */
class WifiDirectClientManager(
    context: Context,
    private val scope: CoroutineScope
) {
    private val appContext = context.applicationContext
    private val wifiP2pManager: WifiP2pManager? =
        appContext.getSystemService(Context.WIFI_P2P_SERVICE) as? WifiP2pManager
    private var channel: WifiP2pManager.Channel? = null
    private val connectMutex = Mutex()

    @Volatile
    private var activeSsid: String? = null
    private var keepAliveJob: Job? = null

    fun hasRequiredPermission(): Boolean {
        return when {
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU ->
                ContextCompat.checkSelfPermission(appContext, Manifest.permission.NEARBY_WIFI_DEVICES) ==
                    PackageManager.PERMISSION_GRANTED
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q ->
                ContextCompat.checkSelfPermission(appContext, Manifest.permission.ACCESS_FINE_LOCATION) ==
                    PackageManager.PERMISSION_GRANTED
            else -> false
        }
    }

    fun isSupported(): Boolean {
        return Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
            wifiP2pManager != null &&
            hasRequiredPermission()
    }

    fun getActiveP2pIp(): String? {
        runCatching {
            val ifaces = NetworkInterface.getNetworkInterfaces() ?: return null
            for (iface in ifaces) {
                if (!iface.isUp || iface.isLoopback) continue
                val name = iface.name.lowercase()
                if (!name.startsWith("p2p")) continue
                for (addr in iface.inetAddresses) {
                    if (addr is Inet4Address && !addr.isLoopbackAddress) {
                        val ip = addr.hostAddress ?: continue
                        if (ip.startsWith("192.168.") || ip.startsWith("10.") || ip.startsWith("172.")) {
                            return ip
                        }
                    }
                }
            }
        }
        return null
    }

    private fun ensureChannel(): WifiP2pManager.Channel? {
        val mgr = wifiP2pManager ?: return null
        if (channel == null) {
            channel = runCatching {
                mgr.initialize(appContext, Looper.getMainLooper(), null)
            }.getOrNull()
        }
        return channel
    }

    @SuppressLint("MissingPermission")
    suspend fun connectToAp(ssid: String, passphrase: String, timeoutMs: Long = 13_000L): String? =
        connectMutex.withLock {
            if (!isSupported()) {
                ServiceStateHolder.addLog("Wi-Fi Direct 不可用（需 Android 10+ 且授予附近设备权限）")
                return@withLock null
            }
            if (ssid.isBlank() || passphrase.length < 8) return@withLock null

            // Reuse warm P2P connection immediately if already joined to the same AP
            val existingIp = getActiveP2pIp()
            if (existingIp != null && activeSsid == ssid) {
                touchKeepAlive()
                return@withLock existingIp
            }

            val mgr = wifiP2pManager ?: return@withLock null
            val ch = ensureChannel() ?: return@withLock null

            if (existingIp != null || activeSsid != null) {
                removeGroupInternal(mgr, ch)
                delay(350)
            }

            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return@withLock null

            val config = runCatching {
                WifiP2pConfig.Builder()
                    .setNetworkName(ssid)
                    .setPassphrase(passphrase)
                    .enablePersistentMode(false)
                    .build()
            }.getOrNull() ?: return@withLock null

            ServiceStateHolder.addLog("Wi-Fi Direct 正在无感连接电脑直连通道 ($ssid)...")

            val connectResult = CompletableDeferred<Int>()
            withContext(Dispatchers.Main) {
                runCatching {
                    mgr.connect(ch, config, object : WifiP2pManager.ActionListener {
                        override fun onSuccess() {
                            connectResult.complete(0)
                        }

                        override fun onFailure(reason: Int) {
                            connectResult.complete(reason)
                        }
                    })
                }.onFailure {
                    connectResult.complete(-1)
                }
            }

            val code = withTimeoutOrNull(5_000L) { connectResult.await() } ?: -2
            if (code != 0) {
                ServiceStateHolder.addLog("Wi-Fi Direct 入组请求失败 (code=$code)")
                return@withLock null
            }

            // Poll until p2p-wlan0-0 acquires DHCP IPv4 address from Windows Virtual AP
            val deadline = System.currentTimeMillis() + timeoutMs
            while (System.currentTimeMillis() < deadline) {
                val p2pIp = getActiveP2pIp()
                if (p2pIp != null) {
                    activeSsid = ssid
                    touchKeepAlive()
                    ServiceStateHolder.addLog("Wi-Fi Direct 直连通道已就绪 ($p2pIp)")
                    return@withLock p2pIp
                }
                delay(250)
            }

            ServiceStateHolder.addLog("Wi-Fi Direct 等待分配 IP 超时")
            removeGroupInternal(mgr, ch)
            null
        }

    fun touchKeepAlive(delayMs: Long = 65_000L) {
        keepAliveJob?.cancel()
        keepAliveJob = scope.launch {
            delay(delayMs)
            disconnect()
        }
    }

    fun disconnect() {
        keepAliveJob?.cancel()
        keepAliveJob = null
        activeSsid = null
        val mgr = wifiP2pManager ?: return
        val ch = channel ?: return
        scope.launch {
            removeGroupInternal(mgr, ch)
        }
    }

    @SuppressLint("MissingPermission")
    private suspend fun removeGroupInternal(mgr: WifiP2pManager, ch: WifiP2pManager.Channel) {
        val done = CompletableDeferred<Unit>()
        withContext(Dispatchers.Main) {
            runCatching {
                mgr.removeGroup(ch, object : WifiP2pManager.ActionListener {
                    override fun onSuccess() {
                        done.complete(Unit)
                    }

                    override fun onFailure(reason: Int) {
                        done.complete(Unit)
                    }
                })
            }.onFailure {
                done.complete(Unit)
            }
        }
        withTimeoutOrNull(1500L) { done.await() }
    }
}
