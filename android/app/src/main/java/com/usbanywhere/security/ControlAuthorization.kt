package com.usbanywhere.security

import android.content.Context
import java.security.MessageDigest
import java.util.UUID
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import org.json.JSONArray
import org.json.JSONObject

data class PairedController(
    val id: String,
    val name: String,
    val pairedAt: Long,
    val lastAddress: String,
)

class ControlAuthorization private constructor(context: Context) {
    companion object {
        private const val MAX_CONTROLLERS = 16
        @Volatile private var instance: ControlAuthorization? = null

        fun get(context: Context): ControlAuthorization =
            instance
                ?: synchronized(this) {
                    instance
                        ?: ControlAuthorization(context.applicationContext).also { instance = it }
                }
    }

    private data class Entry(val controller: PairedController, val digest: String)

    private val preferences =
        context.getSharedPreferences("etherbus_control_authorization", Context.MODE_PRIVATE)
    private var entries = load()
    private val revokedDigests = LinkedHashSet<String>()
    private val mutableControllers = MutableStateFlow(entries.map { it.controller })
    val controllers = mutableControllers.asStateFlow()
    private val mutableRejection = MutableStateFlow("")
    val rejection = mutableRejection.asStateFlow()
    private var lastRejectionAt = Long.MIN_VALUE

    @Synchronized
    fun pair(
        code: String,
        name: String,
        address: String,
        replacingId: String? = null,
    ): Pair<String, PairedController>? {
        val retained = entries.filterNot { it.controller.id == replacingId }
        if (retained.size >= MAX_CONTROLLERS)
            throw IllegalStateException("Controller limit reached")
        val result = PairingCodeManager.verifyCode(code)
        if (!result.success) return null
        val controller =
            PairedController(
                UUID.randomUUID().toString(),
                name.filterNot { it.isISOControl() }.trim().take(64).ifEmpty { "PC" },
                System.currentTimeMillis(),
                address,
            )
        save(retained + Entry(controller, digest(result.controlToken)))
        mutableRejection.value = ""
        return result.controlToken to controller
    }

    @Synchronized
    fun authenticate(token: String?, address: String): PairedController? {
        if (token == null || !token.matches(Regex("[0-9a-f]{32}"))) return null
        val candidate = digest(token).toByteArray(Charsets.US_ASCII)
        val entry =
            entries.firstOrNull {
                MessageDigest.isEqual(candidate, it.digest.toByteArray(Charsets.US_ASCII))
            } ?: return null
        val controller = entry.controller.copy(lastAddress = address)
        entries = entries.map { if (it === entry) it.copy(controller = controller) else it }
        mutableControllers.value = entries.map { it.controller }
        return controller
    }

    @Synchronized
    fun revoke(id: String) {
        val removed = entries.filter { it.controller.id == id }
        save(entries.filterNot { it.controller.id == id })
        removed.forEach {
            if (revokedDigests.size >= 64) {
                revokedDigests.iterator().let { iter ->
                    if (iter.hasNext()) {
                        iter.next()
                        iter.remove()
                    }
                }
            }
            revokedDigests.add(it.digest)
        }
        mutableRejection.value = ""
    }

    @Synchronized
    fun isRecentlyRevokedToken(token: String?): Boolean {
        if (token == null || !token.matches(Regex("[0-9a-f]{32}"))) return false
        val candidate = digest(token).toByteArray(Charsets.US_ASCII)
        return revokedDigests.any {
            MessageDigest.isEqual(candidate, it.toByteArray(Charsets.US_ASCII))
        }
    }

    @Synchronized
    fun reportRejected(address: String) {
        val now = System.nanoTime() / 1_000_000
        if (lastRejectionAt == Long.MIN_VALUE || now - lastRejectionAt >= 10_000) {
            mutableRejection.value =
                "Unpaired control request from $address. Pair this PC to allow changes."
            lastRejectionAt = now
        }
    }

    @Synchronized
    fun clearRejection() {
        mutableRejection.value = ""
    }

    private fun load(): List<Entry> {
        val array = JSONArray(preferences.getString("controllers", "[]"))
        require(array.length() <= MAX_CONTROLLERS) { "Invalid controller store" }
        return (0 until array.length()).map { index ->
            val value = array.getJSONObject(index)
            val hash = value.getString("digest")
            require(hash.matches(Regex("[0-9a-f]{64}"))) { "Invalid controller store" }
            Entry(
                PairedController(
                    value.getString("id"),
                    value.getString("name"),
                    value.getLong("pairedAt"),
                    "",
                ),
                hash,
            )
        }
    }

    private fun save(next: List<Entry>) {
        val array = JSONArray()
        next.forEach {
            array.put(
                JSONObject()
                    .put("id", it.controller.id)
                    .put("name", it.controller.name)
                    .put("pairedAt", it.controller.pairedAt)
                    .put("digest", it.digest),
            )
        }
        check(preferences.edit().putString("controllers", array.toString()).commit()) {
            "Controller store could not be saved"
        }
        entries = next
        mutableControllers.value = entries.map { it.controller }
    }

    private fun digest(token: String): String =
        MessageDigest.getInstance("SHA-256")
            .digest(token.toByteArray(Charsets.US_ASCII))
            .joinToString("") { "%02x".format(it.toInt() and 0xff) }
}
