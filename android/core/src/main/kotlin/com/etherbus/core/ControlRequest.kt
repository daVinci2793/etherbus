package com.etherbus.core

data class ControlRequest(val command: String, val argument: String, val token: String? = null) {
    override fun toString(): String = "ControlRequest [private]"

    val isPublic: Boolean
        get() = command == "LIST" || command == "STATUS"

    fun authorizationError(isTls: Boolean, privatePeer: Boolean, paired: Boolean): String? =
        when {
            isPublic -> null
            !isTls -> "TLS_REQUIRED"
            !privatePeer -> "FORBIDDEN"
            command != "PAIR" && !paired -> "UNAUTHORIZED"
            else -> null
        }

    companion object {
        fun parse(line: String): ControlRequest {
            val envelope = line.trim().split(" ", limit = 3)
            val authenticated = envelope.firstOrNull() == "AUTH"
            val token = if (authenticated) envelope.getOrNull(1) else null
            val request = if (authenticated) envelope.getOrNull(2).orEmpty() else line.trim()
            val parts = request.split(" ", limit = 2)
            return ControlRequest(
                parts.firstOrNull().orEmpty().uppercase(java.util.Locale.ROOT),
                parts.getOrNull(1).orEmpty().trim(),
                token,
            )
        }
    }
}
