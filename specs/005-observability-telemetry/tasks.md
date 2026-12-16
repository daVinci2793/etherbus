---

description: "Executable task list for Local-First Observability & Opt-In Fleet Telemetry (Spec 005)"
---

# Tasks: Local-First Observability & Opt-In Fleet Telemetry

**Input**: Design documents from `specs/005-observability-telemetry/`

**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/telemetry-catalog.md`, `quickstart.md`

**Tests**: Unit, instrumentation, and integration tests are included per Constitution Article V (zero-warning builds, `MeterListener`/`ActivityListener`/`EventSource` verification, Windows Session 0 Event Log & ETW verification, and Linux VM idle-CPU regression gate).

**Organization**: Tasks are grouped by user story so Phase 1 (US1 + US2, zero new NuGet packages) ships cleanly as Milestone A before Phase 2 (US3 + US4, opt-in OTLP and remote counters) ships as Milestone B.

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (different files, no dependencies on incomplete tasks)
- **[Story]**: Maps task to user story (`US1`, `US2`, `US3`, `US4`)
- Exact repository file paths are included in every task

---

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Establish shared pure core module layout and verify clean pre-change build baseline

- [X] T001 Verify clean baseline build and tests (`dotnet build windows/EtherBus.slnx -c Release`, `dotnet test windows/EtherBus.slnx -c Release --no-build`) and create observability directory `windows/src/EtherBus.Service/Observability/`

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Pure functional core models, validation, redaction, rate limiting, and shell telemetry scaffolding shared across all user stories

**CRITICAL**: Complete all tasks in this phase before beginning user story phases.

- [X] T002 [P] Create pure telemetry domain models in `windows/src/EtherBus.Core/TelemetryModels.cs` implementing canonical constraints from `data-model.md` for `LogRuntimeOptions.MinimumLevel`, `LogRuntimeOptions.UseJsonConsole`, `LocalMetricsSnapshot.CapturedAtUtc`, `LocalMetricsSnapshot.UptimeSeconds`, `LocalMetricsSnapshot.OtlpExportActive`, `LocalMetricsSnapshot.Truncated`, `LocalMetricsSnapshot.Counters`, `LocalMetricsSnapshot.Gauges`, `LocalMetricsSnapshot.Histograms`, `MetricCounterEntry.Name`, `MetricCounterEntry.Unit`, `MetricCounterEntry.Tags`, `MetricCounterEntry.Value`, `MetricGaugeEntry.Name`, `MetricGaugeEntry.Unit`, `MetricGaugeEntry.Tags`, `MetricGaugeEntry.Value`, `MetricHistogramEntry.Name`, `MetricHistogramEntry.Unit`, `MetricHistogramEntry.Tags`, `MetricHistogramEntry.Count`, `MetricHistogramEntry.Sum`, `MetricHistogramEntry.Min`, `MetricHistogramEntry.Max`, `MetricHistogramEntry.BucketBoundsMs`, `MetricHistogramEntry.BucketCounts`, `TelemetryExportConfig.Enabled`, `TelemetryExportConfig.OtlpEndpoint`, `TelemetryExportConfig.Protocol`, `TelemetryExportConfig.ServiceName`, `TelemetryExportConfig.ServiceInstanceId`, `TelemetryExportConfig.TraceSamplingRatio`, `TelemetryExportConfig.MetricExportIntervalSeconds`, `TelemetryExportConfig.ExportTimeoutSeconds`, `TelemetryExportConfig.MaxQueueSize`, `TelemetryConfigValidationResult.Warnings`, `RemoteHostMetricsSummary.status`, `RemoteHostMetricsSummary.platform`, `RemoteHostMetricsSummary.uptimeSeconds`, `RemoteHostMetricsSummary.activeSessions`, `RemoteHostMetricsSummary.exportedDevices`, `RemoteHostMetricsSummary.gamepadPacketsSent`, `RemoteHostMetricsSummary.gamepadPacketsReceived`, `RemoteHostMetricsSummary.rumblePacketsHandled`, `RemoteHostMetricsSummary.authRejections`, `RemoteHostMetricsSummary.usbUrbErrors`, and `RemoteHostMetricsSummary.kernelReclaimErrors`
- [X] T003 [P] Implement pure `LogRateLimiter` (`LogRateLimiter.TryAcquire` with bounded key capacity and injected monotonic clock per `data-model.md`) in `windows/src/EtherBus.Core/LogRateLimiter.cs`
- [X] T004 [P] Implement pure `CorrelationIdPolicy` (`RequestId` validation and internal correlation fallback, allowlisted IPC command tag mapping per `data-model.md`), `LogRuntimeOptions` parser, `TelemetryConfigValidator` (fail-closed validation for `TelemetryExportConfig` fields per `data-model.md`), and defense-in-depth `TelemetryRedaction` in `windows/src/EtherBus.Core/TelemetryConfigValidator.cs`
- [X] T005 [P] Add read-only `IpcCommands.GetMetrics` (`GET_METRICS`) to `windows/src/EtherBus.Core/IpcProtocol.cs` and confirm `IpcPeerIdentity.RequiresAdmin("GET_METRICS") == false` in `windows/src/EtherBus.Core/UnixPeerPolicy.cs`
- [X] T006 Create singleton `EtherBusTelemetry` (`IMeterFactory` `Meter("EtherBus.Service")` and `ActivitySource("EtherBus.Service")` with bounded-tag recording wrappers matching `contracts/telemetry-catalog.md` Sections 1 and 2) in `windows/src/EtherBus.Service/Observability/EtherBusTelemetry.cs`
- [X] T007 [P] Create compile-time `[LoggerMessage]` catalog (`EventId` `1000..5999` with allowlisted fields per `contracts/telemetry-catalog.md` Section 3) in `windows/src/EtherBus.Service/Observability/EtherBusLog.cs`
- [X] T008 [P] Create `[EventSource(Name = "EtherBus-Service")]` (`EventId` `1..6` with `IsEnabled()` guards, `[NonEvent]` wrappers, and strict parameter parity per `contracts/telemetry-catalog.md` Section 4) in `windows/src/EtherBus.Service/Observability/EtherBusEventSource.cs`
- [X] T009 Add pure unit tests covering `TelemetryConfigValidator`, `CorrelationIdPolicy`, `TelemetryRedaction`, `LogRateLimiter`, and `LogRuntimeOptions` in `windows/tests/EtherBus.Tests/TelemetryCoreTests.cs`

**Checkpoint**: Foundation ready; Phase 1 user stories (`US1` and `US2`) can now proceed cleanly.

---

## Phase 3: User Story 1 - Live Local Operational Metrics & Snapshot Inspection (Priority: P1, Phase 1 MVP)

**Goal**: Expose all 17 zero-dependency BCL metrics across virtual gamepad, Linux USB/IP host, and IPC/TLS subsystems, backed by a zero-allocation 1000 Hz `LocalMetricsCollector`, `GET_METRICS` IPC, and `etherbus-cli metrics [--json]`.

**Independent Test**: Run `ObservabilityInstrumentationTests` with `MeterListener` and `LocalMetricsCollector` under simulated 1000 Hz UDP frames, HMAC rejections, dead-man triggers, USB/IP attaches/reclaims, and IPC commands; verify exact counts, histogram bucket placement, bounded series (`MaxSeries = 512`), zero per-packet allocation on the UDP callback path, and clean `etherbus-cli metrics --json` output with zero outbound traffic.

### Implementation for User Story 1

- [X] T010 [US1] Implement eager, lock-free `LocalMetricsCollector` (`MeterListener` subscribed strictly to `"EtherBus.Service"` with preallocated `Interlocked` slots, fixed histogram buckets per `data-model.md` `MetricHistogramEntry.BucketBoundsMs`/`BucketCounts`, `MaxSeries = 512` + `Truncated` flag per `data-model.md` `LocalMetricsSnapshot`, and lock-free `RecordObservableInstruments()` polling) in `windows/src/EtherBus.Service/Observability/LocalMetricsCollector.cs`
- [X] T011 [P] [US1] Instrument virtual gamepad UDP 3245 packet outcomes, HMAC rejections, dead-man neutralizations, mounted slot gauge, rumble outcomes, lease renewals, and rate-limited UDP rejection warnings (`LogRateLimiter`) in `windows/src/EtherBus.Service/Gamepads/GamepadSlotWorker.cs` and `windows/src/EtherBus.Service/Gamepads/RumbleDispatcher.cs`
- [X] T012 [P] [US1] Instrument Linux USB/IP host gauges (`devices_bound`, `sessions_active`), `etherbus.hub.attaches`, `etherbus.hub.attach.duration`, `etherbus.hub.reclaim.duration`, `etherbus.hub.quarantines`, `etherbus.hub.hotplug.reconcile.duration`, `etherbus.hub.policy_evaluations`, and `etherbus.hub.netlink.overflows` in `windows/src/EtherBus.Service/Hub/HubHostWorker.cs`, `windows/src/EtherBus.Service/Hub/LinuxUsbIpHostListener.cs`, and `windows/src/EtherBus.Service/Hub/LinuxUsbUeventMonitor.cs`
- [X] T013 [P] [US1] Instrument IPC command counts/latency, TLS inbound/outbound request outcomes (`unauthorized`, `identity_changed`, `timeout`), client USB/IP operations, and observable UDP listener probe failures in `windows/src/EtherBus.Service/NamedPipeIpcServer.cs`, `windows/src/EtherBus.Service/Hub/HubControlPlaneServer.cs`, `windows/src/EtherBus.Service/RemoteControlClient.cs`, `windows/src/EtherBus.Service/UsbIpBackend.cs`, and `windows/src/EtherBus.Service/ReconcilerWorker.cs`
- [X] T014 [US1] Wire `GET_METRICS` read-only IPC dispatch in `windows/src/EtherBus.Service/NamedPipeIpcServer.cs`, register `EtherBusTelemetry` + `LocalMetricsCollector` eagerly in `windows/src/EtherBus.Service/Program.cs`, and implement `etherbus-cli metrics [--json]` in `windows/src/EtherBus.Service/ControlCommandLine.cs`
- [X] T015 [US1] Add `MeterListener` and `LocalMetricsCollector` unit/integration tests (including concurrent `GET_METRICS` + `RecordObservableInstruments()`, histogram bucket verification, unknown IPC command `"unknown"` bucketing, and 1000 Hz UDP allocation/accuracy check) in `windows/tests/EtherBus.Tests/ObservabilityInstrumentationTests.cs`

**Checkpoint**: User Story 1 (MVP) delivers complete live local metrics (`dotnet-counters` + `etherbus-cli metrics --json`) with zero external dependencies and zero outbound traffic.

---

## Phase 4: User Story 2 - Correlated Structured Logs, Request Tracing, Windows Event Log & ETW (Priority: P1, Phase 1)

**Goal**: Propagate validated correlation IDs across structured `[LoggerMessage]` logs and `ActivitySource` spans, wire Windows Service Event Log (`SourceName = "EtherBusService"`) and `EtherBus-Service` ETW safely across service vs ephemeral sidecar modes, add JSON/verbosity runtime controls, and promote `CA1873` to `warning`.

**Independent Test**: Issue local IPC and USB/IP/TLS operations with both valid and malformed `RequestId` inputs, capture `ActivityListener` spans and `EventListener` (`EtherBus-Service` with `ThrowOnEventWriteErrors`), verify correlation IDs and zero secret leakage, verify Windows Event Log source registration and non-elevated `--ephemeral` startup safety, and run zero-warning builds with `CA1873 = warning`.

### Implementation for User Story 2

- [X] T016 [US2] Wire `CorrelationIdPolicy` validation, `ILogger.BeginScope`, `etherbus.ipc.dispatch` `Activity` span, and `EtherBusEventSource.IpcCommandCompleted` emission in `windows/src/EtherBus.Service/NamedPipeIpcServer.cs`
- [X] T017 [P] [US2] Wire remaining boundary `Activity` spans (`etherbus.control.tls.rpc`, `etherbus.usbip.client.op`, `etherbus.hub.import`, `etherbus.hub.reconcile`, `etherbus.reconciler.tick`, `etherbus.gamepad.lease_renew`) and `EtherBusEventSource` milestones (`UsbIpHandoff`, `HubReclaimCompleted`, `GamepadDeadManTriggered`, `SecurityRejection`) across `windows/src/EtherBus.Service/RemoteControlClient.cs`, `windows/src/EtherBus.Service/UsbIpBackend.cs`, `windows/src/EtherBus.Service/ReconcilerWorker.cs`, `windows/src/EtherBus.Service/Hub/LinuxUsbIpHostListener.cs`, `windows/src/EtherBus.Service/Hub/HubHostWorker.cs`, `windows/src/EtherBus.Service/Hub/HubControlPlaneServer.cs`, and `windows/src/EtherBus.Service/Gamepads/GamepadSlotWorker.cs`
- [X] T018 [US2] Migrate all 109 `_logger.Log*` call sites across `windows/src/EtherBus.Service/` to compile-time `[LoggerMessage]` methods in `windows/src/EtherBus.Service/Observability/EtherBusLog.cs`, then promote `dotnet_diagnostic.CA1873.severity = warning` in `.editorconfig`
- [X] T019 [US2] Register dedicated Windows Event Log source `"EtherBusService"` in `"Application"` log during privileged `--install` (handling existing-source conflicts without failing install and preserving source across upgrade/uninstall) in `windows/src/EtherBus.Service/WindowsInstallation.cs`
- [X] T020 [US2] Configure service-only Windows Event Log (`WindowsServiceHelpers.IsWindowsService() && !isConsole && !isEphemeral`, `SourceName = "EtherBusService"`, `EtherBus.* = Information`, removing `EventLogLoggerProvider` in `--ephemeral`/`--console`), retain `EventSourceLoggerProvider` for ETW/EventPipe, emit `EtherBusEventSource.ServiceLifecycle`, and wire `ETHERBUS_LOG_LEVEL` / `ETHERBUS_LOG_FORMAT=json` runtime options in `windows/src/EtherBus.Service/Program.cs`
- [X] T021 [US2] Add `ActivityListener`, `EventSource` (`ThrowOnEventWriteErrors` + `ConstructionException` + event ID/payload decoding), correlation-ID injection rejection, secret non-leakage across logs/spans/metrics, and Windows EventLog provider gating tests in `windows/tests/EtherBus.Tests/ObservabilityInstrumentationTests.cs`

**Checkpoint**: Milestone A (Phase 1) complete: zero new NuGet packages, full local observability, Windows Event Log + ETW, Linux `journald` + JSON console, `CA1873 = warning`, 0 warnings.

---

## Phase 5: User Story 3 - Strictly Opt-In External Telemetry Export (Priority: P2, Phase 2)

**Goal**: Enable fail-closed administrator-configured OpenTelemetry OTLP export (metrics, traces, logs) via `telemetry.json` with per-signal bounded queues, 2-second flush cap, zero inherited env-var bypass in ephemeral sidecar mode, and verified binary-size budget.

**Independent Test**: Verify zero outbound packets (TCP/UDP/DNS) with default config even when `OTEL_EXPORTER_OTLP_ENDPOINT` is injected in the environment; enable admin `telemetry.json` pointing to a local HTTP OTLP test listener and verify all three signals arrive redacted; blackhole the listener during active workloads and verify zero dropped sessions and clean shutdown within 5 seconds.

### Implementation for User Story 3

- [X] T022 [US3] Add `OpenTelemetry.Extensions.Hosting` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` package versions to `windows/Directory.Packages.props` and references to `windows/src/EtherBus.Service/EtherBus.Service.csproj`, then measure Windows single-file `.exe` and Linux `.deb` size delta against plan budget (`<= 8 MB` `.exe` / `<= 5 MB` `.deb`)
- [X] T023 [US3] Implement administrator-owned `telemetry.json` loader (`/etc/etherbus/telemetry.json` on Linux, `%ProgramData%\EtherBus\telemetry.json` on Windows, regular-file + bounded-size guard) and fail-closed `OpenTelemetrySetup` (`OtlpExportProtocol.HttpProtobuf` default, per-signal endpoint validation rejecting URI credentials and unvalidated env overrides, `BatchExportProcessorOptions` for traces/logs, `PeriodicExportingMetricReaderOptions` for metrics, 2-second shutdown flush cap) in `windows/src/EtherBus.Service/Observability/OpenTelemetrySetup.cs` and wire into `windows/src/EtherBus.Service/Program.cs`
- [X] T024 [US3] Add opt-in gating tests (default disabled, ephemeral sidecar ignores inherited `OTEL_EXPORTER_OTLP_*`, invalid/credentialed URI rejected, local HTTP OTLP receiver receives redacted metrics/traces/logs, blackholed collector completes shutdown within 5 seconds) in `windows/tests/EtherBus.Tests/OtlpExportAndRemoteMetricsTests.cs`

