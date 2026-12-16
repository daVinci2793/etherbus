# Implementation Plan: Local-First Observability & Opt-In Fleet Telemetry

**Branch**: `005-observability-telemetry` | **Date**: 2026-12-16 | **Spec**: [specs/005-observability-telemetry/spec.md](spec.md)

**Input**: Feature specification from `/specs/005-observability-telemetry/spec.md`

## Summary

Deliver two-phase Observability Engineering across EtherBus while preserving strict Functional Core / Imperative Shell boundaries, zero default network egress, and native OS integration:

- **Phase 1 (Zero-Dependency Local-First Observability)**: Instrument `EtherBus.Service` using `.NET 10` BCL primitives (`IMeterFactory`/`Meter`, `ActivitySource`, `[LoggerMessage]` compile-time source generation, and `EtherBusEventSource` for native ETW/EventPipe), configure dedicated Windows Event Log reporting (`SourceName = "EtherBusService"`, Service mode only so ephemeral non-elevated runs stay error-free), add container JSON logging and runtime verbosity controls, enforce error-storm rate limiting and secret redaction, and expose `GET_METRICS` / `etherbus-cli metrics` via an in-process `MeterListener`.
- **Phase 2 (Opt-In Fleet Telemetry & Cross-Node Counters)**: Add strictly opt-in OpenTelemetry OTLP export (metrics, traces, logs) activated only when an administrator explicitly configures an endpoint, bounded by drop-on-overload batch queues and validated fail-closed; add authenticated `AUTH <token> METRICS` counter snapshots on pinned TLS `3246` for both Linux hubs and Android TV hosts.

## Technical Context

**Language/Version**: C# 14 / .NET 10 LTS (`windows/src/EtherBus.Core`, `EtherBus.Service`, `EtherBus.UI`, `EtherBus.Tests`), Kotlin 2.x / Android SDK (`android/core`, `android/app` for Phase 2 remote counter endpoint)

**Primary Dependencies**:
- **Phase 1**: Zero new NuGet packages; uses existing `.NET 10` BCL (`System.Diagnostics.ActivitySource`, `System.Diagnostics.Metrics`, `System.Diagnostics.Tracing.EventSource`), `Microsoft.Extensions.Logging` (`[LoggerMessage]`), `Microsoft.Extensions.Hosting.WindowsServices` (`EventLogLoggerProvider`), and `Microsoft.Extensions.Hosting.Systemd`.
- **Phase 2 (Opt-In)**: `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol` (centralized in `windows/Directory.Packages.props`, gated strictly on explicit OTLP endpoint config; zero new Android dependencies).

