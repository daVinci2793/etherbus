package com.usbanywhere.security

import com.usbanywhere.update.AndroidUpdateChecker
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SecurityHardeningTest {

    @Test
    fun updateChecker_rejectsNonHttpsOrUntrustedDownloadUrls() {
        assertTrue(
            AndroidUpdateChecker.isAllowedDownloadUrl(
                "https://github.com/daVinci2793/etherbus/releases/download/v1.1.1/EtherBus-android-release.apk",
            ),
        )
        assertFalse(
            AndroidUpdateChecker.isAllowedDownloadUrl(
                "http://github.com/daVinci2793/etherbus/app.apk",
            ),
        )
        assertFalse(AndroidUpdateChecker.isAllowedDownloadUrl("https://evil.example.com/app.apk"))
        assertTrue(AndroidUpdateChecker.isNewerVersion("1.1.0", "1.1.1"))
        assertFalse(AndroidUpdateChecker.isNewerVersion("1.1.1", "1.1.0"))
    }
}
