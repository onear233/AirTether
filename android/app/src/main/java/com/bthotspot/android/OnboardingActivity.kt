package com.bthotspot.android

import android.Manifest
import android.animation.ValueAnimator
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.view.animation.OvershootInterpolator
import android.view.animation.PathInterpolator
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.interpolator.view.animation.FastOutSlowInInterpolator
import androidx.recyclerview.widget.RecyclerView
import androidx.viewpager2.widget.ViewPager2
import com.bthotspot.android.hotspot.HotspotController
import com.bthotspot.android.hotspot.HotspotMode
import com.bthotspot.android.notification.NotificationMirrorPrefs
import com.google.android.material.button.MaterialButton
import com.google.android.material.card.MaterialCardView
import rikka.shizuku.Shizuku
import kotlin.math.abs
import kotlin.math.roundToInt

class OnboardingActivity : AppCompatActivity() {

    companion object {
        const val PREFS_NAME = "bt_hotspot_prefs"
        const val KEY_ONBOARDING_COMPLETED = "onboarding_completed"
        const val KEY_TUTORIAL_COMPLETED = "app_tutorial_completed"
        const val EXTRA_REPLAY = "extra_replay_onboarding"
        const val EXTRA_START_TUTORIAL = "extra_start_tutorial"
        private const val PAGE_COUNT = 5
    }

    private lateinit var hotspotController: HotspotController
    private lateinit var vpOnboarding: ViewPager2
    private lateinit var layoutIndicatorDots: LinearLayout
    private lateinit var tvStepLabel: TextView
    private lateinit var btnBack: MaterialButton
    private lateinit var btnNext: MaterialButton