**Checkpoint**: User Story 3 delivers production-grade opt-in fleet OTLP export without compromising zero-egress defaults.

---

## Phase 6: User Story 4 - Cross-Node Remote Host Counter Inspection (Priority: P3, Phase 2)

**Goal**: Expose authenticated `AUTH <token> METRICS` counter snapshots (`<= 4 KB`, directional nullable fields) over pinned TLS `3246` on both Linux hubs and Android TV hosts, plus optional `TRACE <traceparent>` propagation and legacy error disambiguation in `RemoteControlClient`.

**Independent Test**: Query paired Linux and Android hosts via `RemoteControlClient.QueryMetricsAsync` and verify bounded JSON with platform-accurate nullable fields; verify revoked tokens fail strictly as `UNAUTHORIZED` (triggering token cleanup) while legacy hosts returning `ERROR` / `UNSUPPORTED_COMMAND` degrade gracefully to `REMOTE_METRICS_UNSUPPORTED`.

### Implementation for User Story 4

- [X] T025 [P] [US4] Implement `AUTH <token> METRICS` handler (returning `RemoteHostMetricsSummary` with Linux-observable fields and `null` for `gamepadPacketsSent`/`usbUrbErrors` per `data-model.md`) and optional `TRACE <traceparent>` context extraction in `windows/src/EtherBus.Service/Hub/HubControlPlaneServer.cs`
- [X] T026 [P] [US4] Create pure `RemoteMetricsCore.kt` serializer (`<= 4 KB`, Android-observable fields and omitted `gamepadPacketsReceived`/`kernelReclaimErrors` per `data-model.md` `RemoteHostMetricsSummary`) in `android/core/src/main/kotlin/com/etherbus/core/RemoteMetricsCore.kt` and wire `AUTH <token> METRICS` in `android/app/src/main/java/com/usbanywhere/server/ControlPlaneServer.kt`
- [X] T027 [US4] Preserve distinct wire error codes (`UNAUTHORIZED` vs `UNSUPPORTED_COMMAND` / legacy Android `ERROR`) in `windows/src/EtherBus.Service/RemoteControlClient.cs`, add `QueryMetricsAsync` (capability-gating any optional `TRACE <traceparent>` prefix strictly to peers verified to support it), and add optional `etherbus-cli remote-metrics <host>` support in `windows/src/EtherBus.Service/ControlCommandLine.cs`
- [X] T028 [US4] Add end-to-end TLS `3246` `METRICS` tests (authenticated Linux hub, revoked credential returns `UNAUTHORIZED`, legacy Android `ERROR` and Linux `UNSUPPORTED_COMMAND` return `REMOTE_METRICS_UNSUPPORTED`) in `windows/tests/EtherBus.Tests/OtlpExportAndRemoteMetricsTests.cs` and pure Kotlin unit tests in `android/core/src/test/kotlin/com/etherbus/core/RemoteMetricsCoreTest.kt`

