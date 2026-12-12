# Control pairing

EtherBus uses TLS on TCP 3246 for remote configuration. Android keeps its
ECDSA P-256 server identity in Android Keystore. Each PC confirms and pins the
certificate, then authenticates with its own random 128-bit bearer credential.
TLS 1.2 and 1.3 are supported. This is server-authenticated TLS with application
authorization; client certificates are not required.

## Pair a PC

1. On Android, start **Settings > Pair a PC**. Keep that dialog open.
2. On Windows, enter the host address under Devices and select **Pair**.
   Compare the entire certificate fingerprint on both screens, then explicitly
   confirm the match. Only then enter the six-digit code.
3. Save the desired gamepad slots or device policy. The desktop reports each
   host's authorization and lease status.

On Linux, run these commands as a user authorized for the EtherBus control
socket, normally a member of the `etherbus` group:

```sh
etherbus-service --pair HOST
etherbus-service --list-paired
etherbus-service --unpair HOST
```

The pairing command displays the certificate received in the TLS handshake.
It requires `MATCH` confirmation before reading the hidden code from standard
input. Codes and credentials are never command-line arguments.

Pair over a trusted connection and compare every fingerprint group. A pairing
code alone does not authenticate a server against an active intermediary.
The code is single-use, expires after five elapsed minutes, and permits five
incorrect attempts. Closing the Android dialog cancels it.

Clearing Android app data, reinstalling, or replacing its Keystore identity
requires fresh fingerprint confirmation and pairing. A changed certificate
produces a distinct identity error. The client does not rotate pins automatically.
Known certificate identities can be recognized at another address; use one
consistent address per physical host in a gamepad slot configuration.

## Revoke or recover

Android Settings lists paired PCs and can revoke one locally. Revocation is
persisted before its gamepad lease is released. A PC can also use **Unpair** or
`--unpair HOST` while the host is reachable.

For an offline host, revoke the PC on Android when available, then remove its
local entry with `--forget-local HOST` or the desktop's explicit local-only
confirmation. Local deletion cannot revoke a credential held elsewhere.
After an interrupted pairing, remove an unused PC entry on Android before
starting again. Re-pairing with a still-valid credential replaces that entry.

Raw USB sharing is independent: revocation stops future control changes and
the controller's gamepad lease. Turn off each device's sharing on Android to
withdraw its USB/IP export. Existing device policy settings remain saved.

## Protocol and storage

| Endpoint | Behavior |
|---|---|
| TCP 3240 | Standard, plaintext USB/IP. Any reachable peer can import an already-shared device. |
| TCP 3241 | Read-only `LIST` and `STATUS`; mutations return `TLS_REQUIRED`. |
| TCP 3246 | TLS control. `PAIR` exchanges a locally generated code; other mutations use `AUTH <credential> <command> <argument>` on one line. |
| UDP 3245 | Per-host, runtime-key-authenticated gamepad input and rumble. Payloads are not encrypted. |

`STATUS` advertises `controlAuth: tls-pinned-token-v1`, `tlsPort`, and `tlsReady`.
It is discovery information, not a trust anchor. Mutations never fall back to
plaintext, including against older Android versions. Upgrade both clients and
the Android host before configuring virtual gamepads.

Both control listeners share a 32-client limit. Requests are bounded to 8 KiB,
with a 2.5-second deadline covering the TLS handshake and response. Mutations
also retain the private-LAN/tunnel source restriction. An Android host accepts
at most 16 paired PCs. Only one PC owns its active gamepad lease at a time.

Android stores credential digests in private, backup-excluded preferences.
The service stores credentials and certificate pins in private `controllers.json`
beside `state.json`; IPC returns only public pairing metadata. Existing service
directory ACLs or Linux `0700`/`0600` modes protect this file.

Gamepad keys are derived independently for each configured host from the
protected local master key and fresh cryptographic randomness. Keys rotate on
service start, reconfiguration and pairing changes. Provisioning uses pinned TLS;
the UDP destination is the authenticated TCP peer. Slot-specific key selection
prevents one host's key from authenticating another host's slots. Failed
authorization removes the affected input keys. Network failures allow only the
remaining 35-second lease, measured monotonically. Ordinary lease renewals retain
the key and do not pause input routing while waiting for network I/O.

## Acceptance

Local .NET loopback tests exercise certificate mismatch, private-state failure,
credential redaction, revocation and gamepad-key rotation. JVM tests cover the
authorization policy and pairing expiry/attempt rules.

On authorized Android test targets, run `ControlTlsIdentityTest` at API 26 and
the current supported API level. It performs real Keystore-backed TLS handshakes.
Desktop/TV fingerprint confirmation, lease ownership and revocation also require
interactive acceptance. These checks do not require exporting a physical USB
device.

## References

- [TLS 1.3, RFC 8446](https://www.rfc-editor.org/rfc/rfc8446)
- [Bearer token transport requirements, RFC 6750 section 5.3](https://www.rfc-editor.org/rfc/rfc6750#section-5.3)
- [Android Keystore](https://developer.android.com/privacy-and-security/keystore)
- [Android key purposes and digest authorization](https://developer.android.com/reference/android/security/keystore/KeyGenParameterSpec.Builder)
- [.NET TLS client authentication options](https://learn.microsoft.com/dotnet/api/system.net.security.sslclientauthenticationoptions)
