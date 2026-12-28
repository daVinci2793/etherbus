# Research: Local-First Observability & Opt-In Fleet Telemetry

**Feature**: `005-observability-telemetry` | **Date**: 2026-12-16

## 1. Functional Core / Imperative Shell Boundary for Telemetry

- **Decision**: Keep `EtherBus.Core` 100% free of `ILogger`, `Meter`, `ActivitySource`, and `EventSource`. Pure core modules (`TelemetryModels.cs`, `TelemetryConfigValidator.cs`, `LogRateLimiter.cs`) return immutable data models, validated configuration `Result<T>`, and deterministic rate-limiting decisions; `EtherBus.Service` emits all signals at worker and transport boundaries.
- **Rationale**: Preserves Constitution Article I (Functional Core, Imperative Shell). Pure core functions remain deterministic and mock-free in xUnit while `EtherBus.Service` centralizes instrumentation in `Observability/EtherBusTelemetry.cs` and `Observability/EtherBusEventSource.cs`.
- **Alternatives considered**:
  - Passing `ILogger` or `Meter` into `EtherBus.Core`: Rejected because it couples pure domain rules to runtime I/O abstractions and breaks Article I.
  - Using third-party AOP / IL weaving: Rejected due to build complexity, AOT/single-file fragility, and hidden runtime overhead.

## 2. Zero-Dependency .NET 10 BCL Instrumentation (Phase 1)

- **Decision**: Instrument metrics, tracing, and structured logging using `.NET 10` Base Class Library primitives only:
  - Metrics via `System.Diagnostics.Metrics.Meter` obtained from `IMeterFactory` (`MeterName = "EtherBus.Service"`).
  - Traces via `System.Diagnostics.ActivitySource` (`ActivitySourceName = "EtherBus.Service"`).
  - Structured logs via `[LoggerMessage]` compile-time source generation (`Microsoft.Extensions.Logging`) with stable `EventId` ranges (`1000` to `5999`), promoting `CA1873` from `suggestion` to `warning` in `.editorconfig` once migrated.
- **Rationale**: Verified against Microsoft Learn (`.NET observability with OpenTelemetry` and `High-performance logging in .NET`). `.NET` implements OpenTelemetry's data model directly in the BCL: `ActivitySource.StartActivity(...)` returns `null` in ~5 ns with zero heap allocation when no listener is attached; `Meter` instruments stream natively to `dotnet-counters`, EventPipe, ETW, Prometheus, and OTLP; `[LoggerMessage]` eliminates argument boxing and template parsing when a log level is disabled. Zero new NuGet packages are needed for Phase 1.
- **Alternatives considered**:
  - Serilog / NLog: Rejected because they add third-party sinks/reflection dependencies, duplicate native `systemd-journald` and Windows Event Log providers, and bypass `.NET 10`'s zero-allocation `[LoggerMessage]` + OTel pipeline.
  - Custom file-based log rotation: Rejected in favor of OS-native log management (`journald`, Windows Event Log, container stdout/stderr).

## 3. Windows Event Log & Native ETW / EventPipe Architecture

- **Decision**: Configure dual Windows-native sinks separately for Windows Service and ephemeral sidecar modes:
  1. **Windows Event Log (`EventLogLoggerProvider`)**:
     - Register dedicated event source `"EtherBusService"` in the `"Application"` log during privileged installation (`WindowsInstallation.InstallOrRepair`, running as `SYSTEM`/Administrator) via `EventLog.SourceExists` / `EventLog.CreateEventSource`. Handle existing-source conflicts (source bound to a different log) by logging a diagnostic warning without failing install, and preserve the registered source across MSI upgrades and uninstalls (so historical Event Viewer entries remain readable after uninstall/upgrade).
     - In `Program.cs`, gate EventLog activation on actual Windows Service execution (`WindowsServiceHelpers.IsWindowsService() && !isConsole && !isEphemeral`), configuring the single `EventLogLoggerProvider` (`TryAddEnumerable` via `AddEventLog(options => { options.LogName = "Application"; options.SourceName = "EtherBusService"; })`, verified in .NET 10 `EventLoggerFactoryExtensions` not to duplicate the default provider) with provider filter rules (`EventLog`: `EtherBus.*` = `Information`, `Microsoft.*` = `Warning`, `Default` = `Warning`).
     - In `--ephemeral` (non-elevated desktop sidecar) and `--console` modes, explicitly remove `EventLogLoggerProvider` from `builder.Logging` so non-elevated runs never touch `HKLM\SYSTEM\CurrentControlSet\Services\EventLog` and dev runs never pollute Event Viewer.
  2. **Native ETW (Windows) and EventPipe (Linux)**:
     - Retain `EventSourceLoggerProvider` (auto-registered by `Host.CreateApplicationBuilder`), which streams all `ILogger` structured events to ETW/EventPipe under `Microsoft-Extensions-Logging`.
     - Retain BCL `Meter` and `ActivitySource`, which automatically emit to ETW/EventPipe under `System.Diagnostics.Metrics` and `Microsoft-Diagnostics-DiagnosticSource`.
     - Add a dedicated, lightweight `[EventSource(Name = "EtherBus-Service")]` (`EtherBusEventSource`) with `if (!IsEnabled()) return;` guards, strict `[Event(id)]` / `WriteEvent(id, ...)` ID/type parity, `[NonEvent]` on all wrapper helpers, and unit tests enabling `ThrowOnEventWriteErrors` + `ConstructionException` validation (including against the published single-file artifact). This allows Windows administrators to filter directly by provider `"EtherBus-Service"` in `logman`, `wpr`, `PerfView`, and `dotnet-trace` at ~1 ns idle cost.
