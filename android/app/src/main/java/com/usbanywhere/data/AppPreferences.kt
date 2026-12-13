package com.usbanywhere.data

import android.content.ComponentName
import android.content.Context
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.util.Log

/**
 * Centralized persistent preferences manager with strict Non-Intrusive design.
 *
 * All auto-start and background hooks (Boot completed, USB plug-in) are DISABLED BY DEFAULT (opt-in
 * only). USBAnywhere never runs in the background or triggers Android system prompts without
 * explicit user consent.
 */
object AppPreferences {

    private const val TAG = "AppPreferences"
    private const val PREFS_NAME = "snakeusbip_preferences"

    // Preference keys
    const val KEY_AUTOSTART_ON_BOOT = "pref_autostart_on_boot"
    const val KEY_AUTOSTART_ON_USB = "pref_autostart_on_usb"
    const val KEY_KEEP_AWAKE = "pref_keep_awake"
    const val KEY_SERVER_PORT = "pref_server_port"
    const val KEY_BIND_ADDRESS = "pref_bind_address"
    const val KEY_OLED_DIM_MODE = "pref_oled_dim_mode"

    // Default values: Strictly Non-Intrusive & Opt-in
    const val DEFAULT_AUTOSTART_ON_BOOT = false
    const val DEFAULT_AUTOSTART_ON_USB = false
    const val DEFAULT_KEEP_AWAKE = true
    const val DEFAULT_OLED_DIM_MODE = false
    const val DEFAULT_SERVER_PORT = 3240
    const val RESERVED_DISCOVERY_PORT = 3241
    const val RESERVED_CONTROL_TLS_PORT = 3246
    val RESERVED_PORTS: Set<Int> = setOf(RESERVED_DISCOVERY_PORT, RESERVED_CONTROL_TLS_PORT)

    fun isValidServerPort(port: Int): Boolean = port in 1024..65535 && port !in RESERVED_PORTS

    fun sanitizeServerPort(port: Int): Int =
        if (isValidServerPort(port)) port else DEFAULT_SERVER_PORT

    private fun getPrefs(context: Context): SharedPreferences {
        return context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    }

    fun isAutostartOnBoot(context: Context): Boolean {
        return getPrefs(context).getBoolean(KEY_AUTOSTART_ON_BOOT, DEFAULT_AUTOSTART_ON_BOOT)
    }

    fun setAutostartOnBoot(context: Context, enabled: Boolean) {
        getPrefs(context).edit().putBoolean(KEY_AUTOSTART_ON_BOOT, enabled).apply()
        syncComponentState(context)
    }

    fun isAutostartOnUsb(context: Context): Boolean {
        return getPrefs(context).getBoolean(KEY_AUTOSTART_ON_USB, DEFAULT_AUTOSTART_ON_USB)
    }

    fun setAutostartOnUsb(context: Context, enabled: Boolean) {
        getPrefs(context).edit().putBoolean(KEY_AUTOSTART_ON_USB, enabled).apply()
        syncComponentState(context)
    }

    fun isKeepAwake(context: Context): Boolean {
        return getPrefs(context).getBoolean(KEY_KEEP_AWAKE, DEFAULT_KEEP_AWAKE)
    }

    fun setKeepAwake(context: Context, enabled: Boolean) {
        getPrefs(context).edit().putBoolean(KEY_KEEP_AWAKE, enabled).apply()
    }

    fun isOledDimMode(context: Context): Boolean {
        return getPrefs(context).getBoolean(KEY_OLED_DIM_MODE, DEFAULT_OLED_DIM_MODE)
    }

    fun setOledDimMode(context: Context, enabled: Boolean) {
        getPrefs(context).edit().putBoolean(KEY_OLED_DIM_MODE, enabled).apply()
    }

    fun getServerPort(context: Context): Int {
        val port = getPrefs(context).getInt(KEY_SERVER_PORT, DEFAULT_SERVER_PORT)
        return sanitizeServerPort(port)
    }

