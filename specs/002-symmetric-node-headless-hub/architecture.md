# EtherBus Symmetric Node & Linux USB/IP Host Architecture (ISO/IEC/IEEE 42010 & Azure WAF View)

This architecture view captures how **Spec 002** evolves EtherBus from an asymmetric **v2** topology (Windows/Linux Clients -> Android TV Host) into a **Symmetric Node** architecture where any Linux `x64` or `arm64` node (PC, home server, or Raspberry Pi) can run `client`, `host`, or `both` roles using the exact same `EtherBus.Service` binary, pure functional core (`EtherBus.Core`), and `v2` pinned-TLS control contract.

## 1. System Context & Network Trust Boundaries (ISO 42010 Context View)

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {'fontFamily': 'Segoe UI, Inter, sans-serif', 'fontSize': '13px', 'lineColor': '#475569', 'edgeLabelBackground': '#FFFFFF'}}}%%
flowchart LR
    classDef client fill:#EFF6FF,stroke:#2563EB,stroke-width:2px,color:#1E3A8A
    classDef hub fill:#ECFDF5,stroke:#059669,stroke-width:2px,color:#064E3B
    classDef android fill:#F5F3FF,stroke:#7C3AED,stroke-width:2px,color:#4C1D95
    classDef proto fill:#FFFBEB,stroke:#D97706,stroke-width:2px,stroke-dasharray: 5 4,color:#78350F

    subgraph CLIENT["Client Node (Windows 11 / Linux)"]
        direction TB
        C_UI["<b>EtherBus.UI / CLI</b><br/>Non-Elevated"]:::client
        C_SVC["<b>EtherBus.Service</b><br/>Client Role<br/>StaticPeers + Favorites"]:::client
        C_DRV["<b>OS Virtual USB</b><br/>Win: usbip-win2<br/>Linux: vhci-hcd"]:::client
        C_UI <-->|"Local IPC"| C_SVC
        C_SVC -->|"usbip attach"| C_DRV
    end

    subgraph NET["Trusted LAN / WireGuard Overlay"]
        direction TB
        P_CTL["<b>Pinned-TLS 1.3 (TCP 3246)</b><br/>v2 JSON: PAIR / VERIFY / LIST"]:::proto
        P_DAT["<b>USB/IP v0x0111 (TCP 3240)</b><br/>Kernel URB Stream"]:::proto
        P_LEG["<b>Android v2 Control & Gamepads</b><br/>TCP 3246/3241 + UDP 3245"]:::proto
    end

    subgraph LINUX["NEW: Symmetric Linux Host (role: host | both)"]
        direction TB
        L_CTL["<b>HubControlPlaneServer</b><br/>5-Attempt Lockout<br/>Allowed-Only LIST"]:::hub
        L_DAT["<b>LinuxUsbIpHostListener</b><br/>Non-Wildcard IPv4<br/>TCP Keepalives -> FD"]:::hub
        L_KRN["<b>Mainline usbip-host</b><br/>No User-Space Relay<br/>MAX_BUSID <= 16"]:::hub
        L_DAT -->|"usbip_sockfd"| L_KRN
    end

    subgraph AND["Existing v2 Android TV (Unchanged)"]
        direction TB
        A_SRV["<b>UsbIpServerService</b><br/>NVIDIA Shield<br/>usbfs JNI + Gamepads"]:::android
    end

    C_SVC <--> P_CTL
    C_DRV <==> P_DAT
    C_SVC <--> P_LEG

    P_CTL <--> L_CTL
    P_DAT <==> L_DAT
    P_DAT <==> A_SRV
    P_LEG <--> A_SRV

    style CLIENT fill:#F8FAFC,stroke:#94A3B8,stroke-width:1.5px,color:#0F172A
    style NET fill:#FFFDF5,stroke:#F59E0B,stroke-width:1.5px,stroke-dasharray: 6 4,color:#78350F
    style LINUX fill:#F0FDF4,stroke:#10B981,stroke-width:1.5px,color:#064E3B
    style AND fill:#FAF5FF,stroke:#A78BFA,stroke-width:1.5px,color:#4C1D95
