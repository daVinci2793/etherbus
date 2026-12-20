# Linux installation and operation

On Linux, the `/dev/uinput` backend exposes buttons, sticks, triggers, D-pad
input, and `EV_FF` (`FF_RUMBLE`) force feedback across `x64` and `arm64` hosts.

Suspend detachment is best effort. An operating system can suspend before a
userspace detach operation completes; the service reconciles live ports after
resume. Disconnect peripherals explicitly before sleep when a clean remote
release is required.

EtherBus's Debian package is framework-dependent. Install an APT-managed .NET 10
runtime before installing the package. A runtime installed with `dotnet-install.sh`
does not satisfy Debian package dependencies.

| Distribution | .NET runtime source |
|---|---|
| Debian 12/13, including corresponding 64-bit Raspberry Pi OS | [Microsoft's Debian feed](https://learn.microsoft.com/dotnet/core/install/linux-debian), x64 or arm64 |
| Ubuntu | [Ubuntu's archive or .NET backports feed](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install), according to the Ubuntu release |

Use one runtime feed. Microsoft no longer supplies .NET packages for current
Ubuntu releases. Install `dotnet-runtime-10.0`, or `aspnetcore-runtime-10.0` if it is
already used by other applications.

Install the matching `amd64` or `arm64` EtherBus package with `apt install ./...deb`.
On Debian, install `usbip` and `kmod` for raw USB forwarding. On Ubuntu, install
`linux-tools-common`, `linux-tools-$(uname -r)`, and `linux-modules-extra-$(uname -r)`
so both the `usbip` binary and the `vhci-hcd`/`usbip-host` kernel modules match the
running kernel.
The package requests the `vhci-hcd` and `uinput` modules at boot. After a first
installation on an already-running system, load them with `modprobe vhci-hcd`
and `modprobe uinput`, then restart `etherbus.service`.

## Local control access

The daemon runs as root for kernel USB/IP and uinput operations. Its socket is
`/run/etherbus/control.sock`, mode `0660`, owned by `root:etherbus`. Grant a local
user control with `sudo adduser USER etherbus`, then start a fresh login session.
This group grants privileged USB/gamepad control, so add only trusted users.

Authorization checks the peer UID and primary or supplementary groups from the
kernel's connection-time credentials. A non-root standalone daemon accepts only
its own UID. Standalone sockets use `$XDG_RUNTIME_DIR/etherbus-runtime/control.sock`,
or a private directory below `$XDG_STATE_HOME/etherbus` when no runtime directory
is available. Health-check clients try the system service first.

The socket admits at most eight clients, with 15-second idle/frame reads and
five-second response writes. A process lock prevents a second daemon from taking
over a live socket. A manual root run without the package's group allows root
clients only.

## State and upgrades

Administrator-authored configuration belongs under `/etc/etherbus`. Mutable
`state.json`, `gamepad.key` and private pairing credentials (`controllers.json`) live under `$STATE_DIRECTORY`, normally
`/var/lib/etherbus`. The state directory is `0700` and files are `0600`; membership
in the control group does not grant direct key access.

Startup copies legacy state and keys from `/etc/etherbus` before constructing the
gamepad worker, tightening writable legacy secret files to mode `0600` when the
source mount permits it. Existing destination files must match during migration.
Conflicts stop startup and preserve both copies for administrator recovery. The
completion record stores each migrated filename and its SHA-256 digest so
subsequent startups reject missing migrated files and detect post-migration edits
made to `/etc/etherbus` after a downgrade. Non-root state moves from
`$XDG_CONFIG_HOME/etherbus` to `$XDG_STATE_HOME/etherbus`, with the usual
`~/.config` and `~/.local/state` defaults.

Legacy source copies remain available for rollback. They are a migration-time
backup: a downgrade requires stopping EtherBus and deliberately restoring the
desired state/key pair. Review compatibility before copying newer state into an
older release.

Docker deployments must persist `/var/lib/etherbus`. During upgrade, mount the old
`/etc/etherbus` volume read-only as well as the new writable state volume.

## Hosting USB devices on Linux

A Linux node can run in `client`, `host`, or `both` role using the same
`EtherBus.Service` binary. Existing installations default to `client` whenever
`/etc/etherbus/hub.json` is absent, so package upgrades preserve client-only
machines without extra setup.

Host mode exports local physical USB peripherals through the mainline Linux
`usbip-host` kernel driver. Load the module once on the host (`sudo modprobe
usbip-host`) and add `usbip-host` to `/etc/modules-load.d/etherbus-host.conf`
when you want it loaded across reboots.

### Configure `/etc/etherbus/hub.json`

Write `/etc/etherbus/hub.json` as an administrator-owned file. The service reads
it at startup and leaves `/etc/etherbus` untouched at runtime. Runtime identity
files (`hub-tls.pfx`, `hub-peers.json`, and `hub-owned-busids.json`) stay in
`/var/lib/etherbus` with `0600` permissions.

Start from the sample shipped at `/usr/share/doc/etherbus-service/hub.json.example`:

```json
{
  "schemaVersion": 1,
  "role": "host",
  "bindAddresses": ["10.100.0.2"],
  "allowedClientCidrs": ["10.100.0.0/24"],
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
      "serialNumber": "00124B0024C1",
      "allowMassStorage": false,
      "label": "Zigbee-Coordinator"
    }
  ]
}
```

Validate the file, then restart the daemon:

```bash
etherbus-cli config validate
sudo systemctl restart etherbus.service
```

### Allowlist rules and full `hub.json` schema

Every physical USB device stays local and unbound until it matches an explicit
entry in `allowlistRules`. Two safety invariants apply unconditionally:

- Devices imported locally through `vhci_hcd`, along with root hubs and USB hubs
  (`0x09`), stay excluded from export even on a node configured with
  `"role": "both"`.
- Devices or composite interfaces advertising Mass Storage (`0x08`) stay local
  unless the matching rule sets `"allowMassStorage": true`.

#### Top-level `hub.json` fields

| Field | Type | Default | Constraints |
| --- | --- | --- | --- |
| `schemaVersion` | `int` | `1` | Must equal `1` |
| `role` | `string` | `"client"` | `"client"`, `"host"`, or `"both"` |
| `bindAddresses` | `string[]` | `[]` | Required (non-empty) for `"host"` or `"both"`. Explicit non-wildcard IPv4 addresses only (`0.0.0.0` and IPv6 rejected) |
| `allowedClientCidrs` | `string[]` | `[]` | Optional source allow list for `TCP 3240` and `TCP 3246`, up to 64 entries such as `"10.100.0.0/24"` or `"192.0.2.7"`. When set, any other source address is dropped at accept. When empty, every source is accepted and sources outside the private ranges are logged (see below) |
| `tcpKeepAliveIdleSeconds` | `int` | `10` | `5..60` |
| `tcpKeepAliveIntervalSeconds` | `int` | `3` | `1..15` |
| `tcpKeepAliveRetryCount` | `int` | `3` | `2..10` |
| `reclaimTimeoutSeconds` | `int` | `15` | `5..120` |
| `maxBoundDevices` | `int` | `16` | `1..16` (mainline Linux `MAX_BUSID` limit in `drivers/usb/usbip/stub_main.c`) |
| `staticPeers` | `object[]` | `[]` | `{ "name": "1..64 chars", "host": "<IPv4 or hostname>" }` (IPv6 rejected) |
| `allowlistRules` | `object[]` | `[]` | Array of rule objects (see below) |

The 16 `match_busid` slots are one table per kernel, shared with any other software that uses `usbip-host`. When the table has no free slot, the Hub logs one warning that splits the slots into EtherBus in use, EtherBus retained (the device was unplugged but the kernel keeps the slot until the module reloads) and external (registered by other software). The warning repeats only when that breakdown changes. EtherBus never removes external entries. To release retained slots, stop the service, run `modprobe -r usbip-host && modprobe usbip-host`, and start the service.

#### `allowlistRules[]` fields

| Field | Required | Constraints |
| --- | --- | --- |
| `id` | Yes | Unique across rules; matches `^[a-zA-Z0-9._-]{1,64}$` |
| `controllerPath` + `portChain` | Paired | Must specify both together or neither. `controllerPath`: `^[a-zA-Z0-9._:/-]+$` (rejects `..` and `vhci_hcd`); `portChain`: `^[0-9]+(\.[0-9]+)*$` |
| `hardwareId` | Optional | `VID:PID` matching `^[0-9a-fA-F]{4}:[0-9a-fA-F]{4}$` |
| `serialNumber` | Optional | Max 128 characters; requires `hardwareId` to also be set |
| `allowMassStorage` | Optional (`false`) | Must be `true` to export any device or composite interface advertising USB Mass Storage (`0x08`) |
| `label` | Optional | Human-readable display label shown in `etherbus-cli devices` and remote `LIST` |

Every rule must specify at least `controllerPath` + `portChain`, or `hardwareId`,
and **both selectors can be combined** on a single rule (all specified fields are
ANDed together):

- **Port only** (`controllerPath` + `portChain`): allows any non-storage peripheral plugged into that physical port across reboots.
- **Model only** (`hardwareId`): allows that `VID:PID` to roam across any physical USB port.
- **Model + serial** (`hardwareId` + `serialNumber`): allows one specific physical device on any port.
- **Combined port + model (+ optional serial)**: allows only that specific model (and serial) when plugged into that exact physical port.

Run `etherbus-cli devices` (or `etherbus-cli devices --json`) to read the exact
`controllerPath` and `portChain` values for plugged-in peripherals. When multiple
rules match one device, or two devices collide on one port-pinned rule, EtherBus
fails closed with `DeniedAmbiguous`.

### Network security boundary and recovery

`bindAddresses` requires explicit non-wildcard IPv4 addresses (such as a trusted
LAN address or a WireGuard/Tailscale interface IP) and rejects `0.0.0.0`. IPv6
peer addresses are outside the current USB/IP client parser scope.

Keep the two ports distinct when planning firewall rules:

- **`TCP 3246` (Control plane)**: Certificate-pinned TLS (1.2/1.3) carrying
  `PAIR`, `VERIFY`, `UNPAIR`, and authenticated `LIST` queries. Pairing uses a
  single-use 6-digit code with a 5-attempt lockout.
- **`TCP 3240` (USB/IP data plane)**: Standard Linux USB/IP v1.1.1 (`0x0111`).
  Once `OP_REQ_IMPORT` succeeds, `EtherBus.Service` hands the socket file
  descriptor straight to kernel `usbip-host` via `usbip_sockfd`. Treat the
  trusted LAN or WireGuard/Tailscale network and host firewall as the access
  boundary for `TCP 3240`; revoking a paired client token revokes `TCP 3246`
  control access only.

`allowedClientCidrs` adds a source-address check in front of both ports as a
second layer behind the firewall. With a list configured, a connection from any
other address is closed before the USB/IP or TLS handshake and logged as a
rate-limited warning (`Rejected ... source is outside allowedClientCidrs`).
Without a list, every source is accepted, and a source outside loopback,
RFC 1918, link-local, `100.64.0.0/10` (Tailscale, CGNAT), `fc00::/7` and
`fe80::/10` produces a rate-limited warning that names the setting. Set the list
to the exact client networks (for example the WireGuard subnet) to enforce it.
A source filter identifies the peer network, and the interface-aware firewall
rules below remain the access boundary.

To verify your WireGuard or firewall boundary after binding `bindAddresses` to a
tunnel interface IP (for example `192.0.2.10` on `wg0`):

1. **Enforce interface-aware firewall rules (`nftables` / `ufw`)**: Linux uses
   the weak-host model by default, so packets targeting a tunnel IP can still
   arrive over `eth0`. Allow `TCP 3240`, `TCP 3246`, and `UDP 3245` strictly on
   `iifname "wg0"` and drop unsolicited traffic on the physical LAN interface.
2. **Verify listeners and both network paths**:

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

If running over WireGuard, add `BindsTo=wg-quick@wg0.service` and
`After=wg-quick@wg0.service` in a systemd drop-in for `etherbus.service` so the
daemon waits for `wg-quick@wg0` before binding `bindAddresses` and stops when
that unit stops (`BindsTo=` follows the systemd unit lifecycle; add
`Restart=on-failure` or restart `etherbus.service` after recreating `wg0`
manually).

Accepted `TCP 3240` sockets enable `IPTOS_LOWDELAY` (`0x10`), bounded TCP
keepalives (`tcpKeepAliveIdleSeconds`, `tcpKeepAliveIntervalSeconds`,
`tcpKeepAliveRetryCount`), and aligned Linux `TCP_USER_TIMEOUT` (RFC 5482)
before kernel handoff so both idle and actively-streaming blackholed links
return the device to `Available` without rebooting the host. On Linux, hotplug
reconciliation reacts to kernel `NETLINK_KOBJECT_UEVENT` notifications (with a
calm 15-second idle sweep, 2-second polling while a client session is active,
and 1-second polling while any device is reclaiming). On daemon restart, EtherBus reconciles live `usbip_status` for its
tracked bus IDs and clears orphaned kernel sessions. It removes the `match_busid`
entry when it unbinds a device it owns. When a bound device is unplugged, the
kernel keeps that entry (`STUB_BUSID_ADDED`) until the device returns, and each
such entry uses one of the 16 `match_busid` slots; `sudo modprobe -r usbip-host`
followed by `sudo modprobe usbip-host` clears them.

### Headless administration (`etherbus-cli`)

The Debian package installs `/usr/bin/etherbus-cli`, talking over
`/run/etherbus/control.sock` with kernel `SO_PEERCRED` peer checks. Every
command accepts `--json` for scripting.

| Command | Required local privilege | Purpose |
| --- | --- | --- |
| `etherbus-cli status` | `etherbus` group or `root` | Show node role, driver health, TLS fingerprint, and bind counts |
| `etherbus-cli devices` | `etherbus` group or `root` | List physical devices, policy outcomes, kernel state, and raw client IP |
| `etherbus-cli metrics` | `etherbus` group or `root` | Display local operational counters, gauges, and latency histograms |
| `etherbus-cli remote-metrics <host>` | `etherbus` group or `root` | Fetch sanitized runtime counters from a paired Linux or Android host over TLS `3246` |
| `etherbus-cli peers list` | `etherbus` group or `root` | List paired `TCP 3246` control clients |
| `etherbus-cli config validate` | `etherbus` group or `root` | Validate `/etc/etherbus/hub.json` through the daemon |
| `etherbus-cli --version` | Any user (offline) | Print binary version, git commit metadata, and .NET runtime/architecture |
| `sudo etherbus-cli pair` | `root` (`uid == 0`) | Display the 64-hex TLS fingerprint and issue a single-use 6-digit code |
| `sudo etherbus-cli peers revoke <id>` | `root` (`uid == 0`) | Revoke a paired client's `TCP 3246` token |
| `sudo etherbus-cli detach <busId>` | `root` (`uid == 0`) | Write `-1` to `usbip_sockfd` and reclaim a bound device |

To connect a client across routed subnets or WireGuard where LAN broadcasts do
not traverse, add the host under `staticPeers` in `hub.json` (or save its IP in
`EtherBus.UI`), pair once using the fingerprint and code from `sudo etherbus-cli
pair`, and attach normally.

### Headless Linux gamepad streaming (`evdev` -> UDP `3245`)

Linux hubs (`role: "host"` or `role: "both"`) automatically discover physical USB
and Bluetooth gamepads exposed under `/dev/input/event*` and advertise them in
authenticated `TCP 3246` `LIST` responses (`gamepads[]`) with zero `hub.json`
edits required:

- **Authoritative PC leases**: Paired Windows or Linux gaming machines push
  slot assignments via `SET_GAMEPAD_SLOTS` over pinned TLS `3246`. Leases and
  32-byte HMAC keys stay strictly in memory under a monotonic lease TTL
  (`35s` default), expiring cleanly if the gaming machine disconnects and
  revoking immediately on `UNPAIR` or `sudo etherbus-cli peers revoke <id>`.
- **Multi-PC & anti-loopback safety**: Only one paired client holds an active
  gamepad lease at a time (conflicting clients receive `LEASE_BUSY`). Locally
  created `/dev/uinput` virtual pads (`/sys/devices/virtual/input/`), imported
  `/vhci_hcd.` virtual devices, `BUS_VIRTUAL`, and unverified userspace `uhid`
  nodes are strictly excluded from gamepad discovery.
- **Bidirectional `EV_FF` rumble**: Reverse authenticated 36-byte `EBRB` rumble
  frames actuate physical vibration motors via `EVIOCSFF` + `EV_FF` (with a
  15-second hardware fail-safe ceiling and immediate zeroing + `EVIOCRMFF` on
  disconnect, lease expiry, or revocation).
- **`usbip-host` mutual exclusion**: When a USB gamepad is also matched by a
  `hub.json` raw USB export rule, an active gamepad lease automatically yields
  the idle controller back to Linux's native input driver (`xpad`,
  `hid-playstation`, `hid-generic`) without disrupting active raw USB/IP
  sessions.

## Observability and diagnostics

`EtherBus.Service` emits local-first metrics, traces, and structured logs with
zero outbound telemetry traffic by default:

- **CLI snapshot**: Run `etherbus-cli metrics` or `etherbus-cli metrics --json`
  for counters, gauges, and latency histograms covering virtual gamepad packets,
  HMAC rejections, dead-man neutralizations, USB/IP handoffs, kernel reclaims,
  netlink overflows, and IPC/TLS requests.
- **Live counters and tracing**: Attach standard .NET diagnostic tools directly
  to the running daemon (`dotnet-counters monitor --name EtherBus.Service
  --counters EtherBus.Service` and `dotnet-trace collect --name EtherBus.Service
  --providers "EtherBus-Service:0:5,Microsoft-Extensions-Logging:4:4,Microsoft-Diagnostics-DiagnosticSource:0:5:FilterAndPayloadSpecs=EtherBus.Service"`).
- **Runtime log controls**: Set `ETHERBUS_LOG_LEVEL` (`Trace`, `Debug`,
  `Information`, `Warning`, `Error`, `Critical`) and `ETHERBUS_LOG_FORMAT=json`
  (single-line UTC JSON with correlation scopes for containers and log shippers)
  in the systemd drop-in or container environment without rebuilding.
- **Windows Service sinks**: When running as an installed Windows Service in
  Session 0, lifecycle, security, and error events log to the Windows
  **Application** Event Log under source `EtherBusService` and stream to native
  ETW under provider `EtherBus-Service` (alongside `Microsoft-Extensions-Logging`,
  `System.Diagnostics.Metrics`, and `Microsoft-Diagnostics-DiagnosticSource`).
- **Opt-in OpenTelemetry OTLP export**: External telemetry export is disabled by
  default and ignores inherited `OTEL_EXPORTER_OTLP_*` environment variables. To
  export traces, metrics, and logs to an OTLP collector (Grafana LGTM, Aspire
  Dashboard, Tempo, or Prometheus OTLP), write an administrator-owned
  `/etc/etherbus/telemetry.json` (Linux) or `%ProgramData%\EtherBus\telemetry.json`
  (Windows):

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

  Endpoints containing embedded credentials are rejected, non-loopback plaintext
  `http://` endpoints log a startup warning, and collector outages drop batches
  asynchronously inside bounded queues without interrupting USB/IP or gamepad
  sessions.

## Service and package checks

Remote gamepad and policy changes require [control pairing](CONTROL-PAIRING.md).
The Debian package installs `/usr/bin/etherbus-service` as a wrapper around
`/usr/lib/etherbus/EtherBus.Service`. Use `etherbus-service --pair HOST` through
the authorized local socket, compare the full Android fingerprint, then enter the
code on standard input. The `--list-paired`, `--unpair HOST` and
`--forget-local HOST` commands manage the service's credentials without exposing
them.

The unit preserves writable USB/IP connection records in `/run/vhci_hcd`.
Tmpfiles creates that directory via basename `etherbus.conf` so administrator
overrides in `/etc/tmpfiles.d/etherbus.conf` take precedence; it survives daemon
restarts so already-attached ports remain identifiable. The systemd sandbox leaves
USB sysfs and `/dev/uinput` available and permits netlink for network-interface
discovery.

Maintainer scripts preserve administrator disablement, guard optional systemd
helpers in `postrm` so removal and purge rely solely on Essential packages, and
use Debian's `deb-systemd-invoke` policy checks. Purging removes EtherBus
configuration/state but retains the system group and USB/IP runtime records.

`dev.ps1 linux-docker-test` runs portable .NET tests and checks root-service IPC
from a supplementary group member and an unrelated user. It also checks socket
permissions and key confidentiality. Real `systemd`, kernel attach/detach,
uinput, and suspend/resume acceptance require a suitable Linux test machine.

References: [Linux USB/IP protocol specification](https://docs.kernel.org/usb/usbip_protocol.html),
[systemd execution sandbox](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html),
[Unix socket credentials](https://man7.org/linux/man-pages/man7/unix.7.html),
[Debian service helpers](https://manpages.debian.org/trixie/init-system-helpers/deb-systemd-helper.1p.en.html),
[FHS variable state](https://refspecs.linuxfoundation.org/FHS_3.0/fhs/ch05s08.html).