**Checkpoint**: All 4 user stories (Phase 1 and Phase 2) are complete and independently verified.

---

## Phase 7: Polish, Documentation & Real-Environment Verification

**Purpose**: Documentation updates, full cross-platform test/format suites, and real-environment hardware/OS acceptance gates

- [X] T029 [P] Document local metrics (`etherbus-cli metrics`, `dotnet-counters`, `dotnet-trace`), runtime log env controls, Windows Event Log (`Source = EtherBusService`) and ETW (`EtherBus-Service`), and opt-in `telemetry.json` OTLP setup in `docs/LINUX.md` and `README.md`
- [X] T030 Run full build, format, and test verification (`dotnet format --verify-no-changes`, `dotnet build -c Release`, `dotnet test`, `.\dev.ps1 linux-docker-test`, and `.\dev.ps1 test-all` including Android `:core:test` and `:app:testDebugUnitTest`)
- [X] T031 Run real-environment verification per `specs/005-observability-telemetry/quickstart.md`: Windows 11 Session 0 Event Viewer + ETW (`EtherBus-Service`) + non-elevated `--ephemeral` check, and Debian 12/13 VM idle-CPU (`< 150 ms`/15s) + RSS (`< 5 MB` delta) + zero-egress check

---

## Dependencies & Execution Order