```

## 2. Linux Symmetric Node Internal Architecture (Functional Core, Imperative Shell & Kernel)

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {'fontFamily': 'Segoe UI, Inter, sans-serif', 'fontSize': '13px', 'lineColor': '#475569', 'edgeLabelBackground': '#FFFFFF'}}}%%
flowchart LR
    classDef admin fill:#FEF3C7,stroke:#D97706,stroke-width:2px,color:#78350F
    classDef core fill:#EFF6FF,stroke:#2563EB,stroke-width:2px,color:#1E3A8A
    classDef shell fill:#ECFDF5,stroke:#059669,stroke-width:2px,color:#064E3B
    classDef kernel fill:#F1F5F9,stroke:#334155,stroke-width:2px,color:#0F172A
    classDef store fill:#FAF5FF,stroke:#7C3AED,stroke-width:1.5px,color:#4C1D95

    subgraph ADMIN["1. Admin & Local IPC (FHS 3.0 + SO_PEERCRED)"]
        direction TB
        CLI_ROOT["<b>sudo etherbus-cli (uid 0)</b><br/>pair | peers revoke | detach"]:::admin
        CLI_GRP["<b>etherbus-cli (etherbus group)</b><br/>status | devices | config validate"]:::admin
        IPC["<b>Local Unix IPC (0660)</b><br/>IpcPeerIdentity (Uid/Gid)<br/>Enforces uid == 0 on Admin"]:::shell
        CFG["<b>/etc/etherbus/hub.json</b><br/>Read-Only to Service<br/>Absent = Client Default"]:::store
        CLI_ROOT --> IPC
        CLI_GRP --> IPC
    end

    subgraph SHELL["2. EtherBus.Service/Hub (Imperative Shell)"]
        direction TB
        WORKER["<b>HubHostWorker</b><br/>Write-Ahead Owned BusIDs<br/>Pre-Import Revalidation<br/>Shutdown Unbind Cleanup"]:::shell
        STATE["<b>/var/lib/etherbus/ (0700)</b><br/>hub-tls.pfx | hub-peers.json<br/>hub-owned-busids.json"]:::store
        NET_SRV["<b>Network Listeners</b><br/>TCP 3246 Pinned-TLS<br/>TCP 3240 + Keepalives"]:::shell
        EXPORTER["<b>LinuxUsbIpHostExporter</b><br/>Canonical realpath sysfs<br/>No-Newline match_busid<br/>Unbind-Before-Del"]:::shell
        WORKER <--> STATE
        WORKER <--> NET_SRV
        WORKER --> EXPORTER
    end

    subgraph RIGHT["3. Pure Functional Core & Mainline Linux Kernel"]
        direction TB
        subgraph CORE["EtherBus.Core (Pure, Zero Side Effects)"]
            direction TB
            C_VAL["<b>HubConfigValidator</b><br/>Non-Wildcard IPv4 | MAX_BUSID <= 16"]:::core
            C_POL["<b>HubPolicyEngine</b><br/>Default-Deny | No /vhci_hcd. or Hubs<br/>Mass Storage (0x08) Opt-In"]:::core
            C_KST["<b>HubKernelStateEngine</b><br/>Monotonic State | Orphan & Swap Cleanup"]:::core
            C_PAIR["<b>HubPairingCodeEngine</b><br/>Single-Use 6-Digit | 5-Attempt Lockout"]:::core
        end

        subgraph KERNEL["Mainline Linux Kernel (Zero Custom Drivers)"]
            direction TB
            K_SYS["<b>sysfs: usbip-host</b><br/>match_busid | bind / unbind<br/>usbip_status (1=Avail, 2=Used, 3=Err)"]:::kernel
            K_STUB["<b>usbip_sockfd (fd / -1)</b><br/>Kernel stub_rx / stub_tx<br/>Async usb_reset_device()"]:::kernel
            K_VHCI["<b>vhci-hcd (role: both)</b><br/>Excluded from Re-Export"]:::kernel
            K_SYS <--> K_STUB
        end
    end

    IPC --> WORKER
    CFG -.->|"Read-Only Load"| WORKER
    WORKER --> CORE
    NET_SRV -->|"FD Handoff"| K_STUB
    EXPORTER <-->|"sysfs"| K_SYS
    K_VHCI -.->|"Anti-Recursion"| EXPORTER

    style ADMIN fill:#F8FAFC,stroke:#CBD5E1,stroke-width:1.5px,color:#0F172A
    style SHELL fill:#F0FDF4,stroke:#86EFAC,stroke-width:1.5px,color:#064E3B
    style RIGHT fill:#FFFFFF,stroke:#E2E8F0,stroke-width:1px,color:#334155
    style CORE fill:#EFF6FF,stroke:#93C5FD,stroke-width:1.5px,color:#1E3A8A
    style KERNEL fill:#F1F5F9,stroke:#94A3B8,stroke-width:1.5px,color:#0F172A
```

