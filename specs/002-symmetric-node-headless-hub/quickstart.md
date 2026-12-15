# Quickstart & Validation Guide: Symmetric Node & Linux USB/IP Host (`002-symmetric-node-headless-hub`)

## 1. Phase 1 Expanded Kernel Spike (Run FIRST Before Higher Layers)

On a Linux VM with mainline kernel modules (`dummy_hcd`, `libcomposite`, `usbip-core`, `usbip-host`, `vhci-hcd`) and running `systemd`:
1. Instantiate a virtual CDC-ACM serial gadget via `configfs` bound to `dummy_udc.0` with an active gadget-side echo responder on `/dev/ttyGS0`.
2. Run the minimal `.NET` kernel proof inside the installed `etherbus.service` unit to verify:
   - Binding to `usbip-host`, reading `usbip_status == 1`, and failed-bind rollback cleaning up `match_busid`.
   - Accepting `OP_REQ_IMPORT`, applying bounded TCP keepalives (`TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`), handing the socket fd to `usbip_sockfd`, releasing user-space ownership without `shutdown()`, and echoing bytes over `vhci-hcd` (`/dev/ttyACM0`).
   - **Stale `match_busid` device-swap safety**: unplugging the allowed CDC-ACM gadget, clearing `match_busid`, and plugging a denied `mass_storage` gadget into the exact same bus ID (verifying `usbip-host` does NOT claim it, including after daemon restart).
   - **Silent network partition detection**: blackholing packets via `nftables`/`iptables` mid-session and confirming kernel TCP keepalives detect the dead peer and transition back to `Available` (plus testing `-1` racing an already-completed disconnect and daemon-restart orphan recovery).

## 2. Pure Functional & Client Integration Unit Tests (Zero Hardware Required)

```powershell
.\dev.ps1 test-all
.\dev.ps1 style-check
```

Verifies:
- Anti-recursion (`/vhci_hcd.` and USB hub `0x09` exclusion), default-deny allowlisting, `AllowMassStorage` opt-in, and stable `ControllerPath` + `PortChain` ambiguity handling.
- Monotonic `KernelExportState` transitions (`Available`, `Attaching`, `Active`, `Reclaiming`, `Error`) and startup orphan / `match_busid` reconciliation.
- `HubConfiguration` validation (absent = `Client`, non-wildcard IPv4 `BindAddresses`, keepalive bounds, `MaxBoundDevices <= 16`).
- Real `UsbIpBackend` + `ReconcilerWorker` flows against both `HubControlPlaneServer` (`TCP 3246` `LIST` with lowercase `busid`) and legacy Android `TCP 3241` fallback, plus 5-attempt pairing lockout and concurrent root vs non-root `IpcPeerIdentity` dispatch.

## 3. Installed `systemd` Client-Only Upgrade & Docker Packaging Test

```powershell
.\dev.ps1 linux-docker-test
```

Plus inside a `systemd`-capable Linux VM/container:

```bash
sudo ./scripts/test-deb-client-upgrade.sh
```

Verifies upgrading an installed previous `.deb` in `client` mode (no `/etc/etherbus/hub.json`, `usbip-host` unloaded), restarting `etherbus.service` cleanly under running `systemd`, and preserving `/var/lib/etherbus/{state.json,gamepad.key}` byte-for-byte.

## 4. Automated Virtual-USB Loopback HIL (Linux VM)

```bash
sudo ./scripts/hil-linux-loopback.sh
```

Proves end-to-end on a real Linux kernel: CDC-ACM serial echo, `match_busid` gadget-swap protection against `mass_storage`, `/vhci_hcd.` anti-recursion on a `both`-role node, blackhole keepalive + `Reclaiming` -> `Available` recovery, daemon crash orphan cleanup, and non-root `etherbus`-group IPC rejection on admin commands.

## 5. Post-Hardware Acceptance Gates (Explicitly Separate From VM Loopback)

1. **Two-Machine Windows Interoperability**: Windows 11 client (`usbip-win2`) saves the Linux host as a `StaticPeer`, pairs via `TCP 3246` (verifying 64-hex cert fingerprint + 6-digit code), lists devices via `TCP 3246` `LIST`, attaches/detaches over LAN and WireGuard, and verifies favorite reconnect and sleep/resume.
2. **Physical Raspberry Pi 4B / 5 (`arm64`) Sign-Off**: Install `etherbus_<ver>_arm64.deb`, plug two identical FTDI/CP210x serial adapters, verify `ControllerPath` + `PortChain` stability across unplug/replug and full reboot, and test physical Ethernet pull + restore recovery.
