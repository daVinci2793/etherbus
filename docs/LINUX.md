# Linux installation and operation

The same `x64` or `arm64` package can [host USB devices](#hosting-usb-devices-on-linux), [stream physical gamepads](#headless-linux-gamepad-streaming-evdev---udp-3245), or run on the PC that uses them. A fresh installation runs as a client. To share local devices as well, set `"role": "both"` in `/etc/etherbus/hub.json`.

On the client, `/dev/uinput` exposes the virtual gamepad's buttons, sticks, triggers, D-pad, and `EV_FF` (`FF_RUMBLE`) force feedback. If another machine needs a USB device when this PC goes to sleep, detach it first. Linux can suspend before a detach finishes, so the service checks the live ports again on resume.

The EtherBus Debian package is framework-dependent, so install an APT-managed .NET 10 runtime before you install the package. A runtime installed with `dotnet-install.sh` doesn't satisfy Debian package dependencies.

| Distribution | .NET runtime source |
|---|---|
| Debian 12/13, including corresponding 64-bit Raspberry Pi OS | [Microsoft's Debian feed](https://learn.microsoft.com/dotnet/core/install/linux-debian), x64 or arm64 |
| Ubuntu | [Ubuntu's archive or .NET backports feed](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install), according to the Ubuntu release |

Use only one runtime feed. Microsoft doesn't publish .NET packages for current Ubuntu releases. Install `dotnet-runtime-10.0`, or `aspnetcore-runtime-10.0` if other applications on the machine already use it.

Install the EtherBus package for your architecture (`amd64` or `arm64`) with `apt install ./...deb`. Raw USB forwarding on Debian needs `usbip` and `kmod`. On Ubuntu, install `linux-tools-common`, `linux-tools-$(uname -r)`, and `linux-modules-extra-$(uname -r)` so that the `usbip` binary and the `vhci-hcd`/`usbip-host` kernel modules both match the running kernel. The package requests the `vhci-hcd` and `uinput` modules at boot. After a first installation on a system that's already running, load them with `modprobe vhci-hcd` and `modprobe uinput`, then restart `etherbus.service`.

## Local control access

The daemon runs as root for kernel USB/IP and uinput operations. Its socket is `/run/etherbus/control.sock`, mode `0660`, owned by `root:etherbus`. To give a local user control, run `sudo adduser USER etherbus`, then have that user start a fresh login session. Membership in this group grants privileged USB and gamepad control, so add only trusted users.

The daemon authorizes a client by its peer UID and its primary or supplementary groups, taken from the credentials the kernel records at connection time. A standalone daemon that isn't running as root accepts only its own UID. Standalone sockets use `$XDG_RUNTIME_DIR/etherbus-runtime/control.sock`, or a private directory below `$XDG_STATE_HOME/etherbus` when no runtime directory is available. Health-check clients try the system service first.

The socket admits at most eight clients. Idle and frame reads time out after 15 seconds, and response writes after five. A process lock stops a second daemon from taking over a live socket. If you start the daemon as root by hand without the package's group, it accepts root clients only.

## State and upgrades

Configuration written by administrators belongs under `/etc/etherbus`. Mutable files live under `$STATE_DIRECTORY`, normally `/var/lib/etherbus`: `state.json`, `gamepad.key` and the private pairing credentials in `controllers.json`. The state directory is `0700` and its files are `0600`, so membership in the control group doesn't grant direct access to the keys.

Before it constructs the gamepad worker, startup copies legacy state and keys from `/etc/etherbus`. When the source mount permits it, startup also tightens writable legacy secret files to mode `0600`. Any destination file that already exists must match its source. A conflict stops startup and keeps both copies so an administrator can recover. The completion record stores each migrated filename with its SHA-256 digest. Later startups use it to reject missing migrated files and to detect post-migration edits made to `/etc/etherbus` after a downgrade. For non-root daemons, state moves from `$XDG_CONFIG_HOME/etherbus` to `$XDG_STATE_HOME/etherbus`, with the usual `~/.config` and `~/.local/state` defaults.

The legacy source copies stay available for rollback, but they're only a backup taken at migration time. To downgrade, stop EtherBus and deliberately restore the state/key pair you want. Review compatibility before you copy newer state into an older release.

Docker deployments must persist `/var/lib/etherbus`. During an upgrade, mount the old `/etc/etherbus` volume read-only alongside the new writable state volume.

## Hosting USB devices on Linux

`EtherBus.Service` starts the host listeners only when `hub.json` sets `role` to `host` or `both` and the kernel's `usbip-host` driver is available. Without the file, an existing client stays in `client` mode across package upgrades.

Load the module with `sudo modprobe usbip-host`. To load it at boot, add `usbip-host` to `/etc/modules-load.d/etherbus-host.conf`.

### Configure `/etc/etherbus/hub.json`

Write `/etc/etherbus/hub.json` as an administrator-owned file. The service reads it at startup and leaves `/etc/etherbus` untouched at runtime. Runtime identity files stay in `/var/lib/etherbus` with `0600` permissions: `hub-tls.pfx`, `hub-peers.json`, and `hub-owned-busids.json`.

For virtual gamepads alone, use the [gamepad host example](../README.md#linux-including-raspberry-pi-os) with an empty `allowlistRules` array. For USB/IP, start from `/usr/share/doc/etherbus-service/hub.json.example`. The example below shows two ways to select USB devices: by physical port or by model and serial number. Replace the example addresses and device identifiers with your own.

```json
{
  "schemaVersion": 1,
  "role": "host",
  "bindAddresses": ["192.0.2.10"],
  "allowedClientCidrs": ["192.0.2.0/24"],
  "tcpKeepAliveIdleSeconds": 10,
  "tcpKeepAliveIntervalSeconds": 3,
  "tcpKeepAliveRetryCount": 3,
  "reclaimTimeoutSeconds": 15,
  "maxBoundDevices": 16,
  "staticPeers": [],
  "allowlistRules": [
    {
      "id": "console-port-3",
      "controllerPath": "pci0000:00/0000:00:14.0",
      "portChain": "1.3",
      "allowMassStorage": false,
      "label": "Switch-Console-Port3"
    },
    {
      "id": "zigbee-stick",
      "hardwareId": "10c4:ea60",
      "serialNumber": "EXAMPLE-001",
      "allowMassStorage": false,
      "label": "Zigbee-Coordinator"
    }
  ]
}
```

With the daemon running, check that validation reports the intended role and number of rules before restarting it:

```bash
sudo etherbus-cli config validate
sudo systemctl restart etherbus.service
```

### Allowlist rules and full `hub.json` schema

`allowlistRules` controls raw USB/IP exports. A device stays local unless it matches a rule, with two further restrictions:

- EtherBus never exports devices imported locally through `vhci_hcd`, root hubs, or USB hubs (`0x09`), even on a node configured with `"role": "both"`.
- A device or composite interface that advertises Mass Storage (`0x08`) stays local unless the matching rule sets `"allowMassStorage": true`.

#### Top-level `hub.json` fields

| Field | Type | Default | Constraints |
| --- | --- | --- | --- |
| `schemaVersion` | `int` | `1` | Must equal `1` |
| `role` | `string` | `"client"` | `"client"`, `"host"`, or `"both"` |
| `bindAddresses` | `string[]` | `[]` | Required (non-empty) for `"host"` or `"both"`. Explicit non-wildcard IPv4 addresses only (`0.0.0.0` and IPv6 rejected) |
| `allowedClientCidrs` | `string[]` | `[]` | Optional source allow list for `TCP 3240` and `TCP 3246`, up to 64 entries such as `"192.0.2.0/24"` or `"192.0.2.7"`. When set, any other source address is dropped at accept. When empty, every source is accepted and sources outside the private ranges are logged (see below) |
| `tcpKeepAliveIdleSeconds` | `int` | `10` | `5..60` |
| `tcpKeepAliveIntervalSeconds` | `int` | `3` | `1..15` |
| `tcpKeepAliveRetryCount` | `int` | `3` | `2..10` |
| `reclaimTimeoutSeconds` | `int` | `15` | `5..120` |
| `maxBoundDevices` | `int` | `16` | `1..16` (mainline Linux `MAX_BUSID` limit in `drivers/usb/usbip/stub_main.c`) |
| `staticPeers` | `object[]` | `[]` | `{ "name": "1..64 chars", "host": "<IPv4 or hostname>" }` (IPv6 rejected) |
| `allowlistRules` | `object[]` | `[]` | Array of rule objects (see below) |

Each kernel has one table of 16 `match_busid` slots, shared with any other software that uses `usbip-host`. When the table has no free slot, the Hub logs one warning that sorts the slots into three groups: EtherBus in use, EtherBus retained, and external. A retained slot belongs to a device that was unplugged; the kernel keeps the slot until the module reloads. External slots were registered by other software. The warning repeats only when that breakdown changes. EtherBus never removes external entries. To release retained slots, stop the service, run `modprobe -r usbip-host && modprobe usbip-host`, and start the service again.

#### `allowlistRules[]` fields

| Field | Required | Constraints |
| --- | --- | --- |
| `id` | Yes | Unique across rules; matches `^[a-zA-Z0-9._-]{1,64}$` |
| `controllerPath` + `portChain` | Paired | Must specify both together or neither. `controllerPath`: `^[a-zA-Z0-9._:/-]+$` (rejects `..` and `vhci_hcd`); `portChain`: `^[0-9]+(\.[0-9]+)*$` |
| `hardwareId` | Optional | `VID:PID` matching `^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$` |
| `serialNumber` | Optional | Max 128 characters; requires `hardwareId` to also be set |
| `allowMassStorage` | Optional (`false`) | Must be `true` to export any device or composite interface advertising USB Mass Storage (`0x08`) |
| `label` | Optional | Max 64 printable characters; display label shown in `etherbus-cli devices` and remote `LIST` |

Select a port with `controllerPath` and `portChain`, a model with `hardwareId`, or both. All fields in a rule must match the same device.

| Rule shape | Fields | What it allows |
| --- | --- | --- |
| Port only | `controllerPath` + `portChain` | Any non-storage peripheral plugged into that physical port, across reboots |
| Model only | `hardwareId` | That `VID:PID` on any physical USB port |
| Model + serial | `hardwareId` + `serialNumber` | One specific physical device on any port |
| Combined port + model (+ optional serial) | `controllerPath` + `portChain` + `hardwareId` (+ `serialNumber`) | Only that specific model (and serial) when plugged into that exact physical port |

To read the exact `controllerPath` and `portChain` values for plugged-in peripherals, run `etherbus-cli devices` or `etherbus-cli devices --json`. If several rules match one device, or two devices collide on one port-pinned rule, EtherBus fails closed with `DeniedAmbiguous`.

### Network security boundary and recovery

`bindAddresses` requires explicit non-wildcard IPv4 addresses, such as a trusted LAN address or a WireGuard/Tailscale interface IP, and rejects `0.0.0.0`. The USB/IP client parser doesn't handle IPv6 peer addresses.

Plan firewall rules for the two TCP ports separately:

- **`TCP 3246` (Control plane)**: Certificate-pinned TLS (1.2/1.3) carries `PAIR`, `VERIFY`, `UNPAIR`, `METRICS`, `SET_GAMEPAD_SLOTS`, and authenticated `LIST` queries. Pairing uses a single-use 6-digit code and locks out after 5 attempts.
- **`TCP 3240` (USB/IP data plane)**: Standard Linux USB/IP v1.1.1 (`0x0111`). Once `OP_REQ_IMPORT` succeeds, `EtherBus.Service` hands the socket file descriptor straight to the kernel's `usbip-host` through `usbip_sockfd`. The access boundary for this port is the trusted LAN or WireGuard/Tailscale network, together with the host firewall. Revoking a paired client's token revokes only its `TCP 3246` control access.

Use `allowedClientCidrs` to restrict both listeners to specific clients or subnets. For example, `["192.0.2.7/32"]` admits one IPv4 address. The hub closes other connections before the USB/IP or TLS handshake and logs a rate-limited warning (`Rejected ... source is outside allowedClientCidrs`).

An empty or omitted list accepts every source. In that case the hub logs a rate-limited warning for sources outside loopback, RFC 1918, link-local, `100.64.0.0/10` (Tailscale, CGNAT), `fc00::/7`, and `fe80::/10`.

The source address alone doesn't tell you which interface a packet arrived on. After setting `bindAddresses` to a tunnel address (for example `192.0.2.10` on `wg0`), check the firewall from inside and outside the tunnel:

1. Enforce interface-aware firewall rules with `nftables` or `ufw`. Linux uses the weak-host model by default, so packets addressed to a tunnel IP can still arrive over `eth0`. Allow `TCP 3240`, `TCP 3246`, and `UDP 3245` only on `iifname "wg0"`, and drop unsolicited traffic on the physical LAN interface.
2. Check the listeners and both network paths:

```bash
# 1. Confirm listeners bind strictly to the tunnel IP
ss -tlnp | grep -E '3240|3246'

# 2. From a LAN host outside WireGuard, confirm TCP 3240/3246 to BOTH
#    the LAN IP and the tunnel IP are dropped or refused:
nc -zv -w 2 <lan-ip> 3240       # Expected: refused or timed out
nc -zv -w 2 <tunnel-ip> 3240    # Expected: refused or timed out from LAN

# 3. From the authorized WireGuard peer over wg0, confirm control access works:
nc -zv -w 2 <tunnel-ip> 3246    # Expected: succeeded
```

Over WireGuard, add `BindsTo=wg-quick@wg0.service` and `After=wg-quick@wg0.service` in a systemd drop-in for `etherbus.service`. The daemon then waits for `wg-quick@wg0` before binding `bindAddresses`, and stops when that unit stops. `BindsTo=` follows the systemd unit lifecycle, so if you recreate `wg0` manually, add `Restart=on-failure` or restart `etherbus.service` afterwards.

Before handing a `TCP 3240` socket to the kernel, the hub sets `IPTOS_LOWDELAY` (`0x10`), TCP keepalives (`tcpKeepAliveIdleSeconds`, `tcpKeepAliveIntervalSeconds`, `tcpKeepAliveRetryCount`), and a matching Linux `TCP_USER_TIMEOUT` (RFC 5482). If the link goes silent, these timeouts let the kernel release idle and active sessions without a host reboot.

EtherBus responds to kernel `NETLINK_KOBJECT_UEVENT` notifications and also checks for device changes every 15 seconds when idle, every 2 seconds during a client session, and every second while reclaiming a device. After a daemon restart it checks `usbip_status` for the bus IDs it owns and clears orphaned sessions.

When EtherBus unbinds a device it owns, it removes the `match_busid` entry. Unplugging a bound device can leave the kernel entry in `STUB_BUSID_ADDED`, which still consumes one of the 16 slots. See [the kernel slot limit](#top-level-hubjson-fields) before reloading `usbip-host`.

### Headless administration (`etherbus-cli`)

The Debian package installs `/usr/bin/etherbus-cli`, which talks to the daemon over `/run/etherbus/control.sock` with kernel `SO_PEERCRED` peer checks. Every command accepts `--json` for scripting.

| Command | Required local privilege | Purpose |
| --- | --- | --- |
| `etherbus-cli status` | `etherbus` group or `root` | Show node role, driver health, TLS fingerprint, and bind counts |
| `etherbus-cli devices` | `etherbus` group or `root` | List physical devices, policy outcomes, kernel state, and raw client IP |
| `etherbus-cli metrics` | `etherbus` group or `root` | Display local operational counters, gauges, and latency histograms |
| `etherbus-cli remote-metrics <host>` | `etherbus` group or `root` | Fetch sanitized runtime counters from a paired Linux or Android host over TLS `3246` |
| `etherbus-cli peers list` | `etherbus` group or `root` | List paired `TCP 3246` control clients |
| `etherbus-cli config validate [--file <path>]` | `etherbus` group or `root` (`--file` requires `root`) | Validate `/etc/etherbus/hub.json` (or an alternate file as `root`) through the daemon |
| `etherbus-cli --version` | Any user (offline) | Print binary version, git commit metadata, and .NET runtime/architecture |
| `sudo etherbus-cli pair [--ttl <sec>]` | `root` (`uid == 0`) | Display the 64-hex TLS fingerprint and issue a single-use 6-digit code (`15..300` s, default `120` s) |
| `sudo etherbus-cli peers revoke <id>` | `root` (`uid == 0`) | Revoke a paired client's `TCP 3246` token |
| `sudo etherbus-cli detach <busId>` | `root` (`uid == 0`) | Write `-1` to `usbip_sockfd` and reclaim a bound device |

LAN broadcasts don't cross routed subnets or WireGuard. To connect a client across them, add the host under `staticPeers` in `hub.json` or save its IP in `EtherBus.UI`. Then pair once with the fingerprint and code from `sudo etherbus-cli pair`, and attach normally.

### Headless Linux gamepad streaming (`evdev` -> UDP `3245`)

Once the hub is running, connect a USB controller or pair a Bluetooth controller with Linux. Run `etherbus-cli status` to see how many gamepads the hub detected under `/dev/input/event*`. Paired PCs see these devices in `gamepads[]` in the authenticated `LIST` response on TCP `3246`, even when there are no USB/IP export rules.

- The PC sends its slot assignments with `SET_GAMEPAD_SLOTS` over pinned TLS on TCP `3246`. The hub keeps the lease and its 32-byte HMAC keys in memory. If the PC stops renewing, the lease expires after 35 seconds by default, measured on a monotonic clock. `UNPAIR` or `sudo etherbus-cli peers revoke <id>` ends it immediately.
- Only one PC can hold the lease at a time. If a second PC reports `LEASE_BUSY`, release the first PC's lease or wait for it to expire.
- To prevent input from looping back to the sender, discovery excludes locally created `/dev/uinput` gamepads (`/sys/devices/virtual/input/`), imported `/vhci_hcd.` virtual devices, `BUS_VIRTUAL`, and unverified userspace `uhid` nodes.
- Rumble travels in the reverse direction: authenticated 36-byte UDP rumble frames (header `0x45 0x42 0x01 0x10`) drive the physical vibration motors through `EVIOCSFF` + `EV_FF`. A 15-second hardware fail-safe ceiling applies. On disconnect, lease expiry, or revocation, the hub zeroes the motors immediately and calls `EVIOCRMFF`.
- If a `hub.json` raw USB export rule also matches a USB gamepad, an active gamepad lease automatically yields the idle controller back to Linux's native input driver (`xpad`, `hid-playstation`, `hid-generic`). Active raw USB/IP sessions continue undisturbed.

## Observability and diagnostics

By default, `EtherBus.Service` keeps its metrics, traces, and structured logs local and sends no outbound telemetry traffic:

- For a snapshot, run `etherbus-cli metrics` or `etherbus-cli metrics --json`. It reports counters, gauges, and latency histograms for virtual gamepad packets, HMAC rejections, dead-man neutralizations, USB/IP handoffs, kernel reclaims, netlink overflows, and IPC/TLS requests.
- For live counters and tracing, attach standard .NET diagnostic tools directly to the running daemon: `dotnet-counters monitor --name EtherBus.Service --counters EtherBus.Service` and `dotnet-trace collect --name EtherBus.Service --providers "EtherBus-Service:0:5,Microsoft-Extensions-Logging:4:4,Microsoft-Diagnostics-DiagnosticSource:0:5:FilterAndPayloadSpecs=EtherBus.Service"`.
- To adjust logging without rebuilding, set `ETHERBUS_LOG_LEVEL` (`Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`) and `ETHERBUS_LOG_FORMAT=json` in the systemd drop-in or container environment. The JSON format writes single-line UTC JSON with correlation scopes for containers and log shippers.
- As an installed Windows Service in Session 0, the service logs lifecycle, security, and error events to the Windows **Application** Event Log under source `EtherBusService`. The same events stream to native ETW under provider `EtherBus-Service`, alongside `Microsoft-Extensions-Logging`, `System.Diagnostics.Metrics`, and `Microsoft-Diagnostics-DiagnosticSource`.
- OpenTelemetry OTLP export is opt-in. External telemetry export is off by default and ignores inherited `OTEL_EXPORTER_OTLP_*` environment variables. To export traces, metrics, and logs to an OTLP collector (Grafana LGTM, Aspire Dashboard, Tempo, or Prometheus OTLP), write an administrator-owned `/etc/etherbus/telemetry.json` (Linux) or `%ProgramData%\EtherBus\telemetry.json` (Windows):

  ```json
  {
    "enabled": true,
    "otlpEndpoint": "https://otel.lan.example:4318",
    "protocol": "HttpProtobuf",
    "serviceName": "etherbus-hub-01",
    "traceSamplingRatio": 1.0,
    "metricExportIntervalSeconds": 15,
    "exportTimeoutSeconds": 2,
    "maxQueueSize": 2048
  }
  ```

  The service rejects endpoints that contain embedded credentials and logs a startup warning for non-loopback plaintext `http://` endpoints. If the collector goes down, batches are dropped asynchronously inside bounded queues, and USB/IP and gamepad sessions keep running.

## Service and package checks

The Debian package installs `/usr/bin/etherbus-service`, a wrapper around `/usr/lib/etherbus/EtherBus.Service`. For [control pairing](CONTROL-PAIRING.md), run `etherbus-service --pair HOST` as root or a member of the `etherbus` group. Compare the full fingerprint with the one displayed on the Linux or Android TV host before entering the code. Use `--list-paired`, `--unpair HOST`, and `--forget-local HOST` to manage the service's credentials without exposing them.

The unit preserves writable USB/IP connection records in `/run/vhci_hcd`. Tmpfiles creates that directory from the basename `etherbus.conf`, so an administrator override in `/etc/tmpfiles.d/etherbus.conf` takes precedence. The directory survives daemon restarts, which keeps already-attached ports identifiable. The systemd sandbox leaves USB sysfs and `/dev/uinput` available and permits netlink for network-interface discovery.

The maintainer scripts preserve an administrator's decision to disable the service and use Debian's `deb-systemd-invoke` policy checks. In `postrm` they guard the optional systemd helpers, so that removal and purge rely solely on Essential packages. Purging removes EtherBus configuration and state but keeps the system group and the USB/IP runtime records.

`dev.ps1 linux-docker-test` runs the portable .NET tests and checks root-service IPC from a supplementary group member and from an unrelated user. It also checks socket permissions and key confidentiality. Acceptance testing of real `systemd`, kernel attach/detach, uinput, and suspend/resume needs a suitable Linux test machine.

References: [Linux USB/IP protocol specification](https://docs.kernel.org/usb/usbip_protocol.html), [systemd execution sandbox](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html), [Unix socket credentials](https://man7.org/linux/man-pages/man7/unix.7.html), [Debian service helpers](https://manpages.debian.org/trixie/init-system-helpers/deb-systemd-helper.1p.en.html), [FHS variable state](https://refspecs.linuxfoundation.org/FHS_3.0/fhs/ch05s08.html).
