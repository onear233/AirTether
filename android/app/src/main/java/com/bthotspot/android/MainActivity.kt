package com.bthotspot.android

import android.Manifest
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.drawable.Drawable
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.style.ForegroundColorSpan
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.graphics.ColorUtils
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.core.widget.ImageViewCompat
import androidx.core.widget.doAfterTextChanged
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.bthotspot.android.ble.BleHotspotService
import com.bthotspot.android.ble.ServiceStateHolder
import com.bthotspot.android.databinding.ActivityMainBinding
import com.bthotspot.android.hotspot.HotspotController
import com.bthotspot.android.hotspot.HotspotMode
import com.bthotspot.android.monitor.PhoneStateMonitor
import com.bthotspot.android.notification.NotificationMirrorPrefs
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.checkbox.MaterialCheckBox
import com.google.android.material.snackbar.Snackbar
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import rikka.shizuku.Shizuku
import kotlin.math.roundToInt

class MainActivity : AppCompatActivity() {

    companion object {
        private const val KEY_SELECTED_TAB = "selected_tab_id"
        private const val PREFS_NAME = "bt_hotspot_prefs"
        private const val KEY_DEV_MODE = "dev_mode_enabled"
    }

    private lateinit var binding: ActivityMainBinding
    private lateinit var hotspotController: HotspotController
    private var localMonitor: PhoneStateMonitor? = null
    private var rootAvailable: Boolean? = null
    private var isHotspotCommandInFlight = false
    private var latestHotspotEnabled = false
    private var latestHotspotTransitioning = false
    private var isLoadingWhitelist = false
    private var isUpdatingNotifSwitches = false
    private var currentTabId = R.id.nav_home
    private var activeDiagDialog: BottomSheetDialog? = null
    private var activeDiagModeStatusView: TextView? = null
    private var activeDiagHotspotDescView: TextView? = null
    private var activeDiagHotspotBtn: com.google.android.material.button.MaterialButton? = null
    private var activeLogsCountView: TextView? = null
    private var activeLogsTextView: TextView? = null
    private var activeLogsScrollView: android.widget.ScrollView? = null

