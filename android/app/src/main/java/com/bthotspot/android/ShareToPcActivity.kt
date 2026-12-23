package com.bthotspot.android

import android.content.ClipData
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import com.bthotspot.android.ble.BleHotspotService
import com.bthotspot.android.ble.ServiceStateHolder

/**
 * Lightweight transparent share target that allows users to share files, photos,
 * links, or text directly to a connected Windows PC via AirTether from Android's
 * system Share sheet without leaving their current app.
 */
class ShareToPcActivity : AppCompatActivity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        handleShareIntent(intent)
        finish()
    }

    private fun handleShareIntent(intent: Intent?) {
        val action = intent?.action ?: return
        if (action != Intent.ACTION_SEND && action != Intent.ACTION_SEND_MULTIPLE) return

        val sharedUris = extractSharedUris(intent)
        val sharedText = extractSharedText(intent)

        if (sharedUris.isEmpty() && sharedText.isNullOrBlank()) {
            Toast.makeText(this, "未检测到可分享的内容", Toast.LENGTH_SHORT).show()
            return
        }

        if (!ServiceStateHolder.isRunning.value || ServiceStateHolder.connectedCount.value <= 0) {
            Toast.makeText(this, "请先启动 AirTether 服务并连接电脑", Toast.LENGTH_SHORT).show()
            runCatching {
                startActivity(
                    Intent(this, MainActivity::class.java).apply {
                        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    }
                )
            }
            return
        }

        if (sharedUris.isNotEmpty()) {
            val serviceIntent = Intent(this, BleHotspotService::class.java).apply {
                this.action = BleHotspotService.ACTION_SEND_SHARED_FILES
                putParcelableArrayListExtra(BleHotspotService.EXTRA_SHARED_URIS, ArrayList(sharedUris))
                val clip = ClipData.newRawUri("AirTetherShare", sharedUris[0])
                for (i in 1 until sharedUris.size) {
                    clip.addItem(ClipData.Item(sharedUris[i]))
                }
                clipData = clip
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            ContextCompat.startForegroundService(this, serviceIntent)
            val msg = if (sharedUris.size == 1) {
                "正在通过 AirTether 发送到电脑..."
            } else {
                "正在通过 AirTether 发送 ${sharedUris.size} 个文件到电脑..."
            }
            Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
            return
        }

        val text = sharedText!!.trim()
        val isUrl = text.startsWith("http://", true) || text.startsWith("https://", true)
        if (BleHotspotService.sendClipboardToPc(text, openInBrowser = isUrl)) {
            Toast.makeText(
                this,
                if (isUrl) "已通过 AirTether 分享链接到电脑" else "已通过 AirTether 发送文本到电脑",
                Toast.LENGTH_SHORT
            ).show()
        } else {
            Toast.makeText(this, "发送失败，请检查与电脑的连接状态", Toast.LENGTH_SHORT).show()
        }
    }

    private fun extractSharedUris(intent: Intent): List<Uri> {
        val result = LinkedHashSet<Uri>()

        if (intent.action == Intent.ACTION_SEND) {
            @Suppress("DEPRECATION")
            val singleUri = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                intent.getParcelableExtra(Intent.EXTRA_STREAM)
            }
            if (singleUri != null) {
                result.add(singleUri)
            }
        } else if (intent.action == Intent.ACTION_SEND_MULTIPLE) {
            @Suppress("DEPRECATION")
            val list = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM)
            }
            if (list != null) {
                result.addAll(list)
            }
        }

        if (result.isEmpty()) {
            val clip = intent.clipData
            if (clip != null) {
                for (i in 0 until clip.itemCount) {
                    val uri = clip.getItemAt(i)?.uri
                    if (uri != null) {
                        result.add(uri)
                    }
                }
            }
        }

        return result.toList()
    }

    private fun extractSharedText(intent: Intent): String? {
        if (intent.action == Intent.ACTION_SEND) {
            val direct = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()?.trim()
            if (!direct.isNullOrBlank()) return direct
            val html = intent.getStringExtra(Intent.EXTRA_HTML_TEXT)?.trim()
            if (!html.isNullOrBlank()) return html
        } else if (intent.action == Intent.ACTION_SEND_MULTIPLE) {
            val list = intent.getStringArrayListExtra(Intent.EXTRA_TEXT)
            val joined = list?.map { it.trim() }?.filter { it.isNotEmpty() }?.joinToString("\n")
            if (!joined.isNullOrBlank()) return joined
        }

        val clip = intent.clipData
        if (clip != null && clip.itemCount > 0) {
            val clipText = clip.getItemAt(0)?.text?.toString()?.trim()
            if (!clipText.isNullOrBlank()) return clipText
        }
        return null
    }
}
