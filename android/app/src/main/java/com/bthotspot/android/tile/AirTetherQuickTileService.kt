package com.bthotspot.android.tile

import android.app.PendingIntent
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import com.bthotspot.android.QuickActionActivity
import com.bthotspot.android.R
import com.bthotspot.android.ble.ServiceStateHolder

/**
 * Android Quick Settings (Control Center) tile for fast cross-device clipboard & file transfer.
 */
class AirTetherQuickTileService : TileService() {

    override fun onStartListening() {
        super.onStartListening()
        refreshTileState()
    }

    override fun onClick() {
        super.onClick()
        val openQuickPanel = Runnable {
            val intent = Intent(this, QuickActionActivity::class.java).apply {
                action = QuickActionActivity.ACTION_CHOOSER
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                val pi = PendingIntent.getActivity(
                    this,
                    3001,
                    intent,
                    PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
                )
                startActivityAndCollapse(pi)
            } else {
                @Suppress("DEPRECATION")
                startActivityAndCollapse(intent)
            }
        }

        if (isLocked) {
            unlockAndRun(openQuickPanel)
        } else {
            openQuickPanel.run()
        }
    }

    private fun refreshTileState() {
        val tile = qsTile ?: return
        val running = ServiceStateHolder.isRunning.value
        val connected = ServiceStateHolder.connectedCount.value > 0

        tile.label = getString(R.string.qs_tile_label)
        tile.state = if (running && connected) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            tile.subtitle = when {
                running && connected -> "发文件 / 剪贴板"
                running -> "等待电脑连接"
                else -> "未连接"
            }
        }
        tile.updateTile()
    }
}
