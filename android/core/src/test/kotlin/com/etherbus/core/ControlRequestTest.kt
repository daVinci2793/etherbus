package com.etherbus.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ControlRequestTest {
    @Test
    fun mutationsRequireTlsAndPairingWhileDiscoveryStaysPublic() {
        for (command in
            listOf(
                "BIND",
                "UNBIND",
                "SET_POLICY",
                "SET_GAMEPAD_SLOTS",
                "UNPAIR",
                "FUTURE_COMMAND",
            )) {
            val request = ControlRequest.parse("$command argument")
            assertEquals("TLS_REQUIRED", request.authorizationError(false, true, true))
            assertEquals("FORBIDDEN", request.authorizationError(true, false, true))
            assertEquals("UNAUTHORIZED", request.authorizationError(true, true, false))
            assertNull(request.authorizationError(true, true, true))
        }
        for (command in listOf("LIST", "STATUS")) {
            assertNull(ControlRequest.parse(command).authorizationError(false, false, false))
        }
        assertNull(ControlRequest.parse("PAIR {}").authorizationError(true, true, false))
        assertEquals(
            "TLS_REQUIRED",
            ControlRequest.parse("PAIR {}").authorizationError(false, true, false),
        )
    }

    @Test
    fun sameLineAuthorizationPreservesPayloadAndMalformedEnvelopesFailClosed() {
        val request = ControlRequest.parse("AUTH opaque SET_POLICY 1234:abcd stream_only")
        assertEquals("SET_POLICY", request.command)
        assertEquals("1234:abcd stream_only", request.argument)
        assertEquals("opaque", request.token)
        assertEquals(
            "UNAUTHORIZED",
            ControlRequest.parse("AUTH opaque").authorizationError(true, true, false),
        )
    }
}
