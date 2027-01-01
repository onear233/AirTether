package com.bthotspot.android.ble

import android.content.Context
import com.bthotspot.android.R

enum class DeviceFeature(
    val key: String,
    val label: String,
    val iconRes: Int,
    val circleBgRes: Int,
    val iconTintRes: Int?
) {
    REMOTE_HOTSPOT(
        key = "remote_hotspot",
        label = "远程热点",
        iconRes = R.drawable.ic_hotspot_wifi,
        circleBgRes = R.drawable.bg_circle_blue,
        iconTintRes = R.color.accent_blue
    ),
    NOTIF_MIRROR(
        key = "notif_mirror",
        label = "通知镜像",
        iconRes = R.drawable.ic_feat_notif,
        circleBgRes = R.drawable.bg_circle_blue,
        iconTintRes = R.color.accent_blue
    ),
    OTP_SYNC(
        key = "otp_sync",
        label = "验证码快传",
        iconRes = R.drawable.ic_feat_otp,
        circleBgRes = R.drawable.bg_circle_green,
        iconTintRes = R.color.status_green
    ),
    PROXIMITY_LOCK(
        key = "proximity_lock",
        label = "离远锁屏",
        iconRes = R.drawable.ic_feat_lock,
        circleBgRes = R.drawable.bg_circle_amber,
        iconTintRes = R.color.status_amber
    ),
    FIND_PHONE(
        key = "find_phone",
        label = "查找设备",
        iconRes = R.drawable.ic_feat_find,
        circleBgRes = R.drawable.bg_circle_amber,
        iconTintRes = R.color.status_amber
    ),
    WEB_HANDOFF(
        key = "web_handoff",
        label = "网页接力",
        iconRes = R.drawable.ic_feat_web,
        circleBgRes = R.drawable.bg_circle_blue,
        iconTintRes = R.color.accent_blue
    ),
    LOW_BATTERY(
        key = "low_battery",
        label = "低电量通知",
        iconRes = R.drawable.ic_battery_charge,
        circleBgRes = R.drawable.bg_circle_green,
        iconTintRes = null
    ),
    FILE_TRANSFER(
        key = "file_transfer",
        label = "文件快传",
        iconRes = R.drawable.ic_fast_send,
        circleBgRes = R.drawable.bg_circle_blue,
        iconTintRes = null
    )
}

object DeviceFeaturePrefs {
    private const val PREFS_NAME = "airtether_device_features"

    private fun prefKey(address: String, feature: DeviceFeature): String =
        "${address.trim().uppercase()}_${feature.key}"

    fun isEnabled(context: Context, address: String, feature: DeviceFeature): Boolean {
        if (address.isBlank()) return true
        return context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getBoolean(prefKey(address, feature), true)
    }

    fun setEnabled(context: Context, address: String, feature: DeviceFeature, enabled: Boolean) {
        if (address.isBlank()) return
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putBoolean(prefKey(address, feature), enabled)
            .apply()
    }

    fun toggle(context: Context, address: String, feature: DeviceFeature): Boolean {
        val next = !isEnabled(context, address, feature)
        setEnabled(context, address, feature, next)
        return next
    }

    fun enabledCount(context: Context, address: String): Int {
        return DeviceFeature.entries.count { isEnabled(context, address, it) }
    }
}