- **Rationale**: Verified against Microsoft Learn (`Logging providers in .NET`). Without explicit configuration, `EventLogLoggerProvider` defaults to `SourceName = ".NET Runtime"` and `LogLevel.Warning`, hiding service lifecycle and security milestones from Event Viewer. Gating `EventLog` to service mode avoids non-elevated `SecurityException` in portable sidecar mode.
- **Alternatives considered**:
  - Creating a custom Windows Event Log channel (`Applications and Services Logs/EtherBus`) via a Win32 ETW manifest (`wevtutil im`): Deferred because shipping/registering compiled `.man`/resource DLL manifests adds MSI custom-action fragility and upgrade locking compared to `"Application"` log with dedicated `SourceName = "EtherBusService"` plus self-describing `EventSource` ETW.
  - Emitting every 1000 Hz UDP packet to Event Log: Rejected because Event Log is disk-backed and would throttle/wrap the Application log; high-frequency packet telemetry belongs strictly in `Meter` counters and `EventLevel.Verbose` ETW.

## 4. Linux `journald`, Container JSON Logging & Runtime Verbosity

- **Decision**:
  - Preserve `AddSystemd()` on Linux services (`!isConsole && !isEphemeral`). That call configures the `SystemdConsoleFormatter` with `<N>` syslog priority prefixes parsed natively by `systemd-journald`.
  - Support environment-driven overrides (`ETHERBUS_LOG_LEVEL` accepting `Trace|Debug|Information|Warning|Error|Critical`, and `ETHERBUS_LOG_FORMAT=json` activating `AddJsonConsole` with `UseUtcTimestamp = true` and `IncludeScopes = true` for Docker/Kubernetes log shippers).
- **Rationale**: Gives container and Linux administrators structured JSON logs and dynamic verbosity control without custom configuration files or rebuilds, while preserving existing human-readable console and `journald` behavior by default.
- **Alternatives considered**:
  - Introducing a mandatory `appsettings.json` alongside `/etc/etherbus/hub.json`: Rejected to avoid splitting operator configuration across two files; standard .NET `Logging__*` environment variables plus concise `ETHERBUS_LOG_*` aliases keep `/etc/etherbus/` clean.

## 5. Local CLI Metrics Snapshot (`GET_METRICS` IPC + `etherbus-cli metrics`)

- **Decision**: Implement an in-process `LocalMetricsCollector` wrapping `System.Diagnostics.Metrics.MeterListener` subscribed strictly to `"EtherBus.Service"`, started eagerly before hosted workers launch. To keep the 1000 Hz UDP 3245 hot path strictly zero-allocation and lock-free, preallocate fixed metric slots mapped by static instrument + bounded tag indices and update them via `Interlocked` operations (no dictionary allocation or shared snapshot lock inside measurement callbacks). On `GET_METRICS`, call `RecordObservableInstruments()` outside collector locks, then copy the bounded preallocated state (`MaxSeries = 512`, with explicit `Truncated` flag and fixed histogram bucket bounds) into `LocalMetricsSnapshot`. Expose read-only IPC command `GET_METRICS` and CLI `etherbus-cli metrics [--json]`.
- **Rationale**: Reuses the exact same BCL `Meter` instruments as `dotnet-counters` and Phase 2 OTLP (single source of truth), guarantees zero per-packet allocation at 1000 Hz, and provides real latency distributions via fixed histogram buckets without external tools on headless SBCs.
- **Alternatives considered**:
  - Embedding a local HTTP `/metrics` Prometheus listener in Phase 1: Rejected because opening an extra TCP port widens attack surface and adds Kestrel/HTTP listener complexity when local Unix socket / Named Pipe IPC already provides kernel-authenticated read access.

