package com.bthotspot.android.ble

import com.bthotspot.android.protocol.BleProtocol
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

data class TransferUiState(
    val active: Boolean = false,
    val title: String = "",
    val detail: String = "",
    val progress: Int = 0,
    val indeterminate: Boolean = false
)

data class ConnectedPcDevice(
    val address: String,
    val name: String
)

object ServiceStateHolder {
    private val _isRunning = MutableStateFlow(false)
    val isRunning: StateFlow<Boolean> = _isRunning.asStateFlow()

    private val _isAdvertising = MutableStateFlow(false)
    val isAdvertising: StateFlow<Boolean> = _isAdvertising.asStateFlow()

    private val _connectedCount = MutableStateFlow(0)
    val connectedCount: StateFlow<Int> = _connectedCount.asStateFlow()

    private val _connectedDevices = MutableStateFlow<List<ConnectedPcDevice>>(emptyList())
    val connectedDevices: StateFlow<List<ConnectedPcDevice>> = _connectedDevices.asStateFlow()

    private val _connectedDeviceNames = MutableStateFlow<List<String>>(emptyList())
    val connectedDeviceNames: StateFlow<List<String>> = _connectedDeviceNames.asStateFlow()

    private val _isFindingPhone = MutableStateFlow(false)
    val isFindingPhone: StateFlow<Boolean> = _isFindingPhone.asStateFlow()

    private val _status = MutableStateFlow(BleProtocol.HotspotStatus())
    val status: StateFlow<BleProtocol.HotspotStatus> = _status.asStateFlow()

    private val _transferState = MutableStateFlow(TransferUiState())
    val transferState: StateFlow<TransferUiState> = _transferState.asStateFlow()

    private val _logs = MutableStateFlow<List<String>>(emptyList())
    val logs: StateFlow<List<String>> = _logs.asStateFlow()

    private val timeFormat = SimpleDateFormat("HH:mm:ss", Locale.getDefault())

    fun setRunning(running: Boolean) {
        _isRunning.value = running
    }

    fun setAdvertising(advertising: Boolean) {
        _isAdvertising.value = advertising
    }

    fun setConnectedCount(count: Int) {
        _connectedCount.value = count
    }

    fun setConnectedDevices(devices: List<ConnectedPcDevice>) {
        _connectedDevices.value = devices
        _connectedDeviceNames.value = devices.map { it.name }
        _connectedCount.value = devices.size
    }

    fun setFindingPhone(ringing: Boolean) {
        _isFindingPhone.value = ringing
    }

    fun setStatus(status: BleProtocol.HotspotStatus) {
        _status.value = status
    }

    fun setTransferState(state: TransferUiState) {
        _transferState.value = state
    }

    fun addLog(message: String) {
        val line = "[${timeFormat.format(Date())}] $message"
        val current = _logs.value
        _logs.value = (current + line).takeLast(150)
    }

    fun clearLogs() {
        _logs.value = emptyList()
    }
}
