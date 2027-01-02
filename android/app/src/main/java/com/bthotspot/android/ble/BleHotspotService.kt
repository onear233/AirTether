package com.bthotspot.android.ble

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattDescriptor
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.BluetoothLeAdvertiser
import android.content.BroadcastReceiver
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.net.Uri
import android.os.Build
import android.os.IBinder
import android.os.ParcelUuid
import android.service.quicksettings.TileService
import android.util.Base64
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.bthotspot.android.MainActivity
import com.bthotspot.android.QuickActionActivity
import com.bthotspot.android.R
import com.bthotspot.android.tile.AirTetherQuickTileService
import com.bthotspot.android.find.FindPhoneManager
import com.bthotspot.android.hotspot.HotspotController
import com.bthotspot.android.monitor.PhoneStateMonitor
import com.bthotspot.android.notification.AirTetherNotificationListener
import com.bthotspot.android.notification.NotificationMirrorPrefs
import com.bthotspot.android.protocol.BleFrameCodec
import com.bthotspot.android.protocol.BleProtocol
import com.bthotspot.android.transfer.FileTransferManager
import com.bthotspot.android.transfer.WifiDirectClientManager
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.util.UUID
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

class BleHotspotService : Service() {

    companion object {
        const val ACTION_START = "com.bthotspot.android.ACTION_START"
        const val ACTION_STOP = "com.bthotspot.android.ACTION_STOP"
        const val ACTION_STOP_FIND_PHONE = "com.bthotspot.android.ACTION_STOP_FIND_PHONE"
        const val ACTION_SEND_SHARED_FILES = "com.bthotspot.android.ACTION_SEND_SHARED_FILES"
        const val EXTRA_COPY_CLIP_TEXT = "com.bthotspot.android.EXTRA_COPY_CLIP_TEXT"
        const val EXTRA_SHARED_URIS = "com.bthotspot.android.EXTRA_SHARED_URIS"
        private const val CHANNEL_ID = "ble_hotspot_channel"
        private const val ALERT_CHANNEL_ID = "airtether_alerts_channel"
        private const val NOTIFICATION_ID = 1001
        private const val FIND_PHONE_NOTIF_ID = 1002

        @Volatile
        private var activeInstance: BleHotspotService? = null

        fun sendClipboardToPc(text: String, openInBrowser: Boolean = false): Boolean {
            val svc = activeInstance ?: return false
            if (svc.airTetherClients.isEmpty()) return false
            val trimmed = text.trim().take(1200)
            if (trimmed.isBlank()) return false
            val json = JSONObject().apply {
                put("t", "clip")
                put("text", trimmed)
                put("open", openInBrowser)
            }.toString()
            if (!svc.sendEventJsonToPc(json, requiredFeature = DeviceFeature.WEB_HANDOFF)) return false
            ServiceStateHolder.addLog("已发送剪贴板到电脑 (${trimmed.length} 字符)")
            return true
        }

        fun sendFileToPc(uri: Uri): Boolean {
            val svc = activeInstance ?: return false
            if (svc.airTetherClients.isEmpty()) return false
            svc.enqueueOutgoingFileTransfers(listOf(uri))
            return true
        }

        fun simulateIncomingCall(): Boolean {
            val svc = activeInstance ?: return false
            return svc.triggerSimulatedIncomingCall()
        }

        fun simulateFarAway(): Boolean {
            val svc = activeInstance ?: return false
            val json = JSONObject().apply {
                put("t", "dev_far_away")
                put("rssi", -98)
            }.toString()
            if (!svc.sendEventJsonToPc(json, requiredFeature = DeviceFeature.PROXIMITY_LOCK)) return false
            ServiceStateHolder.addLog("[开发者模式] 已向电脑发送模拟远离信号 (-98 dBm)")
            return true
        }

        fun simulateNotification(): Boolean {
            val svc = activeInstance ?: return false
            val timeStr = java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.getDefault()).format(java.util.Date())
            val json = JSONObject().apply {
                put("t", "notif")
                put("key", "dev_sim_${System.currentTimeMillis()}")
                put("pkg", svc.packageName)
                put("app", "AirTether 测试通知")
                put("title", "模拟手机通知")
                put("text", "这是一条来自手机端开发者模式的测试通知 ($timeStr)")
            }.toString()
            if (!svc.sendEventJsonToPc(json, requiredFeature = DeviceFeature.NOTIF_MIRROR)) return false
            ServiceStateHolder.addLog("[开发者模式] 已向电脑发送模拟手机通知")
            return true
        }

        fun toggleFindPhoneLocal(): Boolean {
            val svc = activeInstance ?: return false
            if (ServiceStateHolder.isFindingPhone.value) {
                svc.findPhoneManager.stopRinging()
            } else {
                svc.findPhoneManager.startRinging()
            }
            return true
        }

        fun syncPeerCapabilities(targetAddress: String? = null) {
            activeInstance?.sendPeerCapabilitiesToPc(targetAddress)
        }

        fun syncDeviceFeatures(address: String) {
            activeInstance?.pushDeviceFeatures(address)
        }

