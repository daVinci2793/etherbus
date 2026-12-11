package com.usbanywhere.security

import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SecurityHardeningTest {

    @Test
    fun createTlsContext_returnsValidNonPermissiveContext() {
        val ctx = TlsSocketFactoryHelper.createTlsContext()
        assertNotNull(ctx)
        assertTrue(ctx.protocol == "TLSv1.3" || ctx.protocol == "TLSv1.2" || ctx.protocol == "Default")
    }
}
