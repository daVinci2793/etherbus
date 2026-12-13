package com.usbanywhere.ui.settings

import android.app.Application
import android.os.Build
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.usbanywhere.BuildConfig
import com.usbanywhere.data.AppPreferences
import com.usbanywhere.data.RememberedUsbDevice
import com.usbanywhere.data.SharedDeviceHistory
import com.usbanywhere.diagnostics.AndroidDiagnosticsExporter
import com.usbanywhere.diagnostics.DiagnosticSnapshot
import com.usbanywhere.server.NativeUsbfsBridge
import com.usbanywhere.update.AndroidUpdateChecker
import com.usbanywhere.update.UpdateCheckResult
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

sealed interface UpdateUiState {
    data object Idle : UpdateUiState

    data object Checking : UpdateUiState

    data class UpToDate(val currentVersion: String) : UpdateUiState

    data class Available(val info: UpdateCheckResult) : UpdateUiState

    data class Downloading(val progress: Int) : UpdateUiState

    data class ReadyToInstall(val version: String) : UpdateUiState

    data class InstallPermissionRequired(val version: String, val apk: File) : UpdateUiState

    data class Error(val message: String) : UpdateUiState
}

class SettingsViewModel(application: Application) : AndroidViewModel(application) {

    private val context = application.applicationContext

    private val _isKeepAwakeEnabled = MutableStateFlow(AppPreferences.isKeepAwake(context))
    val isKeepAwakeEnabled: StateFlow<Boolean> = _isKeepAwakeEnabled.asStateFlow()

    private val _isOledDimModeEnabled = MutableStateFlow(AppPreferences.isOledDimMode(context))
    val isOledDimModeEnabled: StateFlow<Boolean> = _isOledDimModeEnabled.asStateFlow()

    private val _isAutostartOnUsbEnabled =
        MutableStateFlow(AppPreferences.isAutostartOnUsb(context))
    val isAutostartOnUsbEnabled: StateFlow<Boolean> = _isAutostartOnUsbEnabled.asStateFlow()

    private val _isAutostartOnBootEnabled =
        MutableStateFlow(AppPreferences.isAutostartOnBoot(context))
    val isAutostartOnBootEnabled: StateFlow<Boolean> = _isAutostartOnBootEnabled.asStateFlow()

    private val _serverPort = MutableStateFlow(AppPreferences.getServerPort(context))
    val serverPort: StateFlow<Int> = _serverPort.asStateFlow()

    private val _isRootAvailable = MutableStateFlow(false)
    val isRootAvailable: StateFlow<Boolean> = _isRootAvailable.asStateFlow()

    private val _bindAddress = MutableStateFlow(AppPreferences.getBindAddress(context))
    val bindAddress: StateFlow<String> = _bindAddress.asStateFlow()

    private val _updateState = MutableStateFlow<UpdateUiState>(UpdateUiState.Idle)
    val updateState: StateFlow<UpdateUiState> = _updateState.asStateFlow()

    private val _logs = MutableStateFlow<List<String>>(emptyList())
    val logs: StateFlow<List<String>> = _logs.asStateFlow()

    private val _diagnosticExportStatus = MutableStateFlow<String?>(null)
    val diagnosticExportStatus: StateFlow<String?> = _diagnosticExportStatus.asStateFlow()

    private val deviceHistory = SharedDeviceHistory(context)
    private val _rememberedDevices = MutableStateFlow(deviceHistory.listAll())
    val rememberedDevices: StateFlow<List<RememberedUsbDevice>> = _rememberedDevices.asStateFlow()

    val isNativeUsbfsAvailable: StateFlow<Boolean> =
        MutableStateFlow(NativeUsbfsBridge.isAvailable).asStateFlow()

    private val logList = mutableListOf<String>()
    private val timeFormat = SimpleDateFormat("HH:mm:ss.SSS", Locale.getDefault())