    fun setServerPort(context: Context, port: Int): Boolean {
        if (!isValidServerPort(port)) return false
        getPrefs(context).edit().putInt(KEY_SERVER_PORT, port).apply()
        return true
    }

    fun isValidBindAddress(ip: String?): Boolean {
        val s = ip?.trim().orEmpty()
        if (s.isEmpty() || s == "0.0.0.0" || s == "::" || s.equals("any", ignoreCase = true))
            return true
        val ipv4 = Regex("""^((25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(25[0-5]|2[0-4]\d|[01]?\d\d?)$""")
        if (ipv4.matches(s)) return true
        return s.contains(':') &&
            s.all { it.isDigit() || it in 'a'..'f' || it in 'A'..'F' || it == ':' || it == '.' }
    }

    fun getBindAddress(context: Context): String {
        val raw = getPrefs(context).getString(KEY_BIND_ADDRESS, "")?.trim().orEmpty()
        return if (isValidBindAddress(raw)) raw else ""
    }

    fun setBindAddress(context: Context, ip: String) {
        val s = ip.trim()
        val normalized =
            if (s == "0.0.0.0" || s.equals("any", ignoreCase = true) || !isValidBindAddress(s)) ""
            else s
        getPrefs(context).edit().putString(KEY_BIND_ADDRESS, normalized).apply()
    }

    fun getDeviceHandoffPolicy(
        context: Context,
        busId: String,
    ): com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy {
        val raw = getPrefs(context).getString("pref_handoff_policy_$busId", null)
        return try {
            if (raw != null) com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.valueOf(raw)
            else com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ONLY_DURING_STREAM
        } catch (_: Exception) {
            com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy.ONLY_DURING_STREAM
        }
    }

    fun setDeviceHandoffPolicy(
        context: Context,
        busId: String,
        policy: com.usbanywhere.gaming.sunshine.DeviceHandoffPolicy,
    ) {
        getPrefs(context).edit().putString("pref_handoff_policy_$busId", policy.name).apply()
    }

    private val syncExecutor = java.util.concurrent.Executors.newSingleThreadExecutor()

    /**
     * Synchronizes Android OS Component visibility with user preferences off the main thread. Only
     * calls PackageManager.setComponentEnabledSetting when state actually differs.
     */
    fun syncComponentState(context: Context) {
        val appCtx = context.applicationContext ?: context
        syncExecutor.execute {
            try {
                val pm = appCtx.packageManager ?: return@execute
                val bootComponent =
                    ComponentName(appCtx, "com.usbanywhere.receiver.BootCompletedReceiver")
                val usbComponent =
                    ComponentName(appCtx, "com.usbanywhere.receiver.UsbAttachedReceiver")

                val bootWanted = isAutostartOnBoot(appCtx)
                val usbWanted = isAutostartOnUsb(appCtx)

                val bootState =
                    if (bootWanted) {
                        PackageManager.COMPONENT_ENABLED_STATE_ENABLED
                    } else {
                        PackageManager.COMPONENT_ENABLED_STATE_DISABLED
                    }

                val usbState =
                    if (usbWanted) {
                        PackageManager.COMPONENT_ENABLED_STATE_ENABLED
                    } else {
                        PackageManager.COMPONENT_ENABLED_STATE_DISABLED
                    }

                if (pm.getComponentEnabledSetting(bootComponent) != bootState) {
                    pm.setComponentEnabledSetting(
                        bootComponent,
                        bootState,
                        PackageManager.DONT_KILL_APP,
                    )
                }
                if (pm.getComponentEnabledSetting(usbComponent) != usbState) {
                    pm.setComponentEnabledSetting(
                        usbComponent,
                        usbState,
                        PackageManager.DONT_KILL_APP,
                    )
                }

                Log.d(
                    TAG,
                    "Component state synchronized: BootReceiver=$bootWanted, UsbReceiver=$usbWanted",
                )
            } catch (e: Throwable) {
                // Defensive wrapper for mock test environments or restricted devices
                Log.w(TAG, "Could not sync component enabled settings: ${e.message}")
            }
        }
    }
}