    private val dotViews = mutableListOf<View>()
    private val pageHolders = HashMap<Int, View>()
    private val emphasizedDecelerate = PathInterpolator(0.05f, 0.7f, 0.1f, 1.0f)
    private var currentPosition = 0
    private var lastAnimatedPosition = -1
    private var hasAnimatedInitialWelcome = false
    private var isReplay = false

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        refreshAllDynamicPages()
    }

    private val shizukuPermissionListener = Shizuku.OnRequestPermissionResultListener { _, grantResult ->
        if (grantResult == PackageManager.PERMISSION_GRANTED) {
            Toast.makeText(this, "Shizuku 权限已授予", Toast.LENGTH_SHORT).show()
        }
        refreshAllDynamicPages()
    }

    private val shizukuBinderListener = Shizuku.OnBinderReceivedListener {
        refreshAllDynamicPages()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setupImmersiveBars()
        setContentView(R.layout.activity_onboarding)

        isReplay = intent.getBooleanExtra(EXTRA_REPLAY, false)
        hotspotController = HotspotController(this)

        vpOnboarding = findViewById(R.id.vpOnboarding)
        layoutIndicatorDots = findViewById(R.id.layoutIndicatorDots)
        tvStepLabel = findViewById(R.id.tvOnbStepLabel)
        btnBack = findViewById(R.id.btnOnbBack)
        btnNext = findViewById(R.id.btnOnbNext)

        applyInsets()
        buildIndicatorDots()
        setupViewPager()
        setupNavigationButtons()

        Shizuku.addRequestPermissionResultListener(shizukuPermissionListener)
        Shizuku.addBinderReceivedListenerSticky(shizukuBinderListener)

        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                if (vpOnboarding.currentItem > 0) {
                    vpOnboarding.setCurrentItem(vpOnboarding.currentItem - 1, true)
                } else if (isReplay) {
                    finish()
                } else {
                    isEnabled = false
                    onBackPressedDispatcher.onBackPressed()
                }
            }
        })
    }

    override fun onResume() {
        super.onResume()
        refreshAllDynamicPages()
    }

    override fun onDestroy() {
        Shizuku.removeRequestPermissionResultListener(shizukuPermissionListener)
        Shizuku.removeBinderReceivedListener(shizukuBinderListener)
        super.onDestroy()
    }

    @Suppress("DEPRECATION")
    private fun setupImmersiveBars() {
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

    private fun applyInsets() {
        val density = resources.displayMetrics.density
        val topBase = (18 * density).roundToInt()
        val bottomBase = (20 * density).roundToInt()
        val sidePad = (24 * density).roundToInt()

        val root = findViewById<View>(R.id.onbRoot)
        val topBar = findViewById<View>(R.id.onbTopBar)
        val bottomBar = findViewById<View>(R.id.onbBottomBar)

        ViewCompat.setOnApplyWindowInsetsListener(root) { v, insets ->
            val bars = insets.getInsets(
                WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout()
            )
            v.setPadding(bars.left, 0, bars.right, 0)
            topBar.setPadding(sidePad, bars.top + topBase, sidePad, (10 * density).roundToInt())
            bottomBar.setPadding(sidePad, (12 * density).roundToInt(), sidePad, bars.bottom + bottomBase)
            insets
        }
    }

    private fun buildIndicatorDots() {
        val density = resources.displayMetrics.density
        val dotHeight = (8 * density).roundToInt()
        val dotMargin = (6 * density).roundToInt()
        layoutIndicatorDots.removeAllViews()
        dotViews.clear()

        for (i in 0 until PAGE_COUNT) {
            val dot = View(this)
            val widthPx = if (i == 0) (28 * density).roundToInt() else dotHeight
            dot.layoutParams = LinearLayout.LayoutParams(widthPx, dotHeight).apply {
                if (i < PAGE_COUNT - 1) marginEnd = dotMargin
            }
            dot.background = GradientDrawable().apply {
                shape = GradientDrawable.RECTANGLE
                cornerRadius = 999f
                setColor(
                    ContextCompat.getColor(
                        this@OnboardingActivity,
                        if (i == 0) R.color.md_theme_primary else R.color.md_theme_outlineVariant
                    )
                )
            }
            layoutIndicatorDots.addView(dot)
            dotViews.add(dot)
        }
    }

    private fun animateIndicatorDots(activeIndex: Int) {
        val density = resources.displayMetrics.density
        val activeW = (28 * density).roundToInt()
        val inactiveW = (8 * density).roundToInt()
        val activeColor = ContextCompat.getColor(this, R.color.md_theme_primary)
        val inactiveColor = ContextCompat.getColor(this, R.color.md_theme_outlineVariant)
        val interpolator = FastOutSlowInInterpolator()

        dotViews.forEachIndexed { idx, dot ->
            val targetW = if (idx == activeIndex) activeW else inactiveW
            val startW = dot.layoutParams.width
            if (startW != targetW) {
                ValueAnimator.ofInt(startW, targetW).apply {
                    duration = 280L
                    this.interpolator = interpolator
                    addUpdateListener { anim ->
                        val lp = dot.layoutParams
                        lp.width = anim.animatedValue as Int
                        dot.layoutParams = lp
                    }
                    start()
                }
            }
            (dot.background as? GradientDrawable)?.setColor(if (idx == activeIndex) activeColor else inactiveColor)
        }
    }

    private fun setupViewPager() {
        vpOnboarding.adapter = OnboardingPagerAdapter()
        vpOnboarding.offscreenPageLimit = PAGE_COUNT
        (vpOnboarding.getChildAt(0) as? ViewGroup)?.apply {
            clipChildren = false
            clipToPadding = false
        }
        vpOnboarding.setPageTransformer { page, position ->
            val absPos = abs(position)
            page.alpha = (1f - absPos * 0.30f).coerceIn(0.60f, 1f)
            page.scaleX = 1f
            page.scaleY = 1f
            page.translationX = 0f
        }

        vpOnboarding.registerOnPageChangeCallback(object : ViewPager2.OnPageChangeCallback() {
            override fun onPageSelected(position: Int) {
                val isSameInitial = position == 0 && lastAnimatedPosition == 0 && hasAnimatedInitialWelcome
                val fromRight = lastAnimatedPosition < 0 || position >= lastAnimatedPosition
                currentPosition = position
                lastAnimatedPosition = position
                animateIndicatorDots(position)
                tvStepLabel.text = "${position + 1} / $PAGE_COUNT"
                btnBack.visibility = if (position == 0) View.INVISIBLE else View.VISIBLE
                btnNext.text = when (position) {
                    0 -> "开始配置"
                    PAGE_COUNT - 1 -> "进入 AirTether"
                    else -> "下一步"
                }
                if (position < PAGE_COUNT - 1) {
                    if (!isSameInitial) {
                        animatePageStaggeredEntrance(position, fromRight)
                    }
                } else {
                    animatePageHero(position)
                }
                refreshAllDynamicPages()
            }
        })
    }

    private fun animatePageStaggeredEntrance(position: Int, fromRight: Boolean) {
        if (position < 0 || position >= PAGE_COUNT - 1) return
        val pageView = pageHolders[position] ?: return
        val container = ((pageView as? ViewGroup)?.getChildAt(0) as? ViewGroup) ?: return
        container.clipChildren = false
        container.clipToPadding = false
        val offsetPx = (if (fromRight) 64f else -48f) * resources.displayMetrics.density

        var visibleIndex = 0
        for (i in 0 until container.childCount) {
            val child = container.getChildAt(i)
            if (child.visibility != View.VISIBLE) continue
            child.animate().cancel()
            child.translationX = offsetPx
            child.alpha = 0f
            val delay = (visibleIndex * 42L).coerceAtMost(260L)
            child.animate()
                .translationX(0f)
                .alpha(1f)
                .setStartDelay(delay)
                .setDuration(380L)
                .setInterpolator(emphasizedDecelerate)
                .withLayer()
                .start()
            visibleIndex++
        }
    }

    private fun resetPageChildrenTransform(pageView: View) {
        val container = ((pageView as? ViewGroup)?.getChildAt(0) as? ViewGroup) ?: return
        for (i in 0 until container.childCount) {
            val child = container.getChildAt(i)
            child.animate().cancel()
            child.translationX = 0f
            child.alpha = 1f
        }
    }

    private fun animatePageHero(position: Int) {
        val pageView = pageHolders[position] ?: return
        val hero = when (position) {
            0 -> pageView.findViewById<View>(R.id.heroWelcomeEmblem)
            4 -> pageView.findViewById<View>(R.id.heroDoneEmblem)
            else -> null
        } ?: return

        hero.animate().cancel()
        hero.scaleX = 0.82f
        hero.scaleY = 0.82f
        hero.alpha = 0.6f
        hero.animate()
            .scaleX(1f)
            .scaleY(1f)
            .alpha(1f)
            .setDuration(420L)
            .setInterpolator(OvershootInterpolator(1.35f))
            .start()
    }

    private fun setupNavigationButtons() {
        btnBack.setOnClickListener {
            val prev = vpOnboarding.currentItem - 1
            if (prev >= 0) vpOnboarding.setCurrentItem(prev, true)
        }

        btnNext.setOnClickListener {
            val next = vpOnboarding.currentItem + 1
            if (next < PAGE_COUNT) {
                vpOnboarding.setCurrentItem(next, true)
            } else {
                completeOnboarding()
            }
        }
    }

    private fun completeOnboarding() {
        getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putBoolean(KEY_ONBOARDING_COMPLETED, true)
            .apply()

        val intent = Intent(this, MainActivity::class.java).apply {
            putExtra(EXTRA_START_TUTORIAL, true)
            if (isReplay) {
                addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            }
        }
        startActivity(intent)
        finish()
        @Suppress("DEPRECATION")
        overridePendingTransition(android.R.anim.fade_in, android.R.anim.fade_out)
    }

    private fun bluetoothPermissions(): Array<String> {
        return when {
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU -> arrayOf(
                Manifest.permission.BLUETOOTH_ADVERTISE,
                Manifest.permission.BLUETOOTH_CONNECT,
                Manifest.permission.BLUETOOTH_SCAN,
                Manifest.permission.NEARBY_WIFI_DEVICES
            )
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.S -> arrayOf(
                Manifest.permission.BLUETOOTH_ADVERTISE,
                Manifest.permission.BLUETOOTH_CONNECT,
                Manifest.permission.BLUETOOTH_SCAN,
                Manifest.permission.ACCESS_FINE_LOCATION
            )
            else -> arrayOf(Manifest.permission.ACCESS_FINE_LOCATION)
        }
    }

    private fun hasBluetoothPermissions(): Boolean {
        return bluetoothPermissions().all {
            ContextCompat.checkSelfPermission(this, it) == PackageManager.PERMISSION_GRANTED
        }
    }

    private fun hasBatteryOptIgnored(): Boolean {
        val pm = getSystemService(PowerManager::class.java)
        return pm != null && pm.isIgnoringBatteryOptimizations(packageName)
    }

    private fun phonePermissions(): Array<String> {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            arrayOf(
                Manifest.permission.READ_PHONE_STATE,
                Manifest.permission.READ_CALL_LOG,
                Manifest.permission.ANSWER_PHONE_CALLS
            )
        } else {
            arrayOf(
                Manifest.permission.READ_PHONE_STATE,
                Manifest.permission.READ_CALL_LOG
            )
        }
    }

    private fun hasPhonePermissions(): Boolean {
        return ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.READ_PHONE_STATE
        ) == PackageManager.PERMISSION_GRANTED
    }

    private fun hasPostNotifPermission(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.POST_NOTIFICATIONS
            ) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun openBatterySettings() {
        if (hasBatteryOptIgnored()) {
            Toast.makeText(this, "电池优化已设为无限制", Toast.LENGTH_SHORT).show()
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

    private fun refreshAllDynamicPages() {
        pageHolders[1]?.let { bindModePage(it) }
        pageHolders[2]?.let { bindRequiredPermsPage(it) }
        pageHolders[3]?.let { bindOptionalPermsPage(it) }
    }

    private fun bindModePage(root: View) {
        val currentMode = hotspotController.mode
        val cards = listOf(
            Triple(HotspotMode.AUTO, root.findViewById<MaterialCardView>(R.id.cardOnbModeAuto), root.findViewById<View>(R.id.checkOnbModeAuto)),
            Triple(HotspotMode.SHIZUKU, root.findViewById<MaterialCardView>(R.id.cardOnbModeShizuku), root.findViewById<View>(R.id.checkOnbModeShizuku)),
            Triple(HotspotMode.ROOT, root.findViewById<MaterialCardView>(R.id.cardOnbModeRoot), root.findViewById<View>(R.id.checkOnbModeRoot)),
            Triple(HotspotMode.BASIC, root.findViewById<MaterialCardView>(R.id.cardOnbModeBasic), root.findViewById<View>(R.id.checkOnbModeBasic))
        )

        val selectedStroke = ContextCompat.getColor(this, R.color.md_theme_primary)
        val normalStroke = ContextCompat.getColor(this, R.color.card_stroke)
        val selectedBg = ContextCompat.getColor(this, R.color.hero_card_bg)
        val normalBg = ContextCompat.getColor(this, R.color.card_bg)

        for ((mode, card, check) in cards) {
            val isSelected = mode == currentMode
            card.strokeColor = if (isSelected) selectedStroke else normalStroke
            card.setCardBackgroundColor(if (isSelected) selectedBg else normalBg)
            if (isSelected) {
                if (check.visibility != View.VISIBLE) {
                    check.visibility = View.VISIBLE
                    check.scaleX = 0.4f
                    check.scaleY = 0.4f
                    check.animate()
                        .scaleX(1f)
                        .scaleY(1f)
                        .setDuration(260L)
                        .setInterpolator(OvershootInterpolator(1.8f))
                        .start()
                }
            } else {
                check.visibility = View.INVISIBLE
            }
            card.setOnClickListener {
                if (hotspotController.mode != mode) {
                    hotspotController.mode = mode
                    bindModePage(root)
                }
            }
        }
    }

    private fun bindRequiredPermsPage(root: View) {
        val btOk = hasBluetoothPermissions()
        val batOk = hasBatteryOptIgnored()

        val tvBtPill = root.findViewById<TextView>(R.id.tvOnbBtPill)
        val btnBt = root.findViewById<MaterialButton>(R.id.btnOnbGrantBt)
        tvBtPill.text = if (btOk) "已授权" else "待授权"
        tvBtPill.setBackgroundResource(if (btOk) R.drawable.bg_pill_green else R.drawable.bg_pill_amber)
        tvBtPill.setTextColor(ContextCompat.getColor(this, if (btOk) R.color.status_green else R.color.status_amber))
        btnBt.text = if (btOk) "蓝牙权限已就绪" else "授予蓝牙权限"
        btnBt.isEnabled = !btOk
        btnBt.setOnClickListener {
            permissionLauncher.launch(bluetoothPermissions())
        }

        val tvBatPill = root.findViewById<TextView>(R.id.tvOnbBatPill)
        val btnBat = root.findViewById<MaterialButton>(R.id.btnOnbGrantBat)
        tvBatPill.text = if (batOk) "无限制" else "待设置"
        tvBatPill.setBackgroundResource(if (batOk) R.drawable.bg_pill_green else R.drawable.bg_pill_amber)
        tvBatPill.setTextColor(ContextCompat.getColor(this, if (batOk) R.color.status_green else R.color.status_amber))
        btnBat.text = if (batOk) "已设为无限制" else "前往电池优化设置"
        btnBat.isEnabled = !batOk
        btnBat.setOnClickListener {
            openBatterySettings()
        }
    }

    private fun bindOptionalPermsPage(root: View) {
        val notifAccessOk = NotificationMirrorPrefs.hasNotificationAccess(this)
        val btnNotifAccess = root.findViewById<MaterialButton>(R.id.btnOnbGrantNotifAccess)
        btnNotifAccess.text = if (notifAccessOk) "已授权" else "去授权"
        btnNotifAccess.isEnabled = !notifAccessOk
        btnNotifAccess.setOnClickListener {
            runCatching { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
        }

        val phoneOk = hasPhonePermissions()
        val btnPhone = root.findViewById<MaterialButton>(R.id.btnOnbGrantPhone)
        btnPhone.text = if (phoneOk) "已授权" else "去授权"
        btnPhone.isEnabled = !phoneOk
        btnPhone.setOnClickListener {
            permissionLauncher.launch(phonePermissions())
        }

        val postNotifOk = hasPostNotifPermission()
        val btnPostNotif = root.findViewById<MaterialButton>(R.id.btnOnbGrantPostNotif)
        btnPostNotif.text = if (postNotifOk) "已授权" else "去授权"
        btnPostNotif.isEnabled = !postNotifOk
        btnPostNotif.setOnClickListener {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                permissionLauncher.launch(arrayOf(Manifest.permission.POST_NOTIFICATIONS))
            }
        }

        val shizukuRunning = hotspotController.isShizukuAvailable()
        val shizukuGranted = hotspotController.isShizukuGranted()
        val tvShizukuSub = root.findViewById<TextView>(R.id.tvOnbShizukuSub)
        val btnShizuku = root.findViewById<MaterialButton>(R.id.btnOnbGrantShizuku)
        when {
            shizukuGranted -> {
                tvShizukuSub.text = "Shizuku 已授权就绪，可在电脑上远程开关热点"
                btnShizuku.text = "已授权"
                btnShizuku.isEnabled = false
            }
            shizukuRunning -> {
                tvShizukuSub.text = "检测到 Shizuku 正在运行，点击右侧按钮完成授权"
                btnShizuku.text = "授权"
                btnShizuku.isEnabled = true
            }
            else -> {
                tvShizukuSub.text = "Shizuku 未运行，可跳过并以基础模式互联"
                btnShizuku.text = "未运行"
                btnShizuku.isEnabled = true
            }
        }
        btnShizuku.setOnClickListener {
            if (!hotspotController.isShizukuAvailable()) {
                Toast.makeText(this, "请先启动 Shizuku 服务后再授权", Toast.LENGTH_SHORT).show()
            } else if (!hotspotController.isShizukuGranted()) {
                Shizuku.requestPermission(101)
            }
        }
    }

    private inner class OnboardingPagerAdapter : RecyclerView.Adapter<OnboardingPagerAdapter.PageVH>() {

        private val layouts = intArrayOf(
            R.layout.item_onboarding_welcome,
            R.layout.item_onboarding_mode,
            R.layout.item_onboarding_required_perms,
            R.layout.item_onboarding_optional_perms,
            R.layout.item_onboarding_done
        )

        override fun getItemCount(): Int = layouts.size

        override fun getItemViewType(position: Int): Int = position

        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): PageVH {
            val view = LayoutInflater.from(parent.context).inflate(layouts[viewType], parent, false)
            return PageVH(view)
        }

        override fun onBindViewHolder(holder: PageVH, position: Int) {
            pageHolders[position] = holder.itemView
            when (position) {
                0 -> if (!hasAnimatedInitialWelcome) {
                    hasAnimatedInitialWelcome = true
                    lastAnimatedPosition = 0
                    holder.itemView.post { animatePageStaggeredEntrance(0, fromRight = true) }
                }
                1 -> bindModePage(holder.itemView)
                2 -> bindRequiredPermsPage(holder.itemView)
                3 -> bindOptionalPermsPage(holder.itemView)
            }
        }

        override fun onViewRecycled(holder: PageVH) {
            super.onViewRecycled(holder)
            resetPageChildrenTransform(holder.itemView)
            pageHolders.entries.removeAll { it.value === holder.itemView }
        }

        inner class PageVH(itemView: View) : RecyclerView.ViewHolder(itemView)
    }
}
