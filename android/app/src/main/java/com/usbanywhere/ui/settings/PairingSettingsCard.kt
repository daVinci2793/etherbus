package com.usbanywhere.ui.settings

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.usbanywhere.security.ControlAuthorization
import com.usbanywhere.security.ControlTlsIdentity
import com.usbanywhere.security.PairedController
import com.usbanywhere.security.PairingCodeManager
import com.usbanywhere.server.UsbIpServerService
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
fun PairingSettingsCard() {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var authorization by remember { mutableStateOf<ControlAuthorization?>(null) }
    var message by remember { mutableStateOf("") }
    var code by remember { mutableStateOf("") }
    var fingerprint by remember { mutableStateOf("") }
    var busy by remember { mutableStateOf(false) }
    var revoking by remember { mutableStateOf<PairedController?>(null) }
    val controllers = authorization?.controllers?.collectAsStateWithLifecycle()?.value.orEmpty()
    val rejected = authorization?.rejection?.collectAsStateWithLifecycle()?.value.orEmpty()
    val serverStats by UsbIpServerService.serverStats.collectAsStateWithLifecycle()
    var previousIds by remember { mutableStateOf(emptySet<String>()) }

    LaunchedEffect(Unit) {
        try {
            authorization = withContext(Dispatchers.IO) { ControlAuthorization.get(context) }
        } catch (_: Exception) {
            message =
                "Pairing state could not be read. Restore the app's private data before pairing."
        }
    }
    LaunchedEffect(controllers) {
        if (code.isNotEmpty() && controllers.any { it.id !in previousIds }) {
            code = ""
            PairingCodeManager.cancel()
            message = "PC paired."
        }
        previousIds = controllers.map { it.id }.toSet()
    }
    LaunchedEffect(code) {
        if (code.isNotEmpty()) {
            delay(5 * 60 * 1000L)
            PairingCodeManager.cancel()
            code = ""
            message = "Pairing code expired."
        }
    }
    DisposableEffect(Unit) {
        onDispose { PairingCodeManager.cancel() }
    }

    Card(modifier = Modifier.fillMaxWidth()) {
        Column(
            modifier = Modifier.padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text("Paired PCs", style = MaterialTheme.typography.titleMedium)
            Text("Pair to manage gamepad slots and device policies over encrypted control.")
            if (rejected.isNotEmpty()) Text(rejected)
            if (serverStats.controlTlsError != null) {
                Text("Encrypted control listener failed: ${serverStats.controlTlsError}")
            }
            if (message.isNotEmpty()) Text(message)
            Button(
                enabled = authorization != null && !busy,
                onClick = {
                    busy = true
                    scope.launch {
                        try {
                            fingerprint =
                                withContext(Dispatchers.IO) { ControlTlsIdentity.fingerprint }
                            UsbIpServerService.startService(context)
                            code = PairingCodeManager.createCode()
                            message = ""
                        } catch (_: Exception) {
                            message =
                                "Encrypted control could not start. Check the server diagnostics."
                        } finally {
                            busy = false
                        }
                    }
                },
            ) {
                Text("Pair a PC")
            }
            controllers.forEach { controller ->
                Text("${controller.name} ${controller.lastAddress}")
                TextButton(onClick = { revoking = controller }) {
                    Text("Revoke ${controller.name}")
                }
            }
        }
    }
    if (code.isNotEmpty()) {
        AlertDialog(
            onDismissRequest = {
                code = ""
                PairingCodeManager.cancel()
            },
            title = { Text("Pair over a trusted connection") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text(
                        "First compare this entire fingerprint with the PC. Confirm the match there before entering the code.",
                    )
                    Text(
                        fingerprint.chunked(8).joinToString(" "),
                        fontFamily = FontFamily.Monospace,
                    )
                    Text(
                        code,
                        style = MaterialTheme.typography.headlineLarge,
                        fontFamily = FontFamily.Monospace,
                    )
                    Text("One use. Expires in five minutes. Five incorrect attempts cancel it.")
                }
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        code = ""
                        PairingCodeManager.cancel()
                    },
                ) {
                    Text("Close")
                }
            },
        )
    }
    revoking?.let { controller ->
        AlertDialog(
            onDismissRequest = { revoking = null },
            title = { Text("Revoke ${controller.name}?") },
            text = {
                Text(
                    "This stops its gamepad lease and future control changes. Shared USB devices remain accessible on the network until you turn their sharing off.",
                )
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        revoking = null
                        scope.launch {
                            try {
                                withContext(Dispatchers.IO) {
                                    UsbIpServerService.revokeController(context, controller.id)
                                }
                                message = "PC revoked."
                            } catch (_: Exception) {
                                message = "Revocation could not be saved. Try again."
                            }
                        }
                    },
                ) {
                    Text("Revoke")
                }
            },
            dismissButton = { TextButton(onClick = { revoking = null }) { Text("Cancel") } },
        )
    }
}
