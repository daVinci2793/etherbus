# Data Model: Local-First Observability & Opt-In Fleet Telemetry

**Feature**: `005-observability-telemetry` | **Date**: 2026-12-16

All pure domain models and validators live in `EtherBus.Core` (zero logging, metrics, or I/O dependencies). Shell collectors and providers live in `EtherBus.Service/Observability/`.

---

## 1. Pure Core Entities (`EtherBus.Core`)

### `LogRuntimeOptions`
Validated startup log settings parsed from environment variables (`ETHERBUS_LOG_LEVEL`, `ETHERBUS_LOG_FORMAT`).

| Field | Type | Constraints / Default |
|---|---|---|
| `MinimumLevel` | `string` (`Trace`/`Debug`/`Information`/`Warning`/`Error`/`Critical`) | Default `"Information"` |
| `UseJsonConsole` | `bool` | Default `false` (`true` when `ETHERBUS_LOG_FORMAT=json`) |

### `TelemetryExportConfig` (Phase 2)
Administrator-authored opt-in external OTLP export configuration loaded strictly from admin-owned `telemetry.json` (`/etc/etherbus/telemetry.json` or `%ProgramData%\EtherBus\telemetry.json`). Inherited process environment variables alone never activate export.

| Field | Type | Constraints / Default |
|---|---|---|
| `Enabled` | `bool` | Default `false`; explicit master enablement gate required |
| `OtlpEndpoint` | `string?` | Valid `http://` or `https://` absolute URI without embedded `userinfo` credentials |
| `Protocol` | `TelemetryExportProtocol` (`HttpProtobuf` / `Grpc`) | Default `HttpProtobuf` |
| `ServiceName` | `string` | Default `"etherbus-service"`; ASCII `[a-zA-Z0-9._-]`, 1..64 chars |
| `ServiceInstanceId` | `string?` | Optional stable node name; defaults to machine hostname |
| `TraceSamplingRatio` | `double` | `[0.0, 1.0]`, default `1.0` |
| `MetricExportIntervalSeconds` | `int` | `[5, 300]`, default `15` (used by `PeriodicExportingMetricReaderOptions`) |
| `ExportTimeoutSeconds` | `int` | `[1, 5]`, default `2` (fits cleanly inside the 5-second total shutdown budget) |
| `MaxQueueSize` | `int` | `[128, 8192]`, default `2048` (used by trace/log `BatchExportProcessorOptions`) |

### `TelemetryConfigValidationResult` (Phase 2)
Returned by pure `TelemetryConfigValidator.Validate(TelemetryExportConfig)`:
- `Result<TelemetryExportConfig>` plus non-fatal `IReadOnlyList<string> Warnings` (for example, warning when `http://` is configured for a non-loopback collector host). Rejects any URI containing `userinfo` (`user:pass@host`) or non-HTTP(S) schemes.

### `CorrelationIdPolicy` (Phase 1)
Pure validator in `EtherBus.Core` sanitizing untrusted client-supplied identifiers before any log, scope, or trace attribute emission:
- Accepts `^[A-Za-z0-9._-]{1,64}$`.
- When an incoming IPC `RequestId` fails validation, generates a fresh internal correlation ID (`eb-<16hex>`) for logs/spans while preserving the original `RequestId` strictly on the IPC reply frame for wire compatibility.
- Maps unknown IPC commands to the fixed tag value `"unknown"`.

### `LocalMetricsSnapshot` & `MetricSeriesPoint` (Phase 1)
Bounded immutable IPC payload returned by `GET_METRICS` and rendered by `etherbus-cli metrics`.

| Entity | Fields | Notes |
|---|---|---|
| `LocalMetricsSnapshot` | `DateTimeOffset CapturedAtUtc`, `long UptimeSeconds`, `bool OtlpExportActive`, `bool Truncated`, `IReadOnlyList<MetricCounterEntry> Counters`, `IReadOnlyList<MetricGaugeEntry> Gauges`, `IReadOnlyList<MetricHistogramEntry> Histograms` | Bounded to `MaxSeries = 512` (covers full catalog including all 29 IPC commands without truncation; sets `Truncated = true` if ever exceeded) |
| `MetricCounterEntry` | `string Name`, `string Unit`, `IReadOnlyDictionary<string, string> Tags`, `long Value` | Monotonic cumulative totals since service start |
| `MetricGaugeEntry` | `string Name`, `string Unit`, `IReadOnlyDictionary<string, string> Tags`, `double Value` | Current instantaneous gauge values |
| `MetricHistogramEntry` | `string Name`, `string Unit`, `IReadOnlyDictionary<string, string> Tags`, `long Count`, `double Sum`, `double Min`, `double Max`, `IReadOnlyList<double> BucketBoundsMs`, `IReadOnlyList<long> BucketCounts` | Fixed latency buckets (`[0.5, 1, 2, 5, 10, 25, 50, 100, 250, 500, 1000, 5000, 15000]` ms + `+Inf`) supporting accurate distribution and percentile estimates |