    private val backToHomeCallback = object : OnBackPressedCallback(false) {
        override fun handleOnBackPressed() {
            binding.bottomNav.selectedItemId = R.id.nav_home
        }
    }

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        updateAuthAndModeUi()
        localMonitor?.refreshSnapshot()
    }

    private val filePickerLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri != null) {
            dispatchFileToPc(uri)
        }
    }

    private val shizukuPermissionListener = Shizuku.OnRequestPermissionResultListener { _, grantResult ->
        val granted = grantResult == PackageManager.PERMISSION_GRANTED
        ServiceStateHolder.addLog(if (granted) "Shizuku 权限已授予" else "Shizuku 权限被拒绝")
        updateAuthAndModeUi()
        localMonitor?.refreshSnapshot()
        BleHotspotService.refreshStatusNow()
        if (granted) {
            triggerAutoSsidRefresh(silent = true)
        }
    }

    private val shizukuBinderListener = Shizuku.OnBinderReceivedListener {
        updateAuthAndModeUi()
        localMonitor?.refreshSnapshot()
        BleHotspotService.refreshStatusNow()
    }

    private val shizukuBinderDeadListener = Shizuku.OnBinderDeadListener {
        updateAuthAndModeUi()
        localMonitor?.refreshSnapshot()
        BleHotspotService.refreshStatusNow()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setupImmersiveStatusBar()

        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)
        applySystemBarInsets()

        hotspotController = HotspotController(this)
        localMonitor = PhoneStateMonitor(this, hotspotController).also {
            if (!ServiceStateHolder.isRunning.value) {
                it.start()
            }
        }

        Shizuku.addRequestPermissionResultListener(shizukuPermissionListener)
        Shizuku.addBinderReceivedListenerSticky(shizukuBinderListener)
        Shizuku.addBinderDeadListener(shizukuBinderDeadListener)

        setupUi()
        onBackPressedDispatcher.addCallback(this, backToHomeCallback)
        if (savedInstanceState != null) {
            val savedTabId = savedInstanceState.getInt(KEY_SELECTED_TAB, R.id.nav_home)
            if (savedTabId == R.id.nav_settings) {
                binding.bottomNav.selectedItemId = savedTabId
            } else {
                showTab(R.id.nav_home, animate = false)
            }
        } else {
            showTab(R.id.nav_home, animate = false)
        }
        observeState()
        updateAuthAndModeUi()
        updateNotifMirrorUi()
        checkPrivilegesAndSsid()
        handleIncomingShareIntent(intent)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putInt(KEY_SELECTED_TAB, binding.bottomNav.selectedItemId)
    }

    override fun onResume() {
        super.onResume()
        updateNotifMirrorUi()
        updateAuthAndModeUi()
        localMonitor?.refreshSnapshot()
        BleHotspotService.refreshStatusNow()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingShareIntent(intent)
    }

    @Suppress("DEPRECATION")
    private fun setupImmersiveStatusBar() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        window.statusBarColor = Color.TRANSPARENT
        window.navigationBarColor = Color.TRANSPARENT
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            window.isStatusBarContrastEnforced = false
            window.isNavigationBarContrastEnforced = false
        }
        val isNight = (resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK) ==
            Configuration.UI_MODE_NIGHT_YES
        WindowInsetsControllerCompat(window, window.decorView).apply {
            isAppearanceLightStatusBars = !isNight
            isAppearanceLightNavigationBars = !isNight
        }
    }

    private fun applySystemBarInsets() {
        val density = resources.displayMetrics.density
        val pad20 = (20 * density).toInt()
        val pad14 = (14 * density).toInt()
        val pad12 = (12 * density).toInt()

        ViewCompat.setOnApplyWindowInsetsListener(binding.bottomNav) { v, insets ->
            val navInsets = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            v.setPadding(0, 0, 0, navInsets.bottom)
            insets
        }

        ViewCompat.setOnApplyWindowInsetsListener(binding.rootContainer) { view, windowInsets ->
            val bars = windowInsets.getInsets(
                WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout()
            )
            view.setPadding(bars.left, 0, bars.right, 0)
            binding.topHeaderBar.setPadding(pad20, bars.top + pad14, pad20, pad12)
            windowInsets
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        Shizuku.removeRequestPermissionResultListener(shizukuPermissionListener)
        Shizuku.removeBinderReceivedListener(shizukuBinderListener)
        Shizuku.removeBinderDeadListener(shizukuBinderDeadListener)
        localMonitor?.stop()
        // Never kill shared Shizuku daemon when Activity closes while BleHotspotService is running
        hotspotController.unbind(killDaemon = !ServiceStateHolder.isRunning.value)
    }

    private fun showTab(tabId: Int, animate: Boolean) {
        val targetView = when (tabId) {
            R.id.nav_settings -> binding.tabSettings.root
            else -> binding.tabDashboard.root
        }
        val wasDifferent = currentTabId != tabId
        currentTabId = tabId
        backToHomeCallback.isEnabled = tabId != R.id.nav_home

        when (tabId) {
            R.id.nav_settings -> {
                binding.tvTopTitle.setText(R.string.title_settings)
                binding.tvTopSubtitle.setText(R.string.subtitle_settings)
            }
            else -> {
                binding.tvTopTitle.setText(R.string.title_dashboard)
                binding.tvTopSubtitle.setText(R.string.subtitle_dashboard)
            }
        }

        listOf(binding.tabDashboard.root, binding.tabSettings.root).forEach { v ->
            v.animate().cancel()
            v.visibility = if (v === targetView) View.VISIBLE else View.GONE
            if (v !== targetView) {
                v.alpha = 1f
                v.translationY = 0f
            }
        }

        if (animate && wasDifferent) {
            val offsetPx = 6f * resources.displayMetrics.density
            targetView.alpha = 0f
            targetView.translationY = offsetPx
            targetView.animate()
                .alpha(1f)
                .translationY(0f)
                .setDuration(150L)
                .start()
        } else {
            targetView.alpha = 1f
            targetView.translationY = 0f
        }
    }

    private fun showAnchoredSnackbar(message: String) {
        Snackbar.make(binding.root, message, Snackbar.LENGTH_SHORT)
            .setAnchorView(binding.bottomNav)
            .show()
    }

    private fun setupUi() {
        binding.bottomNav.setOnItemSelectedListener { item ->
            when (item.itemId) {
                R.id.nav_home, R.id.nav_settings -> {
                    showTab(item.itemId, animate = true)
                    true
                }
                else -> false
            }
        }

        val dash = binding.tabDashboard
        val settingsUi = binding.tabSettings

        val initialBtnId = when (hotspotController.mode) {
            HotspotMode.AUTO -> R.id.btnModeAuto
            HotspotMode.SHIZUKU -> R.id.btnModeShizuku
            HotspotMode.ROOT -> R.id.btnModeRoot
        }
        settingsUi.toggleModeGroup.check(initialBtnId)

        settingsUi.toggleModeGroup.addOnButtonCheckedListener { _, checkedId, isChecked ->
            if (!isChecked) return@addOnButtonCheckedListener
            val mode = when (checkedId) {
                R.id.btnModeRoot -> HotspotMode.ROOT
                R.id.btnModeShizuku -> HotspotMode.SHIZUKU
                else -> HotspotMode.AUTO
            }
            if (hotspotController.mode != mode) {
                hotspotController.mode = mode
                ServiceStateHolder.addLog("控制模式切换为: ${mode.displayName}")
                updateAuthAndModeUi()
                localMonitor?.refreshSnapshot()
                BleHotspotService.refreshStatusNow()
            }
        }

        dash.btnRequestPerms.setOnClickListener {
            requestRuntimePermissions()
        }

        dash.btnFixBatteryOpt.setOnClickListener {
            openBatteryOptimizationSettings()
        }

        settingsUi.btnSettingsCheckPerms.setOnClickListener {
            val missing = missingPermissions()
            if (missing.isEmpty()) {
                showAnchoredSnackbar("所有核心运行权限均已授予")
            } else {
                requestRuntimePermissions()
            }
        }

        settingsUi.btnSettingsCheckShizuku.setOnClickListener {
            checkPrivilegesAndSsid()
            requestOrCheckShizuku()
        }

        settingsUi.btnBatteryOptimization.setOnClickListener {
            openBatteryOptimizationSettings()
        }

        dash.btnToggleService.setOnClickListener {
            if (ServiceStateHolder.isRunning.value) {
                val intent = Intent(this, BleHotspotService::class.java).apply {
                    action = BleHotspotService.ACTION_STOP
                }
                startService(intent)
            } else {
                if (missingPermissions().isNotEmpty()) {
                    requestRuntimePermissions()
                    showAnchoredSnackbar("请先授予所需运行时权限")
                    return@setOnClickListener
                }
                val intent = Intent(this, BleHotspotService::class.java).apply {
                    action = BleHotspotService.ACTION_START
                }
                ContextCompat.startForegroundService(this, intent)
            }
        }

        updateLocalHotspotControls(enabled = false, transitioning = false)

        dash.btnSendClipToPc.setOnClickListener {
            if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
                showAnchoredSnackbar("请先启动 BLE 服务并连接电脑")
                return@setOnClickListener
            }
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val clipText = cm.primaryClip?.getItemAt(0)?.coerceToText(this)?.toString()?.trim() ?: ""
            if (clipText.isBlank()) {
                showAnchoredSnackbar("手机剪贴板为空")
                return@setOnClickListener
            }
            val isUrl = clipText.startsWith("http://", true) || clipText.startsWith("https://", true)
            if (BleHotspotService.sendClipboardToPc(clipText, openInBrowser = isUrl)) {
                showAnchoredSnackbar("已发送剪贴板到电脑")
            }
        }

        dash.btnSendFileToPc.setOnClickListener {
            if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
                showAnchoredSnackbar("请先启动 BLE 服务并连接电脑")
                return@setOnClickListener
            }
            filePickerLauncher.launch(arrayOf("*/*"))
        }

        settingsUi.swNotifMirror.setOnCheckedChangeListener { _, isChecked ->
            if (isUpdatingNotifSwitches) return@setOnCheckedChangeListener
            if (isChecked && !NotificationMirrorPrefs.hasNotificationAccess(this)) {
                isUpdatingNotifSwitches = true
                settingsUi.swNotifMirror.isChecked = false
                isUpdatingNotifSwitches = false
                NotificationMirrorPrefs.setEnabled(this, false)
                showAnchoredSnackbar("未授予通知使用权，无法开启通知镜像，正在前往系统授权")
                runCatching { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
                updateNotifMirrorUi()
                return@setOnCheckedChangeListener
            }
            NotificationMirrorPrefs.setEnabled(this, isChecked)
            updateNotifMirrorUi()
            BleHotspotService.syncPeerCapabilities()
        }

        settingsUi.swOtpSync.setOnCheckedChangeListener { _, isChecked ->
            if (isUpdatingNotifSwitches) return@setOnCheckedChangeListener
            if (isChecked && !NotificationMirrorPrefs.hasNotificationAccess(this)) {
                isUpdatingNotifSwitches = true
                settingsUi.swOtpSync.isChecked = false
                isUpdatingNotifSwitches = false
                NotificationMirrorPrefs.setOtpSyncEnabled(this, false)
                showAnchoredSnackbar("未授予通知使用权，无法开启验证码秒传，正在前往系统授权")
                runCatching { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
                updateNotifMirrorUi()
                return@setOnCheckedChangeListener
            }
            NotificationMirrorPrefs.setOtpSyncEnabled(this, isChecked)
            updateNotifMirrorUi()
            BleHotspotService.syncPeerCapabilities()
        }

        settingsUi.btnEditNotifWhitelist.setOnClickListener {
            showWhitelistPickerDialog()
        }

        settingsUi.etManualSsid.setText(hotspotController.manualSsid)
        updateSsidInfoText()

        settingsUi.btnRefreshSsid.setOnClickListener {
            triggerAutoSsidRefresh(silent = false)
        }

        settingsUi.btnSaveManualSsid.setOnClickListener {
            val input = settingsUi.etManualSsid.text?.toString()?.trim() ?: ""
            hotspotController.manualSsid = input
            localMonitor?.refreshSnapshot()
            updateSsidInfoText()
            val msg = if (input.isBlank()) "已清除手动 SSID，将使用自动读取值" else "已保存热点 SSID: $input"
            ServiceStateHolder.addLog(msg)
            showAnchoredSnackbar(msg)
        }

        val versionText = "v${getAppVersionName()}"
        binding.tvTopVersionBadge.text = versionText
        settingsUi.tvSettingsAboutVersion.text = versionText

        settingsUi.rowSettingsDiagnostics.setOnClickListener {
            showDiagnosticsBottomSheet()
        }

        settingsUi.rowSettingsAbout.setOnClickListener {
            showAboutBottomSheet()
        }
    }

    private fun isDeveloperModeEnabled(): Boolean {
        return getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getBoolean(KEY_DEV_MODE, false)
    }

    private fun setDeveloperModeEnabled(enabled: Boolean) {
        getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit().putBoolean(KEY_DEV_MODE, enabled).apply()
    }

    private fun isBatteryOptimizationIgnored(): Boolean {
        val pm = getSystemService(PowerManager::class.java)
        return pm != null && pm.isIgnoringBatteryOptimizations(packageName)
    }

    private fun getAppVersionName(): String {
        return runCatching {
            val info = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                packageManager.getPackageInfo(packageName, PackageManager.PackageInfoFlags.of(0))
            } else {
                @Suppress("DEPRECATION")
                packageManager.getPackageInfo(packageName, 0)
            }
            info.versionName ?: "1.2.0"
        }.getOrDefault("1.2.0")
    }

    private fun showDiagnosticsBottomSheet() {
        activeDiagDialog?.dismiss()
        val sheetDialog = BottomSheetDialog(this)
        val sheetView = LayoutInflater.from(this).inflate(R.layout.dialog_diagnostics_sheet, null)
        sheetDialog.setContentView(sheetView)

        val density = resources.displayMetrics.density
        val logsContainer = sheetView.findViewById<View>(R.id.sheetLogsContainer)
        logsContainer.layoutParams = logsContainer.layoutParams.apply {
            height = (resources.displayMetrics.heightPixels * 0.34f).roundToInt()
                .coerceIn((200 * density).roundToInt(), (360 * density).roundToInt())
        }

        val tvDiagMode = sheetView.findViewById<TextView>(R.id.tvDiagModeStatus)
        val tvDiagDesc = sheetView.findViewById<TextView>(R.id.tvDiagHotspotDesc)
        val btnDiagHotspot = sheetView.findViewById<com.google.android.material.button.MaterialButton>(R.id.btnDiagToggleHotspotLocal)
        val cardDevMode = sheetView.findViewById<View>(R.id.cardDiagDevMode)
        val btnDisableDev = sheetView.findViewById<View>(R.id.btnDiagDisableDevMode)
        val btnDevSimCall = sheetView.findViewById<View>(R.id.btnDevSimCall)
        val btnDevSimFarAway = sheetView.findViewById<View>(R.id.btnDevSimFarAway)
        val btnDevSimClipboard = sheetView.findViewById<View>(R.id.btnDevSimClipboard)
        val btnDevSimFile = sheetView.findViewById<View>(R.id.btnDevSimFile)
        val btnDevSimNotif = sheetView.findViewById<View>(R.id.btnDevSimNotif)
        val tvCount = sheetView.findViewById<TextView>(R.id.tvSheetLogCount)
        val tvLogs = sheetView.findViewById<TextView>(R.id.tvSheetLogs)
        val scrollLogs = sheetView.findViewById<android.widget.ScrollView>(R.id.scrollSheetLogs)
        val btnCopy = sheetView.findViewById<View>(R.id.btnSheetCopyLogs)
        val btnShare = sheetView.findViewById<View>(R.id.btnSheetShareLogs)
        val btnClear = sheetView.findViewById<View>(R.id.btnSheetClearLogs)
        val btnClose = sheetView.findViewById<View>(R.id.btnSheetCloseLogs)

        activeDiagDialog = sheetDialog
        activeDiagModeStatusView = tvDiagMode
        activeDiagHotspotDescView = tvDiagDesc
        activeDiagHotspotBtn = btnDiagHotspot
        activeLogsCountView = tvCount
        activeLogsTextView = tvLogs
        activeLogsScrollView = scrollLogs

        btnDiagHotspot.setOnClickListener {
            toggleLocalHotspot()
        }

        cardDevMode.visibility = if (isDeveloperModeEnabled()) View.VISIBLE else View.GONE
        btnDisableDev.setOnClickListener {
            setDeveloperModeEnabled(false)
            cardDevMode.visibility = View.GONE
            Toast.makeText(this, "已关闭开发者模式", Toast.LENGTH_SHORT).show()
        }

        fun ensureConnectedForDev(): Boolean {
            if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
                Toast.makeText(this, "请先启动 BLE 服务并连接电脑", Toast.LENGTH_SHORT).show()
                return false
            }
            return true
        }

        btnDevSimCall.setOnClickListener {
            if (!ensureConnectedForDev()) return@setOnClickListener
            if (BleHotspotService.simulateIncomingCall()) {
                Toast.makeText(this, "已向电脑发送模拟来电（12秒后自动结束）", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "电脑未订阅来电通道，发送失败", Toast.LENGTH_SHORT).show()
            }
        }

        btnDevSimFarAway.setOnClickListener {
            if (!ensureConnectedForDev()) return@setOnClickListener
            if (BleHotspotService.simulateFarAway()) {
                Toast.makeText(this, "已向电脑发送模拟远离信号 (-98 dBm)", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "电脑未订阅互联事件通道（请尝试取消配对刷新 GATT 缓存）", Toast.LENGTH_LONG).show()
            }
        }

        btnDevSimClipboard.setOnClickListener {
            if (!ensureConnectedForDev()) return@setOnClickListener
            val timeStr = java.text.SimpleDateFormat("HH:mm:ss", java.util.Locale.getDefault()).format(java.util.Date())
            val sampleText = "AirTether 测试剪贴板文本 ($timeStr) - 跨端剪贴板同步正常"
            if (BleHotspotService.sendClipboardToPc(sampleText, openInBrowser = false)) {
                Toast.makeText(this, "已发送默认测试文本到电脑剪贴板", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "电脑未订阅互联事件通道，发送失败", Toast.LENGTH_SHORT).show()
            }
        }

        btnDevSimNotif.setOnClickListener {
            if (!ensureConnectedForDev()) return@setOnClickListener
            if (BleHotspotService.simulateNotification()) {
                Toast.makeText(this, "已向电脑发送模拟手机通知", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "电脑未订阅互联事件通道，发送失败", Toast.LENGTH_SHORT).show()
            }
        }

        btnDevSimFile.setOnClickListener {
            if (!ensureConnectedForDev()) return@setOnClickListener
            btnDevSimFile.isEnabled = false
            lifecycleScope.launch {
                try {
                    val sampleUri = withContext(Dispatchers.IO) {
                        val sampleFile = java.io.File(cacheDir, "airtether_sample_1024KB.txt")
                        val targetBytes = 1024 * 1024
                        val block = "AirTether 1024KB Sample File - BLE + LAN/Hotspot Fast Transfer Test!\n".toByteArray(Charsets.UTF_8)
                        java.io.FileOutputStream(sampleFile).use { fos ->
                            var remaining = targetBytes
                            while (remaining > 0) {
                                val toWrite = minOf(remaining, block.size)
                                fos.write(block, 0, toWrite)
                                remaining -= toWrite
                            }
                            fos.flush()
                        }
                        Uri.fromFile(sampleFile)
                    }
                    if (BleHotspotService.sendFileToPc(sampleUri)) {
                        ServiceStateHolder.addLog("[开发者模式] 已生成并发送 1024KB 示例文件 (airtether_sample_1024KB.txt)")
                        Toast.makeText(this@MainActivity, "已开始向电脑发送 1024KB 示例文件", Toast.LENGTH_SHORT).show()
                    } else {
                        Toast.makeText(this@MainActivity, "发送示例文件失败", Toast.LENGTH_SHORT).show()
                    }
                } catch (t: Throwable) {
                    Toast.makeText(this@MainActivity, "生成示例文件失败: ${t.message}", Toast.LENGTH_SHORT).show()
                } finally {
                    btnDevSimFile.isEnabled = true
                }
            }
        }

        updateAuthAndModeUi()
        updateLocalHotspotControls(latestHotspotEnabled, latestHotspotTransitioning)
        renderLogsIntoSheet(ServiceStateHolder.logs.value)

        btnCopy.setOnClickListener {
            val text = ServiceStateHolder.logs.value.joinToString("\n")
            if (text.isBlank()) {
                Toast.makeText(this, "暂无可复制的日志", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            cm.setPrimaryClip(ClipData.newPlainText("AirTether Logs", text))
            Toast.makeText(this, "已复制运行日志到剪贴板", Toast.LENGTH_SHORT).show()
        }

        btnShare.setOnClickListener {
            val text = ServiceStateHolder.logs.value.joinToString("\n")
            if (text.isBlank()) {
                Toast.makeText(this, "暂无可导出的日志", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            val shareIntent = Intent(Intent.ACTION_SEND).apply {
                type = "text/plain"
                putExtra(Intent.EXTRA_SUBJECT, "AirTether 诊断日志")
                putExtra(Intent.EXTRA_TEXT, text)
            }
            runCatching { startActivity(Intent.createChooser(shareIntent, "导出诊断日志")) }
        }

        btnClear.setOnClickListener {
            ServiceStateHolder.clearLogs()
        }

        btnClose.setOnClickListener { sheetDialog.dismiss() }
        sheetDialog.setOnDismissListener {
            if (activeDiagDialog === sheetDialog) {
                activeDiagDialog = null
                activeDiagModeStatusView = null
                activeDiagHotspotDescView = null
                activeDiagHotspotBtn = null
                activeLogsCountView = null
                activeLogsTextView = null
                activeLogsScrollView = null
            }
        }

        sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        sheetDialog.behavior.skipCollapsed = true
        sheetDialog.show()
    }

    private fun renderLogsIntoSheet(lines: List<String>) {
        activeLogsCountView?.text = "${lines.size} 条"
        activeLogsTextView?.text = if (lines.isEmpty()) getString(R.string.label_empty_logs) else buildColoredLogs(lines)
        if (lines.isNotEmpty()) {
            activeLogsScrollView?.post { activeLogsScrollView?.fullScroll(View.FOCUS_DOWN) }
        }
    }

    private fun showAboutBottomSheet() {
        val sheetDialog = BottomSheetDialog(this)
        val sheetView = LayoutInflater.from(this).inflate(R.layout.dialog_about_sheet, null)
        sheetDialog.setContentView(sheetView)

        val versionName = getAppVersionName()
        sheetView.findViewById<TextView>(R.id.tvAboutVersionDetail).text =
            "版本 $versionName  ·  Android 跨端协同端"

        var iconTapCount = 0
        var lastTapMs = 0L
        sheetView.findViewById<View>(R.id.cardAboutAppIcon).setOnClickListener {
            if (isDeveloperModeEnabled()) {
                Toast.makeText(this, "已处于开发者模式，请前往 设置 → 诊断 使用", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            val now = System.currentTimeMillis()
            if (now - lastTapMs > 2500L) {
                iconTapCount = 0
            }
            lastTapMs = now
            iconTapCount++
            if (iconTapCount >= 5) {
                iconTapCount = 0
                setDeveloperModeEnabled(true)
                ServiceStateHolder.addLog("已开启开发者模式")
                Toast.makeText(this, "已开启开发者模式！请前往 设置 → 诊断 查看调试功能", Toast.LENGTH_LONG).show()
            } else if (iconTapCount >= 2) {
                Toast.makeText(this, "再点击 ${5 - iconTapCount} 次开启开发者模式", Toast.LENGTH_SHORT).show()
            }
        }

        sheetView.findViewById<View>(R.id.btnAboutGithub).setOnClickListener {
            val url = getString(R.string.about_github_url)
            runCatching {
                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
            }.onFailure {
                Toast.makeText(this, "无法打开浏览器", Toast.LENGTH_SHORT).show()
            }
        }

        sheetView.findViewById<View>(R.id.btnAboutClose).setOnClickListener {
            sheetDialog.dismiss()
        }

        sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        sheetDialog.behavior.skipCollapsed = true
        sheetDialog.show()
    }

    private fun dispatchFileToPc(uri: Uri) {
        if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
            Toast.makeText(this, "请先启动 BLE 服务并连接电脑后再发送文件", Toast.LENGTH_SHORT).show()
            return
        }
        if (BleHotspotService.sendFileToPc(uri)) {
            Toast.makeText(this, "已启动无网快传，正在通知电脑接收...", Toast.LENGTH_SHORT).show()
        }
    }

    private fun handleIncomingShareIntent(intent: Intent?) {
        val copyText = intent?.getStringExtra(BleHotspotService.EXTRA_COPY_CLIP_TEXT)
        if (!copyText.isNullOrBlank()) {
            intent.removeExtra(BleHotspotService.EXTRA_COPY_CLIP_TEXT)
            runCatching {
                val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                cm.setPrimaryClip(ClipData.newPlainText("AirTether", copyText))
                Toast.makeText(this, "已复制到手机剪贴板", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun updateNotifMirrorUi() {
        val hasAccess = NotificationMirrorPrefs.hasNotificationAccess(this)
        val enabledPref = NotificationMirrorPrefs.isEnabled(this)
        val otpPref = NotificationMirrorPrefs.isOtpSyncEnabled(this)
        val effectiveEnabled = hasAccess && enabledPref
        val effectiveOtp = hasAccess && otpPref
        val count = NotificationMirrorPrefs.getWhitelist(this).size

        val settingsUi = binding.tabSettings
        isUpdatingNotifSwitches = true
        settingsUi.swNotifMirror.isChecked = effectiveEnabled
        settingsUi.swOtpSync.isChecked = effectiveOtp
        isUpdatingNotifSwitches = false

        settingsUi.tvNotifMirrorStatus.text = when {
            !hasAccess -> "未授予通知使用权，请点击开关前往系统开启授权"
            !effectiveEnabled -> "已关闭（白名单已选 $count 个应用）"
            else -> "已启用 · 正在镜像 $count 个白名单应用通知"
        }
    }

    private fun showWhitelistPickerDialog() {
        if (isLoadingWhitelist) return
        isLoadingWhitelist = true
        val btnWhitelist = binding.tabSettings.btnEditNotifWhitelist
        val origText = btnWhitelist.text
        btnWhitelist.isEnabled = false
        btnWhitelist.text = "读取应用中..."

        lifecycleScope.launch {
            try {
                val current = NotificationMirrorPrefs.getWhitelist(this@MainActivity).toMutableSet()
                val apps = withContext(Dispatchers.IO) {
                    val pm = packageManager
                    val launcherIntent = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
                    val resolved = pm.queryIntentActivities(launcherIntent, 0)
                    val unique = LinkedHashMap<String, String>()
                    for (ri in resolved) {
                        val pkg = ri.activityInfo?.packageName ?: continue
                        if (pkg == packageName) continue
                        val label = ri.loadLabel(pm)?.toString()?.trim().orEmpty().ifBlank { pkg }
                        unique[pkg] = label
                    }
                    unique.entries
                        .map { WhitelistAppItem(pkg = it.key, label = it.value) }
                        .sortedWith(
                            compareByDescending<WhitelistAppItem> { current.contains(it.pkg) }
                                .thenBy { it.label.lowercase() }
                        )
                }

                if (apps.isEmpty()) {
                    showAnchoredSnackbar("未读取到可选择的应用列表")
                    return@launch
                }

                val sheetDialog = BottomSheetDialog(this@MainActivity)
                val sheetView = LayoutInflater.from(this@MainActivity)
                    .inflate(R.layout.dialog_whitelist_sheet, null)
                sheetDialog.setContentView(sheetView)

                val density = resources.displayMetrics.density
                val listContainer = sheetView.findViewById<View>(R.id.sheetListContainer)
                listContainer.layoutParams = listContainer.layoutParams.apply {
                    height = (resources.displayMetrics.heightPixels * 0.56f).roundToInt()
                        .coerceIn((280 * density).roundToInt(), (520 * density).roundToInt())
                }

                val tvSelectedCount = sheetView.findViewById<TextView>(R.id.tvSheetSelectedCount)
                val btnClearAll = sheetView.findViewById<View>(R.id.btnSheetClearAll)
                val etSearch = sheetView.findViewById<com.google.android.material.textfield.TextInputEditText>(R.id.etSheetSearch)
                val rvApps = sheetView.findViewById<RecyclerView>(R.id.rvSheetApps)
                val tvEmpty = sheetView.findViewById<TextView>(R.id.tvSheetEmpty)
                val btnCancel = sheetView.findViewById<View>(R.id.btnSheetCancel)
                val btnSave = sheetView.findViewById<View>(R.id.btnSheetSave)

                fun refreshCount() {
                    tvSelectedCount.text = "已选 ${current.size} 个"
                }

                val iconCache = HashMap<String, Drawable>()
                val adapter = WhitelistAppAdapter(
                    selected = current,
                    iconProvider = { pkg ->
                        iconCache.getOrPut(pkg) {
                            runCatching { packageManager.getApplicationIcon(pkg) }
                                .getOrElse {
                                    ContextCompat.getDrawable(this@MainActivity, android.R.drawable.sym_def_app_icon)!!
                                }
                        }
                    },
                    onToggle = { refreshCount() }
                )

                rvApps.layoutManager = LinearLayoutManager(this@MainActivity)
                rvApps.adapter = adapter

                fun applyFilter(rawQuery: String) {
                    val q = rawQuery.trim().lowercase()
                    val filtered = if (q.isEmpty()) {
                        apps
                    } else {
                        apps.filter {
                            it.label.lowercase().contains(q) || it.pkg.lowercase().contains(q)
                        }
                    }
                    adapter.submitList(filtered)
                    tvEmpty.visibility = if (filtered.isEmpty()) View.VISIBLE else View.GONE
                    rvApps.visibility = if (filtered.isEmpty()) View.GONE else View.VISIBLE
                }

                refreshCount()
                applyFilter("")

                etSearch.doAfterTextChanged { text ->
                    applyFilter(text?.toString().orEmpty())
                }

                btnClearAll.setOnClickListener {
                    current.clear()
                    refreshCount()
                    adapter.notifyDataSetChanged()
                }

                btnCancel.setOnClickListener { sheetDialog.dismiss() }
                btnSave.setOnClickListener {
                    NotificationMirrorPrefs.setWhitelist(this@MainActivity, current)
                    updateNotifMirrorUi()
                    BleHotspotService.syncPeerCapabilities()
                    sheetDialog.dismiss()
                    showAnchoredSnackbar("已保存 ${current.size} 个白名单应用")
                }

                sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
                sheetDialog.behavior.skipCollapsed = true
                sheetDialog.show()
            } finally {
                isLoadingWhitelist = false
                btnWhitelist.isEnabled = true
                btnWhitelist.text = origText
            }
        }
    }

    private data class WhitelistAppItem(val pkg: String, val label: String)

    private class WhitelistAppAdapter(
        private val selected: MutableSet<String>,
        private val iconProvider: (String) -> Drawable,
        private val onToggle: () -> Unit
    ) : RecyclerView.Adapter<WhitelistAppAdapter.AppViewHolder>() {

        private var items: List<WhitelistAppItem> = emptyList()

        fun submitList(newItems: List<WhitelistAppItem>) {
            items = newItems
            notifyDataSetChanged()
        }

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): AppViewHolder {
            val view = LayoutInflater.from(parent.context)
                .inflate(R.layout.item_whitelist_app, parent, false)
            return AppViewHolder(view)
        }

        override fun getItemCount(): Int = items.size

        override fun onBindViewHolder(holder: AppViewHolder, position: Int) {
            val item = items[position]
            holder.tvLabel.text = item.label
            holder.tvPkg.text = item.pkg
            holder.ivIcon.setImageDrawable(iconProvider(item.pkg))
            holder.cbSelected.isChecked = selected.contains(item.pkg)

            holder.itemView.setOnClickListener {
                val nowChecked = !selected.contains(item.pkg)
                if (nowChecked) {
                    selected.add(item.pkg)
                } else {
                    selected.remove(item.pkg)
                }
                holder.cbSelected.isChecked = nowChecked
                onToggle()
            }
        }

        class AppViewHolder(itemView: View) : RecyclerView.ViewHolder(itemView) {
            val ivIcon: ImageView = itemView.findViewById(R.id.ivAppIcon)
            val tvLabel: TextView = itemView.findViewById(R.id.tvAppLabel)
            val tvPkg: TextView = itemView.findViewById(R.id.tvAppPkg)
            val cbSelected: MaterialCheckBox = itemView.findViewById(R.id.cbAppSelected)
        }
    }

    private fun requestOrCheckShizuku() {
        if (!hotspotController.isShizukuAvailable()) {
            Toast.makeText(this, "Shizuku 服务未运行，请先启动 Shizuku", Toast.LENGTH_SHORT).show()
            return
        }
        if (!hotspotController.isShizukuGranted()) {
            Shizuku.requestPermission(100)
        } else {
            Toast.makeText(this, "Shizuku 已授权就绪", Toast.LENGTH_SHORT).show()
        }
    }

    private fun openBatteryOptimizationSettings() {
        val pm = getSystemService(PowerManager::class.java)
        if (pm != null && pm.isIgnoringBatteryOptimizations(packageName)) {
            Toast.makeText(this, "AirTether 已在电池优化白名单中", Toast.LENGTH_SHORT).show()
            return
        }
        val opened = runCatching {
            startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
        }.isSuccess
        if (!opened) {
            runCatching {
                startActivity(
                    Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                        data = Uri.parse("package:$packageName")
                    }
                )
            }
        }
    }

    private fun triggerAutoSsidRefresh(silent: Boolean) {
        lifecycleScope.launch {
            val ssid = hotspotController.refreshAutoSsid()
            localMonitor?.refreshSnapshot()
            updateSsidInfoText()
            if (!silent) {
                if (ssid.isNotBlank()) {
                    ServiceStateHolder.addLog("自动读取到热点 SSID: $ssid")
                    Toast.makeText(this@MainActivity, "读取成功: $ssid", Toast.LENGTH_SHORT).show()
                } else {
                    Toast.makeText(this@MainActivity, "未能从系统读取 SSID，可在下方手动填写兜底", Toast.LENGTH_SHORT).show()
                }
            }
        }
    }

    private fun updateSsidInfoText() {
        val auto = hotspotController.cachedAutoSsid
        val manual = hotspotController.manualSsid
        binding.tabSettings.tvAutoSsidInfo.text = when {
            manual.isNotBlank() && auto.isNotBlank() ->
                "当前生效: $manual (手动指定) · 系统读取: $auto"
            manual.isNotBlank() ->
                "当前生效: $manual (手动兜底) · 系统读取: 未读取到"
            auto.isNotBlank() ->
                "当前生效: $auto (系统自动读取)"
            else ->
                "系统读取: 未读取到（可在下方手动填写热点名称供电脑端自动连接）"
        }
    }

    private fun toggleLocalHotspot() {
        if (isHotspotCommandInFlight || latestHotspotTransitioning) return
        if (!hotspotController.isHotspotControlAvailable()) {
            Toast.makeText(this, "当前处于基础模式，请先启动 Shizuku 或授予 Root 权限", Toast.LENGTH_SHORT).show()
            return
        }
        val targetEnable = !latestHotspotEnabled
        val label = if (targetEnable) "开启" else "关闭"
        isHotspotCommandInFlight = true
        updateLocalHotspotControls(latestHotspotEnabled, transitioning = true)
        ServiceStateHolder.addLog("本地${label}热点 (${hotspotController.mode.displayName})...")
        lifecycleScope.launch {
            try {
                val result = hotspotController.setHotspotEnabled(targetEnable)
                if (result.success) {
                    latestHotspotEnabled = targetEnable
                    ServiceStateHolder.addLog("本地${label}热点成功")
                    Toast.makeText(this@MainActivity, "热点${label}成功", Toast.LENGTH_SHORT).show()
                    if (targetEnable) {
                        hotspotController.refreshAutoSsid()
                        updateSsidInfoText()
                    }
                } else {
                    ServiceStateHolder.addLog("本地${label}热点失败: ${result.error}")
                    Toast.makeText(this@MainActivity, "失败: ${result.error}", Toast.LENGTH_LONG).show()
                }
                localMonitor?.refreshSnapshot()
            } finally {
                isHotspotCommandInFlight = false
                updateLocalHotspotControls(latestHotspotEnabled, latestHotspotTransitioning)
            }
        }
    }

    private fun updateLocalHotspotControls(enabled: Boolean, transitioning: Boolean) {
        val busy = isHotspotCommandInFlight || transitioning
        val accentBlue = ContextCompat.getColor(this, R.color.accent_blue)
        val statusGreen = ContextCompat.getColor(this, R.color.status_green)

        val dash = binding.tabDashboard
        dash.hotspotTileIconBg.setBackgroundResource(
            if (enabled) R.drawable.bg_circle_green else R.drawable.bg_circle_blue
        )
        ImageViewCompat.setImageTintList(
            dash.ivHotspotTileIcon,
            ColorStateList.valueOf(if (enabled) statusGreen else accentBlue)
        )
        dash.cardHotspotTile.strokeColor = ContextCompat.getColor(
            this,
            if (enabled) R.color.hero_card_stroke_connected else R.color.card_stroke
        )

        val canControl = hotspotController.isHotspotControlAvailable()
        activeDiagHotspotDescView?.text = when {
            !canControl -> "当前运行于基础模式（未检测到 Shizuku / Root），仅支持基础互联与文件快传"
            enabled -> "便携式热点当前已开启，点击下方按钮可测试关闭"
            else -> "便携式热点当前已关闭，点击下方按钮可测试开启"
        }

        val btn = activeDiagHotspotBtn ?: return
        btn.stateListAnimator = null
        btn.elevation = 0f
        if (!canControl) {
            btn.isEnabled = false
            btn.text = "基础模式不可用（需 Shizuku / Root）"
            btn.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.status_neutral_soft))
            btn.strokeWidth = 0
            btn.setTextColor(ContextCompat.getColor(this, R.color.status_neutral))
        } else if (busy) {
            btn.isEnabled = false
            btn.text = "正在切换热点..."
        } else if (enabled) {
            btn.isEnabled = true
            btn.text = "关闭便携式热点"
            btn.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.card_bg))
            btn.strokeWidth = (1f * resources.displayMetrics.density).roundToInt().coerceAtLeast(1)
            btn.strokeColor = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.md_theme_outline))
            btn.setTextColor(ContextCompat.getColor(this, R.color.text_primary))
        } else {
            btn.isEnabled = true
            btn.text = "开启便携式热点"
            btn.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.md_theme_secondaryContainer))
            btn.strokeWidth = 0
            btn.setTextColor(ContextCompat.getColor(this, R.color.md_theme_onSecondaryContainer))
        }
    }

    private fun updateServiceToggleButtonStyle(running: Boolean) {
        val btn = binding.tabDashboard.btnToggleService
        btn.stateListAnimator = null
        btn.elevation = 0f
        if (!running) {
            btn.text = "启动 BLE 后台服务"
            val primary = ContextCompat.getColor(this, R.color.md_theme_primary)
            val onPrimary = ContextCompat.getColor(this, R.color.md_theme_onPrimary)
            btn.backgroundTintList = ColorStateList.valueOf(primary)
            btn.setTextColor(onPrimary)
            btn.strokeWidth = 0
            btn.rippleColor = ColorStateList.valueOf(ColorUtils.setAlphaComponent(onPrimary, 36))
        } else {
            btn.text = "停止 BLE 后台服务"
            val surface = ContextCompat.getColor(this, R.color.card_bg)
            val stopText = ContextCompat.getColor(this, R.color.status_red)
            val outline = ContextCompat.getColor(this, R.color.md_theme_outlineVariant)
            btn.backgroundTintList = ColorStateList.valueOf(surface)
            btn.setTextColor(stopText)
            btn.strokeWidth = (1f * resources.displayMetrics.density).roundToInt().coerceAtLeast(1)
            btn.strokeColor = ColorStateList.valueOf(outline)
            btn.rippleColor = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.status_red_soft))
        }
    }

    private fun observeState() {
        // Avoid duplicate PhoneStateMonitor polling when foreground BLE service is running
        lifecycleScope.launch {
            ServiceStateHolder.isRunning.collect { running ->
                if (running) {
                    localMonitor?.stop()
                } else {
                    localMonitor?.start()
                }
            }
        }

        lifecycleScope.launch {
            combine(
                ServiceStateHolder.isRunning,
                ServiceStateHolder.isAdvertising,
                ServiceStateHolder.connectedCount
            ) { running, adv, count ->
                Triple(running, adv, count)
            }.collect { (running, adv, count) ->
                val dash = binding.tabDashboard
                updateServiceToggleButtonStyle(running)
                when {
                    !running -> {
                        val neutral = ContextCompat.getColor(this@MainActivity, R.color.status_neutral)
                        dash.tvBleState.text = "服务未启动 · 点击下方按钮开启广播"
                        dash.tvBleBadge.text = "已停止"
                        dash.tvBleBadge.setBackgroundResource(R.drawable.bg_pill_neutral)
                        dash.tvBleBadge.setTextColor(neutral)
                        dash.heroIconBg.setBackgroundResource(R.drawable.bg_circle_neutral)
                        ImageViewCompat.setImageTintList(dash.ivHeroBleIcon, ColorStateList.valueOf(neutral))
                        dash.cardHeroBle.setCardBackgroundColor(ContextCompat.getColor(this@MainActivity, R.color.card_bg))
                        dash.cardHeroBle.strokeColor = ContextCompat.getColor(this@MainActivity, R.color.card_stroke)
                    }
                    count > 0 -> {
                        val green = ContextCompat.getColor(this@MainActivity, R.color.status_green)
                        dash.tvBleState.text = "正在协同 · 已连接 $count 台电脑"
                        dash.tvBleBadge.text = "已连接 ($count)"
                        dash.tvBleBadge.setBackgroundResource(R.drawable.bg_pill_green)
                        dash.tvBleBadge.setTextColor(green)
                        dash.heroIconBg.setBackgroundResource(R.drawable.bg_circle_green)
                        ImageViewCompat.setImageTintList(dash.ivHeroBleIcon, ColorStateList.valueOf(green))
                        dash.cardHeroBle.setCardBackgroundColor(ContextCompat.getColor(this@MainActivity, R.color.hero_card_bg))
                        dash.cardHeroBle.strokeColor = ContextCompat.getColor(this@MainActivity, R.color.hero_card_stroke_connected)
                    }
                    adv -> {
                        val blue = ContextCompat.getColor(this@MainActivity, R.color.accent_blue)
                        dash.tvBleState.text = "BLE 广播中 · 等待电脑端连接"
                        dash.tvBleBadge.text = "广播中"
                        dash.tvBleBadge.setBackgroundResource(R.drawable.bg_pill_blue)
                        dash.tvBleBadge.setTextColor(blue)
                        dash.heroIconBg.setBackgroundResource(R.drawable.bg_circle_blue)
                        ImageViewCompat.setImageTintList(dash.ivHeroBleIcon, ColorStateList.valueOf(blue))
                        dash.cardHeroBle.setCardBackgroundColor(ContextCompat.getColor(this@MainActivity, R.color.hero_card_bg))
                        dash.cardHeroBle.strokeColor = ContextCompat.getColor(this@MainActivity, R.color.hero_card_stroke)
                    }
                    else -> {
                        val amber = ContextCompat.getColor(this@MainActivity, R.color.status_amber)
                        dash.tvBleState.text = "服务运行中 (广播恢复中)"
                        dash.tvBleBadge.text = "运行中"
                        dash.tvBleBadge.setBackgroundResource(R.drawable.bg_pill_amber)
                        dash.tvBleBadge.setTextColor(amber)
                        dash.heroIconBg.setBackgroundResource(R.drawable.bg_circle_amber)
                        ImageViewCompat.setImageTintList(dash.ivHeroBleIcon, ColorStateList.valueOf(amber))
                        dash.cardHeroBle.setCardBackgroundColor(ContextCompat.getColor(this@MainActivity, R.color.hero_card_bg))
                        dash.cardHeroBle.strokeColor = amber
                    }
                }
            }
        }

        lifecycleScope.launch {
            val monitorFlow = localMonitor?.status ?: ServiceStateHolder.status
            combine(ServiceStateHolder.isRunning, ServiceStateHolder.status, monitorFlow) { running, svcSt, locSt ->
                if (running) svcSt else locSt
            }.collect { st ->
                val dash = binding.tabDashboard
                latestHotspotEnabled = st.hotspotEnabled
                latestHotspotTransitioning = st.isTransitioning
                updateLocalHotspotControls(st.hotspotEnabled, st.isTransitioning)

                dash.tvHotspotState.text = when {
                    st.isTransitioning -> "切换中..."
                    st.hotspotEnabled -> "已开启"
                    else -> "已关闭"
                }
                dash.tvHotspotState.setTextColor(
                    ContextCompat.getColor(
                        this@MainActivity,
                        if (st.hotspotEnabled) R.color.status_green else R.color.text_primary
                    )
                )
                dash.tvHotspotSsidSub.text =
                    if (st.ssid.isNotBlank()) "SSID: ${st.ssid}" else "SSID: 未设置（可在设置页填写）"
                dash.tvNetTypeValue.text = st.networkType.label
                dash.tvSignalValue.text = "${st.signalBars} / 4 格"
                dash.progSignal.progress = st.signalBars.coerceIn(0, 4)

                if (st.batteryPercent >= 0) {
                    dash.tvBatteryValue.text = "${st.batteryPercent}%"
                    dash.progBattery.progress = st.batteryPercent.coerceIn(0, 100)
                    dash.tvBatteryLabel.text = if (st.isCharging) "手机电量 · 充电中" else "手机电量"
                } else {
                    dash.tvBatteryValue.text = "--%"
                    dash.progBattery.progress = 0
                    dash.tvBatteryLabel.text = "手机电量"
                }
            }
        }

        lifecycleScope.launch {
            ServiceStateHolder.transferState.collect { st ->
                val dash = binding.tabDashboard
                if (!st.active) {
                    dash.layoutTransferProgress.visibility = View.GONE
                    return@collect
                }
                dash.layoutTransferProgress.visibility = View.VISIBLE
                dash.tvTransferTitle.text = st.title
                dash.tvTransferDetail.text = st.detail
                val prog = dash.progTransfer
                if (prog.isIndeterminate != st.indeterminate) {
                    prog.visibility = View.INVISIBLE
                    prog.isIndeterminate = st.indeterminate
                    prog.visibility = View.VISIBLE
                }
                if (!st.indeterminate) {
                    prog.progress = st.progress.coerceIn(0, 100)
                }
            }
        }

        lifecycleScope.launch {
            ServiceStateHolder.logs.collect { lines ->
                binding.tabSettings.tvSettingsLogCount.text = "${lines.size} 条"
                if (activeDiagDialog?.isShowing == true) {
                    renderLogsIntoSheet(lines)
                }
            }
        }
    }

    private fun buildColoredLogs(lines: List<String>): CharSequence {
        val sb = SpannableStringBuilder()
        val timeColor = Color.parseColor("#7D8FA3")
        val errColor = Color.parseColor("#F87171")
        val okColor = Color.parseColor("#34D399")
        val warnColor = Color.parseColor("#FBBF24")

        lines.forEachIndexed { idx, line ->
            val start = sb.length
            sb.append(line)
            val end = sb.length
            val bracketEnd = line.indexOf(']')
            if (line.startsWith('[') && bracketEnd > 0) {
                sb.setSpan(ForegroundColorSpan(timeColor), start, start + bracketEnd + 1, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            }
            val msgStart = if (bracketEnd > 0) start + bracketEnd + 1 else start
            val color = when {
                line.contains("失败") || line.contains("错误") || line.contains("异常") || line.contains("拒绝") || line.contains("无法") -> errColor
                line.contains("成功") || line.contains("已连接") || line.contains("已授予") || line.contains("已保存") || line.contains("已就绪") -> okColor
                line.contains("断开") || line.contains("关闭") || line.contains("停止") || line.contains("缺少") || line.contains("未") -> warnColor
                else -> null
            }
            if (color != null && msgStart < end) {
                sb.setSpan(ForegroundColorSpan(color), msgStart, end, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
            }
            if (idx < lines.lastIndex) sb.append('\n')
        }
        return sb
    }

    private fun requiredPermissions(): List<String> {
        val list = mutableListOf(
            Manifest.permission.READ_PHONE_STATE,
            Manifest.permission.READ_CALL_LOG
        )
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            list.add(Manifest.permission.ANSWER_PHONE_CALLS)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            list.add(Manifest.permission.BLUETOOTH_ADVERTISE)
            list.add(Manifest.permission.BLUETOOTH_CONNECT)
            list.add(Manifest.permission.BLUETOOTH_SCAN)
        } else {
            list.add(Manifest.permission.ACCESS_FINE_LOCATION)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            list.add(Manifest.permission.POST_NOTIFICATIONS)
        }
        return list
    }

    private fun missingPermissions(): List<String> {
        return requiredPermissions().filter {
            ContextCompat.checkSelfPermission(this, it) != PackageManager.PERMISSION_GRANTED
        }
    }

    private fun requestRuntimePermissions() {
        val missing = missingPermissions()
        if (missing.isEmpty()) {
            updateAuthAndModeUi()
        } else {
            permissionLauncher.launch(missing.toTypedArray())
        }
    }

    private fun checkPrivilegesAndSsid() {
        updateAuthAndModeUi()
        lifecycleScope.launch {
            rootAvailable = hotspotController.isRootAvailable()
            updateAuthAndModeUi()
            localMonitor?.refreshSnapshot()
            BleHotspotService.refreshStatusNow()
            triggerAutoSsidRefresh(silent = true)
        }
    }

    private fun updateAuthAndModeUi() {
        val missingPerms = missingPermissions()
        val hasMissingPerms = missingPerms.isNotEmpty()
        val batteryIgnored = isBatteryOptimizationIgnored()
        val hasBatteryWarning = !batteryIgnored

        val dash = binding.tabDashboard
        val settingsUi = binding.tabSettings

        // Dashboard top warning ONLY checks core runtime permissions & battery optimization status
        // (sub-feature permissions like Notification Listener and optional Shizuku do NOT trigger this warning)
        dash.layoutPermWarning.visibility = if (hasMissingPerms) View.VISIBLE else View.GONE
        if (hasMissingPerms) {
            dash.tvPermWarning.text = "缺少 ${missingPerms.size} 项核心运行权限（蓝牙 / 电话 / 通知）"
        }
        dash.layoutBatteryWarning.visibility = if (hasBatteryWarning) View.VISIBLE else View.GONE
        dash.cardAuthWarning.visibility = if (hasMissingPerms || hasBatteryWarning) View.VISIBLE else View.GONE

        // Redesigned Settings -> System Permissions & Keep-Alive card
        val allCoreReady = !hasMissingPerms && batteryIgnored
        settingsUi.tvKeepAliveStatus.text = if (allCoreReady) "全部就绪" else "待完善"
        settingsUi.tvKeepAliveStatus.setTextColor(
            ContextCompat.getColor(this, if (allCoreReady) R.color.status_green else R.color.status_amber)
        )
        settingsUi.tvKeepAliveStatus.setBackgroundResource(
            if (allCoreReady) R.drawable.bg_pill_green else R.drawable.bg_pill_amber
        )

        settingsUi.tvRuntimePermState.text = if (hasMissingPerms) {
            "缺少 ${missingPerms.size} 项核心权限（蓝牙 / 电话 / 通知）"
        } else {
            "核心运行权限已全部授予"
        }
        settingsUi.btnSettingsCheckPerms.text = if (hasMissingPerms) "立即授权" else "已授权"

        settingsUi.tvBatteryOptState.text = if (batteryIgnored) {
            "已设为无限制（后台保活已就绪）"
        } else {
            "受系统省电策略限制，息屏后可能断连"
        }
        settingsUi.btnBatteryOptimization.text = if (batteryIgnored) "已无限制" else "去设置"

        val shizukuRunning = hotspotController.isShizukuAvailable()
        val shizukuGranted = hotspotController.isShizukuGranted()
        val isRootOk = rootAvailable == true
        val mode = hotspotController.mode

        val (statusText, statusColorRes, pillBgRes, privDetailText) = when (mode) {
            HotspotMode.SHIZUKU -> when {
                shizukuGranted -> Quad("Shizuku 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Shizuku 已授权，支持远程开关手机热点")
                shizukuRunning -> Quad("Shizuku 待授权", R.color.status_amber, R.drawable.bg_pill_amber, "检测到 Shizuku 运行中，点击右侧按钮完成授权；未授权时以基础模式运行")
                else -> Quad("基础模式", R.color.status_neutral, R.drawable.bg_pill_neutral, "Shizuku 未启动，当前以基础模式运行（支持互联与快传，热点开关不可用）")
            }
            HotspotMode.ROOT -> when (rootAvailable) {
                null -> Quad("检测 Root 中...", R.color.status_amber, R.drawable.bg_pill_amber, "正在检测 Root 特权通道...")
                true -> Quad("Root 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Root 已授权，支持远程开关手机热点")
                false -> Quad("基础模式", R.color.status_neutral, R.drawable.bg_pill_neutral, "未检测到 Root 权限，当前以基础模式运行（支持互联与快传）")
            }
            HotspotMode.AUTO -> when {
                shizukuGranted -> Quad("Shizuku 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Shizuku 已授权，支持远程开关手机热点")
                isRootOk -> Quad("Root 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Root 已授权，支持远程开关手机热点")
                rootAvailable == null -> Quad("检测环境中...", R.color.status_amber, R.drawable.bg_pill_amber, "正在检测 Shizuku / Root 特权状态...")
                shizukuRunning -> Quad("待授权 Shizuku", R.color.status_amber, R.drawable.bg_pill_amber, "Shizuku 已运行但尚未授权，当前以基础模式运行")
                else -> Quad("基础模式", R.color.status_neutral, R.drawable.bg_pill_neutral, "未启动 Shizuku/Root，当前以基础模式运行（可正常基础互联与文件快传）")
            }
        }

        val color = ContextCompat.getColor(this, statusColorRes)
        settingsUi.tvSettingsModeStatus.text = statusText
        settingsUi.tvSettingsModeStatus.setTextColor(color)
        settingsUi.tvSettingsModeStatus.setBackgroundResource(pillBgRes)
        settingsUi.tvPrivilegeStateDetail.text = privDetailText
        settingsUi.btnSettingsCheckShizuku.text = if (shizukuRunning && !shizukuGranted) "授权 Shizuku" else "刷新状态"

        activeDiagModeStatusView?.let { v ->
            v.text = statusText
            v.setTextColor(color)
            v.setBackgroundResource(pillBgRes)
        }
        updateLocalHotspotControls(latestHotspotEnabled, latestHotspotTransitioning)
    }

    private data class Quad<A, B, C, D>(
        val first: A,
        val second: B,
        val third: C,
        val fourth: D
    )
}
