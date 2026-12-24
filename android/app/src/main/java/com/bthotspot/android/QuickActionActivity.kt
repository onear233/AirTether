package com.bthotspot.android

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.view.LayoutInflater
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import com.bthotspot.android.ble.BleHotspotService
import com.bthotspot.android.ble.ServiceStateHolder
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.button.MaterialButton

/**
 * Lightweight translucent Activity backing notification bar action buttons
 * and the Android Quick Settings Control Center tile.
 * Because Android 10+ restricts ClipboardManager access to the focused foreground window,
 * reading the clipboard inside this briefly focused Activity works reliably from anywhere.
 */
class QuickActionActivity : AppCompatActivity() {

    companion object {
        const val ACTION_SEND_CLIPBOARD = "com.bthotspot.android.ACTION_QUICK_SEND_CLIPBOARD"
        const val ACTION_SEND_FILE = "com.bthotspot.android.ACTION_QUICK_SEND_FILE"
        const val ACTION_CHOOSER = "com.bthotspot.android.ACTION_QUICK_CHOOSER"
    }

    private var pendingClipboardRead = false
    private var launchedFilePicker = false
    private var chooserDialog: BottomSheetDialog? = null

    private val multiFilePickerLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        launchedFilePicker = false
        if (uris.isNotEmpty()) {
            dispatchFilesToService(uris)
        }
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        handleAction(intent?.action)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleAction(intent.action)
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus && pendingClipboardRead) {
            pendingClipboardRead = false
            performSendClipboardAndFinish()
        }
    }

    override fun onDestroy() {
        chooserDialog?.dismiss()
        chooserDialog = null
        super.onDestroy()
    }

    private fun handleAction(action: String?) {
        when (action) {
            ACTION_SEND_CLIPBOARD -> {
                if (!isConnectedToPc()) {
                    Toast.makeText(this, "请先启动 AirTether 服务并连接电脑", Toast.LENGTH_SHORT).show()
                    finish()
                    return
                }
                pendingClipboardRead = true
                // Fallback in case window already has focus
                window.decorView.postDelayed({
                    if (pendingClipboardRead && !isFinishing) {
                        pendingClipboardRead = false
                        performSendClipboardAndFinish()
                    }
                }, 260L)
            }
            ACTION_SEND_FILE -> {
                if (!isConnectedToPc()) {
                    Toast.makeText(this, "请先启动 AirTether 服务并连接电脑", Toast.LENGTH_SHORT).show()
                    finish()
                    return
                }
                launchFilePicker()
            }
            else -> {
                showQuickChooserSheet()
            }
        }
    }

    private fun isConnectedToPc(): Boolean {
        return ServiceStateHolder.isRunning.value && ServiceStateHolder.connectedCount.value > 0
    }

    private fun performSendClipboardAndFinish() {
        if (!isConnectedToPc()) {
            Toast.makeText(this, "请先启动 AirTether 服务并连接电脑", Toast.LENGTH_SHORT).show()
            finish()
            return
        }
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        val clipText = cm.primaryClip?.getItemAt(0)?.coerceToText(this)?.toString()?.trim().orEmpty()
        if (clipText.isBlank()) {
            Toast.makeText(this, "手机剪贴板为空", Toast.LENGTH_SHORT).show()
            finish()
            return
        }
        val isUrl = clipText.startsWith("http://", true) || clipText.startsWith("https://", true)
        if (BleHotspotService.sendClipboardToPc(clipText, openInBrowser = isUrl)) {
            Toast.makeText(this, "已发送剪贴板到电脑", Toast.LENGTH_SHORT).show()
        } else {
            Toast.makeText(this, "发送剪贴板失败，请检查连接状态", Toast.LENGTH_SHORT).show()
        }
        finish()
    }

    private fun launchFilePicker() {
        launchedFilePicker = true
        runCatching {
            multiFilePickerLauncher.launch(arrayOf("*/*"))
        }.onFailure {
            launchedFilePicker = false
            Toast.makeText(this, "无法打开文件选择器", Toast.LENGTH_SHORT).show()
            finish()
        }
    }

    private fun dispatchFilesToService(uris: List<Uri>) {
        if (!isConnectedToPc()) {
            Toast.makeText(this, "未连接电脑，无法发送文件", Toast.LENGTH_SHORT).show()
            return
        }
        val serviceIntent = Intent(this, BleHotspotService::class.java).apply {
            action = BleHotspotService.ACTION_SEND_SHARED_FILES
            putParcelableArrayListExtra(BleHotspotService.EXTRA_SHARED_URIS, ArrayList(uris))
            val clip = ClipData.newRawUri("AirTetherQuickSend", uris[0])
            for (i in 1 until uris.size) {
                clip.addItem(ClipData.Item(uris[i]))
            }
            clipData = clip
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        ContextCompat.startForegroundService(this, serviceIntent)
        val msg = if (uris.size == 1) {
            "正在通过 AirTether 发送文件到电脑..."
        } else {
            "正在通过 AirTether 发送 ${uris.size} 个文件到电脑..."
        }
        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
    }

    private fun showQuickChooserSheet() {
        chooserDialog?.dismiss()
        val sheetDialog = BottomSheetDialog(this)
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_quick_actions_sheet, null)
        sheetDialog.setContentView(view)

        val connected = isConnectedToPc()
        val running = ServiceStateHolder.isRunning.value
        val count = ServiceStateHolder.connectedCount.value

        val tvBadge = view.findViewById<TextView>(R.id.tvQuickConnBadge)
        val tvSubtitle = view.findViewById<TextView>(R.id.tvQuickConnSubtitle)
        val btnClip = view.findViewById<MaterialButton>(R.id.btnQuickSendClip)
        val btnFile = view.findViewById<MaterialButton>(R.id.btnQuickSendFile)
        val btnOpen = view.findViewById<MaterialButton>(R.id.btnQuickOpenApp)

        when {
            connected -> {
                tvBadge.text = "已连接 ($count)"
                tvBadge.setBackgroundResource(R.drawable.bg_pill_green)
                tvBadge.setTextColor(ContextCompat.getColor(this, R.color.status_green))
                tvSubtitle.text = "将当前剪贴板或本地文件快速发送到已连接的电脑"
            }
            running -> {
                tvBadge.text = "等待连接"
                tvBadge.setBackgroundResource(R.drawable.bg_pill_blue)
                tvBadge.setTextColor(ContextCompat.getColor(this, R.color.accent_blue))
                tvSubtitle.text = "BLE 服务运行中，请先在电脑端连接此手机"
            }
            else -> {
                tvBadge.text = "未启动"
                tvBadge.setBackgroundResource(R.drawable.bg_pill_neutral)
                tvBadge.setTextColor(ContextCompat.getColor(this, R.color.status_neutral))
                tvSubtitle.text = "请先打开 AirTether 并启动 BLE 服务连接电脑"
            }
        }

        btnClip.isEnabled = connected
        btnFile.isEnabled = connected

        btnClip.setOnClickListener {
            sheetDialog.dismiss()
            performSendClipboardAndFinish()
        }

        btnFile.setOnClickListener {
            launchedFilePicker = true
            sheetDialog.dismiss()
            launchFilePicker()
        }

        btnOpen.setOnClickListener {
            sheetDialog.dismiss()
            runCatching {
                startActivity(
                    Intent(this, MainActivity::class.java).apply {
                        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    }
                )
            }
            finish()
        }

        sheetDialog.setOnDismissListener {
            if (!launchedFilePicker && !isFinishing) {
                finish()
            }
        }

        chooserDialog = sheetDialog
        sheetDialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
        sheetDialog.behavior.skipCollapsed = true
        sheetDialog.show()
    }
}