    init {
        checkRootAccess()
        addLog("EtherBus initialized.")
        addLog(
            "Non-Intrusive Engine: Boot=${_isAutostartOnBootEnabled.value}, USB=${_isAutostartOnUsbEnabled.value}",
        )
        addLog("USB/IP port: ${_serverPort.value}")
        addLog("USB/IP uses TCP_NODELAY and 64 KiB socket buffers.")
        addLog("su binary present: ${_isRootAvailable.value}")
        addLog(
            "Native usbfs ISO/CLEAR_HALT Engine: ${if (NativeUsbfsBridge.isAvailable) "Active" else "Fallback"}",
        )
    }

    fun refreshRememberedDevices() {
        _rememberedDevices.value = deviceHistory.listAll()
    }

    fun forgetRememberedDevice(vendorId: Int, productId: Int) {
        deviceHistory.forgetModel(vendorId, productId)
        _rememberedDevices.value = deviceHistory.listAll()
        addLog("Forgot remembered USB device %04X:%04X".format(vendorId, productId))
    }

    fun clearRememberedDevices() {
        deviceHistory.clear()
        _rememberedDevices.value = emptyList()
        addLog("Cleared all remembered USB devices")
    }

    private fun checkRootAccess() {
        val paths =
            arrayOf(
                "/system/bin/su",
                "/system/xbin/su",
                "/sbin/su",
                "/data/local/xbin/su",
                "/data/local/bin/su",
                "/system/sd/xbin/su",
            )
        val hasSu = paths.any { File(it).exists() }
        _isRootAvailable.value = hasSu
    }

    fun toggleKeepAwake() {
        val next = !_isKeepAwakeEnabled.value
        _isKeepAwakeEnabled.value = next
        AppPreferences.setKeepAwake(context, next)
        addLog("Keep screen awake: ${if (next) "Enabled" else "Disabled"}")
    }

    fun toggleOledDimMode() {
        val next = !_isOledDimModeEnabled.value
        _isOledDimModeEnabled.value = next
        AppPreferences.setOledDimMode(context, next)
        addLog("OLED Dim Mode (Burn-in Protection): ${if (next) "Enabled" else "Disabled"}")
    }

    fun toggleAutostartOnUsb() {
        val next = !_isAutostartOnUsbEnabled.value
        _isAutostartOnUsbEnabled.value = next
        AppPreferences.setAutostartOnUsb(context, next)
        addLog(
            "Non-Intrusive Autostart on USB attach: ${if (next) "Enabled (Opt-in)" else "Disabled (Zero Intrusion)"}",
        )
    }

    fun toggleAutostartOnBoot() {
        val next = !_isAutostartOnBootEnabled.value
        _isAutostartOnBootEnabled.value = next
        AppPreferences.setAutostartOnBoot(context, next)
        addLog(
            "Non-Intrusive Autostart on Boot: ${if (next) "Enabled (Opt-in)" else "Disabled (Zero Intrusion)"}",
        )
    }

    fun setServerPort(port: Int): Boolean {
        if (!AppPreferences.isValidServerPort(port)) {
            addLog(
                "Rejected USB/IP Server Port $port (must be 1024..65535 and cannot use reserved ports 3241 or 3246)",
            )
            return false
        }
        _serverPort.value = port
        AppPreferences.setServerPort(context, port)
        addLog("USB/IP Server Port set to: $port (Requires server restart to rebind)")
        return true
    }

    fun setBindAddress(ip: String): Boolean {
        if (!AppPreferences.isValidBindAddress(ip)) return false
        AppPreferences.setBindAddress(context, ip)
        val saved = AppPreferences.getBindAddress(context)
        _bindAddress.value = saved
        addLog("Bind interface IP: ${if (saved.isEmpty()) "0.0.0.0 (All)" else saved}")
        return true
    }

    fun checkForUpdates() {
        val currentVersion =
            try {
                @Suppress("DEPRECATION")
                context.packageManager.getPackageInfo(context.packageName, 0).versionName
                    ?: BuildConfig.VERSION_NAME
            } catch (_: Exception) {
                BuildConfig.VERSION_NAME
            }
        _updateState.value = UpdateUiState.Checking
        viewModelScope.launch(Dispatchers.IO) {
            val res = AndroidUpdateChecker.checkForUpdate(currentVersion)
            _updateState.value =
                when {
                    res.error != null -> UpdateUiState.Error(res.error)
                    res.updateAvailable -> UpdateUiState.Available(res)
                    else -> UpdateUiState.UpToDate(currentVersion)
                }
        }
    }