### Phase Dependencies

- **Phase 1 (Setup)**: Starts immediately.
- **Phase 2 (Foundational)**: Depends on Phase 1; blocks all user stories (`US1`–`US4`).
- **Phase 3 (`US1`, Phase 1 MVP)**: Depends on Phase 2; independently shippable.
- **Phase 4 (`US2`, Phase 1 Complete)**: Depends on Phase 2 (and coordinates cleanly with `US1` on `NamedPipeIpcServer.cs` and `Program.cs`); completes Milestone A (zero new NuGet packages).
- **Phase 5 (`US3`, Phase 2 Opt-In OTLP)**: Depends on Phase 3 + Phase 4 so all 17 metrics, 6 spans, and `[LoggerMessage]` logs flow cleanly through OTLP once enabled.
- **Phase 6 (`US4`, Phase 2 Cross-Node Counters)**: Depends on Phase 2 (and Phase 3 for Linux hub counters); parallelizable across `.NET` (`T025`) and Android (`T026`).
- **Phase 7 (Polish & Verification)**: Depends on desired milestone completion (can run after Milestone A for a Phase 1 PR, then again after Milestone B for a Phase 2 PR).

### Parallel Opportunities

- **Foundational**: `T002`, `T003`, `T004`, `T005` (pure `EtherBus.Core` files) and `T007`, `T008` (`EtherBusLog.cs`, `EtherBusEventSource.cs`) can run in parallel.
- **US1**: `T011` (Gamepads), `T012` (Linux Hub), and `T013` (IPC/Client/TLS) touch disjoint files and can run in parallel after `T006` + `T010`.
- **US4**: `T025` (Linux `HubControlPlaneServer.cs`) and `T026` (Android `RemoteMetricsCore.kt` + `ControlPlaneServer.kt`) run completely in parallel.

