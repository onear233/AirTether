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
import android.graphics.RectF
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
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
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
import com.bthotspot.android.ble.ConnectedPcDevice
import com.bthotspot.android.ble.DeviceFeature
import com.bthotspot.android.ble.DeviceFeaturePrefs
import com.bthotspot.android.ble.ServiceStateHolder
import com.bthotspot.android.ble.TransferUiState
import com.bthotspot.android.databinding.ActivityMainBinding
import com.bthotspot.android.hotspot.HotspotController
import com.bthotspot.android.hotspot.HotspotMode
import com.bthotspot.android.monitor.PhoneStateMonitor
import com.bthotspot.android.notification.NotificationMirrorPrefs
import com.bthotspot.android.protocol.BleProtocol
import com.bthotspot.android.ui.CoachmarkOverlayView
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import com.google.android.material.checkbox.MaterialCheckBox
import com.google.android.material.progressindicator.LinearProgressIndicator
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
        private const val PREFS_NAME = OnboardingActivity.PREFS_NAME
        private const val KEY_DEV_MODE = "dev_mode_enabled"
    }

    private enum class FeatureKey {
        NOTIF_MIRROR,
        OTP_SYNC,
        PROXIMITY_LOCK,
        FIND_PHONE,
        WEB_HANDOFF,
        LOW_BATTERY,
        FILE_TRANSFER
    }

    private lateinit var binding: ActivityMainBinding
    private lateinit var hotspotController: HotspotController
    private var localMonitor: PhoneStateMonitor? = null
    private var rootAvailable: Boolean? = null
    private var isHotspotCommandInFlight = false
    private var latestStatus = BleProtocol.HotspotStatus()
    private var latestTransferState = TransferUiState()
    private var latestHotspotEnabled = false
    private var latestHotspotTransitioning = false
    private var latestConnectedDevices: List<ConnectedPcDevice> = emptyList()
    private val expandedDeviceAddresses = mutableSetOf<String>()
    private var coachmarkOverlay: CoachmarkOverlayView? = null
    private var isTutorialActive = false
    private var isTutorialDemoDeviceActive = false
    private val demoPcDevice = ConnectedPcDevice(
        address = "DEMO:00:00:00:00:01",
        name = "示例电脑 (Windows PC)"
    )
    private var isLoadingWhitelist = false
    private var isUpdatingFeatureSwitch = false
    private var currentTabId = R.id.nav_home

    // Active Remote Hotspot BottomSheet references
    private var activeRemoteHotspotDialog: BottomSheetDialog? = null
    private var activeRemoteHotspotSubtitle: TextView? = null
    private var activeRemoteHotspotPill: TextView? = null
    private var activeRemoteModeStatus: TextView? = null
    private var activeRemoteSsidInfo: TextView? = null
    private var activeRemoteToggleModeGroup: com.google.android.material.button.MaterialButtonToggleGroup? = null

    // Active Diagnostics BottomSheet references
    private var activeDiagDialog: BottomSheetDialog? = null
    private var activeDiagModeStatusView: TextView? = null
    private var activeDiagHotspotDescView: TextView? = null
    private var activeDiagHotspotBtn: MaterialButton? = null
    private var activeDiagHotspotTile: MaterialCardView? = null
    private var activeDiagHotspotIconBg: FrameLayout? = null
    private var activeDiagHotspotIcon: ImageView? = null
    private var activeDiagHotspotState: TextView? = null
    private var activeDiagHotspotSsid: TextView? = null
    private var activeDiagNetType: TextView? = null
    private var activeDiagSignalVal: TextView? = null
    private var activeDiagSignalProg: LinearProgressIndicator? = null
    private var activeDiagBatteryLabel: TextView? = null
    private var activeDiagBatteryVal: TextView? = null
    private var activeDiagBatteryProg: LinearProgressIndicator? = null
    private var activeLogsCountView: TextView? = null
    private var activeLogsTextView: TextView? = null
    private var activeLogsScrollView: android.widget.ScrollView? = null

    // Active Feature Detail BottomSheet reference
    private var activeFeatureDialog: BottomSheetDialog? = null
    private var activeFeatureRefresh: (() -> Unit)? = null

    private val backToHomeCallback = object : OnBackPressedCallback(false) {
        override fun handleOnBackPressed() {
            if (isTutorialActive) {
                skipInteractiveTutorial()
            } else {
                binding.bottomNav.selectedItemId = R.id.nav_home
            }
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

        // Show Material Design 3 Expressive onboarding for first-time users
        val onboardingDone = getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getBoolean(OnboardingActivity.KEY_ONBOARDING_COMPLETED, false)
        if (!onboardingDone) {
            startActivity(Intent(this, OnboardingActivity::class.java))
            finish()
            return
        }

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
            if (savedTabId == R.id.nav_devices || savedTabId == R.id.nav_settings) {
                binding.bottomNav.selectedItemId = savedTabId
            } else {
                showTab(R.id.nav_home, animate = false)
            }
        } else {
            showTab(R.id.nav_home, animate = false)
        }
        observeState()
        updateAuthAndModeUi()
        updateDiagnosticsRowVisibility()
        updateFeatureRowSummaries()
        updateConnectedDevicesUi(ServiceStateHolder.connectedDevices.value)
        checkPrivilegesAndSsid()
        handleIncomingShareIntent(intent)

        val shouldStartTutorial = intent.getBooleanExtra(OnboardingActivity.EXTRA_START_TUTORIAL, false) ||
            !getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
                .getBoolean(OnboardingActivity.KEY_TUTORIAL_COMPLETED, false)
        if (shouldStartTutorial) {
            intent.removeExtra(OnboardingActivity.EXTRA_START_TUTORIAL)
            binding.mainWindowRoot.post { startInteractiveTutorial() }
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        if (::binding.isInitialized) {
            outState.putInt(KEY_SELECTED_TAB, binding.bottomNav.selectedItemId)
        }
    }

    override fun onResume() {
        super.onResume()
        if (!::binding.isInitialized) return
        updateFeatureRowSummaries()
        activeFeatureRefresh?.invoke()
        updateAuthAndModeUi()
        updateDiagnosticsRowVisibility()
        syncRemoteHotspotModeSelection()
        localMonitor?.refreshSnapshot()
        BleHotspotService.refreshStatusNow()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingShareIntent(intent)
        if (intent.getBooleanExtra(OnboardingActivity.EXTRA_START_TUTORIAL, false)) {
            intent.removeExtra(OnboardingActivity.EXTRA_START_TUTORIAL)
            binding.mainWindowRoot.post { startInteractiveTutorial() }
        }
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
        if (::hotspotController.isInitialized) {
            Shizuku.removeRequestPermissionResultListener(shizukuPermissionListener)
            Shizuku.removeBinderReceivedListener(shizukuBinderListener)
            Shizuku.removeBinderDeadListener(shizukuBinderDeadListener)
            localMonitor?.stop()
            hotspotController.unbind(killDaemon = !ServiceStateHolder.isRunning.value)
        }
        activeDiagDialog?.dismiss()
        activeFeatureDialog?.dismiss()
        activeRemoteHotspotDialog?.dismiss()
        coachmarkOverlay?.let { binding.mainWindowRoot.removeView(it) }
        coachmarkOverlay = null
        super.onDestroy()
    }

    private fun showTab(tabId: Int, animate: Boolean) {
        val targetView = when (tabId) {
            R.id.nav_devices -> binding.tabDevices.root
            R.id.nav_settings -> binding.tabSettings.root
            else -> binding.tabDashboard.root
        }
        val wasDifferent = currentTabId != tabId
        currentTabId = tabId
        backToHomeCallback.isEnabled = isTutorialActive || tabId != R.id.nav_home

        when (tabId) {
            R.id.nav_devices -> {
                binding.tvTopTitle.setText(R.string.title_devices)
                binding.tvTopSubtitle.setText(R.string.subtitle_devices)
            }
            R.id.nav_settings -> {
                binding.tvTopTitle.setText(R.string.title_settings)
                binding.tvTopSubtitle.setText(R.string.subtitle_settings)
            }
            else -> {
                binding.tvTopTitle.setText(R.string.title_dashboard)
                binding.tvTopSubtitle.setText(R.string.subtitle_dashboard)
            }
        }
        binding.btnTopHelp.visibility = if (tabId == R.id.nav_devices) View.VISIBLE else View.GONE

        listOf(binding.tabDashboard.root, binding.tabDevices.root, binding.tabSettings.root).forEach { v ->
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

    private fun syncRemoteHotspotModeSelection() {
        val group = activeRemoteToggleModeGroup ?: return
        val btnId = when (hotspotController.mode) {
            HotspotMode.AUTO -> R.id.btnRemoteModeAuto
            HotspotMode.SHIZUKU -> R.id.btnRemoteModeShizuku
            HotspotMode.ROOT -> R.id.btnRemoteModeRoot
            HotspotMode.BASIC -> R.id.btnRemoteModeBasic
        }
        if (group.checkedButtonId != btnId) {
            group.check(btnId)
        }
    }

    private fun updateDiagnosticsRowVisibility() {
        val visibility = if (isDeveloperModeEnabled()) View.VISIBLE else View.GONE
        binding.tabSettings.rowSettingsDiagnostics.visibility = visibility
        binding.tabSettings.dividerSettingsDiagnostics.visibility = visibility
    }

    private fun setupUi() {
        binding.bottomNav.setOnItemSelectedListener { item ->
            when (item.itemId) {
                R.id.nav_home, R.id.nav_devices, R.id.nav_settings -> {
                    showTab(item.itemId, animate = true)
                    true
                }
                else -> false
            }
        }

        val dash = binding.tabDashboard
        val settingsUi = binding.tabSettings

        // Dashboard current device card jumps to Devices tab
        dash.cardCurrentDevice.setOnClickListener {
            binding.bottomNav.selectedItemId = R.id.nav_devices
        }

        // 8 Independent Feature Hub entries on Dashboard
        dash.rowFeatRemoteHotspot.setOnClickListener { showRemoteHotspotSheet() }
        dash.rowFeatNotifMirror.setOnClickListener { showFeatureDetailSheet(FeatureKey.NOTIF_MIRROR) }
        dash.rowFeatOtp.setOnClickListener { showFeatureDetailSheet(FeatureKey.OTP_SYNC) }
        dash.rowFeatProxLock.setOnClickListener { showFeatureDetailSheet(FeatureKey.PROXIMITY_LOCK) }
        dash.rowFeatFindPhone.setOnClickListener { showFeatureDetailSheet(FeatureKey.FIND_PHONE) }
        dash.rowFeatWebHandoff.setOnClickListener { showFeatureDetailSheet(FeatureKey.WEB_HANDOFF) }
        dash.rowFeatLowBattery.setOnClickListener { showFeatureDetailSheet(FeatureKey.LOW_BATTERY) }
        dash.rowFeatFileTransfer.setOnClickListener { showFeatureDetailSheet(FeatureKey.FILE_TRANSFER) }

        dash.btnRequestPerms.setOnClickListener { requestRuntimePermissions() }
        dash.btnFixBatteryOpt.setOnClickListener { openBatteryOptimizationSettings() }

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

        val versionText = "v${getAppVersionName()}"
        settingsUi.tvSettingsAboutVersion.text = versionText

        binding.btnTopHelp.setOnClickListener {
            showDevicesHelpSheet()
        }

        settingsUi.rowSettingsDiagnostics.setOnClickListener {
            showDiagnosticsBottomSheet()
        }

        settingsUi.rowSettingsAbout.setOnClickListener {
            showAboutBottomSheet()
        }

        updateDiagnosticsRowVisibility()
    }

    private fun updateFeatureRowSummaries() {
        val dash = binding.tabDashboard
        val st = latestStatus
        val hasNotifAccess = NotificationMirrorPrefs.hasNotificationAccess(this)
        val notifOn = hasNotifAccess && NotificationMirrorPrefs.isEnabled(this)
        val otpOn = hasNotifAccess && NotificationMirrorPrefs.isOtpSyncEnabled(this)
        val whitelistCount = NotificationMirrorPrefs.getWhitelist(this).size

        val hsStateLabel = when {
            st.isTransitioning -> "切换中"
            st.hotspotEnabled -> "已开启"
            else -> "已关闭"
        }
        val hsSsidLabel = hotspotController.manualSsid.ifBlank { hotspotController.cachedAutoSsid }
            .ifBlank { st.ssid }
        val hsModeLabel = hotspotController.mode.displayName
        dash.tvFeatHotspotStatus.text = if (hsSsidLabel.isNotBlank()) {
            "$hsStateLabel · $hsSsidLabel · $hsModeLabel"
        } else {
            "$hsStateLabel · $hsModeLabel"
        }

        // Also keep active Remote Hotspot sheet header synced
        activeRemoteHotspotPill?.let { pill ->
            when {
                st.isTransitioning -> {
                    pill.text = "切换中"
                    pill.setBackgroundResource(R.drawable.bg_pill_amber)
                    pill.setTextColor(ContextCompat.getColor(this, R.color.status_amber))
                }
                st.hotspotEnabled -> {
                    pill.text = "已开启"
                    pill.setBackgroundResource(R.drawable.bg_pill_green)
                    pill.setTextColor(ContextCompat.getColor(this, R.color.status_green))
                }
                else -> {
                    pill.text = "已关闭"
                    pill.setBackgroundResource(R.drawable.bg_pill_neutral)
                    pill.setTextColor(ContextCompat.getColor(this, R.color.status_neutral))
                }
            }
        }
        activeRemoteHotspotSubtitle?.text = if (hsSsidLabel.isNotBlank()) {
            "当前热点: $hsSsidLabel · 模式: $hsModeLabel"
        } else {
            "管理热点引擎控制方式与 SSID 标识"
        }

        dash.tvFeatNotifStatus.text = when {
            !hasNotifAccess -> "未授予通知使用权 · 点击开启"
            notifOn -> "已开启 · 镜像 $whitelistCount 个白名单应用"
            else -> "已关闭 · 白名单 $whitelistCount 个应用"
        }

        dash.tvFeatOtpStatus.text = when {
            !hasNotifAccess -> "未授予通知使用权 · 点击开启"
            otpOn -> "已开启 · 自动识别并秒传电脑剪贴板"
            else -> "已关闭 · 点击前往开启"
        }

        dash.tvFeatProxStatus.text = when {
            ServiceStateHolder.connectedCount.value > 0 -> "BLE 信号广播中 · 阈值在电脑端设置"
            ServiceStateHolder.isRunning.value -> "等待电脑连接 · 阈值在电脑端设置"
            else -> "蓝牙近场感应 · 电脑端配置阈值"
        }

        dash.tvFeatFindStatus.text = if (ServiceStateHolder.isFindingPhone.value) {
            "正在响铃与闪光灯提醒 · 点击停止"
        } else {
            "待命中 · 支持最大音量响铃"
        }

        dash.tvFeatWebStatus.text = if (ServiceStateHolder.connectedCount.value > 0) {
            "已连接 · 一键推送剪贴板与网页链接"
        } else {
            "一键推送剪贴板与网页链接"
        }

        dash.tvFeatBatteryStatus.text = if (st.batteryPercent >= 0) {
            val chargeLabel = if (st.isCharging) " · 充电中" else ""
            "当前 ${st.batteryPercent}%$chargeLabel · 电脑端可配提醒阈值"
        } else {
            "电量同步中 · 电脑端低电量/充满提醒"
        }

        val xfer = latestTransferState
        dash.tvFeatFileStatus.text = if (xfer.active) {
            "${xfer.title} (${xfer.detail})"
        } else {
            "无网高速互传 · 支持系统分享菜单"
        }
    }

    private fun showDevicesHelpSheet() {
        val sheetDialog = BottomSheetDialog(this)
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_devices_help_sheet, null)
        sheetDialog.setContentView(view)
        view.findViewById<View>(R.id.btnDevicesHelpClose).setOnClickListener {
            sheetDialog.dismiss()
        }
        sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        sheetDialog.behavior.skipCollapsed = true
        sheetDialog.show()
    }

    private fun showRemoteHotspotSheet() {
        activeRemoteHotspotDialog?.dismiss()
        val sheetDialog = BottomSheetDialog(this)
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_remote_hotspot_sheet, null)
        sheetDialog.setContentView(view)

        val tvSubtitle = view.findViewById<TextView>(R.id.tvRemoteHotspotSubtitle)
        val tvPill = view.findViewById<TextView>(R.id.tvRemoteHotspotPill)
        val tvModeStatus = view.findViewById<TextView>(R.id.tvRemoteModeStatus)
        val toggleGroup = view.findViewById<com.google.android.material.button.MaterialButtonToggleGroup>(R.id.toggleRemoteModeGroup)
        val btnRefreshSsid = view.findViewById<MaterialButton>(R.id.btnRemoteRefreshSsid)
        val tvAutoSsidInfo = view.findViewById<TextView>(R.id.tvRemoteAutoSsidInfo)
        val etManualSsid = view.findViewById<com.google.android.material.textfield.TextInputEditText>(R.id.etRemoteManualSsid)
        val btnSaveManualSsid = view.findViewById<MaterialButton>(R.id.btnRemoteSaveManualSsid)
        val btnClose = view.findViewById<MaterialButton>(R.id.btnRemoteHotspotClose)

        activeRemoteHotspotDialog = sheetDialog
        activeRemoteHotspotSubtitle = tvSubtitle
        activeRemoteHotspotPill = tvPill
        activeRemoteModeStatus = tvModeStatus
        activeRemoteSsidInfo = tvAutoSsidInfo
        activeRemoteToggleModeGroup = toggleGroup

        syncRemoteHotspotModeSelection()
        etManualSsid.setText(hotspotController.manualSsid)
        updateSsidInfoText()
        updateAuthAndModeUi()
        updateFeatureRowSummaries()

        toggleGroup.addOnButtonCheckedListener { _, checkedId, isChecked ->
            if (!isChecked) return@addOnButtonCheckedListener
            val mode = when (checkedId) {
                R.id.btnRemoteModeRoot -> HotspotMode.ROOT
                R.id.btnRemoteModeShizuku -> HotspotMode.SHIZUKU
                R.id.btnRemoteModeBasic -> HotspotMode.BASIC
                else -> HotspotMode.AUTO
            }
            if (hotspotController.mode != mode) {
                hotspotController.mode = mode
                ServiceStateHolder.addLog("控制模式切换为: ${mode.displayName}")
                updateAuthAndModeUi()
                updateFeatureRowSummaries()
                localMonitor?.refreshSnapshot()
                BleHotspotService.refreshStatusNow()
            }
        }

        btnRefreshSsid.setOnClickListener {
            triggerAutoSsidRefresh(silent = false)
        }

        btnSaveManualSsid.setOnClickListener {
            val input = etManualSsid.text?.toString()?.trim() ?: ""
            hotspotController.manualSsid = input
            localMonitor?.refreshSnapshot()
            updateSsidInfoText()
            updateFeatureRowSummaries()
            val msg = if (input.isBlank()) "已清除手动 SSID，将使用自动读取值" else "已保存热点 SSID: $input"
            ServiceStateHolder.addLog(msg)
            Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
        }

        btnClose.setOnClickListener { sheetDialog.dismiss() }
        sheetDialog.setOnDismissListener {
            if (activeRemoteHotspotDialog === sheetDialog) {
                activeRemoteHotspotDialog = null
                activeRemoteHotspotSubtitle = null
                activeRemoteHotspotPill = null
                activeRemoteModeStatus = null
                activeRemoteSsidInfo = null
                activeRemoteToggleModeGroup = null
            }
        }

        sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        sheetDialog.behavior.skipCollapsed = true
        sheetDialog.show()
    }

    private fun showFeatureDetailSheet(key: FeatureKey) {
        activeFeatureDialog?.dismiss()
        val sheetDialog = BottomSheetDialog(this)
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_feature_detail_sheet, null)
        sheetDialog.setContentView(view)

        val iconBg = view.findViewById<FrameLayout>(R.id.featSheetIconBg)
        val ivIcon = view.findViewById<ImageView>(R.id.ivFeatSheetIcon)
        val tvTitle = view.findViewById<TextView>(R.id.tvFeatSheetTitle)
        val tvSubtitle = view.findViewById<TextView>(R.id.tvFeatSheetSubtitle)
        val tvPill = view.findViewById<TextView>(R.id.tvFeatSheetPill)
        val cardSwitch = view.findViewById<View>(R.id.cardFeatSheetSwitch)
        val tvSwitchTitle = view.findViewById<TextView>(R.id.tvFeatSheetSwitchTitle)
        val tvSwitchDesc = view.findViewById<TextView>(R.id.tvFeatSheetSwitchDesc)
        val swToggle = view.findViewById<com.google.android.material.materialswitch.MaterialSwitch>(R.id.swFeatSheetToggle)
        val cardMetric = view.findViewById<View>(R.id.cardFeatSheetMetric)
        val tvMetricTitle = view.findViewById<TextView>(R.id.tvFeatSheetMetricTitle)
        val tvMetricVal = view.findViewById<TextView>(R.id.tvFeatSheetMetricValue)
        val progMetric = view.findViewById<LinearProgressIndicator>(R.id.progFeatSheetMetric)
        val tvBody = view.findViewById<TextView>(R.id.tvFeatSheetBody)
        val btnPrimary = view.findViewById<MaterialButton>(R.id.btnFeatSheetPrimary)
        val btnClose = view.findViewById<MaterialButton>(R.id.btnFeatSheetClose)

        fun stylePill(text: String, bgRes: Int, colorRes: Int) {
            tvPill.text = text
            tvPill.setBackgroundResource(bgRes)
            tvPill.setTextColor(ContextCompat.getColor(this, colorRes))
        }

        val refresh: () -> Unit = {
            when (key) {
                FeatureKey.NOTIF_MIRROR -> {
                    val hasAccess = NotificationMirrorPrefs.hasNotificationAccess(this)
                    val enabled = hasAccess && NotificationMirrorPrefs.isEnabled(this)
                    val count = NotificationMirrorPrefs.getWhitelist(this).size
                    iconBg.setBackgroundResource(R.drawable.bg_circle_blue)
                    ivIcon.setImageResource(R.drawable.ic_feat_notif)
                    ImageViewCompat.setImageTintList(ivIcon, ColorStateList.valueOf(ContextCompat.getColor(this, R.color.accent_blue)))
                    tvTitle.text = "通知镜像"
                    tvSubtitle.text = "白名单已选 $count 个应用"
                    if (!hasAccess) {
                        stylePill("未授权", R.drawable.bg_pill_amber, R.color.status_amber)
                    } else if (enabled) {
                        stylePill("已开启", R.drawable.bg_pill_green, R.color.status_green)
                    } else {
                        stylePill("已关闭", R.drawable.bg_pill_neutral, R.color.status_neutral)
                    }
                    cardSwitch.visibility = View.VISIBLE
                    tvSwitchTitle.text = "通知镜像到电脑"
                    tvSwitchDesc.text = if (!hasAccess) "未授予通知使用权，打开开关将前往系统授权" else "将白名单应用的通知同步为 Windows 原生通知"
                    isUpdatingFeatureSwitch = true
                    swToggle.isChecked = enabled
                    isUpdatingFeatureSwitch = false
                    cardMetric.visibility = View.GONE
                    tvBody.text = "开启后，手机上来自白名单应用的通知会通过 BLE 实时同步到 Windows 通知中心，支持在电脑端直接清除手机通知。\n\n注意：未授予系统“通知使用权”时此开关无法保持开启。"
                    btnPrimary.visibility = View.VISIBLE
                    btnPrimary.text = "配置白名单（已选 $count 个）"
                }
                FeatureKey.OTP_SYNC -> {
                    val hasAccess = NotificationMirrorPrefs.hasNotificationAccess(this)
                    val enabled = hasAccess && NotificationMirrorPrefs.isOtpSyncEnabled(this)
                    iconBg.setBackgroundResource(R.drawable.bg_circle_green)
                    ivIcon.setImageResource(R.drawable.ic_feat_otp)
                    ImageViewCompat.setImageTintList(ivIcon, ColorStateList.valueOf(ContextCompat.getColor(this, R.color.status_green)))
                    tvTitle.text = "验证码快传"
                    tvSubtitle.text = "智能识别短信与应用验证码"
                    if (!hasAccess) {
                        stylePill("未授权", R.drawable.bg_pill_amber, R.color.status_amber)
                    } else if (enabled) {
                        stylePill("已开启", R.drawable.bg_pill_green, R.color.status_green)
                    } else {
                        stylePill("已关闭", R.drawable.bg_pill_neutral, R.color.status_neutral)
                    }
                    cardSwitch.visibility = View.VISIBLE
                    tvSwitchTitle.text = "验证码秒传电脑剪贴板"
                    tvSwitchDesc.text = if (!hasAccess) "未授予通知使用权，打开开关将前往系统授权" else "自动提取 4~8 位验证码并写入电脑剪贴板"
                    isUpdatingFeatureSwitch = true
                    swToggle.isChecked = enabled
                    isUpdatingFeatureSwitch = false
                    cardMetric.visibility = View.GONE
                    tvBody.text = "验证码快传会自动识别来自短信及各应用的 4~8 位数字验证码，无需加入白名单，直接秒传至已连接的电脑剪贴板并弹出系统通知。\n\n注意：未授予系统“通知使用权”时此开关无法保持开启。"
                    btnPrimary.visibility = View.GONE
                }
                FeatureKey.PROXIMITY_LOCK -> {
                    val running = ServiceStateHolder.isRunning.value
                    val connected = ServiceStateHolder.connectedCount.value > 0
                    iconBg.setBackgroundResource(R.drawable.bg_circle_amber)
                    ivIcon.setImageResource(R.drawable.ic_feat_lock)
                    ImageViewCompat.setImageTintList(ivIcon, ColorStateList.valueOf(ContextCompat.getColor(this, R.color.status_amber)))
                    tvTitle.text = "离远锁屏"
                    tvSubtitle.text = "BLE 近场信号感应"
                    when {
                        connected -> stylePill("监听中", R.drawable.bg_pill_green, R.color.status_green)
                        running -> stylePill("广播中", R.drawable.bg_pill_blue, R.color.accent_blue)
                        else -> stylePill("未启动", R.drawable.bg_pill_neutral, R.color.status_neutral)
                    }
                    cardSwitch.visibility = View.GONE
                    cardMetric.visibility = View.GONE
                    tvBody.text = "离远锁屏利用低功耗蓝牙信号强度 (RSSI) 判断手机与电脑的距离。当你携带手机离开且信号持续弱于阈值或断开超时，电脑会自动锁屏。\n\n• 手机端只需保持 BLE 服务开启即可\n• 开关、RSSI 阈值 (-95 ~ -55 dBm) 与延迟时长均在 Windows 端“设置 → 安全与系统”中调整"
                    btnPrimary.visibility = View.GONE
                }
                FeatureKey.FIND_PHONE -> {
                    val ringing = ServiceStateHolder.isFindingPhone.value
                    iconBg.setBackgroundResource(R.drawable.bg_circle_amber)
                    ivIcon.setImageResource(R.drawable.ic_feat_find)
                    ImageViewCompat.setImageTintList(ivIcon, ColorStateList.valueOf(ContextCompat.getColor(this, R.color.status_amber)))
                    tvTitle.text = "查找设备"
                    tvSubtitle.text = "最大音量响铃与闪光灯提醒"
                    if (ringing) {
                        stylePill("响铃中", R.drawable.bg_pill_red, R.color.status_red)
                    } else {
                        stylePill("待命中", R.drawable.bg_pill_green, R.color.status_green)
                    }
                    cardSwitch.visibility = View.GONE
                    cardMetric.visibility = View.GONE
                    tvBody.text = "在 Windows 端托盘面板点击“找手机”或右键菜单“寻找我的手机”后，本机将立即以最大音量响铃并闪烁闪光灯，方便快速定位手机。\n\n点击下方按钮可本地测试响铃效果或立即停止响铃。"
                    btnPrimary.visibility = View.VISIBLE
                    btnPrimary.text = if (ringing) "停止响铃" else "测试响铃"
                }
                FeatureKey.WEB_HANDOFF -> {
                    val connected = ServiceStateHolder.connectedCount.value > 0
                    iconBg.setBackgroundResource(R.drawable.bg_circle_blue)
                    ivIcon.setImageResource(R.drawable.ic_feat_web)
                    ImageViewCompat.setImageTintList(ivIcon, ColorStateList.valueOf(ContextCompat.getColor(this, R.color.accent_blue)))
                    tvTitle.text = "网页接力"
                    tvSubtitle.text = "剪贴板与网页链接双向接力"
                    if (connected) {
                        stylePill("已连接", R.drawable.bg_pill_green, R.color.status_green)
                    } else {
                        stylePill("未连接", R.drawable.bg_pill_neutral, R.color.status_neutral)
                    }
                    cardSwitch.visibility = View.GONE
                    cardMetric.visibility = View.GONE
                    tvBody.text = "支持将手机当前剪贴板文本或浏览器网页链接一键推送至电脑。你也可以在任意应用的“系统分享”菜单中选择“使用 AirTether 发送到电脑”，或在通知栏 / 控制中心快捷瓷贴中直接发送。\n\n在 Windows 端设置中开启“网页链接自动接力”后，收到的链接将自动打开浏览器。"
                    btnPrimary.visibility = View.VISIBLE
                    btnPrimary.text = "发送当前剪贴板 / 链接到电脑"
                }
                FeatureKey.LOW_BATTERY -> {
                    val st = latestStatus
                    iconBg.setBackgroundResource(R.drawable.bg_circle_green)
                    ivIcon.setImageResource(R.drawable.ic_battery_charge)
                    ImageViewCompat.setImageTintList(ivIcon, null)
                    tvTitle.text = "低电量通知"
                    tvSubtitle.text = "实时电量上报与电脑桌面提醒"
                    if (st.isCharging) {
                        stylePill("充电中", R.drawable.bg_pill_green, R.color.status_green)
                    } else if (st.batteryPercent in 0..20) {
                        stylePill("低电量", R.drawable.bg_pill_amber, R.color.status_amber)
                    } else {
                        stylePill("正常", R.drawable.bg_pill_blue, R.color.accent_blue)
                    }
                    cardSwitch.visibility = View.GONE
                    cardMetric.visibility = View.VISIBLE
                    tvMetricTitle.text = if (st.isCharging) "当前电量（充电中）" else "当前手机电量"
                    tvMetricVal.text = if (st.batteryPercent >= 0) "${st.batteryPercent}%" else "--%"
                    progMetric.isIndeterminate = false
                    progMetric.progress = st.batteryPercent.coerceIn(0, 100)
                    tvBody.text = "手机电量与充电状态会通过 BLE 实时同步给 Windows 桌面端。\n\n当电量低于设定阈值（默认 20%）或充电至 100% 时，电脑端会弹出原生系统通知提醒。提醒开关与阈值可在 Windows 端“设置 → 通知与协同”中自定义。"
                    btnPrimary.visibility = View.GONE
                }
                FeatureKey.FILE_TRANSFER -> {
                    val xfer = latestTransferState
                    val connected = ServiceStateHolder.connectedCount.value > 0
                    iconBg.setBackgroundResource(R.drawable.bg_circle_blue)
                    ivIcon.setImageResource(R.drawable.ic_fast_send)
                    ImageViewCompat.setImageTintList(ivIcon, null)
                    tvTitle.text = "文件快传"
                    tvSubtitle.text = "BLE 握手 + 局域网 / 热点高速直传"
                    when {
                        xfer.active -> stylePill("传输中", R.drawable.bg_pill_blue, R.color.accent_blue)
                        connected -> stylePill("已就绪", R.drawable.bg_pill_green, R.color.status_green)
                        else -> stylePill("未连接", R.drawable.bg_pill_neutral, R.color.status_neutral)
                    }
                    cardSwitch.visibility = View.GONE
                    if (xfer.active) {
                        cardMetric.visibility = View.VISIBLE
                        tvMetricTitle.text = xfer.title
                        tvMetricVal.text = xfer.detail
                        if (progMetric.isIndeterminate != xfer.indeterminate) {
                            progMetric.visibility = View.INVISIBLE
                            progMetric.isIndeterminate = xfer.indeterminate
                            progMetric.visibility = View.VISIBLE
                        }
                        if (!xfer.indeterminate) {
                            progMetric.progress = xfer.progress.coerceIn(0, 100)
                        }
                    } else {
                        cardMetric.visibility = View.GONE
                    }
                    tvBody.text = "三级智能无网快传：同局域网 Wi-Fi 优先秒传；无网时 ≤200KB 小文件走 BLE 直接传输，大文件通过 Windows Wi-Fi Direct 虚拟直连通道免 Root/不断网高速互传（并自动保活 60 秒以支持连续秒传），必要时自动回退至便携式热点。\n\n• 手机端：点击下方按钮、通知栏“发文件”、控制中心瓷贴或任意应用分享菜单\n• 电脑端：拖入托盘面板或右键文件“使用AirTether发送到手机”"
                    btnPrimary.visibility = View.VISIBLE
                    btnPrimary.text = "选择文件发送到电脑"
                }
            }
        }

        swToggle.setOnCheckedChangeListener { _, isChecked ->
            if (isUpdatingFeatureSwitch) return@setOnCheckedChangeListener
            if (key == FeatureKey.NOTIF_MIRROR || key == FeatureKey.OTP_SYNC) {
                if (isChecked && !NotificationMirrorPrefs.hasNotificationAccess(this)) {
                    isUpdatingFeatureSwitch = true
                    swToggle.isChecked = false
                    isUpdatingFeatureSwitch = false
                    if (key == FeatureKey.NOTIF_MIRROR) {
                        NotificationMirrorPrefs.setEnabled(this, false)
                    } else {
                        NotificationMirrorPrefs.setOtpSyncEnabled(this, false)
                    }
                    Toast.makeText(this, "未授予通知使用权，请前往系统开启授权", Toast.LENGTH_SHORT).show()
                    runCatching { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
                    refresh()
                    updateFeatureRowSummaries()
                    return@setOnCheckedChangeListener
                }
                if (key == FeatureKey.NOTIF_MIRROR) {
                    NotificationMirrorPrefs.setEnabled(this, isChecked)
                } else {
                    NotificationMirrorPrefs.setOtpSyncEnabled(this, isChecked)
                }
                BleHotspotService.syncPeerCapabilities()
                refresh()
                updateFeatureRowSummaries()
            }
        }

        btnPrimary.setOnClickListener {
            when (key) {
                FeatureKey.NOTIF_MIRROR -> {
                    showWhitelistPickerDialog(btnPrimary)
                }
                FeatureKey.FIND_PHONE -> {
                    if (!ServiceStateHolder.isRunning.value) {
                        Toast.makeText(this, "请先启动 BLE 后台服务后再测试响铃", Toast.LENGTH_SHORT).show()
                        return@setOnClickListener
                    }
                    if (!BleHotspotService.toggleFindPhoneLocal()) {
                        Toast.makeText(this, "服务尚未就绪", Toast.LENGTH_SHORT).show()
                    }
                }
                FeatureKey.WEB_HANDOFF -> {
                    if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
                        Toast.makeText(this, "请先启动 BLE 服务并连接电脑", Toast.LENGTH_SHORT).show()
                        return@setOnClickListener
                    }
                    val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                    val clipText = cm.primaryClip?.getItemAt(0)?.coerceToText(this)?.toString()?.trim().orEmpty()
                    if (clipText.isBlank()) {
                        Toast.makeText(this, "手机剪贴板为空", Toast.LENGTH_SHORT).show()
                        return@setOnClickListener
                    }
                    val isUrl = clipText.startsWith("http://", true) || clipText.startsWith("https://", true)
                    if (BleHotspotService.sendClipboardToPc(clipText, openInBrowser = isUrl)) {
                        Toast.makeText(this, "已发送剪贴板到电脑", Toast.LENGTH_SHORT).show()
                        sheetDialog.dismiss()
                    }
                }
                FeatureKey.FILE_TRANSFER -> {
                    if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
                        Toast.makeText(this, "请先启动 BLE 服务并连接电脑", Toast.LENGTH_SHORT).show()
                        return@setOnClickListener
                    }
                    sheetDialog.dismiss()
                    filePickerLauncher.launch(arrayOf("*/*"))
                }
                else -> Unit
            }
        }

        btnClose.setOnClickListener { sheetDialog.dismiss() }
        sheetDialog.setOnDismissListener {
            if (activeFeatureDialog === sheetDialog) {
                activeFeatureDialog = null
                activeFeatureRefresh = null
            }
        }

        activeFeatureDialog = sheetDialog
        activeFeatureRefresh = refresh
        refresh()

        sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        sheetDialog.behavior.skipCollapsed = true
        sheetDialog.show()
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
            info.versionName ?: "1.4.0"
        }.getOrDefault("1.4.0")
    }

    private fun renderTelemetryIntoDiagnostics(st: BleProtocol.HotspotStatus) {
        activeDiagHotspotState?.let { tv ->
            tv.text = when {
                st.isTransitioning -> "切换中..."
                st.hotspotEnabled -> "已开启"
                else -> "已关闭"
            }
            tv.setTextColor(
                ContextCompat.getColor(
                    this,
                    if (st.hotspotEnabled) R.color.status_green else R.color.text_primary
                )
            )
        }
        activeDiagHotspotSsid?.text =
            if (st.ssid.isNotBlank()) "SSID: ${st.ssid}" else "SSID: 未设置"
        activeDiagNetType?.text = st.networkType.label
        activeDiagSignalVal?.text = "${st.signalBars} / 4 格"
        activeDiagSignalProg?.progress = st.signalBars.coerceIn(0, 4)

        if (st.batteryPercent >= 0) {
            activeDiagBatteryVal?.text = "${st.batteryPercent}%"
            activeDiagBatteryProg?.progress = st.batteryPercent.coerceIn(0, 100)
            activeDiagBatteryLabel?.text = if (st.isCharging) "手机电量 · 充电中" else "手机电量"
        } else {
            activeDiagBatteryVal?.text = "--%"
            activeDiagBatteryProg?.progress = 0
            activeDiagBatteryLabel?.text = "手机电量"
        }

        val accentBlue = ContextCompat.getColor(this, R.color.accent_blue)
        val statusGreen = ContextCompat.getColor(this, R.color.status_green)
        activeDiagHotspotIconBg?.setBackgroundResource(
            if (st.hotspotEnabled) R.drawable.bg_circle_green else R.drawable.bg_circle_blue
        )
        activeDiagHotspotIcon?.let {
            ImageViewCompat.setImageTintList(it, ColorStateList.valueOf(if (st.hotspotEnabled) statusGreen else accentBlue))
        }
        activeDiagHotspotTile?.strokeColor = ContextCompat.getColor(
            this,
            if (st.hotspotEnabled) R.color.hero_card_stroke_connected else R.color.card_stroke
        )
    }

    private fun showDiagnosticsBottomSheet() {
        activeDiagDialog?.dismiss()
        val sheetDialog = BottomSheetDialog(this)
        val sheetView = LayoutInflater.from(this).inflate(R.layout.dialog_diagnostics_sheet, null)
        sheetDialog.setContentView(sheetView)

        val density = resources.displayMetrics.density
        val logsContainer = sheetView.findViewById<View>(R.id.sheetLogsContainer)
        logsContainer.layoutParams = logsContainer.layoutParams.apply {
            height = (resources.displayMetrics.heightPixels * 0.30f).roundToInt()
                .coerceIn((180 * density).roundToInt(), (320 * density).roundToInt())
        }

        activeDiagHotspotTile = sheetView.findViewById(R.id.cardDiagHotspotTile)
        activeDiagHotspotIconBg = sheetView.findViewById(R.id.diagHotspotIconBg)
        activeDiagHotspotIcon = sheetView.findViewById(R.id.ivDiagHotspotIcon)
        activeDiagHotspotState = sheetView.findViewById(R.id.tvDiagHotspotState)
        activeDiagHotspotSsid = sheetView.findViewById(R.id.tvDiagHotspotSsid)
        activeDiagNetType = sheetView.findViewById(R.id.tvDiagNetTypeValue)
        activeDiagSignalVal = sheetView.findViewById(R.id.tvDiagSignalValue)
        activeDiagSignalProg = sheetView.findViewById(R.id.progDiagSignal)
        activeDiagBatteryLabel = sheetView.findViewById(R.id.tvDiagBatteryLabel)
        activeDiagBatteryVal = sheetView.findViewById(R.id.tvDiagBatteryValue)
        activeDiagBatteryProg = sheetView.findViewById(R.id.progDiagBattery)

        val tvDiagMode = sheetView.findViewById<TextView>(R.id.tvDiagModeStatus)
        val tvDiagDesc = sheetView.findViewById<TextView>(R.id.tvDiagHotspotDesc)
        val btnDiagHotspot = sheetView.findViewById<MaterialButton>(R.id.btnDiagToggleHotspotLocal)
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
            updateDiagnosticsRowVisibility()
            Toast.makeText(this, "已关闭开发者模式", Toast.LENGTH_SHORT).show()
            sheetDialog.dismiss()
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

        renderTelemetryIntoDiagnostics(latestStatus)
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
                activeDiagHotspotTile = null
                activeDiagHotspotIconBg = null
                activeDiagHotspotIcon = null
                activeDiagHotspotState = null
                activeDiagHotspotSsid = null
                activeDiagNetType = null
                activeDiagSignalVal = null
                activeDiagSignalProg = null
                activeDiagBatteryLabel = null
                activeDiagBatteryVal = null
                activeDiagBatteryProg = null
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
                updateDiagnosticsRowVisibility()
                ServiceStateHolder.addLog("已开启开发者模式")
                Toast.makeText(this, "已开启开发者模式！请前往 设置 → 诊断 查看调试功能", Toast.LENGTH_LONG).show()
            } else if (iconTapCount >= 2) {
                Toast.makeText(this, "再点击 ${5 - iconTapCount} 次开启开发者模式", Toast.LENGTH_SHORT).show()
            }
        }

        sheetView.findViewById<View>(R.id.btnAboutReplayOnboarding).setOnClickListener {
            sheetDialog.dismiss()
            startActivity(
                Intent(this, OnboardingActivity::class.java).apply {
                    putExtra(OnboardingActivity.EXTRA_REPLAY, true)
                }
            )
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

    private fun showWhitelistPickerDialog(triggerButton: MaterialButton? = null) {
        if (isLoadingWhitelist) return
        isLoadingWhitelist = true
        val origText = triggerButton?.text
        triggerButton?.isEnabled = false
        triggerButton?.text = "读取应用中..."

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
                    Toast.makeText(this@MainActivity, "未读取到可选择的应用列表", Toast.LENGTH_SHORT).show()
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
                    updateFeatureRowSummaries()
                    activeFeatureRefresh?.invoke()
                    BleHotspotService.syncPeerCapabilities()
                    sheetDialog.dismiss()
                    Toast.makeText(this@MainActivity, "已保存 ${current.size} 个白名单应用", Toast.LENGTH_SHORT).show()
                }

                sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
                sheetDialog.behavior.skipCollapsed = true
                sheetDialog.show()
            } finally {
                isLoadingWhitelist = false
                triggerButton?.isEnabled = true
                if (origText != null) triggerButton.text = origText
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
        activeRemoteSsidInfo?.text = when {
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
        val canControl = hotspotController.isHotspotControlAvailable()
        activeDiagHotspotDescView?.text = when {
            !canControl -> "当前运行于基础模式，仅支持基础互联与文件快传"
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

    private fun applyFeatureTileVisual(tileView: View, feature: DeviceFeature, enabled: Boolean) {
        val iconBg = tileView.findViewById<FrameLayout>(R.id.tileIconBg)
        val ivIcon = tileView.findViewById<ImageView>(R.id.ivTileIcon)
        val tvLabel = tileView.findViewById<TextView>(R.id.tvTileLabel)

        ivIcon.setImageResource(feature.iconRes)
        tvLabel.text = feature.label

        if (enabled) {
            iconBg.setBackgroundResource(feature.circleBgRes)
            iconBg.alpha = 1f
            val tint = feature.iconTintRes?.let { ColorStateList.valueOf(ContextCompat.getColor(this, it)) }
            ImageViewCompat.setImageTintList(ivIcon, tint)
            ivIcon.alpha = 1f
            tvLabel.setTextColor(ContextCompat.getColor(this, R.color.text_primary))
            tvLabel.setTypeface(null, android.graphics.Typeface.BOLD)
            tvLabel.alpha = 1f
        } else {
            iconBg.setBackgroundResource(R.drawable.bg_circle_neutral)
            iconBg.alpha = 0.65f
            ImageViewCompat.setImageTintList(
                ivIcon,
                ColorStateList.valueOf(ContextCompat.getColor(this, R.color.status_neutral))
            )
            ivIcon.alpha = 0.65f
            tvLabel.setTextColor(ContextCompat.getColor(this, R.color.text_secondary))
            tvLabel.setTypeface(null, android.graphics.Typeface.NORMAL)
            tvLabel.alpha = 0.6f
        }
    }

    private fun updateConnectedDevicesUi(devices: List<ConnectedPcDevice>) {
        latestConnectedDevices = devices
        val displayedDevices = if (isTutorialDemoDeviceActive) {
            listOf(demoPcDevice) + devices.filterNot { it.address == demoPcDevice.address }
        } else {
            devices
        }
        val count = displayedDevices.size
        val realCount = devices.size
        val activeAddrs = displayedDevices.mapTo(mutableSetOf()) { it.address }
        expandedDeviceAddresses.retainAll(activeAddrs)

        val dash = binding.tabDashboard
        val dev = binding.tabDevices
        val green = ContextCompat.getColor(this, R.color.status_green)
        val neutral = ContextCompat.getColor(this, R.color.status_neutral)

        // Dashboard top connected device card reflects real connected devices
        if (realCount > 0) {
            dash.tvDashDeviceName.text = if (realCount == 1) devices[0].name else "${devices[0].name} 等 $realCount 台设备"
            dash.tvDashDeviceSub.text = "正在协同 · 点击管理多设备"
            dash.tvDashDeviceBadge.text = "已连接"
            dash.tvDashDeviceBadge.setBackgroundResource(R.drawable.bg_pill_green)
            dash.tvDashDeviceBadge.setTextColor(green)
            dash.dashDeviceIconBg.setBackgroundResource(R.drawable.bg_circle_green)
            ImageViewCompat.setImageTintList(dash.ivDashDeviceIcon, ColorStateList.valueOf(green))
            dash.cardCurrentDevice.strokeColor = ContextCompat.getColor(this, R.color.hero_card_stroke_connected)
        } else {
            dash.tvDashDeviceName.text = "暂未连接电脑"
            dash.tvDashDeviceSub.text = "点击查看多设备列表"
            dash.tvDashDeviceBadge.text = "未连接"
            dash.tvDashDeviceBadge.setBackgroundResource(R.drawable.bg_pill_neutral)
            dash.tvDashDeviceBadge.setTextColor(neutral)
            dash.dashDeviceIconBg.setBackgroundResource(R.drawable.bg_circle_neutral)
            ImageViewCompat.setImageTintList(dash.ivDashDeviceIcon, ColorStateList.valueOf(neutral))
            dash.cardCurrentDevice.strokeColor = ContextCompat.getColor(this, R.color.card_stroke)
        }

        // Devices Tab UI
        dev.tvDevicesCountPill.text = "$count 台"
        if (count > 0) {
            dev.tvDevicesCountPill.setBackgroundResource(R.drawable.bg_pill_green)
            dev.tvDevicesCountPill.setTextColor(green)
            dev.tvDevicesSummary.text = "已连接到${count}台设备"
            dev.cardDevicesEmpty.visibility = View.GONE
        } else {
            dev.tvDevicesCountPill.setBackgroundResource(R.drawable.bg_pill_neutral)
            dev.tvDevicesCountPill.setTextColor(neutral)
            dev.tvDevicesSummary.text = "当前暂无已连接的电脑设备"
            dev.cardDevicesEmpty.visibility = View.VISIBLE
        }

        val inflater = LayoutInflater.from(this)
        dev.layoutConnectedDevicesList.removeAllViews()
        val totalFeatures = DeviceFeature.entries.size

        for (pc in displayedDevices) {
            val card = inflater.inflate(R.layout.item_connected_device_card, dev.layoutConnectedDevicesList, false)
            val rowHeader = card.findViewById<View>(R.id.rowDeviceHeader)
            val tvName = card.findViewById<TextView>(R.id.tvDeviceName)
            val tvSub = card.findViewById<TextView>(R.id.tvDeviceSub)
            val ivChevron = card.findViewById<ImageView>(R.id.ivDeviceExpandChevron)
            val panel = card.findViewById<View>(R.id.layoutDeviceFeaturesPanel)
            val rowTop = card.findViewById<LinearLayout>(R.id.rowFeaturesTop)
            val rowBottom = card.findViewById<LinearLayout>(R.id.rowFeaturesBottom)

            tvName.text = pc.name
            var isExpanded = expandedDeviceAddresses.contains(pc.address)

            fun refreshDeviceSub() {
                val enabledCount = DeviceFeaturePrefs.enabledCount(this, pc.address)
                tvSub.text = "已开启 $enabledCount/$totalFeatures 项功能"
            }

            refreshDeviceSub()
            panel.visibility = if (isExpanded) View.VISIBLE else View.GONE
            ivChevron.rotation = if (isExpanded) 270f else 90f

            // Populate Android 10 Quick Settings 4x2 feature tiles
            DeviceFeature.entries.forEachIndexed { idx, feature ->
                val parentRow = if (idx < 4) rowTop else rowBottom
                val tile = inflater.inflate(R.layout.item_device_feature_tile, parentRow, false)
                val initialEnabled = DeviceFeaturePrefs.isEnabled(this, pc.address, feature)
                applyFeatureTileVisual(tile, feature, initialEnabled)

                tile.setOnClickListener {
                    val nextEnabled = DeviceFeaturePrefs.toggle(this, pc.address, feature)
                    applyFeatureTileVisual(tile, feature, nextEnabled)
                    tile.animate().scaleX(0.9f).scaleY(0.9f).setDuration(70L).withEndAction {
                        tile.animate().scaleX(1f).scaleY(1f).setDuration(110L).start()
                    }.start()
                    refreshDeviceSub()
                    if (pc.address != demoPcDevice.address) {
                        BleHotspotService.syncDeviceFeatures(pc.address)
                        val action = if (nextEnabled) "开启" else "关闭"
                        ServiceStateHolder.addLog("已为 ${pc.name} ${action}「${feature.label}」")
                    }
                }

                parentRow.addView(tile)
            }

            rowHeader.setOnClickListener {
                isExpanded = !isExpanded
                if (isExpanded) {
                    expandedDeviceAddresses.add(pc.address)
                } else {
                    expandedDeviceAddresses.remove(pc.address)
                }
                panel.visibility = if (isExpanded) View.VISIBLE else View.GONE
                ivChevron.animate().rotation(if (isExpanded) 270f else 90f).setDuration(160L).start()
                refreshDeviceSub()
            }

            dev.layoutConnectedDevicesList.addView(card)
        }
    }

    private fun startInteractiveTutorial() {
        if (isTutorialActive) return
        isTutorialActive = true
        backToHomeCallback.isEnabled = true

        val overlay = CoachmarkOverlayView(this).also {
            coachmarkOverlay = it
            binding.mainWindowRoot.addView(
                it,
                FrameLayout.LayoutParams(
                    FrameLayout.LayoutParams.MATCH_PARENT,
                    FrameLayout.LayoutParams.MATCH_PARENT
                )
            )
        }
        showTutorialStep1(overlay)
    }

    private fun resolveTargetRectInOverlay(targetView: View, clipParent: View? = null): RectF? {
        val overlay = coachmarkOverlay ?: return null
        if (!targetView.isShown || targetView.width == 0 || targetView.height == 0) return null

        val targetLoc = IntArray(2)
        val overlayLoc = IntArray(2)
        targetView.getLocationInWindow(targetLoc)
        overlay.getLocationInWindow(overlayLoc)

        val rect = RectF(
            (targetLoc[0] - overlayLoc[0]).toFloat(),
            (targetLoc[1] - overlayLoc[1]).toFloat(),
            (targetLoc[0] - overlayLoc[0] + targetView.width).toFloat(),
            (targetLoc[1] - overlayLoc[1] + targetView.height).toFloat()
        )

        if (clipParent != null && clipParent.isShown && clipParent.width > 0 && clipParent.height > 0) {
            val clipLoc = IntArray(2)
            clipParent.getLocationInWindow(clipLoc)
            val clipRect = RectF(
                (clipLoc[0] - overlayLoc[0]).toFloat(),
                (clipLoc[1] - overlayLoc[1]).toFloat(),
                (clipLoc[0] - overlayLoc[0] + clipParent.width).toFloat(),
                (clipLoc[1] - overlayLoc[1] + clipParent.height).toFloat()
            )
            rect.intersect(clipRect)
        }
        return if (rect.width() > 0f && rect.height() > 0f) rect else null
    }

    private fun showTutorialStep1(overlay: CoachmarkOverlayView) {
        if (!isTutorialActive) return
        binding.bottomNav.selectedItemId = R.id.nav_home
        binding.tabDashboard.scrollDashboard.scrollTo(0, 0)
        binding.tabDashboard.cardHeroBle.postDelayed({
            if (!isTutorialActive) return@postDelayed
            val rect = resolveTargetRectInOverlay(
                binding.tabDashboard.cardHeroBle,
                binding.tabDashboard.scrollDashboard
            )
            overlay.showStep(
                targetRect = rect,
                stepBadge = "1 / 4",
                title = "第一部分：蓝牙协同开关",
                body = "这是本应用的主开关，开启后电脑端即可扫描到此设备；在首次配对后后续自动连接",
                actionLabel = "下一步",
                onNext = { showTutorialStep2(overlay) },
                onSkip = { skipInteractiveTutorial() }
            )
        }, 180L)
    }

    private fun showTutorialStep2(overlay: CoachmarkOverlayView) {
        if (!isTutorialActive) return
        val scroll = binding.tabDashboard.scrollDashboard
        val child = scroll.getChildAt(0)
        val maxScroll = if (child != null) (child.height - scroll.height).coerceAtLeast(0) else 0
        scroll.smoothScrollTo(0, maxScroll)
        scroll.postDelayed({
            if (!isTutorialActive) return@postDelayed
            val rect = resolveTargetRectInOverlay(binding.tabDashboard.cardFeatureHub, scroll)
            overlay.showStep(
                targetRect = rect,
                stepBadge = "2 / 4",
                title = "第二部分：跨端协同功能",
                body = "这是本应用的主要功能，点击每一项可查看介绍与对应设置",
                actionLabel = "下一步",
                onNext = { showTutorialStep3(overlay) },
                onSkip = { skipInteractiveTutorial() }
            )
        }, 420L)
    }

    private fun showTutorialStep3(overlay: CoachmarkOverlayView) {
        if (!isTutorialActive) return
        isTutorialDemoDeviceActive = true
        expandedDeviceAddresses.add(demoPcDevice.address)
        updateConnectedDevicesUi(latestConnectedDevices)
        binding.bottomNav.selectedItemId = R.id.nav_devices

        val scroll = binding.tabDevices.scrollDevices
        scroll.postDelayed({
            if (!isTutorialActive) return@postDelayed
            val demoCard = binding.tabDevices.layoutConnectedDevicesList.getChildAt(0)
            if (demoCard != null) {
                val targetY = (demoCard.top - (12 * resources.displayMetrics.density).roundToInt()).coerceAtLeast(0)
                scroll.smoothScrollTo(0, targetY)
            }
            scroll.postDelayed({
                if (!isTutorialActive) return@postDelayed
                val card = binding.tabDevices.layoutConnectedDevicesList.getChildAt(0)
                val rect = if (card != null) resolveTargetRectInOverlay(card, scroll) else null
                overlay.showStep(
                    targetRect = rect,
                    stepBadge = "3 / 4",
                    title = "第三部分：多设备管理",
                    body = "在此处可以配置每台设备的功能可用性，按下功能对应的按钮可切换开启或关闭状态；若连接到了多台电脑，这些设置通常很有用\n若您开启了多台设备的同一功能，应用将会在推送时询问目标设备",
                    actionLabel = "下一步",
                    onNext = { showTutorialStep4(overlay) },
                    onSkip = { skipInteractiveTutorial() }
                )
            }, 300L)
        }, 220L)
    }

    private fun showTutorialStep4(overlay: CoachmarkOverlayView) {
        if (!isTutorialActive) return
        cleanupTutorialDemoDevice()
        binding.bottomNav.selectedItemId = R.id.nav_settings
        val scroll = binding.tabSettings.scrollSettings
        scroll.scrollTo(0, 0)
        scroll.postDelayed({
            if (!isTutorialActive) return@postDelayed
            val rect = resolveTargetRectInOverlay(binding.tabSettings.layoutSettingsContent, scroll)
            overlay.showStep(
                targetRect = rect,
                stepBadge = "4 / 4",
                title = "第四部分：设置页面",
                body = "在此处可以检查权限以及针对应用做其他设置",
                actionLabel = "完成",
                onNext = { showTutorialCompletionStep(overlay) },
                onSkip = { skipInteractiveTutorial() }
            )
        }, 220L)
    }

    private fun showTutorialCompletionStep(overlay: CoachmarkOverlayView) {
        if (!isTutorialActive) return
        binding.bottomNav.selectedItemId = R.id.nav_home
        binding.tabDashboard.scrollDashboard.scrollTo(0, 0)
        binding.mainWindowRoot.postDelayed({
            if (!isTutorialActive) return@postDelayed
            overlay.showStep(
                targetRect = null,
                stepBadge = null,
                title = "恭喜！您已完成新手教学",
                body = "您随时可在关于页面重新观看引导",
                actionLabel = "开始使用",
                isCompletion = true,
                onNext = { finishInteractiveTutorial() },
                onSkip = { finishInteractiveTutorial() }
            )
        }, 200L)
    }

    private fun cleanupTutorialDemoDevice() {
        if (isTutorialDemoDeviceActive) {
            isTutorialDemoDeviceActive = false
            expandedDeviceAddresses.remove(demoPcDevice.address)
            updateConnectedDevicesUi(latestConnectedDevices)
        }
    }

    private fun markTutorialCompleted() {
        getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putBoolean(OnboardingActivity.KEY_TUTORIAL_COMPLETED, true)
            .apply()
    }

    private fun skipInteractiveTutorial() {
        if (!isTutorialActive) return
        isTutorialActive = false
        markTutorialCompleted()
        cleanupTutorialDemoDevice()
        backToHomeCallback.isEnabled = currentTabId != R.id.nav_home
        val overlay = coachmarkOverlay
        coachmarkOverlay = null
        overlay?.dismiss {
            binding.mainWindowRoot.removeView(overlay)
        }
        showAnchoredSnackbar("已跳过引导，您随时可在设置中的关于页面再次观看演示")
    }

    private fun finishInteractiveTutorial() {
        if (!isTutorialActive) return
        isTutorialActive = false
        markTutorialCompleted()
        cleanupTutorialDemoDevice()
        backToHomeCallback.isEnabled = currentTabId != R.id.nav_home
        val overlay = coachmarkOverlay
        coachmarkOverlay = null
        overlay?.dismiss {
            binding.mainWindowRoot.removeView(overlay)
        }
    }

    private fun observeState() {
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
            ServiceStateHolder.connectedDevices.collect { devices ->
                updateConnectedDevicesUi(devices)
                updateFeatureRowSummaries()
                activeFeatureRefresh?.invoke()
            }
        }

        lifecycleScope.launch {
            ServiceStateHolder.isFindingPhone.collect {
                updateFeatureRowSummaries()
                activeFeatureRefresh?.invoke()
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
                updateFeatureRowSummaries()
                activeFeatureRefresh?.invoke()
            }
        }

        lifecycleScope.launch {
            val monitorFlow = localMonitor?.status ?: ServiceStateHolder.status
            combine(ServiceStateHolder.isRunning, ServiceStateHolder.status, monitorFlow) { running, svcSt, locSt ->
                if (running) svcSt else locSt
            }.collect { st ->
                latestStatus = st
                latestHotspotEnabled = st.hotspotEnabled
                latestHotspotTransitioning = st.isTransitioning
                updateLocalHotspotControls(st.hotspotEnabled, st.isTransitioning)
                renderTelemetryIntoDiagnostics(st)
                updateFeatureRowSummaries()
                activeFeatureRefresh?.invoke()
            }
        }

        lifecycleScope.launch {
            ServiceStateHolder.transferState.collect { st ->
                latestTransferState = st
                val dash = binding.tabDashboard
                if (!st.active) {
                    dash.layoutDashTransferProgress.visibility = View.GONE
                } else {
                    dash.layoutDashTransferProgress.visibility = View.VISIBLE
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
                updateFeatureRowSummaries()
                activeFeatureRefresh?.invoke()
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
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) {
                list.add(Manifest.permission.ACCESS_FINE_LOCATION)
            }
        } else {
            list.add(Manifest.permission.ACCESS_FINE_LOCATION)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            list.add(Manifest.permission.POST_NOTIFICATIONS)
            list.add(Manifest.permission.NEARBY_WIFI_DEVICES)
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
            updateConnectedDevicesUi(latestConnectedDevices)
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
        dash.layoutPermWarning.visibility = if (hasMissingPerms) View.VISIBLE else View.GONE
        if (hasMissingPerms) {
            dash.tvPermWarning.text = "缺少 ${missingPerms.size} 项核心运行权限（蓝牙 / 电话 / 通知）"
        }
        dash.layoutBatteryWarning.visibility = if (hasBatteryWarning) View.VISIBLE else View.GONE
        dash.cardAuthWarning.visibility = if (hasMissingPerms || hasBatteryWarning) View.VISIBLE else View.GONE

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
            "已设为无限制"
        } else {
            "受系统省电策略限制，息屏后可能断连"
        }
        settingsUi.btnBatteryOptimization.text = if (batteryIgnored) "已无限制" else "去设置"

        val shizukuRunning = hotspotController.isShizukuAvailable()
        val shizukuGranted = hotspotController.isShizukuGranted()
        val isRootOk = rootAvailable == true
        val mode = hotspotController.mode

        val (statusText, statusColorRes, pillBgRes, privDetailText) = when (mode) {
            HotspotMode.BASIC -> Quad(
                "基础模式",
                R.color.status_neutral,
                R.drawable.bg_pill_neutral,
                "已手动选择基础模式，电脑端不可开关热点"
            )
            HotspotMode.SHIZUKU -> when {
                shizukuGranted -> Quad("Shizuku 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Shizuku 已授权，支持远程开关手机热点")
                shizukuRunning -> Quad("Shizuku 待授权", R.color.status_amber, R.drawable.bg_pill_amber, "检测到 Shizuku 运行中，点击右侧按钮完成授权；未授权时以基础模式运行")
                else -> Quad("基础模式", R.color.status_neutral, R.drawable.bg_pill_neutral, "Shizuku 未启动，当前以基础模式运行，热点开关不可用")
            }
            HotspotMode.ROOT -> when (rootAvailable) {
                null -> Quad("检测 Root 中...", R.color.status_amber, R.drawable.bg_pill_amber, "正在检测 Root 特权通道...")
                true -> Quad("Root 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Root 已授权，支持远程开关手机热点")
                false -> Quad("基础模式", R.color.status_neutral, R.drawable.bg_pill_neutral, "未检测到 Root 权限，当前以基础模式运行")
            }
            HotspotMode.AUTO -> when {
                shizukuGranted -> Quad("Shizuku 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Shizuku 已授权，支持远程开关手机热点")
                isRootOk -> Quad("Root 已就绪", R.color.status_green, R.drawable.bg_pill_green, "Root 已授权，支持远程开关手机热点")
                rootAvailable == null -> Quad("检测环境中...", R.color.status_amber, R.drawable.bg_pill_amber, "正在检测 Shizuku / Root 特权状态...")
                shizukuRunning -> Quad("待授权 Shizuku", R.color.status_amber, R.drawable.bg_pill_amber, "Shizuku 已运行但尚未授权，当前以基础模式运行")
                else -> Quad("基础模式", R.color.status_neutral, R.drawable.bg_pill_neutral, "未启动 Shizuku/Root，当前以基础模式运行")
            }
        }

        val color = ContextCompat.getColor(this, statusColorRes)
        activeRemoteModeStatus?.let { v ->
            v.text = statusText
            v.setTextColor(color)
            v.setBackgroundResource(pillBgRes)
        }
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
