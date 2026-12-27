# Configuration, Control Plane, Data Plane & CLI Contracts (`002-symmetric-node-headless-hub`)

## 1. Read-Only Declarative Host Configuration (`/etc/etherbus/hub.json`)

An administrator edits `/etc/etherbus/hub.json`; the service only reads it. If the file is absent, the service defaults to `role: "client"` so existing clients keep working after an upgrade. The service stores its TLS identity and peer credentials in `0600` files under `$STATE_DIRECTORY` (`/var/lib/etherbus/`, mode `0700`).

```json
{
  "schemaVersion": 1,
  "role": "host",
  "bindAddresses": ["192.0.2.10"],
  "tcpKeepAliveIdleSeconds": 10,
  "tcpKeepAliveIntervalSeconds": 3,
  "tcpKeepAliveRetryCount": 3,
  "reclaimTimeoutSeconds": 15,
  "maxBoundDevices": 16,
  "staticPeers": [
    {
      "name": "workshop-pi",
      "host": "192.0.2.7"
    }
  ],
  "allowlistRules": [
    {
      "id": "serial-port-3",
      "controllerPath": "platform/scb/fd500000.pcie/pci0000:00/0000:00:00.0/0000:01:00.0",
      "portChain": "1.3",
      "allowMassStorage": false,
      "label": "Switch-Console-Port3"
    },
    {
      "id": "zigbee-coordinator",
      "hardwareId": "10c4:ea60",
      "serialNumber": "EXAMPLE-001",
      "allowMassStorage": false,
      "label": "Zigbee-Stick"
    }
  ]
}
```

## 2. Exact `v2` Pinned-TLS Control Plane Contract (`TCP 3246`)

`RemoteControlClient.cs` and `UsbIpBackend.cs` exchange UTF-8 lines terminated by `\n` (at most 8192 bytes). The client pins the server's TLS certificate by its 64-digit SHA-256 fingerprint.

- **Pairing (`PAIR`)**:
  - Request: `PAIR {"code":"123456","name":"DESKTOP-WIN11"}\n`
  - Response (OK): `{"status":"OK","serverId":"<64-hex-cert-sha256>","clientId":"<guid>","token":"<32-hex-token>"}\n`
  - Response (Invalid / Locked out after 5 failed attempts): `{"status":"DENIED","message":"Invalid, expired, or locked pairing code."}\n`
- **Authenticated commands** (prefixed `AUTH <32-hex-token> `):
  - `VERIFY` -> `{"status":"OK","role":"host","maxBoundDevices":16}\n`
  - `UNPAIR` -> `{"status":"OK"}\n`
  - `LIST` -> `{"status":"OK","devices":[{"busid":"1-1.3","vid":"10c4","pid":"ea60","description":"Switch-Console-Port3","kernelStatus":"Available","activeRemoteIp":null}]}\n`
  - Unauthorized token -> `{"status":"UNAUTHORIZED"}\n`
- **Client Query Order (`UsbIpBackend.QueryHostAsync`)**:
  - If the host is paired in `ControlCredentialStore`, query `AUTH <token> LIST` on pinned-TLS `TCP 3246` first (parsing lowercase `busid`, `vid`, `pid`, `description`), falling back to legacy `TCP 3241` `LIST` for existing Android `v2` hosts.

## 3. Linux USB/IP Data Plane Contract (`TCP 3240`)

- **Network security boundary**: `TCP 3240` (`OP_REQ_DEVLIST`/`OP_REQ_IMPORT`) carries unauthenticated raw USB/IP v1.1.1 (`0x0111`). `LinuxUsbIpHostListener` binds strictly to explicit non-wildcard IPv4 `BindAddresses` (rejecting `0.0.0.0`), and host firewall + trusted LAN or WireGuard/Tailscale overlay enforce network access. Revoking a `TCP 3246` token revokes control-plane access only.
- **`match_busid` lifecycle**: EtherBus registers `add <busid>` only when an enumerated physical device matches an `AllowlistRule` and immediately writes `del <busid>` on unbind, unplug, error rollback, and startup cleanup of unallowed EtherBus-owned bus IDs (never clobbering externally owned entries).
- **Keepalive + `usbip_sockfd` handoff**: Before handing an accepted socket fd to `/sys/bus/usb/devices/<busid>/usbip_sockfd`, configure `SO_KEEPALIVE`, `TCP_KEEPIDLE`, `TCP_KEEPINTVL`, and `TCP_KEEPCNT` from `HubConfiguration`, transfer fd ownership per the proven `T001` sequence without `shutdown()`, record `ActiveRemoteIp`, and track async `-1` teardown until `usbip_status == 1` (`Available`) or `Error` quarantine.

## 4. Hardened Local IPC & `etherbus-cli` Contract (`/run/etherbus/control.sock`)

`IpcTransportListener` extracts immutable `IpcPeerIdentity` (`SO_PEERCRED` `Uid`/`Gid` on Linux; elevation on Windows) per connection and passes it to `NamedPipeIpcServer` for per-command authorization (missing credentials fail closed). `etherbus-cli` runs via `/usr/bin/etherbus-cli` invoking `EtherBus.Service`'s extended `ControlCommandLine`:

| IPC Command | Required `IpcPeerIdentity` | `etherbus-cli` Subcommand |
| --- | --- | --- |
| `GetHubStatus` | `etherbus` group or `IsAdmin` | `etherbus-cli status [--json]` |
| `ListHubDevices` | `etherbus` group or `IsAdmin` | `etherbus-cli devices [--json]` |
| `ListHubPeers` | `etherbus` group or `IsAdmin` | `etherbus-cli peers list [--json]` |
| `ValidateHubConfig` | `etherbus` group or `IsAdmin` | `etherbus-cli config validate [--file /etc/etherbus/hub.json] [--json]` |
| `CreateHubPairingCode` | **`IsAdmin` (`uid == 0`) ONLY** | `sudo etherbus-cli pair [--ttl 120] [--json]` (prints 64-hex cert fingerprint + 6-digit code) |
| `RevokeHubPeer` | **`IsAdmin` (`uid == 0`) ONLY** | `sudo etherbus-cli peers revoke <clientId> [--json]` (notes control-plane scope) |
| `ForceDetachHubDevice` | **`IsAdmin` (`uid == 0`) ONLY** | `sudo etherbus-cli detach <busId> [--json]` |
