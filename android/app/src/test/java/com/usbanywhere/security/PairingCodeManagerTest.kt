package com.usbanywhere.security

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

class PairingCodeManagerTest {

    @Before
    fun resetState() {
        PairingCodeManager.resetForTests()
    }

    @Test
    fun pairingCodeManagerValidExpiryAndLockout() {
        val t0 = 1_000_000L
        val code = PairingCodeManager.createCode(nowMs = t0)
        assertEquals(6, code.length)

        // Wrong attempt
        val bad =
            PairingCodeManager.verifyCode(
                "000000".takeIf { it != code } ?: "111111",
                nowMs = t0 + 100,
            )
        assertFalse(bad.success)

        // Valid redemption
        val ok = PairingCodeManager.verifyCode(code, nowMs = t0 + 200)
        assertTrue(ok.success)
        assertEquals(32, ok.controlToken.length)
        assertFalse(PairingCodeManager.verifyCode(code, nowMs = t0 + 201).success)

        // Expiry check
        val expCode = PairingCodeManager.createCode(nowMs = t0)
        val expired = PairingCodeManager.verifyCode(expCode, nowMs = t0 + 301_000L)
        assertFalse(expired.success)

        // 5-attempt lockout
        val lockCode = PairingCodeManager.createCode(nowMs = t0)
        val wrong = "999999".takeIf { it != lockCode } ?: "888888"
        repeat(5) {
            assertFalse(PairingCodeManager.verifyCode(wrong, nowMs = t0 + 1000L).success)
        }
        val locked = PairingCodeManager.verifyCode(lockCode, nowMs = t0 + 1500L)
        assertFalse(locked.success)
        assertTrue(locked.message.contains("Locked"))
    }

    @Test
    fun pairingRejectsDecoratedCodesAndExpiresAtDeadline() {
        val code = PairingCodeManager.createCode(nowMs = 1000)
        assertFalse(PairingCodeManager.verifyCode("PC $code", nowMs = 1001).success)
        assertFalse(PairingCodeManager.verifyCode("$code PC2", nowMs = 1002).success)
        assertFalse(PairingCodeManager.verifyCode(code, nowMs = 301000).success)
        val next = PairingCodeManager.createCode(nowMs = 400000)
        PairingCodeManager.cancel()
        assertFalse(PairingCodeManager.verifyCode(next, nowMs = 400001).success)
    }
}