    fun downloadAndInstallUpdate(info: UpdateCheckResult) {
        _updateState.value = UpdateUiState.Downloading(0)
        viewModelScope.launch {
            val dl =
                withContext(Dispatchers.IO) {
                    AndroidUpdateChecker.downloadAndVerifyApk(context, info) { pct ->
                        _updateState.value = UpdateUiState.Downloading(pct)
                    }
                }
            dl.fold(
                onSuccess = { apk ->
                    launchVerifiedUpdate(info.latestVersion, apk)
                },
                onFailure = { err ->
                    _updateState.value = UpdateUiState.Error(err.message ?: "Verification failed")
                },
            )
        }
    }

    fun reportUpdateError(message: String) {
        _updateState.value = UpdateUiState.Error(message)
    }

    fun launchVerifiedUpdate(version: String, apk: File) {
        _updateState.value =
            when (val result = AndroidUpdateChecker.launchApkInstaller(context, apk)) {
                com.usbanywhere.update.ApkInstallResult.Launched ->
                    UpdateUiState.ReadyToInstall(version)
                com.usbanywhere.update.ApkInstallResult.PermissionRequired ->
                    UpdateUiState.InstallPermissionRequired(version, apk)
                is com.usbanywhere.update.ApkInstallResult.Failed ->
                    UpdateUiState.Error(result.message)
            }
    }

    fun addLog(message: String) {
        val entry = "[${timeFormat.format(Date())}] $message"
        synchronized(logList) {
            logList.add(0, entry)
            if (logList.size > 150) logList.removeAt(logList.size - 1)
            _logs.value = logList.toList()
        }
    }

    fun clearLogs() {
        synchronized(logList) {
            logList.clear()
            _logs.value = emptyList()
        }
    }

    private fun buildCurrentSnapshot(
        usbDevices: List<String>,
        logcatLines: List<String>,
    ): DiagnosticSnapshot {
        return DiagnosticSnapshot(
            appName = "EtherBus",
            appVersion = BuildConfig.VERSION_NAME,
            versionCode = BuildConfig.VERSION_CODE,
            deviceModel = "${Build.MANUFACTURER} ${Build.MODEL}",
            androidVersion = Build.VERSION.RELEASE ?: "unknown",
            sdkInt = Build.VERSION.SDK_INT,
            serverPort = _serverPort.value,
            bindAddress = _bindAddress.value,
            isRootAvailable = _isRootAvailable.value,
            keepAwake = _isKeepAwakeEnabled.value,
            autostartOnBoot = _isAutostartOnBootEnabled.value,
            autostartOnUsb = _isAutostartOnUsbEnabled.value,
            usbDevicesSummary = usbDevices,
            appLogs = _logs.value,
            logcatLines = logcatLines,
        )
    }

    fun buildClipboardDiagnosticText(): String {
        val usb = AndroidDiagnosticsExporter.collectConnectedUsbSummary(context)
        return AndroidDiagnosticsExporter.buildSummaryText(buildCurrentSnapshot(usb, emptyList()))
    }

    fun exportDiagnostics() {
        _diagnosticExportStatus.value = "Exporting diagnostic bundle..."
        viewModelScope.launch(Dispatchers.IO) {
            val usb = AndroidDiagnosticsExporter.collectConnectedUsbSummary(context)
            val logcat = AndroidDiagnosticsExporter.captureOwnLogcat()
            val snapshot = buildCurrentSnapshot(usb, logcat)
            val res = AndroidDiagnosticsExporter.exportAndShare(context, snapshot)
            res.fold(
                onSuccess = { zipFile ->
                    val msg = "Diagnostics ready: ${zipFile.name}"
                    _diagnosticExportStatus.value = msg
                    addLog(msg)
                },
                onFailure = { err ->
                    val msg = "Diagnostic export error: ${err.message}"
                    _diagnosticExportStatus.value = msg
                    addLog(msg)
                },
            )
        }
    }
}