## 6. Phase 2: Strictly Opt-In OpenTelemetry OTLP Export & Binary Size Budget

- **Decision**: Add `OpenTelemetry.Extensions.Hosting` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` in Phase 2, gated fail-closed behind an **administrator-authored configuration file** (`/etc/etherbus/telemetry.json` on Linux, `%ProgramData%\EtherBus\telemetry.json` on Windows) requiring `enabled: true` and a validated `otlpEndpoint`.
  - **Environment trust boundary**: Inherited `OTEL_EXPORTER_OTLP_*` environment variables NEVER activate export on their own (preventing an unprivileged user launching `--ephemeral` desktop sidecar mode or stray shell variables from redirecting daemon telemetry). When `enabled: true` is set in admin config, validate the effective endpoint for **every signal** (metrics, traces, logs) explicitly in code and ignore unvalidated signal-specific env overrides.
  - **Endpoint validation (`TelemetryConfigValidator`)**: Allow `https://` everywhere; allow `http://` on loopback (`127.0.0.1`, `::1`, `localhost`) silently and emit a startup `Warning` for non-loopback `http://`; reject malformed URIs and any URI containing embedded `userinfo` credentials (`user:pass@host`); never log exporter headers or secret-bearing URLs.
  - **Per-signal backpressure and total shutdown budget**: Explicitly configure `OtlpExportProtocol.HttpProtobuf` (the .NET exporter defaults to gRPC), configure traces and logs with `BatchExportProcessorOptions` (`MaxQueueSize = 2048`, `MaxExportBatchSize = 512`, `ScheduledDelayMilliseconds = 5000`, `ExporterTimeoutMilliseconds = 2000`), configure metrics with `PeriodicExportingMetricReaderOptions` (`ExportIntervalMilliseconds = 15000`, `ExportTimeoutMilliseconds = 2000`), and cap total telemetry flush on shutdown to `2000 ms` (well inside the 5-second service stop target, dropping pending batches cleanly on timeout).
  - Measure published single-file Windows `EtherBus.Service.exe` and Linux `.deb` size delta before merging Phase 2 (budget: `<= 5 MB` compressed `.deb` / `<= 8 MB` single-file `.exe` delta).
- **Rationale**: Enforces fail-closed activation across all process trust boundaries (Session 0, systemd, non-elevated ephemeral sidecar) while guaranteeing collector outages never stall workers or service shutdown.
- **Alternatives considered**:
  - Activating directly from `OTEL_EXPORTER_OTLP_ENDPOINT`: Rejected because ephemeral desktop sidecar processes inherit user environment variables and OTel supports unvalidated per-signal env overrides.

## 7. Phase 2: Cross-Node Remote Host Counter Inspection (`METRICS` on TCP 3246) & Correlation Boundaries

- **Decision**:
  - **Cross-node correlation limits**: Fixed USB/IP wire frames (TCP `3240`) carry no trace headers, and asynchronous `ReconcilerWorker` ticks run independently of IPC requests. Phase 1 spans are strictly node-local; Phase 2 adds an optional, backward-compatible `TRACE <traceparent>` prefix on authenticated TLS `3246` commands between peers that advertise support, while linking asynchronous reconciler/reclaim work by session correlation metadata rather than fabricating parent-child spans across TCP `3240`.
  - **Authenticated remote counters**: Extend pinned-TLS TCP `3246` (`HubControlPlaneServer` on Linux and `ControlPlaneServer.kt` on Android TV) with `AUTH <token> METRICS` returning a bounded JSON snapshot (`<= 4 KB`) with explicit directional and platform-accurate nullable counters (returning `null`/omitted where a platform cannot observe a metric, such as per-URB kernel transfer errors inside Linux `usbip-host`).
  - **Legacy error disambiguation**: Update `RemoteControlClient` to preserve distinct wire statuses (`UNAUTHORIZED` vs `UNSUPPORTED_COMMAND` / legacy Android `ERROR` on `METRICS` probe vs `CONTROL_DENIED`) so revoked credentials always fail as `UNAUTHORIZED` and trigger token cleanup instead of being mistaken for a legacy host.
- **Rationale**: Avoids bundling the heavy OpenTelemetry Java/Android SDK into the Shield APK, reports truthful platform-specific metrics without fake zeros, and keeps authorization errors distinct from legacy feature gaps.
