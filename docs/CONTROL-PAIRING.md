# Control pairing

Pair a PC with a Linux or Android TV host to assign gamepads and manage the host over TLS on TCP 3246. The Windows app can list Android TV devices before pairing, but a Linux host requires a paired connection for that list.

USB/IP imports on TCP 3240 work independently of pairing. Use the host firewall to control who can attach shared USB devices.

## Pair a PC

First, get the certificate fingerprint and single-use pairing code from the host:

- **Android TV:** Open **Settings > Pair a PC**. Leave the dialog open because closing it cancels the code, which otherwise expires after five minutes.
- **Linux:** Run `sudo etherbus-cli pair` on the host. Use the fingerprint and code it prints even if the PC's prompt mentions Android. The code expires after two minutes by default.

On a Windows PC, enter the host address under **Settings** and select **Pair Host**, or select **Pair** on a discovered host under **Devices**. Compare the entire fingerprint with the one on the host before confirming the match and entering the six-digit code. You can then save gamepad slots or device policies and check the host's authorization and lease status.

On a Linux PC, run the following commands as root or a member of the `etherbus` group. Replace `HOST` with the address of the machine that issued the code:

```sh
etherbus-service --pair HOST
etherbus-service --list-paired
```

If the fingerprint from the TLS handshake matches the one on the host, type `MATCH` and enter the code at the hidden prompt. `--pair` accepts only the host address as an argument, so the code and credentials stay out of the command line.

Compare the fingerprints over a trusted connection because a code alone cannot identify the host in the presence of an active intermediary. Both hosts invalidate the code after five incorrect attempts.

Clearing Android app data, reinstalling, or replacing its Keystore identity requires fresh fingerprint confirmation and pairing. A changed certificate produces a distinct identity error, and the client never rotates pins automatically. Known certificate identities can be recognized at another address, so use one consistent address per physical host in a gamepad slot configuration.

## Revoke or recover

To revoke a PC on Android TV, select it in **Settings**. On a Linux host, look up its ID with `etherbus-cli peers list` and run `sudo etherbus-cli peers revoke <id>`. The host saves the revocation before releasing the PC's gamepad lease.

While the host is reachable, the PC can unpair itself with **Unpair** on Windows or `etherbus-service --unpair HOST` on Linux.

If the host is offline, `--forget-local HOST` or the desktop's local-only confirmation removes just the PC's copy. Revoke the credential on the host when it's available again.

After an interrupted pairing, remove the unused PC entry on Android before starting again. Re-pairing with a still-valid credential replaces that entry.

To stop exporting a USB device on Android, turn off sharing for that device. Android keeps its saved policy.

## Protocol and storage

EtherBus supports TLS 1.2 and 1.3. The PC pins the host certificate and authenticates with a bearer credential rather than a client certificate. Android stores its ECDSA P-256 identity in Android Keystore and issues each paired PC a random 128-bit credential.

The table describes the Android TV host. [Linux hosts](LINUX.md#network-security-boundary-and-recovery) do not open port `3241`; they serve `PAIR` plus authenticated `LIST`, `VERIFY`, `UNPAIR`, `METRICS`, and `SET_GAMEPAD_SLOTS` over TLS on TCP `3246`, optionally filtered by `allowedClientCidrs`.

| Endpoint | Behavior |
|---|---|
| TCP 3240 | Standard, plaintext USB/IP. Any reachable peer can import an already-shared device. |
| TCP 3241 | Read-only `LIST` and `STATUS`; mutations return `TLS_REQUIRED`. |
| TCP 3246 | TLS control. `LIST` and `STATUS` are public on Android; `PAIR` exchanges a locally generated code; other commands (`VERIFY`, `METRICS`, `UNPAIR`, `BIND`, `UNBIND`, `SET_POLICY`, `SET_GAMEPAD_SLOTS`) use `AUTH <credential> <command> <argument>` on one line. |
| UDP 3245 | Per-host, runtime-key-authenticated gamepad input and rumble. Payloads are not encrypted. |

Android advertises `controlAuth: tls-pinned-token-v1`, `tlsPort`, and `tlsReady` in `STATUS`. Clients use those fields for discovery and the pinned certificate for trust. If an older Android host lacks TLS control, upgrade the client and host before configuring virtual gamepads. Clients never send changes over plaintext.

Both control listeners share a 32-client limit. Requests are bounded to 8 KiB, with a 2.5-second deadline covering the TLS handshake and response. Mutations must also pass the private-LAN/tunnel source restriction. An Android host accepts at most 16 paired PCs, and only one PC at a time owns its active gamepad lease.

Android stores credential digests in private, backup-excluded preferences. A Linux host stores its self-signed TLS identity in `/var/lib/etherbus/hub-tls.pfx` and paired client records in `/var/lib/etherbus/hub-peers.json` (both mode `0600` inside `0700` `/var/lib/etherbus`). The PC service stores credentials and certificate pins in a private `controllers.json` beside `state.json`, and IPC returns only public pairing metadata. The service directory ACLs, or Linux `0700`/`0600` modes, protect this file.

Gamepad keys are derived independently for each configured host from the protected local master key and fresh cryptographic randomness. They rotate on service start, reconfiguration and pairing changes. Keys are provisioned over pinned TLS, and UDP goes to the authenticated TCP peer. Slot-specific key selection prevents one host's key from authenticating another host's slots. Failed TLS control-plane authorization removes the affected host's input keys. After a network failure, a key lasts only for the rest of its 35-second lease, measured monotonically. Ordinary lease renewals keep the key and do not pause input routing while they wait for network I/O.

## Acceptance

Local .NET loopback tests exercise certificate mismatch, private-state failure, credential redaction, revocation and gamepad-key rotation. JVM tests cover the authorization policy and pairing expiry/attempt rules.

Run `ControlTlsIdentityTest` on Android test devices at API 26 and at the current supported API level to exercise Keystore-backed TLS handshakes. Check fingerprint confirmation, lease ownership, and revocation interactively on the desktop and TV. You can leave USB sharing off for these checks.

## References

- [TLS 1.3, RFC 8446](https://www.rfc-editor.org/rfc/rfc8446)
- [Bearer token transport requirements, RFC 6750 section 5.3](https://www.rfc-editor.org/rfc/rfc6750#section-5.3)
- [Android Keystore](https://developer.android.com/privacy-and-security/keystore)
- [Android key purposes and digest authorization](https://developer.android.com/reference/android/security/keystore/KeyGenParameterSpec.Builder)
- [.NET TLS client authentication options](https://learn.microsoft.com/dotnet/api/system.net.security.sslclientauthenticationoptions)