**Storage**: N/A for telemetry persistence (OS-native log retention via Windows Event Log, Linux `systemd-journald`, and container stdout; optional administrator-owned `telemetry` config in `/etc/etherbus/` or `%ProgramData%\EtherBus\`).

**Testing**: xUnit (`windows/tests/EtherBus.Tests` on Windows + Linux Docker), `MeterListener` & `ActivityListener` in-process unit/integration assertions, JUnit (`android:core:test` & `:app:testDebugUnitTest` for Phase 2), Windows Session 0 SCM Event Viewer + ETW verification, and Debian 12/13 VM idle-CPU/RSS regression checks.

**Target Platform**: Windows 11 (`win-x64`, `win-arm64`), Debian 12/13 & Ubuntu 24.04 (`linux-x64`, `linux-arm64`), Android TV (Phase 2 remote counter response only).

**Project Type**: Cross-platform least-privilege system daemon (`EtherBus.Service`), pure functional domain library (`EtherBus.Core`), thin WPF desktop UI (`EtherBus.UI`), CLI (`etherbus-cli`), and Android TV host (`android/`).

**Performance Goals**:
- Idle Linux host 15s CPU `< 150 ms` (`< 1%` of 1 vCPU) and RSS delta `< 5 MB` with no external collector attached.
- Zero frame loss and zero per-packet log-formatting allocations at 1000 Hz UDP 3245 gamepad traffic under default Info logging.
- Sub-millisecond `GET_METRICS` IPC snapshot generation.

**Constraints**:
- Zero outbound telemetry traffic by default (fresh installs and upgrades).
- Strictly bounded metric label cardinality (no arbitrary remote IPs, serials, or user strings as tags).
- Mandatory secret redaction across logs, traces, metrics, and CLI snapshots (tokens, HMAC keys, private keys, pairing codes).
- Non-elevated `--ephemeral` Windows sidecar runs must never throw `SecurityException` touching Event Log source registration.
- Phase 2 binary size budget: `<= 5 MB` compressed `.deb` delta and `<= 8 MB` Windows single-file `.exe` delta (verified empirically before merge).

**Scale/Scope**: Single-node workstations/SBCs (up to 16 exported USB/IP devices, 4 virtual gamepad slots at 1000 Hz) and opt-in multi-node homelab/enterprise fleets.

## Constitution Check

*GATE: Evaluated before Phase 0 and re-checked post-Phase 1 design.*

| Article | Pre-Design Check | Post-Design Status |
|---|---|---|
| **Art. I (Functional Core, Imperative Shell)** | Pure models, validators, redaction, and rate-limiter logic must live in `EtherBus.Core` with zero logging/metrics side effects. | **PASS**: `TelemetryModels`, `TelemetryConfigValidator`, `LogRateLimiter`, and `TelemetryRedaction` are 100% pure in `EtherBus.Core`; all `Meter`, `ActivitySource`, `EventSource`, and `[LoggerMessage]` calls live strictly in `EtherBus.Service/Observability/`. |
| **Art. II (Cross-Platform Least-Privilege Service)** | Windows Session 0 service, non-elevated ephemeral sidecar, Linux `systemd` (`Type=notify`), hardened IPC ACLs (`SO_PEERCRED` / Named Pipe ACLs). | **PASS**: `EventLog` source registration runs only in privileged `--install`; `EventLogLoggerProvider` activates only in Windows Service mode (avoiding `SecurityException` in `--ephemeral`). `GET_METRICS` is read-only and respects existing IPC ACLs and 256 KB frame limits. |
| **Art. III (Safe Defaults & Fail-Closed Policies)** | Opt-in external export off by default; invalid endpoints fail closed; security rejections counted without leaking secrets. | **PASS**: Zero outbound traffic unless explicitly configured and validated by `TelemetryConfigValidator`; collector outages drop asynchronously inside bounded queues without disrupting USB/IP or gamepad workers. |
| **Art. IV (Human-Centered UX/UI)** | Zero marketing fluff or cluttered UI charts; concise CLI output. | **PASS**: Exposes clean `etherbus-cli metrics [--json]` without cluttering the Windows/Android UIs. |
| **Art. V (Deterministic DevX & Verification)** | `.NET 10 LTS`, `TreatWarningsAsErrors=true`, 0-warning builds, real-environment verification. | **PASS**: Migrating to `[LoggerMessage]` enables promoting `CA1873` to `warning`; quickstart covers Windows Event Viewer/ETW, Linux `journald`/VM idle-CPU gate, and OTLP collector blackhole testing. |

## Project Structure

### Documentation (this feature)

```text
specs/005-observability-telemetry/
├── spec.md                              # Feature specification (Phase 1 & Phase 2)
├── plan.md                              # This implementation plan
├── research.md                          # Phase 0 trade study & primary-source research
├── data-model.md                        # Phase 1 pure core + shell telemetry entities
├── quickstart.md                        # Phase 1 end-to-end validation scenarios
├── checklists/
│   └── requirements.md                  # Spec quality validation checklist
└── contracts/
    └── telemetry-catalog.md             # Metrics, spans, EventIds, ETW, IPC & OTLP contracts
```

### Source Code (repository root)

```text
.editorconfig                                                    # Promote CA1873 to warning after Phase 1 [LoggerMessage] migration

windows/
├── Directory.Packages.props                                     # Phase 2 only: OpenTelemetry.Extensions.Hosting + OTLP exporter
├── src/
│   ├── EtherBus.Core/
│   │   ├── TelemetryModels.cs                                   # Pure LogRuntimeOptions, LocalMetricsSnapshot (MaxSeries=512, fixed buckets), TelemetryExportConfig, RemoteHostMetricsSummary
│   │   ├── TelemetryConfigValidator.cs                          # Pure fail-closed telemetry.json OTLP validation, CorrelationIdPolicy, allowlist redaction helpers
│   │   ├── LogRateLimiter.cs                                    # Pure bounded-key error-storm rate limiter (clock-injected)
│   │   └── IpcProtocol.cs                                       # Add IpcCommands.GetMetrics (read-only)
│   └── EtherBus.Service/
│       ├── Observability/
│       │   ├── EtherBusTelemetry.cs                             # Singleton IMeterFactory Meter + ActivitySource + bounded tag wrappers
│       │   ├── EtherBusEventSource.cs                           # [EventSource(Name = "EtherBus-Service")] for native ETW / EventPipe
│       │   ├── EtherBusLog.cs                                   # Compile-time [LoggerMessage] partial methods (EventId 1000..5999)
│       │   ├── LocalMetricsCollector.cs                         # In-process MeterListener for GET_METRICS & etherbus-cli metrics
│       │   └── OpenTelemetrySetup.cs                            # Phase 2 only: strictly opt-in OTLP registration with bounded batch queues
│       ├── Program.cs                                           # Service-only Windows EventLog config, JSON/level env overrides, Phase 2 opt-in OTLP
│       ├── WindowsInstallation.cs                               # Privileged EventLog source ("EtherBusService") registration on --install
│       ├── NamedPipeIpcServer.cs                                # GET_METRICS dispatch, RequestId BeginScope + etherbus.ipc.dispatch Activity
│       ├── ControlCommandLine.cs                                # `etherbus-cli metrics [--json]`
│       ├── Gamepads/GamepadSlotWorker.cs                        # UDP packet/HMAC/dead-man/rumble metrics + rate-limited error logs + lease span
│       ├── Hub/HubHostWorker.cs                                 # Reconcile/reclaim spans & histograms, bound/active gauges, [LoggerMessage]
│       ├── Hub/LinuxUsbIpHostListener.cs                        # Import handoff span & outcome counters
│       ├── Hub/LinuxUsbUeventMonitor.cs                         # Netlink overflow counter + [LoggerMessage]
│       ├── Hub/HubControlPlaneServer.cs                         # TLS auth rejection counters + Phase 2 `AUTH <token> METRICS`
│       ├── RemoteControlClient.cs                               # Outbound TLS RPC span + identity-change/unauthorized counters + Phase 2 `QueryMetricsAsync`
│       ├── UsbIpBackend.cs                                      # Client attach/detach/query spans & counters
│       └── ReconcilerWorker.cs                                  # Reconcile metrics + observable UDP probe failures
└── tests/
    └── EtherBus.Tests/
        ├── TelemetryCoreTests.cs                                # Pure validator, redaction, and LogRateLimiter tests
        ├── ObservabilityInstrumentationTests.cs                 # MeterListener, ActivityListener, LocalMetricsCollector, and EventSource tests
        └── OtlpExportAndRemoteMetricsTests.cs                   # Phase 2: opt-in gating, local HTTP OTLP blackhole resilience, TCP 3246 METRICS

android/                                                         # Phase 2 only (US4)
├── core/src/main/kotlin/com/etherbus/core/
│   └── RemoteMetricsCore.kt                                     # Pure counter snapshot serializer (<= 4 KB)
└── app/src/main/java/com/usbanywhere/server/
    └── ControlPlaneServer.kt                                    # Authenticated `AUTH <token> METRICS` handler
```

**Structure Decision**: Extends the existing `EtherBus.Core` + `EtherBus.Service` separation without creating any new `.csproj` assemblies. Placing all shell observability wrappers under `EtherBus.Service/Observability/` keeps instrumentation discoverable, centralized, and easy to audit for cardinality and redaction.

## Complexity Tracking

No Constitution violations require exceptions. Phase 1 adds zero NuGet dependencies and zero new projects; Phase 2 isolates optional OTLP packages strictly behind explicit administrator configuration and bounded asynchronous queues.

