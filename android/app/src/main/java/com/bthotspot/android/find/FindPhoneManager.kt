package com.bthotspot.android.find

import android.content.Context
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.media.AudioAttributes
import android.media.AudioManager
import android.media.MediaPlayer
import android.media.RingtoneManager
import android.os.Build
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import com.bthotspot.android.ble.ServiceStateHolder
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/**
 * Rings the phone loudly via ALARM audio stream (bypassing Silent/Vibrate mode),
 * vibrates continuously, and blinks the rear flashlight until stopped or timed out.
 */
class FindPhoneManager(
    private val context: Context,
    private val scope: CoroutineScope,
    private val onStateChanged: (Boolean) -> Unit
) {
    private val appContext = context.applicationContext

    @Volatile
    var isRinging: Boolean = false
        private set

    private var mediaPlayer: MediaPlayer? = null
    private var previousAlarmVolume: Int = -1
    private var strobeJob: Job? = null
    private var timeoutJob: Job? = null
    private var torchCameraId: String? = null

    fun startRinging(timeoutMs: Long = 60_000L) {
        if (isRinging) return
        isRinging = true
        ServiceStateHolder.addLog("开始响铃寻找手机（已强制绕过静音模式）")

        // 1. Boost alarm stream volume & save previous volume
        runCatching {
            val am = appContext.getSystemService(Context.AUDIO_SERVICE) as AudioManager
            previousAlarmVolume = am.getStreamVolume(AudioManager.STREAM_ALARM)
            val maxVol = am.getStreamMaxVolume(AudioManager.STREAM_ALARM)
            val targetVol = (maxVol * 0.85f).toInt().coerceAtLeast(1)
            if (previousAlarmVolume < targetVol) {
                am.setStreamVolume(AudioManager.STREAM_ALARM, targetVol, 0)
            }
        }

        // 2. Play looping alarm/ringtone on USAGE_ALARM so it sounds even in silent mode
        runCatching {
            val uri = RingtoneManager.getDefaultUri(RingtoneManager.TYPE_ALARM)
                ?: RingtoneManager.getDefaultUri(RingtoneManager.TYPE_RINGTONE)
            val mp = MediaPlayer().apply {
                setAudioAttributes(
                    AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_ALARM)
                        .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
                        .build()
                )
                setDataSource(appContext, uri)
                isLooping = true
                prepare()
                start()
            }
            mediaPlayer = mp
        }

        // 3. Continuous vibration pattern
        runCatching {
            val vibrator = getVibrator()
            val pattern = longArrayOf(0, 600, 350, 600, 350)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                vibrator?.vibrate(VibrationEffect.createWaveform(pattern, 0))
            } else {
                @Suppress("DEPRECATION")
                vibrator?.vibrate(pattern, 0)
            }
        }

        // 4. Flashlight strobe (best-effort)
        startFlashlightStrobe()

        // 5. Auto-stop safety timeout
        timeoutJob?.cancel()
        timeoutJob = scope.launch {
            delay(timeoutMs)
            if (isRinging) {
                ServiceStateHolder.addLog("寻找手机已达超时上限，自动停止响铃")
                stopRinging()
            }
        }

        onStateChanged(true)
    }

    fun stopRinging() {
        if (!isRinging) return
        isRinging = false

        timeoutJob?.cancel()
        timeoutJob = null

        strobeJob?.cancel()
        strobeJob = null
        setTorch(false)

        runCatching {
            mediaPlayer?.stop()
            mediaPlayer?.release()
        }
        mediaPlayer = null

        runCatching {
            getVibrator()?.cancel()
        }

        // Restore original alarm volume
        if (previousAlarmVolume >= 0) {
            runCatching {
                val am = appContext.getSystemService(Context.AUDIO_SERVICE) as AudioManager
                am.setStreamVolume(AudioManager.STREAM_ALARM, previousAlarmVolume, 0)
            }
            previousAlarmVolume = -1
        }

        ServiceStateHolder.addLog("已停止寻找手机响铃")
        onStateChanged(false)
    }

    private fun startFlashlightStrobe() {
        val cm = appContext.getSystemService(Context.CAMERA_SERVICE) as? CameraManager ?: return
        torchCameraId = runCatching {
            cm.cameraIdList.firstOrNull { id ->
                val chars = cm.getCameraCharacteristics(id)
                val hasFlash = chars.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
                val isBack = chars.get(CameraCharacteristics.LENS_FACING) == CameraCharacteristics.LENS_FACING_BACK
                hasFlash && isBack
            }
        }.getOrNull() ?: return

        strobeJob?.cancel()
        strobeJob = scope.launch(Dispatchers.Default) {
            var on = false
            while (isActive && isRinging) {
                on = !on
                setTorch(on)
                delay(450)
            }
            setTorch(false)
        }
    }

    private fun setTorch(enabled: Boolean) {
        val camId = torchCameraId ?: return
        runCatching {
            val cm = appContext.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
            cm?.setTorchMode(camId, enabled)
        }
    }

    private fun getVibrator(): Vibrator? {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            val vm = appContext.getSystemService(Context.VIBRATOR_MANAGER_SERVICE) as? VibratorManager
            vm?.defaultVibrator
        } else {
            @Suppress("DEPRECATION")
            appContext.getSystemService(Context.VIBRATOR_SERVICE) as? Vibrator
        }
    }
}