---

## Implementation Strategy

### Milestone A (Recommended First PR: Phase 1 Local-First Observability)

1. Complete Phase 1 (Setup) + Phase 2 (Foundational)
2. Complete Phase 3 (`US1`: local metrics, lock-free `LocalMetricsCollector`, `GET_METRICS`, `etherbus-cli metrics`)
3. Complete Phase 4 (`US2`: `[LoggerMessage]`, `CA1873 = warning`, `ActivitySource` spans, `CorrelationIdPolicy`, Windows Event Log `EtherBusService`, `EtherBus-Service` ETW, JSON/level env controls)
4. Run `T029` (Phase 1 docs), `T030`, and `T031` (Windows Event Viewer/ETW + Linux VM idle CPU/RSS gate) -> Ship clean zero-dependency PR!

### Milestone B (Follow-Up PR: Phase 2 Opt-In Fleet Telemetry & Remote Counters)

1. Complete Phase 5 (`US3`: opt-in admin `telemetry.json` OTLP export + binary-size verification + blackhole resilience tests)
2. Complete Phase 6 (`US4`: authenticated TCP `3246` `AUTH <token> METRICS` on Linux + Android TV + legacy error disambiguation)
3. Update docs (`T029`) and re-run `T030` + `T031` -> Ship clean opt-in Phase 2 PR!
