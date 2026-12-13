package com.usbanywhere

import android.content.Context
import com.usbanywhere.security.ControlAuthorization
import com.usbanywhere.server.UsbGamepadStreamManager
import com.usbanywhere.server.UsbHostManager

/**
 * Lightweight explicit dependency container (no reflection / DI framework overhead) replacing
 * ad-hoc singleton lookups for active EtherBus server components.
 */
class AppContainer(appContext: Context) {
    val applicationContext: Context = appContext.applicationContext
    val usbHostManager: UsbHostManager by lazy { UsbHostManager.get(applicationContext) }
    val controlAuthorization: ControlAuthorization by lazy {
        ControlAuthorization.get(applicationContext)
    }
    val gamepadStreamManager: UsbGamepadStreamManager by lazy {
        UsbGamepadStreamManager(applicationContext, usbHostManager)
    }
}