        fun refreshStatusNow() {
            activeInstance?.triggerImmediateStatusRefresh()
        }
    }

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    private lateinit var hotspotController: HotspotController
    private lateinit var phoneStateMonitor: PhoneStateMonitor
    private lateinit var fileTransferManager: FileTransferManager
    private lateinit var wifiDirectClient: WifiDirectClientManager
    private lateinit var findPhoneManager: FindPhoneManager

    private val frameCodec = BleFrameCodec()
    private val alertNotifId = AtomicInteger(2000)

    private var bluetoothManager: BluetoothManager? = null
    private var bluetoothAdapter: BluetoothAdapter? = null
    private var gattServer: BluetoothGattServer? = null
    private var advertiser: BluetoothLeAdvertiser? = null
    private var statusCharacteristic: BluetoothGattCharacteristic? = null
    private var callCharacteristic: BluetoothGattCharacteristic? = null
    private var eventUpCharacteristic: BluetoothGattCharacteristic? = null

    private val connectedDevices = ConcurrentHashMap<String, BluetoothDevice>()
    private val airTetherClients = ConcurrentHashMap<String, BluetoothDevice>()
    private val subscribedDevices = ConcurrentHashMap<String, BluetoothDevice>()
    private val subscribedCallDevices = ConcurrentHashMap<String, BluetoothDevice>()
    private val subscribedEventDevices = ConcurrentHashMap<String, BluetoothDevice>()
    private val deviceMtu = ConcurrentHashMap<String, Int>()
    private var simCallResetJob: Job? = null

    private val gattNotifyMutex = Mutex()
    private val pendingNotifyAck = ConcurrentHashMap<String, CompletableDeferred<Int>>()
    private val outgoingFileQueue = ArrayDeque<Uri>()
    private var outgoingQueueJob: Job? = null
    private var pendingOutgoingAck: CompletableDeferred<String>? = null
    private val pendingOutgoingRemainingAcks = AtomicInteger(0)
    private var pendingP2pApResponse: CompletableDeferred<P2pApReply>? = null
    private var pendingBleInlineAck: CompletableDeferred<Boolean>? = null
    private val incomingBleInlineSessions = ConcurrentHashMap<String, IncomingBleInlineSession>()
    private var advDowngradeJob: Job? = null

    private data class P2pApReply(
        val id: String,
        val ok: Boolean,
        val ssid: String,
        val pwd: String,
        val ip: String
    )

    private class IncomingBleInlineSession(
        val id: String,
        val fromAddress: String,
        val fileName: String,
        val totalSize: Long,
        val totalBlocks: Int,
        val buffer: ByteArrayOutputStream = ByteArrayOutputStream(),
        var receivedBlocks: Int = 0
    )

    private var isAdvertisingStarted = false
    private var isServiceInitialized = false
    private var btReceiverRegistered = false
    private var lastNotifiedStatus: BleProtocol.HotspotStatus? = null

    private val bluetoothStateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action == BluetoothAdapter.ACTION_STATE_CHANGED) {
                val state = intent.getIntExtra(BluetoothAdapter.EXTRA_STATE, BluetoothAdapter.ERROR)
                when (state) {
                    BluetoothAdapter.STATE_ON -> {
                        ServiceStateHolder.addLog("检测到手机蓝牙已开启，自动恢复 BLE 服务")
                        stopBleServerAndAdvertising()
                        startBleServerAndAdvertising()
                    }
                    BluetoothAdapter.STATE_TURNING_OFF, BluetoothAdapter.STATE_OFF -> {
                        ServiceStateHolder.addLog("手机蓝牙已关闭，暂停 BLE 服务")
                        stopBleServerAndAdvertising()
                        ServiceStateHolder.setAdvertising(false)
                        ServiceStateHolder.setConnectedCount(0)
                        updateNotification("手机蓝牙已关闭")
                    }
                }
            }
        }
    }

    override fun onCreate() {
        super.onCreate()
        activeInstance = this
        hotspotController = HotspotController(this)
        phoneStateMonitor = PhoneStateMonitor(this, hotspotController)
        fileTransferManager = FileTransferManager(this, hotspotController)
        wifiDirectClient = WifiDirectClientManager(this, serviceScope)
        findPhoneManager = FindPhoneManager(this, serviceScope) { ringing ->
            onFindPhoneStateChanged(ringing)
        }
        AirTetherNotificationListener.onMirrorJsonReady = { json ->
            val requiredFeature = when (runCatching { JSONObject(json).optString("t") }.getOrNull()) {
                "otp" -> DeviceFeature.OTP_SYNC
                "notif" -> DeviceFeature.NOTIF_MIRROR
                else -> null
            }
            sendEventJsonToPc(json, requiredFeature = requiredFeature)
        }
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                ServiceStateHolder.addLog("收到停止服务指令")
                stopSelf()
                return START_NOT_STICKY
            }
            ACTION_STOP_FIND_PHONE -> {
                findPhoneManager.stopRinging()
                return START_STICKY
            }
            ACTION_SEND_SHARED_FILES -> {
                if (!isServiceInitialized) {
                    startForegroundWithNotification("正在处理分享任务...")
                }
                val uris = extractSharedUrisFromIntent(intent)
                if (uris.isNotEmpty() && isServiceInitialized && airTetherClients.isNotEmpty()) {
                    enqueueOutgoingFileTransfers(uris)
                } else if (uris.isNotEmpty()) {
                    ServiceStateHolder.addLog("收到系统分享文件，但当前未连接电脑")
                }
                return START_STICKY
            }
        }

        startForegroundWithNotification("正在初始化 BLE 服务...")
        ServiceStateHolder.setRunning(true)
        requestQuickTileRefresh()

        if (!hasBlePermissions()) {
            ServiceStateHolder.addLog("缺少蓝牙权限，无法启动 BLE 服务")
            updateNotification("缺少蓝牙权限，请在应用内授权")
            return START_STICKY
        }

        if (!isServiceInitialized) {
            isServiceInitialized = true
            registerBluetoothStateReceiver()
            phoneStateMonitor.start()
            startBleServerAndAdvertising()
            observeStateUpdates()
        } else if (gattServer == null || !isAdvertisingStarted) {
            startBleServerAndAdvertising()
        }

        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onDestroy() {
        super.onDestroy()
        if (activeInstance === this) activeInstance = null
        AirTetherNotificationListener.onMirrorJsonReady = null
        outgoingQueueJob?.cancel()
        outgoingQueueJob = null
        pendingOutgoingAck?.complete("cancelled")
        pendingOutgoingAck = null
        pendingP2pApResponse?.complete(P2pApReply("", false, "", "", ""))
        pendingP2pApResponse = null
        pendingBleInlineAck?.complete(false)
        pendingBleInlineAck = null
        incomingBleInlineSessions.clear()
        outgoingFileQueue.clear()
        findPhoneManager.stopRinging()
        fileTransferManager.stopServer()
        fileTransferManager.stopUploadServer()
        wifiDirectClient.disconnect()
        unregisterBluetoothStateReceiver()
        stopBleServerAndAdvertising()
        phoneStateMonitor.stop()
        hotspotController.unbind(killDaemon = true)
        isServiceInitialized = false
        lastNotifiedStatus = null
        ServiceStateHolder.setRunning(false)
        ServiceStateHolder.setAdvertising(false)
        ServiceStateHolder.setConnectedDevices(emptyList())
        ServiceStateHolder.setFindingPhone(false)
        requestQuickTileRefresh()
        ServiceStateHolder.addLog("BLE 后台服务已停止")
        serviceScope.cancel()
    }

    private fun registerBluetoothStateReceiver() {
        if (btReceiverRegistered) return
        val filter = IntentFilter(BluetoothAdapter.ACTION_STATE_CHANGED)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            registerReceiver(bluetoothStateReceiver, filter, Context.RECEIVER_EXPORTED)
        } else {
            @Suppress("UnspecifiedRegisterReceiverFlag")
            registerReceiver(bluetoothStateReceiver, filter)
        }
        btReceiverRegistered = true
    }

    private fun unregisterBluetoothStateReceiver() {
        if (!btReceiverRegistered) return
        runCatching { unregisterReceiver(bluetoothStateReceiver) }
        btReceiverRegistered = false
    }

    private fun startForegroundWithNotification(text: String) {
        val notification = buildNotification(text)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(
                NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
            )
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val nm = getSystemService(NotificationManager::class.java)
            val channel = NotificationChannel(
                CHANNEL_ID,
                "BLE 热点控制服务",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "保持低功耗蓝牙广播与 GATT 连接以响应电脑端热点控制"
            }
            nm.createNotificationChannel(channel)

            val alertChannel = NotificationChannel(
                ALERT_CHANNEL_ID,
                "AirTether 协同提醒",
                NotificationManager.IMPORTANCE_HIGH
            ).apply {
                description = "接收电脑剪贴板、网页接力与文件快传完成提醒"
            }
            nm.createNotificationChannel(alertChannel)
        }
    }

    private fun buildNotification(contentText: String): Notification {
        val openIntent = Intent(this, MainActivity::class.java)
        val pendingIntent = PendingIntent.getActivity(
            this,
            0,
            openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val clipIntent = Intent(this, QuickActionActivity::class.java).apply {
            action = QuickActionActivity.ACTION_SEND_CLIPBOARD
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        }
        val clipPendingIntent = PendingIntent.getActivity(
            this,
            2,
            clipIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val fileIntent = Intent(this, QuickActionActivity::class.java).apply {
            action = QuickActionActivity.ACTION_SEND_FILE
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
        }
        val filePendingIntent = PendingIntent.getActivity(
            this,
            3,
            fileIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val stopIntent = Intent(this, BleHotspotService::class.java).apply {
            action = ACTION_STOP
        }
        val stopPendingIntent = PendingIntent.getService(
            this,
            1,
            stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_airtether)
            .setContentTitle("AirTether 服务运行中")
            .setContentText(contentText)
            .setContentIntent(pendingIntent)
            .setOngoing(true)
            .addAction(0, "发剪贴板", clipPendingIntent)
            .addAction(0, "发文件", filePendingIntent)
            .addAction(0, "停止服务", stopPendingIntent)
            .build()
    }

    private fun requestQuickTileRefresh() {
        runCatching {
            TileService.requestListeningState(
                this,
                ComponentName(this, AirTetherQuickTileService::class.java)
            )
        }
    }

    private fun triggerImmediateStatusRefresh() {
        serviceScope.launch {
            hotspotController.isRootAvailable()
            phoneStateMonitor.refreshSnapshot()
            notifyAllSubscribed(phoneStateMonitor.status.value)
            sendPeerCapabilitiesToPc()
        }
    }

    private fun updateNotification(contentText: String) {
        val nm = getSystemService(NotificationManager::class.java)
        nm.notify(NOTIFICATION_ID, buildNotification(contentText))
    }

    private fun hasBlePermissions(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(this, Manifest.permission.BLUETOOTH_CONNECT) ==
                PackageManager.PERMISSION_GRANTED &&
                ContextCompat.checkSelfPermission(this, Manifest.permission.BLUETOOTH_ADVERTISE) ==
                PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun observeStateUpdates() {
        serviceScope.launch {
            hotspotController.isRootAvailable()
            hotspotController.refreshAutoSsid()
            phoneStateMonitor.refreshSnapshot()
        }

        serviceScope.launch {
            phoneStateMonitor.status.collect { status ->
                ServiceStateHolder.setStatus(status)
                if (status != lastNotifiedStatus) {
                    lastNotifiedStatus = status
                    notifyAllSubscribed(status)
                    refreshNotificationText()
                }
            }
        }

        serviceScope.launch {
            phoneStateMonitor.callInfo.collect { callInfo ->
                if (callInfo.state == BleProtocol.CallState.RINGING) {
                    ServiceStateHolder.addLog("来电: ${callInfo.phoneNumber}")
                }
                notifyAllCallSubscribed(callInfo)
            }
        }

        serviceScope.launch {
            while (isActive) {
                delay(5000)
                phoneStateMonitor.refreshSnapshot()
            }
        }
    }

    private fun refreshNotificationText() {
        val count = airTetherClients.size
        val st = phoneStateMonitor.status.value
        val hsText = if (st.hotspotEnabled) "热点已开启" else "热点已关闭"
        val connText = if (count > 0) "已连接 $count 台电脑" else "等待电脑连接"
        updateNotification("$connText · $hsText · ${st.networkType.label}")
    }

    @SuppressLint("MissingPermission")
    private fun publishConnectedDevices() {
        val list = airTetherClients.entries
            .map { (addr, dev) ->
                val name = runCatching { dev.name }.getOrNull()?.takeIf { it.isNotBlank() } ?: addr
                ConnectedPcDevice(address = addr, name = name)
            }
            .sortedBy { it.address }
        ServiceStateHolder.setConnectedDevices(list)
    }

    @SuppressLint("MissingPermission")
    private fun markAirTetherClientActive(device: BluetoothDevice) {
        val addr = device.address
        connectedDevices[addr] = device
        val isNewClient = airTetherClients.putIfAbsent(addr, device) == null
        if (isNewClient) {
            val name = runCatching { device.name }.getOrNull()?.takeIf { it.isNotBlank() } ?: addr
            publishConnectedDevices()
            ServiceStateHolder.addLog("电脑已连接: $name ($addr)")
            refreshNotificationText()
            requestQuickTileRefresh()
            // Keep BLE connectable advertising alive so additional PCs can discover and connect concurrently.
            scheduleRestartAdvertising(fastReconnect = false, delayMs = 600L)
        }
    }

    private fun removeAirTetherClient(addr: String, reason: String? = null) {
        val removed = airTetherClients.remove(addr)
        publishConnectedDevices()
        if (removed != null) {
            if (!reason.isNullOrBlank()) {
                ServiceStateHolder.addLog(reason)
            }
            refreshNotificationText()
            requestQuickTileRefresh()
        }
    }

    private fun triggerSimulatedIncomingCall(): Boolean {
        if (subscribedCallDevices.isEmpty()) return false
        simCallResetJob?.cancel()
        val simCall = BleProtocol.CallInfo(
            state = BleProtocol.CallState.RINGING,
            phoneNumber = "13800138000",
            contactName = "AirTether 测试来电"
        )
        notifyAllCallSubscribed(simCall)
        ServiceStateHolder.addLog("[开发者模式] 已向电脑发送模拟来电 (13800138000)")
        simCallResetJob = serviceScope.launch {
            delay(12_000L)
            notifyAllCallSubscribed(BleProtocol.CallInfo(state = BleProtocol.CallState.IDLE))
            ServiceStateHolder.addLog("[开发者模式] 模拟来电已自动结束")
        }
        return true
    }

    @SuppressLint("MissingPermission")
    private fun startBleServerAndAdvertising() {
        bluetoothManager = getSystemService(Context.BLUETOOTH_SERVICE) as BluetoothManager
        bluetoothAdapter = bluetoothManager?.adapter

        if (bluetoothAdapter == null || bluetoothAdapter?.isEnabled != true) {
            ServiceStateHolder.addLog("蓝牙未开启，请先打开手机蓝牙")
            updateNotification("蓝牙未开启")
            return
        }

        if (gattServer != null) {
            startAdvertisingInternal()
            return
        }

        val server = bluetoothManager?.openGattServer(this, gattServerCallback)
        if (server == null) {
            ServiceStateHolder.addLog("无法打开 BluetoothGattServer")
            return
        }
        gattServer = server

        val service = BluetoothGattService(
            BleProtocol.SERVICE_UUID,
            BluetoothGattService.SERVICE_TYPE_PRIMARY
        )

        val statusChar = BluetoothGattCharacteristic(
            BleProtocol.STATUS_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_READ or BluetoothGattCharacteristic.PROPERTY_NOTIFY,
            BluetoothGattCharacteristic.PERMISSION_READ
        )
        val cccd = BluetoothGattDescriptor(
            BleProtocol.CCCD_UUID,
            BluetoothGattDescriptor.PERMISSION_READ or BluetoothGattDescriptor.PERMISSION_WRITE
        )
        statusChar.addDescriptor(cccd)
        statusCharacteristic = statusChar

        val commandChar = BluetoothGattCharacteristic(
            BleProtocol.COMMAND_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_WRITE or BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE,
            BluetoothGattCharacteristic.PERMISSION_WRITE
        )

        val callChar = BluetoothGattCharacteristic(
            BleProtocol.CALL_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_READ or BluetoothGattCharacteristic.PROPERTY_NOTIFY,
            BluetoothGattCharacteristic.PERMISSION_READ
        )
        val callCccd = BluetoothGattDescriptor(
            BleProtocol.CCCD_UUID,
            BluetoothGattDescriptor.PERMISSION_READ or BluetoothGattDescriptor.PERMISSION_WRITE
        )
        callChar.addDescriptor(callCccd)
        callCharacteristic = callChar

        val eventUpChar = BluetoothGattCharacteristic(
            BleProtocol.EVENT_UP_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_NOTIFY,
            BluetoothGattCharacteristic.PERMISSION_READ
        )
        val eventUpCccd = BluetoothGattDescriptor(
            BleProtocol.CCCD_UUID,
            BluetoothGattDescriptor.PERMISSION_READ or BluetoothGattDescriptor.PERMISSION_WRITE
        )
        eventUpChar.addDescriptor(eventUpCccd)
        eventUpCharacteristic = eventUpChar

        val eventDownChar = BluetoothGattCharacteristic(
            BleProtocol.EVENT_DOWN_CHAR_UUID,
            BluetoothGattCharacteristic.PROPERTY_WRITE or BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE,
            BluetoothGattCharacteristic.PERMISSION_WRITE
        )

        service.addCharacteristic(statusChar)
        service.addCharacteristic(commandChar)
        service.addCharacteristic(callChar)
        service.addCharacteristic(eventUpChar)
        service.addCharacteristic(eventDownChar)
        server.addService(service)
        ServiceStateHolder.addLog("GATT Server 已启动")

        val adv = bluetoothAdapter?.bluetoothLeAdvertiser
        if (adv == null) {
            ServiceStateHolder.addLog("设备不支持 BLE 广播 (Peripheral Mode)")
            return
        }
        advertiser = adv
        startAdvertisingInternal()
    }

    @SuppressLint("MissingPermission")
    private fun startAdvertisingInternal(fastReconnect: Boolean = true) {
        val adv = advertiser ?: bluetoothAdapter?.bluetoothLeAdvertiser ?: return
        advertiser = adv
        if (bluetoothAdapter?.isEnabled != true) return

        advDowngradeJob?.cancel()
        if (isAdvertisingStarted) {
            runCatching { adv.stopAdvertising(advertiseCallback) }
            isAdvertisingStarted = false
        }

        val mode = if (fastReconnect) {
            AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY
        } else {
            AdvertiseSettings.ADVERTISE_MODE_BALANCED
        }

        val settings = AdvertiseSettings.Builder()
            .setAdvertiseMode(mode)
            .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_HIGH)
            .setConnectable(true)
            .setTimeout(0)
            .build()

        val data = AdvertiseData.Builder()
            .setIncludeDeviceName(false)
            .addServiceUuid(ParcelUuid(BleProtocol.SERVICE_UUID))
            .build()

        val scanResponse = AdvertiseData.Builder()
            .setIncludeDeviceName(true)
            .build()

        runCatching {
            adv.startAdvertising(settings, data, scanResponse, advertiseCallback)
            isAdvertisingStarted = true
        }.onFailure {
            ServiceStateHolder.addLog("重启 BLE 广播异常: ${it.message}")
        }

        if (fastReconnect) {
            advDowngradeJob = serviceScope.launch {
                delay(45_000)
                if (isServiceInitialized && bluetoothAdapter?.isEnabled == true) {
                    startAdvertisingInternal(fastReconnect = false)
                }
            }
        }
    }

    private fun scheduleRestartAdvertising(fastReconnect: Boolean = true, delayMs: Long = 250L) {
        serviceScope.launch {
            delay(delayMs)
            if (isServiceInitialized && bluetoothAdapter?.isEnabled == true) {
                startAdvertisingInternal(fastReconnect = fastReconnect)
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun stopBleServerAndAdvertising() {
        advDowngradeJob?.cancel()
        advDowngradeJob = null
        if (isAdvertisingStarted) {
            runCatching { advertiser?.stopAdvertising(advertiseCallback) }
            isAdvertisingStarted = false
        }
        runCatching { gattServer?.close() }
        gattServer = null
        simCallResetJob?.cancel()
        simCallResetJob = null
        connectedDevices.clear()
        airTetherClients.clear()
        publishConnectedDevices()
        subscribedDevices.clear()
        subscribedCallDevices.clear()
        subscribedEventDevices.clear()
        deviceMtu.clear()
        pendingNotifyAck.values.forEach { it.complete(BluetoothGatt.GATT_FAILURE) }
        pendingNotifyAck.clear()
    }

    private val advertiseCallback = object : AdvertiseCallback() {
        override fun onStartSuccess(settingsInEffect: AdvertiseSettings?) {
            ServiceStateHolder.setAdvertising(true)
            refreshNotificationText()
        }

        override fun onStartFailure(errorCode: Int) {
            if (errorCode == ADVERTISE_FAILED_ALREADY_STARTED) {
                isAdvertisingStarted = true
                ServiceStateHolder.setAdvertising(true)
                return
            }
            isAdvertisingStarted = false
            ServiceStateHolder.setAdvertising(false)
            ServiceStateHolder.addLog("BLE 广播启动失败: errorCode=$errorCode")
        }
    }

    private fun statusForDevice(base: BleProtocol.HotspotStatus, address: String): BleProtocol.HotspotStatus {
        return if (!DeviceFeaturePrefs.isEnabled(this, address, DeviceFeature.REMOTE_HOTSPOT)) {
            base.copy(isBasicMode = true)
        } else {
            base
        }
    }

    private fun notifyAllSubscribed(status: BleProtocol.HotspotStatus) {
        val server = gattServer ?: return
        val char = statusCharacteristic ?: return
        if (subscribedDevices.isEmpty()) return

        serviceScope.launch(Dispatchers.IO) {
            for ((address, device) in subscribedDevices) {
                val mtu = deviceMtu[address] ?: 23
                val maxPayload = (mtu - 3).coerceAtLeast(20)
                val payload = BleProtocol.encodeStatus(statusForDevice(status, address), maxPayload)
                notifyDeviceSerialized(server, device, char, payload)
            }
        }
    }

    private fun pushDeviceFeatures(address: String) {
        val server = gattServer
        val char = statusCharacteristic
        val statusDevice = subscribedDevices[address]
        serviceScope.launch(Dispatchers.IO) {
            if (server != null && char != null && statusDevice != null) {
                val mtu = deviceMtu[address] ?: 23
                val maxPayload = (mtu - 3).coerceAtLeast(20)
                val tailored = statusForDevice(phoneStateMonitor.status.value, address)
                val payload = BleProtocol.encodeStatus(tailored, maxPayload)
                notifyDeviceSerialized(server, statusDevice, char, payload)
            }
            sendPeerCapabilitiesToPc(targetAddress = address)
        }
    }

    private fun notifyAllCallSubscribed(callInfo: BleProtocol.CallInfo) {
        val server = gattServer ?: return
        val char = callCharacteristic ?: return
        if (subscribedCallDevices.isEmpty()) return

        serviceScope.launch(Dispatchers.IO) {
            for ((address, device) in subscribedCallDevices) {
                val mtu = deviceMtu[address] ?: 23
                val maxPayload = (mtu - 3).coerceAtLeast(20)
                val payload = BleProtocol.encodeCallInfo(callInfo, maxPayload)
                notifyDeviceSerialized(server, device, char, payload)
            }
        }
    }

    @SuppressLint("MissingPermission")
    private suspend fun notifyDeviceSerialized(
        server: BluetoothGattServer,
        device: BluetoothDevice,
        characteristic: BluetoothGattCharacteristic,
        payload: ByteArray
    ): Boolean = gattNotifyMutex.withLock {
        if (!connectedDevices.containsKey(device.address)) return@withLock false
        val ack = CompletableDeferred<Int>()
        pendingNotifyAck[device.address] = ack

        val initiated = runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                server.notifyCharacteristicChanged(device, characteristic, false, payload) ==
                    android.bluetooth.BluetoothStatusCodes.SUCCESS
            } else {
                @Suppress("DEPRECATION")
                characteristic.value = payload
                @Suppress("DEPRECATION")
                server.notifyCharacteristicChanged(device, characteristic, false)
            }
        }.getOrDefault(false)

        if (!initiated) {
            pendingNotifyAck.remove(device.address, ack)
            return@withLock false
        }

        val status = withTimeoutOrNull(1200) { ack.await() }
        pendingNotifyAck.remove(device.address, ack)
        status == BluetoothGatt.GATT_SUCCESS
    }

    private val gattServerCallback = object : BluetoothGattServerCallback() {
        @SuppressLint("MissingPermission")
        override fun onConnectionStateChange(device: BluetoothDevice, status: Int, newState: Int) {
            val addr = device.address
            val name = runCatching { device.name }.getOrNull() ?: addr
            if (newState == BluetoothProfile.STATE_CONNECTED) {
                // Only record raw GATT transport link; count as an AirTether PC client once it
                // subscribes/interacts with our AirTether GATT service (avoids counting watches/earbuds/OS links).
                connectedDevices[addr] = device
                // Android automatically stops connectable advertising upon incoming BLE connection;
                // resume balanced advertising so other PCs can still discover and connect concurrently.
                scheduleRestartAdvertising(fastReconnect = false, delayMs = 600L)
            } else if (newState == BluetoothProfile.STATE_DISCONNECTED) {
                connectedDevices.remove(addr)
                subscribedDevices.remove(addr)
                subscribedCallDevices.remove(addr)
                subscribedEventDevices.remove(addr)
                deviceMtu.remove(addr)
                pendingNotifyAck.remove(addr)?.complete(BluetoothGatt.GATT_FAILURE)
                val wasAirTetherClient = airTetherClients.containsKey(addr)
                removeAirTetherClient(addr, "电脑已断开: $name ($addr, status=$status)，快速恢复广播")
                if (wasAirTetherClient) {
                    scheduleRestartAdvertising()
                }
            }
        }

        override fun onNotificationSent(device: BluetoothDevice, status: Int) {
            pendingNotifyAck.remove(device.address)?.complete(status)
        }

        override fun onMtuChanged(device: BluetoothDevice, mtu: Int) {
            deviceMtu[device.address] = mtu
            ServiceStateHolder.addLog("MTU 协商完成 (${device.address}): $mtu")
        }

        @SuppressLint("MissingPermission")
        override fun onCharacteristicReadRequest(
            device: BluetoothDevice,
            requestId: Int,
            offset: Int,
            characteristic: BluetoothGattCharacteristic
        ) {
            when (characteristic.uuid) {
                BleProtocol.STATUS_CHAR_UUID -> {
                    markAirTetherClientActive(device)
                    val mtu = deviceMtu[device.address] ?: 512
                    val tailored = statusForDevice(phoneStateMonitor.status.value, device.address)
                    val full = BleProtocol.encodeStatus(tailored, mtu.coerceAtLeast(64))
                    val slice = if (offset >= full.size) ByteArray(0) else full.copyOfRange(offset, full.size)
                    gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, slice)
                }
                BleProtocol.CALL_CHAR_UUID -> {
                    markAirTetherClientActive(device)
                    val mtu = deviceMtu[device.address] ?: 512
                    val full = BleProtocol.encodeCallInfo(phoneStateMonitor.callInfo.value, mtu.coerceAtLeast(64))
                    val slice = if (offset >= full.size) ByteArray(0) else full.copyOfRange(offset, full.size)
                    gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, slice)
                }
                else -> {
                    gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_REQUEST_NOT_SUPPORTED, 0, null)
                }
            }
        }

        @SuppressLint("MissingPermission")
        override fun onDescriptorReadRequest(
            device: BluetoothDevice,
            requestId: Int,
            offset: Int,
            descriptor: BluetoothGattDescriptor
        ) {
            if (descriptor.uuid == BleProtocol.CCCD_UUID) {
                val map = when (descriptor.characteristic?.uuid) {
                    BleProtocol.CALL_CHAR_UUID -> subscribedCallDevices
                    BleProtocol.EVENT_UP_CHAR_UUID -> subscribedEventDevices
                    else -> subscribedDevices
                }
                val value = if (map.containsKey(device.address)) {
                    BluetoothGattDescriptor.ENABLE_NOTIFICATION_VALUE
                } else {
                    BluetoothGattDescriptor.DISABLE_NOTIFICATION_VALUE
                }
                gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, value)
            } else {
                gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_REQUEST_NOT_SUPPORTED, 0, null)
            }
        }

        @SuppressLint("MissingPermission")
        override fun onDescriptorWriteRequest(
            device: BluetoothDevice,
            requestId: Int,
            descriptor: BluetoothGattDescriptor,
            preparedWrite: Boolean,
            responseNeeded: Boolean,
            offset: Int,
            value: ByteArray?
        ) {
            if (descriptor.uuid == BleProtocol.CCCD_UUID) {
                val enable = value?.contentEquals(BluetoothGattDescriptor.ENABLE_NOTIFICATION_VALUE) == true
                val charUuid = descriptor.characteristic?.uuid
                val map = when (charUuid) {
                    BleProtocol.CALL_CHAR_UUID -> subscribedCallDevices
                    BleProtocol.EVENT_UP_CHAR_UUID -> subscribedEventDevices
                    else -> subscribedDevices
                }
                if (enable) {
                    map[device.address] = device
                    markAirTetherClientActive(device)
                    if (charUuid == BleProtocol.STATUS_CHAR_UUID) {
                        lastNotifiedStatus = null
                    }
                    val label = when (charUuid) {
                        BleProtocol.CALL_CHAR_UUID -> "来电通知"
                        BleProtocol.EVENT_UP_CHAR_UUID -> "互联事件通道"
                        else -> "状态通知"
                    }
                    ServiceStateHolder.addLog("电脑已订阅$label: ${device.address}")
                } else {
                    map.remove(device.address)
                    val stillSubscribed = subscribedDevices.containsKey(device.address) ||
                        subscribedCallDevices.containsKey(device.address) ||
                        subscribedEventDevices.containsKey(device.address)
                    if (!stillSubscribed) {
                        removeAirTetherClient(device.address, "电脑已取消订阅并断开: ${device.address}")
                        scheduleRestartAdvertising()
                    }
                }
                if (responseNeeded) {
                    gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
                }
                if (enable) {
                    val server = gattServer
                    val mtu = deviceMtu[device.address] ?: 23
                    val maxPayload = (mtu - 3).coerceAtLeast(20)
                    serviceScope.launch(Dispatchers.IO) {
                        when (charUuid) {
                            BleProtocol.CALL_CHAR_UUID -> {
                                val char = callCharacteristic
                                if (char != null && server != null) {
                                    val payload = BleProtocol.encodeCallInfo(phoneStateMonitor.callInfo.value, maxPayload)
                                    notifyDeviceSerialized(server, device, char, payload)
                                }
                            }
                            BleProtocol.STATUS_CHAR_UUID -> {
                                val char = statusCharacteristic
                                if (char != null && server != null) {
                                    val tailored = statusForDevice(phoneStateMonitor.status.value, device.address)
                                    val payload = BleProtocol.encodeStatus(tailored, maxPayload)
                                    notifyDeviceSerialized(server, device, char, payload)
                                }
                            }
                            BleProtocol.EVENT_UP_CHAR_UUID -> {
                                sendPeerCapabilitiesToPc(targetAddress = device.address)
                            }
                        }
                    }
                }
            } else if (responseNeeded) {
                gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_REQUEST_NOT_SUPPORTED, 0, null)
            }
        }

        @SuppressLint("MissingPermission")
        override fun onCharacteristicWriteRequest(
            device: BluetoothDevice,
            requestId: Int,
            characteristic: BluetoothGattCharacteristic,
            preparedWrite: Boolean,
            responseNeeded: Boolean,
            offset: Int,
            value: ByteArray?
        ) {
            when (characteristic.uuid) {
                BleProtocol.COMMAND_CHAR_UUID -> {
                    markAirTetherClientActive(device)
                    if (responseNeeded) {
                        gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
                    }
                    val cmd = BleProtocol.Command.fromBytes(value)
                    if (cmd != null) {
                        handleRemoteCommand(cmd, device.address)
                    } else {
                        ServiceStateHolder.addLog("收到未知指令: ${value?.joinToString(",")}")
                    }
                }
                BleProtocol.EVENT_DOWN_CHAR_UUID -> {
                    markAirTetherClientActive(device)
                    if (responseNeeded) {
                        gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null)
                    }
                    val fullJson = frameCodec.feedChunk(value, device.address)
                    if (fullJson != null) {
                        handleIncomingEventJson(fullJson, device.address)
                    }
                }
                else -> {
                    if (responseNeeded) {
                        gattServer?.sendResponse(device, requestId, BluetoothGatt.GATT_REQUEST_NOT_SUPPORTED, 0, null)
                    }
                }
            }
        }
    }

    private fun handleRemoteCommand(cmd: BleProtocol.Command, fromAddress: String) {
        serviceScope.launch {
            when (cmd) {
                BleProtocol.Command.REFRESH_STATUS -> {
                    ServiceStateHolder.addLog("收到刷新状态请求 ($fromAddress)")
                    phoneStateMonitor.refreshSnapshot()
                    notifyAllSubscribed(phoneStateMonitor.status.value)
                }
                BleProtocol.Command.HOTSPOT_ON,
                BleProtocol.Command.HOTSPOT_OFF,
                BleProtocol.Command.HOTSPOT_TOGGLE -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.REMOTE_HOTSPOT)) {
                        ServiceStateHolder.addLog("已对该电脑 ($fromAddress) 关闭远程热点权限，忽略指令")
                        pushDeviceFeatures(fromAddress)
                        return@launch
                    }
                    if (!hotspotController.isHotspotControlAvailable()) {
                        ServiceStateHolder.addLog("当前处于基础模式（Shizuku/Root 未就绪），已忽略远程热点指令")
                        phoneStateMonitor.refreshSnapshot()
                        notifyAllSubscribed(phoneStateMonitor.status.value)
                        return@launch
                    }
                    val currentOn = phoneStateMonitor.status.value.hotspotEnabled
                    val targetOn = when (cmd) {
                        BleProtocol.Command.HOTSPOT_ON -> true
                        BleProtocol.Command.HOTSPOT_OFF -> false
                        BleProtocol.Command.HOTSPOT_TOGGLE -> !currentOn
                        else -> currentOn
                    }
                    val actionLabel = if (targetOn) "开启" else "关闭"
                    ServiceStateHolder.addLog("收到远程指令: ${actionLabel}热点 ($fromAddress)")
                    val result = hotspotController.setHotspotEnabled(targetOn)
                    if (result.success) {
                        ServiceStateHolder.addLog("热点${actionLabel}成功")
                        if (targetOn) {
                            hotspotController.refreshAutoSsid()
                        }
                    } else {
                        ServiceStateHolder.addLog("热点${actionLabel}失败: ${result.error}")
                    }
                    delay(400)
                    phoneStateMonitor.refreshSnapshot()
                    notifyAllSubscribed(phoneStateMonitor.status.value)
                }
                BleProtocol.Command.CALL_REJECT -> {
                    ServiceStateHolder.addLog("收到远程指令: 拒接来电 ($fromAddress)")
                    if (simCallResetJob?.isActive == true) {
                        simCallResetJob?.cancel()
                        simCallResetJob = null
                        notifyAllCallSubscribed(BleProtocol.CallInfo(state = BleProtocol.CallState.IDLE))
                        ServiceStateHolder.addLog("[开发者模式] 已响应电脑拒接，结束模拟来电")
                        return@launch
                    }
                    val res = hotspotController.rejectIncomingCall()
                    ServiceStateHolder.addLog(if (res.success) "已拒接来电" else "拒接失败: ${res.error}")
                }
                BleProtocol.Command.CALL_SILENCE -> {
                    ServiceStateHolder.addLog("收到远程指令: 来电静音 ($fromAddress)")
                    if (simCallResetJob?.isActive == true) {
                        ServiceStateHolder.addLog("[开发者模式] 已收到电脑静音模拟来电")
                        return@launch
                    }
                    val res = hotspotController.silenceIncomingCall()
                    ServiceStateHolder.addLog(if (res.success) "已静音来电铃声" else "静音失败: ${res.error}")
                }
                BleProtocol.Command.FIND_PHONE_START -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.FIND_PHONE)) {
                        ServiceStateHolder.addLog("已对该电脑 ($fromAddress) 关闭查找设备权限，忽略指令")
                        return@launch
                    }
                    ServiceStateHolder.addLog("收到远程指令: 寻找手机响铃 ($fromAddress)")
                    findPhoneManager.startRinging()
                }
                BleProtocol.Command.FIND_PHONE_STOP -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.FIND_PHONE)) {
                        ServiceStateHolder.addLog("已对该电脑 ($fromAddress) 关闭查找设备权限，忽略指令")
                        return@launch
                    }
                    ServiceStateHolder.addLog("收到远程指令: 停止寻找手机 ($fromAddress)")
                    findPhoneManager.stopRinging()
                }
            }
        }
    }

    fun sendPeerCapabilitiesToPc(targetAddress: String? = null) {
        val server = gattServer ?: return
        val char = eventUpCharacteristic ?: return
        val targets = if (targetAddress != null) {
            subscribedEventDevices[targetAddress]?.let { listOf(targetAddress to it) } ?: emptyList()
        } else {
            subscribedEventDevices.entries.map { it.key to it.value }
        }
        if (targets.isEmpty()) return

        val hasNotifAccess = NotificationMirrorPrefs.hasNotificationAccess(this@BleHotspotService)
        val globalNotifOn = hasNotifAccess && NotificationMirrorPrefs.isEnabled(this@BleHotspotService)
        val globalOtpOn = hasNotifAccess && NotificationMirrorPrefs.isOtpSyncEnabled(this@BleHotspotService)
        val globalHotspotCtrl = hotspotController.isHotspotControlAvailable()

        serviceScope.launch(Dispatchers.IO) {
            for ((address, device) in targets) {
                val hotspotCtrlForPc = globalHotspotCtrl &&
                    DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.REMOTE_HOTSPOT)
                val json = JSONObject().apply {
                    put("t", "peer_caps")
                    put("notifMirror", globalNotifOn && DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.NOTIF_MIRROR))
                    put("notifAccess", hasNotifAccess)
                    put("otpSync", globalOtpOn && DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.OTP_SYNC))
                    put("hotspotControl", hotspotCtrlForPc)
                    put("basicMode", !hotspotCtrlForPc)
                    put("proxLock", DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.PROXIMITY_LOCK))
                    put("batteryAlerts", DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.LOW_BATTERY))
                    put("findPhone", DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.FIND_PHONE))
                    put("webHandoff", DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.WEB_HANDOFF))
                    put("fileTransfer", DeviceFeaturePrefs.isEnabled(this@BleHotspotService, address, DeviceFeature.FILE_TRANSFER))
                }.toString()

                val mtu = deviceMtu[address] ?: 23
                val maxChunk = (mtu - 3).coerceIn(20, 200)
                val chunks = frameCodec.encode(json, maxChunk)
                for (chunk in chunks) {
                    val ok = notifyDeviceSerialized(server, device, char, chunk)
                    if (!ok) break
                }
            }
        }
    }

    fun sendEventJsonToPc(
        json: String,
        requiredFeature: DeviceFeature? = null,
        targetAddress: String? = null
    ): Boolean {
        val server = gattServer ?: return false
        val char = eventUpCharacteristic ?: return false
        val targets = if (targetAddress != null) {
            subscribedEventDevices[targetAddress]?.let { listOf(targetAddress to it) } ?: emptyList()
        } else {
            subscribedEventDevices.entries
                .filter { (addr, _) ->
                    requiredFeature == null || DeviceFeaturePrefs.isEnabled(this@BleHotspotService, addr, requiredFeature)
                }
                .map { it.key to it.value }
        }
        if (targets.isEmpty()) return false

        serviceScope.launch(Dispatchers.IO) {
            for ((address, device) in targets) {
                val mtu = deviceMtu[address] ?: 23
                val maxChunk = (mtu - 3).coerceIn(20, 200)
                val chunks = frameCodec.encode(json, maxChunk)
                for (chunk in chunks) {
                    val ok = notifyDeviceSerialized(server, device, char, chunk)
                    if (!ok) break
                }
            }
        }
        return true
    }

    private fun extractSharedUrisFromIntent(intent: Intent): List<Uri> {
        val uris = LinkedHashSet<Uri>()
        @Suppress("DEPRECATION")
        val extraList = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            intent.getParcelableArrayListExtra(EXTRA_SHARED_URIS, Uri::class.java)
        } else {
            intent.getParcelableArrayListExtra(EXTRA_SHARED_URIS)
        }
        if (extraList != null) {
            uris.addAll(extraList)
        }
        val clip = intent.clipData
        if (clip != null) {
            for (i in 0 until clip.itemCount) {
                clip.getItemAt(i)?.uri?.let { uris.add(it) }
            }
        }
        return uris.toList()
    }

    private suspend fun sendEventJsonAwait(json: String, targetAddress: String): Boolean {
        val server = gattServer ?: return false
        val char = eventUpCharacteristic ?: return false
        val device = subscribedEventDevices[targetAddress] ?: return false
        val mtu = deviceMtu[targetAddress] ?: 23
        val maxChunk = (mtu - 3).coerceIn(20, 200)
        val chunks = frameCodec.encode(json, maxChunk)
        if (chunks.isEmpty()) return false
        return withContext(Dispatchers.IO) {
            for (chunk in chunks) {
                if (!notifyDeviceSerialized(server, device, char, chunk)) {
                    return@withContext false
                }
            }
            true
        }
    }

    private suspend fun sendSmallFileViaBle(uri: Uri, targets: List<String>): Boolean {
        val (fileName, _) = fileTransferManager.queryFileMeta(uri)
        val data = withContext(Dispatchers.IO) { fileTransferManager.readSmallFileBytes(uri) } ?: return false
        val id = UUID.randomUUID().toString().replace("-", "").take(8)
        val blockSize = FileTransferManager.BLE_INLINE_BLOCK_BYTES
        val totalBlocks = ((data.size + blockSize - 1) / blockSize).coerceAtLeast(1)

        ServiceStateHolder.addLog("小文件 (${data.size} B) 通过 BLE 直传发送: $fileName")
        ServiceStateHolder.setTransferState(
            TransferUiState(active = true, title = "BLE 直传: $fileName", detail = "0%", progress = 0, indeterminate = false)
        )

        var anyOk = false
        for (addr in targets) {
            val startJson = JSONObject().apply {
                put("t", "bx_s")
                put("id", id)
                put("name", fileName)
                put("size", data.size)
                put("n", totalBlocks)
            }.toString()
            if (!sendEventJsonAwait(startJson, addr)) continue

            val ack = CompletableDeferred<Boolean>()
            pendingBleInlineAck = ack

            var sendOk = true
            for (i in 0 until totalBlocks) {
                val start = i * blockSize
                val len = minOf(blockSize, data.size - start).coerceAtLeast(0)
                val b64 = if (len > 0) Base64.encodeToString(data, start, len, Base64.NO_WRAP) else ""
                val chunkJson = JSONObject().apply {
                    put("t", "bx_d")
                    put("id", id)
                    put("i", i)
                    put("b", b64)
                }.toString()
                if (!sendEventJsonAwait(chunkJson, addr)) {
                    sendOk = false
                    break
                }
                val pct = (((i + 1) * 100) / totalBlocks).coerceIn(0, 100)
                ServiceStateHolder.setTransferState(
                    TransferUiState(active = true, title = "BLE 直传: $fileName", detail = "$pct%", progress = pct, indeterminate = false)
                )
            }

            if (sendOk) {
                val endJson = JSONObject().apply {
                    put("t", "bx_e")
                    put("id", id)
                }.toString()
                sendEventJsonAwait(endJson, addr)
                val confirmed = withTimeoutOrNull(25_000L) { ack.await() } == true
                if (confirmed) anyOk = true
            }
            if (pendingBleInlineAck === ack) {
                pendingBleInlineAck = null
            }
        }

        ServiceStateHolder.setTransferState(TransferUiState(active = false))
        if (anyOk) {
            ServiceStateHolder.addLog("小文件 BLE 直传完成: $fileName")
        }
        return anyOk
    }

    private fun enqueueOutgoingFileTransfers(uris: List<Uri>) {
        if (uris.isEmpty()) return
        serviceScope.launch {
            uris.forEach { outgoingFileQueue.addLast(it) }
            if (outgoingQueueJob?.isActive == true) return@launch

            outgoingQueueJob = serviceScope.launch {
                try {
                    while (outgoingFileQueue.isNotEmpty()) {
                        val uri = outgoingFileQueue.removeFirst()
                        val eligibleTargets = subscribedEventDevices.keys.filter {
                            DeviceFeaturePrefs.isEnabled(this@BleHotspotService, it, DeviceFeature.FILE_TRANSFER)
                        }
                        if (eligibleTargets.isEmpty()) {
                            ServiceStateHolder.addLog("当前已连接电脑均已关闭文件快传，跳过发送")
                            continue
                        }

                        val (fileName, fileSize) = fileTransferManager.queryFileMeta(uri)
                        val xferId = UUID.randomUUID().toString().replace("-", "").take(8)
                        var completed = false

                        // Fast Path: reuse warm Wi-Fi Direct channel (within 65s keep-alive) for 0ms setup!
                        val warmP2pIp = wifiDirectClient.getActiveP2pIp()
                        if (!warmP2pIp.isNullOrBlank()) {
                            val p2pTransfer = fileTransferManager.startOutgoingFile(
                                uri = uri,
                                preferredBindIp = warmP2pIp,
                                allowAutoHotspot = false,
                                xferId = xferId
                            )
                            if (p2pTransfer != null) {
                                val res = awaitTransferAck(p2pTransfer.toJson(), eligibleTargets.size, 95_000L)
                                if (res == "done") {
                                    wifiDirectClient.touchKeepAlive()
                                    completed = true
                                }
                            }
                        }

                        // Tier 1: Same-LAN fast direct HTTP probe (no hotspot auto-open yet)
                        var needUpgrade = false
                        if (!completed) {
                            val lanTransfer = fileTransferManager.startOutgoingFile(
                                uri = uri,
                                preferredBindIp = null,
                                allowAutoHotspot = false,
                                xferId = xferId
                            )
                            if (lanTransfer != null) {
                                phoneStateMonitor.refreshSnapshot()
                                notifyAllSubscribed(phoneStateMonitor.status.value)
                                val res = awaitTransferAck(lanTransfer.toJson(), eligibleTargets.size, 65_000L)
                                if (res == "done") {
                                    completed = true
                                } else {
                                    needUpgrade = true
                                    fileTransferManager.stopServer()
                                }
                            } else {
                                needUpgrade = true
                            }
                        }

                        // Tier 2A: <= 200 KB BLE GATT direct inline transfer (zero Wi-Fi setup delay)
                        if (!completed && needUpgrade && fileSize in 0..FileTransferManager.BLE_INLINE_MAX_BYTES) {
                            completed = sendSmallFileViaBle(uri, eligibleTargets)
                        }

                        // Tier 2B: Windows Wi-Fi Direct Virtual AP + Android silent WifiP2pManager join
                        if (!completed && needUpgrade && wifiDirectClient.isSupported()) {
                            val primaryTarget = eligibleTargets.first()
                            ServiceStateHolder.setTransferState(
                                TransferUiState(active = true, title = "准备发送: $fileName", detail = "正在建立 Wi-Fi Direct 直连...", indeterminate = true)
                            )
                            val apReplyDeferred = CompletableDeferred<P2pApReply>()
                            pendingP2pApResponse = apReplyDeferred
                            val reqJson = JSONObject().apply {
                                put("t", "p2p_req")
                                put("id", xferId)
                            }.toString()
                            sendEventJsonToPc(reqJson, targetAddress = primaryTarget)

                            val apReply = withTimeoutOrNull(12_000L) { apReplyDeferred.await() }
                            if (pendingP2pApResponse === apReplyDeferred) pendingP2pApResponse = null

                            if (apReply != null && apReply.ok && apReply.ssid.isNotBlank()) {
                                val p2pIp = wifiDirectClient.connectToAp(apReply.ssid, apReply.pwd)
                                if (!p2pIp.isNullOrBlank()) {
                                    val p2pTransfer = fileTransferManager.startOutgoingFile(
                                        uri = uri,
                                        preferredBindIp = p2pIp,
                                        allowAutoHotspot = false,
                                        xferId = xferId
                                    )
                                    if (p2pTransfer != null) {
                                        val res = awaitTransferAck(
                                            p2pTransfer.toJson(),
                                            1,
                                            120_000L,
                                            targetAddress = primaryTarget
                                        )
                                        if (res == "done") {
                                            wifiDirectClient.touchKeepAlive()
                                            completed = true
                                        }
                                    }
                                }
                            }
                        }

                        // Tier 3: Fallback to Phone Hotspot (if Shizuku / Root available)
                        if (!completed) {
                            val hsTransfer = fileTransferManager.startOutgoingFile(
                                uri = uri,
                                preferredBindIp = null,
                                allowAutoHotspot = true,
                                xferId = xferId
                            )
                            if (hsTransfer != null) {
                                phoneStateMonitor.refreshSnapshot()
                                notifyAllSubscribed(phoneStateMonitor.status.value)
                                awaitTransferAck(hsTransfer.toJson(), eligibleTargets.size, 125_000L)
                            } else {
                                ServiceStateHolder.setTransferState(TransferUiState(active = false))
                                ServiceStateHolder.addLog("发送文件失败 ($fileName)：局域网与 Wi-Fi Direct 不可用且无热点控制权限")
                            }
                        }
                    }
                } finally {
                    fileTransferManager.finishBatchCleanup()
                    phoneStateMonitor.refreshSnapshot()
                    notifyAllSubscribed(phoneStateMonitor.status.value)
                }
            }
        }
    }

    private suspend fun awaitTransferAck(
        offerJson: String,
        expectedAcks: Int,
        timeoutMs: Long,
        targetAddress: String? = null
    ): String {
        val ack = CompletableDeferred<String>()
        pendingOutgoingAck = ack
        pendingOutgoingRemainingAcks.set(expectedAcks.coerceAtLeast(1))
        if (targetAddress != null) {
            sendEventJsonToPc(offerJson, targetAddress = targetAddress)
        } else {
            sendEventJsonToPc(offerJson, requiredFeature = DeviceFeature.FILE_TRANSFER)
        }
        val res = withTimeoutOrNull(timeoutMs) { ack.await() } ?: "timeout"
        pendingOutgoingRemainingAcks.set(0)
        if (pendingOutgoingAck === ack) {
            pendingOutgoingAck = null
        }
        return res
    }

    private fun handleIncomingEventJson(jsonStr: String, fromAddress: String) {
        serviceScope.launch {
            val obj = runCatching { JSONObject(jsonStr) }.getOrNull() ?: return@launch
            when (obj.optString("t")) {
                "clip" -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.WEB_HANDOFF)) {
                        ServiceStateHolder.addLog("已对该电脑 ($fromAddress) 关闭网页接力，忽略剪贴板推送")
                        return@launch
                    }
                    val text = obj.optString("text")
                    val open = obj.optBoolean("open", false)
                    if (text.isNotBlank()) {
                        runCatching {
                            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                            cm.setPrimaryClip(ClipData.newPlainText("AirTether", text))
                        }
                        val isUrl = text.startsWith("http://", true) || text.startsWith("https://", true)
                        ServiceStateHolder.addLog("收到电脑剪贴板 ($fromAddress): ${text.take(40)}")
                        postClipboardNotification(text, isUrl && open)
                    }
                }
                "notif_dismiss" -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.NOTIF_MIRROR)) {
                        ServiceStateHolder.addLog("已对该电脑 ($fromAddress) 关闭通知镜像，忽略清除通知指令")
                        return@launch
                    }
                    val key = obj.optString("key")
                    if (key.isNotBlank()) {
                        val ok = AirTetherNotificationListener.cancelNotificationByKey(key)
                        ServiceStateHolder.addLog(if (ok) "已远程清除手机通知" else "清除通知失败（请检查通知使用权）")
                    }
                }
                "xfer_done" -> {
                    val remaining = pendingOutgoingRemainingAcks.decrementAndGet()
                    if (remaining <= 0) {
                        pendingOutgoingRemainingAcks.set(0)
                        val hasMore = outgoingFileQueue.isNotEmpty()
                        fileTransferManager.onTransferCompletedByPc(hasMoreQueued = hasMore)
                        pendingOutgoingAck?.complete("done")
                        phoneStateMonitor.refreshSnapshot()
                        notifyAllSubscribed(phoneStateMonitor.status.value)
                    }
                }
                "xfer_need_p2p" -> {
                    ServiceStateHolder.addLog("电脑反馈局域网不可达，正在切换直连通道...")
                    pendingOutgoingAck?.complete("upgrade")
                }
                "p2p_ap" -> {
                    val reply = P2pApReply(
                        id = obj.optString("id"),
                        ok = obj.optBoolean("ok", false),
                        ssid = obj.optString("ssid"),
                        pwd = obj.optString("pwd"),
                        ip = obj.optString("ip")
                    )
                    pendingP2pApResponse?.complete(reply)
                }
                "p2p_push_req" -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.FILE_TRANSFER)) {
                        val fail = JSONObject().apply {
                            put("t", "p2p_push_failed")
                            put("id", obj.optString("id"))
                            put("msg", "手机已对该电脑关闭文件快传")
                        }.toString()
                        sendEventJsonToPc(fail, targetAddress = fromAddress)
                        return@launch
                    }
                    val id = obj.optString("id")
                    val ssid = obj.optString("ssid")
                    val pwd = obj.optString("pwd")
                    val name = obj.optString("name", "file.bin")
                    val size = obj.optLong("size", -1L)
                    val token = obj.optString("token")
                    val p2pIp = wifiDirectClient.connectToAp(ssid, pwd)
                    if (p2pIp.isNullOrBlank()) {
                        val fail = JSONObject().apply {
                            put("t", "p2p_push_failed")
                            put("id", id)
                            put("msg", "手机无法加入 Wi-Fi Direct 直连通道")
                        }.toString()
                        sendEventJsonToPc(fail, targetAddress = fromAddress)
                        return@launch
                    }
                    val port = fileTransferManager.startIncomingUploadReceiver(
                        bindIp = p2pIp,
                        fileName = name,
                        expectedSize = size,
                        token = token
                    ) { ok, info ->
                        if (ok) wifiDirectClient.touchKeepAlive()
                        postTransferNotification(
                            if (ok) "已接收电脑文件" else "接收电脑文件失败",
                            if (ok) "$name → $info" else "$name ($info)"
                        )
                        val ack = JSONObject().apply {
                            put("t", "xfer_done")
                            put("id", id)
                            put("ok", ok)
                            put("msg", info)
                        }.toString()
                        sendEventJsonToPc(ack, targetAddress = fromAddress)
                    }
                    if (port == null) {
                        val fail = JSONObject().apply {
                            put("t", "p2p_push_failed")
                            put("id", id)
                            put("msg", "手机启动 P2P 接收端口失败")
                        }.toString()
                        sendEventJsonToPc(fail, targetAddress = fromAddress)
                        return@launch
                    }
                    val ready = JSONObject().apply {
                        put("t", "p2p_push_ready")
                        put("id", id)
                        put("ip", p2pIp)
                        put("port", port)
                        put("token", token)
                    }.toString()
                    sendEventJsonToPc(ready, targetAddress = fromAddress)
                }
                "bx_s" -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.FILE_TRANSFER)) {
                        val ack = JSONObject().apply {
                            put("t", "bx_ack")
                            put("id", obj.optString("id"))
                            put("ok", false)
                            put("msg", "手机已对该电脑关闭文件快传")
                        }.toString()
                        sendEventJsonToPc(ack, targetAddress = fromAddress)
                        return@launch
                    }
                    val id = obj.optString("id")
                    val name = obj.optString("name", "file.bin")
                    val size = obj.optLong("size", 0L)
                    val totalBlocks = obj.optInt("n", 1).coerceAtLeast(1)
                    if (id.isNotBlank() && size <= FileTransferManager.BLE_INLINE_MAX_BYTES) {
                        incomingBleInlineSessions[id] = IncomingBleInlineSession(
                            id = id,
                            fromAddress = fromAddress,
                            fileName = name,
                            totalSize = size,
                            totalBlocks = totalBlocks
                        )
                        ServiceStateHolder.addLog("正在通过 BLE 直传接收电脑小文件: $name ($size B)")
                        ServiceStateHolder.setTransferState(
                            TransferUiState(active = true, title = "BLE 接收: $name", detail = "0%", progress = 0, indeterminate = false)
                        )
                    }
                }
                "bx_d" -> {
                    val id = obj.optString("id")
                    val b64 = obj.optString("b")
                    val sess = incomingBleInlineSessions[id] ?: return@launch
                    if (b64.isNotEmpty()) {
                        runCatching {
                            val bytes = Base64.decode(b64, Base64.DEFAULT)
                            sess.buffer.write(bytes)
                        }
                    }
                    sess.receivedBlocks++
                    val pct = ((sess.receivedBlocks * 100) / sess.totalBlocks).coerceIn(0, 100)
                    ServiceStateHolder.setTransferState(
                        TransferUiState(active = true, title = "BLE 接收: ${sess.fileName}", detail = "$pct%", progress = pct, indeterminate = false)
                    )
                }
                "bx_e" -> {
                    val id = obj.optString("id")
                    val sess = incomingBleInlineSessions.remove(id) ?: return@launch
                    val bytes = sess.buffer.toByteArray()
                    val result = withContext(Dispatchers.IO) {
                        runCatching { fileTransferManager.saveBytesToDownloads(sess.fileName, bytes) }
                    }
                    ServiceStateHolder.setTransferState(TransferUiState(active = false))
                    val ok = result.isSuccess
                    val info = result.getOrElse { it.message ?: "保存失败" }
                    ServiceStateHolder.addLog(if (ok) "BLE 接收小文件完成: $info" else "BLE 接收小文件失败: $info")
                    postTransferNotification(
                        if (ok) "已接收电脑文件 (BLE)" else "接收电脑文件失败",
                        if (ok) "${sess.fileName} → $info" else "${sess.fileName} ($info)"
                    )
                    val ack = JSONObject().apply {
                        put("t", "bx_ack")
                        put("id", id)
                        put("ok", ok)
                        put("msg", info)
                    }.toString()
                    sendEventJsonToPc(ack, targetAddress = fromAddress)
                }
                "bx_ack" -> {
                    val ok = obj.optBoolean("ok", false)
                    pendingBleInlineAck?.complete(ok)
                }
                "xfer_pull_start" -> {
                    if (!DeviceFeaturePrefs.isEnabled(this@BleHotspotService, fromAddress, DeviceFeature.FILE_TRANSFER)) {
                        ServiceStateHolder.addLog("已对该电脑 ($fromAddress) 关闭文件快传，已拒绝接收")
                        val rejectAck = JSONObject().apply {
                            put("t", "xfer_done")
                            put("ok", false)
                            put("msg", "手机已对该电脑关闭文件快传")
                        }.toString()
                        sendEventJsonToPc(rejectAck, targetAddress = fromAddress)
                        return@launch
                    }
                    val id = obj.optString("id")
                    val ip = obj.optString("ip")
                    val port = obj.optInt("port", 0)
                    val token = obj.optString("token")
                    val name = obj.optString("name", "file.bin")
                    val allowUpgrade = obj.optBoolean("upgrade", false)
                    if (ip.isNotBlank() && port > 0 && token.isNotBlank()) {
                        val attempts = if (allowUpgrade) 2 else 6
                        val (ok, info) = fileTransferManager.downloadIncomingFile(
                            ip = ip,
                            port = port,
                            token = token,
                            fileName = name,
                            maxAttempts = attempts
                        )
                        if (!ok && allowUpgrade) {
                            val upgradeReq = JSONObject().apply {
                                put("t", "xfer_need_p2p")
                                put("id", id)
                            }.toString()
                            sendEventJsonToPc(upgradeReq, targetAddress = fromAddress)
                            return@launch
                        }
                        postTransferNotification(
                            if (ok) "已接收电脑文件" else "接收电脑文件失败",
                            if (ok) "$name → $info" else "$name ($info)"
                        )
                        val ack = JSONObject().apply {
                            put("t", "xfer_done")
                            put("id", id)
                            put("ok", ok)
                            put("msg", info)
                        }.toString()
                        sendEventJsonToPc(ack, targetAddress = fromAddress)
                    }
                }
            }
        }
    }

    private fun onFindPhoneStateChanged(ringing: Boolean) {
        ServiceStateHolder.setFindingPhone(ringing)
        val nm = getSystemService(NotificationManager::class.java)
        if (ringing) {
            val stopIntent = Intent(this, BleHotspotService::class.java).apply {
                action = ACTION_STOP_FIND_PHONE
            }
            val stopPi = PendingIntent.getService(
                this,
                FIND_PHONE_NOTIF_ID,
                stopIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val notif = NotificationCompat.Builder(this, ALERT_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_stat_alarm)
                .setContentTitle("正在寻找此手机")
                .setContentText("电脑端已触发响铃与闪光灯，点击此处立即停止")
                .setPriority(NotificationCompat.PRIORITY_MAX)
                .setCategory(NotificationCompat.CATEGORY_ALARM)
                .setOngoing(true)
                .setContentIntent(stopPi)
                .addAction(0, "已找到，停止响铃", stopPi)
                .build()
            nm.notify(FIND_PHONE_NOTIF_ID, notif)
        } else {
            nm.cancel(FIND_PHONE_NOTIF_ID)
        }

        val stateJson = JSONObject().apply {
            put("t", "find_state")
            put("ringing", ringing)
        }.toString()
        sendEventJsonToPc(stateJson, requiredFeature = DeviceFeature.FIND_PHONE)
    }

    private fun postClipboardNotification(text: String, isUrl: Boolean) {
        val nm = getSystemService(NotificationManager::class.java)
        val openIntent = if (isUrl) {
            Intent(Intent.ACTION_VIEW, Uri.parse(text)).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
        } else {
            Intent(this, MainActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                putExtra(EXTRA_COPY_CLIP_TEXT, text)
            }
        }
        val pi = PendingIntent.getActivity(
            this,
            alertNotifId.incrementAndGet(),
            openIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val copyIntent = Intent(this, MainActivity::class.java).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            putExtra(EXTRA_COPY_CLIP_TEXT, text)
        }
        val copyPi = PendingIntent.getActivity(
            this,
            alertNotifId.incrementAndGet(),
            copyIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val builder = NotificationCompat.Builder(this, ALERT_CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_airtether)
            .setContentTitle(if (isUrl) "收到电脑网页链接（点击打开）" else "收到电脑剪贴板内容")
            .setContentText(text.take(120))
            .setStyle(NotificationCompat.BigTextStyle().bigText(text.take(400)))
            .setAutoCancel(true)
            .setContentIntent(pi)
            .addAction(0, "复制到剪贴板", copyPi)
        nm.notify(alertNotifId.incrementAndGet(), builder.build())
    }

    private fun postTransferNotification(title: String, body: String) {
        val nm = getSystemService(NotificationManager::class.java)
        val builder = NotificationCompat.Builder(this, ALERT_CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_transfer_done)
            .setContentTitle(title)
            .setContentText(body)
            .setAutoCancel(true)
        nm.notify(alertNotifId.incrementAndGet(), builder.build())
    }
}