## 3. Differences from `v2.2.0`

| Dimension | `v2.2.0` Architecture | Spec `002` Symmetric Node Architecture |
| --- | --- | --- |
| **Node Roles** | Windows/Linux = Client only; Android TV = Host only | Any Linux `x64`/`arm64` node runs `Client` (default when `/etc/etherbus/hub.json` is absent), `Host`, or `Both` from the exact same `EtherBus.Service` binary. |
| **Host Kernel Path** | Android user-mode `usbfs` JNI bridge (`usbfs_bridge.c`) | Mainline Linux `usbip-host` kernel module via `usbip_sockfd` fd handoff (no user-space URB relay, zero custom drivers, `MAX_BUSID <= 16` enforced). |
| **Discovery & Compatibility** | `UsbIpBackend` queries unauthenticated `TCP 3241` `LIST` | Paired hosts are queried over authenticated pinned-TLS `TCP 3246` `LIST` (same lowercase `busid` JSON shape) with automatic fallback to `TCP 3241` for existing Android `v2` hosts, plus `StaticPeers` for WireGuard/routed networks. |
| **Local IPC Privilege Model** | Flat access for `root` + `etherbus` group on `/run/etherbus/control.sock` | Immutable kernel-derived `IpcPeerIdentity` (`SO_PEERCRED` `Uid`/`Gid`) propagated through dispatch: `etherbus` group keeps read/client access, while host admin commands (`pair`, `peers revoke`, `detach`) fail closed unless `uid == 0`. |
| **Device & State Safety** | Client-side VHCI reconciliation only | Host-side default-deny explicit allowlist, unconditional `/vhci_hcd.` + hub exclusion, active `match_busid` cleanup + pre-import identity revalidation, write-ahead owned bus-ID tracking, bounded TCP keepalives for silent partitions, and monotonic `usbip_status` reconciliation (`Available`/`Attaching`/`Active`/`Reclaiming`/`Error`). |

## 4. Azure Well-Architected Framework (WAF) Pillar Alignment

- **Security**: `SO_PEERCRED` distinguishes root (`uid == 0`) from members of the `etherbus` group. The service reads `/etc/etherbus/hub.json` and writes state under `/var/lib/etherbus/` (`0700` directory, `0600` files). Hosts bind to explicit IPv4 addresses and lock out a 6-digit pairing code after five failed attempts. LAN or WireGuard firewall rules control access to unauthenticated `TCP 3240`.
- **Reliability**: Monotonic-clock kernel state reconciliation (`Available`/`Attaching`/`Active`/`Reclaiming`/`Error`), bounded TCP keepalives (`TCP_KEEPIDLE`/`TCP_KEEPINTVL`/`TCP_KEEPCNT`) to detect blackholed networks, write-ahead ownership recovery across daemon crashes, cancellation rollback out of `Attaching`, and guaranteed shutdown unbind.
- **Operational Excellence**: Single `.NET 10` service binary, `etherbus-cli` with structured `--json` output, zero regressions on `client`-only upgrades (verified by an installed `systemd` upgrade test), and an automated `dummy_hcd` virtual-USB kernel loopback HIL.
- **Performance Efficiency**: Zero user-space URB relay after `OP_REQ_IMPORT` fd handoff (`usbip-host` kernel threads handle all URB traffic directly), immutable `volatile` read snapshots avoiding lock contention on accept/IPC paths, and `Host`-only mode skipping client VHCI polling.