### `LogRateLimiter` (Phase 1)
Pure deterministic token/window gate in `EtherBus.Core` (clock injected as monotonic milliseconds) preventing high-rate error storms (for example 1000 Hz malformed UDP packets) from flooding OS logs while returning `SuppressedCount` so the next permitted log line accurately reports how many repeats were aggregated.

| Method | Signature | Behavior |
|---|---|---|
| `TryAcquire` | `(string key, long nowMonotonicMs, out long suppressedSinceLast) -> bool` | Pure state transition per bounded key (max 64 keys, LRU/eviction bounded); allows at most 1 log per `windowMs` (default `5000 ms`) per key |

### `RemoteHostMetricsSummary` (Phase 2)
Compact, sanitized JSON contract returned by `AUTH <token> METRICS` on TCP `3246` (Linux hub and Android TV host). Counters that a platform cannot directly observe are explicitly omitted (`null`) rather than reported as misleading zeros.

| Field | Type | Notes |
|---|---|---|
| `status` | `string` | `"OK"` |
| `platform` | `string` | `"linux"` or `"android"` |
| `uptimeSeconds` | `long` | Monotonic service uptime |
| `activeSessions` | `int` | Currently attached USB/IP client sessions |
| `exportedDevices` | `int` | Devices currently allowed/exported |
| `gamepadPacketsSent` | `long?` | UDP 3245 frames transmitted (populated on Android host; `null` on Linux-only host) |
| `gamepadPacketsReceived` | `long?` | UDP 3245 frames received (populated on Linux node running gamepad receiver; `null` on Android) |
| `rumblePacketsHandled` | `long` | Total reverse rumble frames processed |
| `authRejections` | `long` | Cumulative unauthorized TLS/UDP rejections |
| `usbUrbErrors` | `long?` | Userspace USB/URB transfer errors (populated on Android JNI `UrbSession`; `null` on Linux where kernel `usbip-host` owns URB data path) |
| `kernelReclaimErrors` | `long?` | Kernel `usbip_status = Error` / reclaim timeouts (populated on Linux host; `null` on Android) |

---

## 2. Shell Telemetry Components (`EtherBus.Service/Observability/`)

### `EtherBusTelemetry` (`IDisposable`)
Singleton registered in DI holding:
- `ActivitySource ActivitySource` (`Name = "EtherBus.Service"`, version from assembly informational version)
- `Meter Meter` (`Name = "EtherBus.Service"`, created via `IMeterFactory`)
- Strongly typed instrument wrappers (`RecordGamepadPacket(...)`, `RecordIpcCommand(...)`, `RecordUsbIpAttach(...)`, `RecordReclaimDuration(...)`, `RecordSecurityRejection(...)`, etc.) enforcing bounded tag vocabularies so call sites cannot accidentally introduce high-cardinality tags.

### `EtherBusEventSource` (`EventSource`)
Sealed `EventSource` (`[EventSource(Name = "EtherBus-Service")]`) emitting native ETW (Windows) and EventPipe (Linux) events with `if (!IsEnabled()) return;` fast-path guards, strict `[Event]`/`WriteEvent` ID and parameter parity, and `[NonEvent]` on all wrapper helpers.

### `EtherBusLog` (`static partial class`)
Compile-time `[LoggerMessage]` source-generated logging methods grouped by subsystem (`1000` Service/Lifecycle, `2000` IPC/Auth, `3000` USB/IP Client & Reconciler, `4000` Linux USB/IP Host & Netlink, `5000` Virtual Gamepad & Rumble). Uses allowlisted structured fields and fixed domain `Result.ErrorCode` values; never logs raw protocol lines, auth headers, credentials, or untrusted exception strings containing raw wire input.

### `LocalMetricsCollector` (`IDisposable`)
In-process `MeterListener` subscribed solely to `"EtherBus.Service"` instruments and started eagerly before workers launch. Uses preallocated fixed metric slots updated via `Interlocked` operations (zero per-packet heap allocation and zero shared lock contention at 1000 Hz); calls `RecordObservableInstruments()` outside locks before copying a bounded snapshot for `GET_METRICS`.

### `TelemetryRedaction` (Defense-in-Depth Helper in `EtherBus.Core`)
Allowlist-first primary boundary: only curated domain fields and fixed error codes enter telemetry. `TelemetryRedaction` provides defense-in-depth scrubbing of credentials/headers/PEM blocks on any freeform diagnostic string before emission.
