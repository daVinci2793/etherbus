# Spec 001: EtherBus Hard Fork, Rebrand & Thin UI Completion

## 1. Locked Identity: **EtherBus**

- **Product Name**: `EtherBus` (Open-Source USB over IP)
- **Windows Solution & Assemblies**: `EtherBus.slnx`, `EtherBus.Core`, `EtherBus.Service`, `EtherBus` (UI), `EtherBus.Tests`
- **Windows Service & Pipe**: `EtherBusService`, `\\.\pipe\EtherBus.Control.v1`
- **Linux `systemd` Daemon & Socket**: `etherbusd`, `/run/etherbus/control.sock`
- **Android TV Server App**: `EtherBus` (Android TV 10-foot Material 3 Server)

---

## 2. Target Monorepo Layout

```text
<project-root>/
├── .specify/
│   ├── memory/constitution.md
│   └── specs/001-hard-fork-architecture.md
├── windows/
│   ├── <Name>.slnx
│   ├── global.json
│   ├── Directory.Build.props
│   ├── Directory.Packages.props
│   ├── src/
│   │   ├── <Name>.Core/          (net10.0, pure functional core)
│   │   ├── <Name>.Service/       (net10.0-windows, Session 0 Windows Service)
│   │   └── <Name>.UI/            (net10.0-windows10.0.19041.0, thin non-elevated WPF-UI client)
│   └── tests/
│       └── <Name>.Tests/         (xUnit: Core + Service + IPC integration tests)
├── android/
│   └── app/                      (Kotlin/Compose Android TV 10-foot server)
├── docs/
│   ├── ARCHITECTURE.md
│   └── SECURITY.md
├── dev.ps1                       (Deterministic DevX runner)
├── LICENSE                       (GNU GPL v3.0 + upstream attribution)
└── README.md
```

---

## 3. Thin UI Completion Checklist (Post-Name Lock)

1. **Migrate remaining service responsibilities out of `MainWindow.xaml.cs` into `<Name>.Service`**:
   - Persistent favorites & config store in `%ProgramData%\<Name>\config.json` (with one-time migration from legacy `%APPDATA%`).
   - Background `ConnectionMonitor` + Sunshine streaming session poller + automatic VHCI port reconciliation using `DeviceLifecycleEngine.Reconcile(...)`.
   - Live VHCI port parser (`usbip.exe port`) inside `UsbIpBackend` so `ServiceSnapshot.AttachedDevices` always reflects real kernel VHCI state.
2. **Replace legacy `MainWindow.xaml.cs` (~1,800 lines) with pure reactive `<Name>.UI`**:
   - Remove hidden `TreeView`, direct `UsbipService`, `LocalControlApiService`, and WinForms tray hacks where unnecessary.
   - Render directly from `ServiceSnapshot` over `ServiceIpcClient` (`\\.\pipe\<Name>.Control.v1`) with a live header badge (`Service Running · Session 0` vs. `Service Stopped · Install/Start`).
   - Add an explicit one-click elevated action in Settings to install/uninstall/start/stop the Session 0 Windows Service into `%ProgramFiles%\<Name>\`.
3. **Mechanical Symbol Rename & Clean Git History**:
   - Rename all C# namespaces, assemblies, service names, pipe names, Android package IDs, and docs to the chosen name.
   - Preserve GPL v3 license header and clear attribution to `oscarlosu-lab/USBAnywhere` in `LICENSE` and `README.md`.
