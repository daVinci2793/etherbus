# Contract: Telemetry Catalog, Wire Interfaces & OS Sinks

**Feature**: `005-observability-telemetry` | **Date**: 2026-12-16

---

## 1. Metric Catalog (`Meter = "EtherBus.Service"`)

All metric names follow OpenTelemetry dot-separated lowercase naming (`etherbus.<subsystem>.<name>`). Every tag key is strictly bounded in cardinality.

### Virtual Gamepad & UDP 3245 (`GamepadSlotWorker`, `RumbleDispatcher`)

| Metric Name | Instrument | Unit | Bounded Tags | Description |
| --- | --- | --- | --- | --- |
| `etherbus.gamepad.packets` | `Counter<long>` | `{packet}` | `outcome` (`accepted`, `invalid_hmac`, `replay`, `malformed`, `unmapped_slot`) | Inbound UDP 3245 gamepad frames by disposition |
| `etherbus.gamepad.deadman_triggers` | `Counter<long>` | `{trigger}` | `slot` (`1`..`4`) | 100 ms dead-man neutralizations triggered per virtual slot |
| `etherbus.gamepad.rumble_packets` | `Counter<long>` | `{packet}` | `outcome` (`sent`, `coalesced`, `send_error`) | Reverse force-feedback rumble packet outcomes |
| `etherbus.gamepad.slots_mounted` | `ObservableGauge<int>` | `{slot}` | none | Currently mounted persistent virtual gamepad slots |
| `etherbus.gamepad.lease_renewals` | `Counter<long>` | `{renewal}` | `outcome` (`ok`, `error`) | Remote gamepad transport lease renewal outcomes |

### Linux USB/IP Host & Netlink (`HubHostWorker`, `LinuxUsbIpHostListener`, `LinuxUsbUeventMonitor`)

| Metric Name | Instrument | Unit | Bounded Tags | Description |
| --- | --- | --- | --- | --- |
| `etherbus.hub.devices_bound` | `ObservableGauge<int>` | `{device}` | none | Physical USB devices currently bound to `usbip-host` |
| `etherbus.hub.sessions_active` | `ObservableGauge<int>` | `{session}` | none | Active USB/IP client attachments (`usbip_status = 2`) |
| `etherbus.hub.attaches` | `Counter<long>` | `{attach}` | `outcome` (`ok`, `not_exported`, `device_gone`, `policy_denied`, `handoff_failed`, `protocol_error`) | Incoming TCP 3240 `OP_REQ_IMPORT` handoff outcomes |
| `etherbus.hub.attach.duration` | `Histogram<double>` | `ms` | `outcome` (`ok`, `error`) | Time from `OP_REQ_IMPORT` accept to `usbip_sockfd` kernel handoff completion |
| `etherbus.hub.session.duration` | `Histogram<double>` | `ms` | `outcome` (`released`, `kernel_error`) | Lifetime of an active USB/IP client session from attach until release or kernel error |
| `etherbus.hub.reclaim.duration` | `Histogram<double>` | `ms` | `outcome` (`available`, `timeout_quarantined`, `kernel_error`) | Time spent reclaiming a device back to `usbip_status = 1` |
| `etherbus.hub.quarantines` | `Counter<long>` | `{quarantine}` | `reason` (`startup_error`, `kernel_error`, `reclaim_timeout`) | Devices entering `KernelDeviceStatus.Error` quarantine (both startup and live reclaim) |
| `etherbus.hub.hotplug.reconcile.duration` | `Histogram<double>` | `ms` | `trigger` (`netlink`, `periodic`, `reload`) | Duration of each sysfs discovery and policy reconcile pass |
| `etherbus.hub.netlink.overflows` | `Counter<long>` | `{overflow}` | none | `NETLINK_KOBJECT_UEVENT` `ENOBUFS`/`POLLERR` overflow recoveries |
| `etherbus.hub.policy_evaluations` | `Counter<long>` | `{evaluation}` | `outcome` (`allowed`, `denied_default`, `denied_mass_storage`, `excluded_invariant`) | Physical device policy classification totals |

### Local IPC, USB/IP Client & TLS Control (`NamedPipeIpcServer`, `HubControlPlaneServer`, `RemoteControlClient`, `UsbIpBackend`)

| Metric Name | Instrument | Unit | Bounded Tags | Description |
| --- | --- | --- | --- | --- |
| `etherbus.ipc.requests` | `Counter<long>` | `{request}` | `command` (known `IpcCommands`), `outcome` (`ok`, `auth_denied`, `protocol_mismatch`, `error`) | Local Named Pipe / UDS control requests |
| `etherbus.ipc.request.duration` | `Histogram<double>` | `ms` | `command` | Local IPC request execution latency |
| `etherbus.control.tls.requests` | `Counter<long>` | `{request}` | `direction` (`inbound`, `outbound`), `outcome` (`ok`, `unauthorized`, `identity_changed`, `timeout`, `error`) | Authenticated TCP 3246 TLS control RPCs |
| `etherbus.usbip.client.operations` | `Counter<long>` | `{operation}` | `op` (`attach`, `detach`, `query`), `outcome` (`ok`, `error`) | Client-side USB/IP attach/detach/discovery operations |

---

## 2. Trace Span Catalog (`ActivitySource = "EtherBus.Service"`)

All span attributes are strictly allowlisted and bounded. Untrusted `RequestId` values are validated via `CorrelationIdPolicy` before attaching to spans or log scopes; raw `bus_id` values are omitted from exported trace attributes by default (retained only in local structured logs after `ValidateBusId`). Cross-node spans propagate optionally over authenticated TLS `3246` in Phase 2 (`TRACE <traceparent>` for compatible peers). Fixed USB/IP TCP `3240` frames carry no trace context, so the server and client produce independent spans there, linked by session metadata.

| Span Name | Kind | Key Bounded Attributes | Parent / Trigger |
| --- | --- | --- | --- |
| `etherbus.ipc.dispatch` | `Server` | `etherbus.ipc.command` (allowlisted or `"unknown"`), `etherbus.correlation_id`, `etherbus.outcome` | Inbound Named Pipe / UDS IPC frame |
| `etherbus.control.tls.rpc` | `Client` / `Server` | `etherbus.control.verb`, `etherbus.outcome` | Outbound `RemoteControlClient.SendAsync` or inbound `HubControlPlaneServer` |
| `etherbus.usbip.client.op` | `Client` | `etherbus.usbip.op`, `etherbus.outcome` | `UsbIpBackend` attach/detach/query |
| `etherbus.hub.import` | `Server` | `etherbus.outcome` | `LinuxUsbIpHostListener` TCP 3240 `OP_REQ_IMPORT` -> `usbip_sockfd` handoff |
| `etherbus.hub.reconcile` | `Internal` | `etherbus.trigger`, `etherbus.bound_count` | `HubHostWorker` reconcile pass |
| `etherbus.reconciler.tick` | `Internal` | `etherbus.outcome`, `etherbus.attached_count` | `ReconcilerWorker` periodic client reconciliation pass |
| `etherbus.gamepad.lease_renew` | `Client` | `etherbus.slot_count`, `etherbus.outcome` | `GamepadSlotWorker` lease renewal cycle |

---

## 3. Structured Log Event ID Ranges (`[LoggerMessage]`)

| Range | Subsystem | Default Windows EventLog Level |
| --- | --- | --- |
| `1000`..`1999` | Service lifecycle, startup/shutdown, OS power suspend/resume, state migration | `Information` (milestones), `Warning`/`Error` (faults) |
| `2000`..`2999` | Local IPC transport, `SO_PEERCRED`/ACL denials, TLS 3246 auth & pairing | `Information` (pairing/reload), `Warning` (auth denials) |
| `3000`..`3999` | USB/IP client attach/detach, reconciler, driver health | `Information` (attach/detach), `Warning`/`Error` (faults) |
| `4000`..`4999` | Linux USB/IP host bind/unbind, `usbip_sockfd` handoff, netlink monitor, orphan reclaim | `Information` (lifecycle), `Warning`/`Error` (overflow/quarantine) |
| `5000`..`5999` | Virtual gamepad slots, UDP 3245 rate-limited rejections, dead-man, rumble | `Information` (slot mount/unmount), `Warning` (rate-limited faults) |

---

## 4. Windows Event Log & Native ETW Contract

### Windows Event Log (Windows Service Mode Only)

- **LogName**: `"Application"`
- **SourceName**: `"EtherBusService"` (registered during privileged `WindowsInstallation.InstallOrRepair`; skipped cleanly in `--ephemeral` and `--console` modes so non-elevated runs never throw `SecurityException`).
- **EventLog Provider Filter**: `EtherBus.* = Information`, `Microsoft.* = Warning`, `Default = Warning`.

### Native ETW / EventPipe Providers

1. **`EtherBus-Service`** (custom `EtherBusEventSource`; explicit `[Event(id)]` / `WriteEvent(id, ...)` parity, `[NonEvent]` helpers, verified with `ThrowOnEventWriteErrors` in unit tests):
   - `EventId 1` (`ServiceLifecycle`, `Informational`): `(string stage, string mode)`
   - `EventId 2` (`IpcCommandCompleted`, `Informational`): `(string correlationId, string command, bool ok, double durationMs)`
   - `EventId 3` (`UsbIpHandoff`, `Informational`): `(string correlationId, string outcome, double durationMs)`
   - `EventId 4` (`GamepadDeadManTriggered`, `Warning`): `(int slotIndex)`
   - `EventId 5` (`SecurityRejection`, `Warning`): `(string surface, string reason)`
   - `EventId 6` (`HubReclaimCompleted`, `Informational`): `(string correlationId, string outcome, double durationMs)`
2. **`Microsoft-Extensions-Logging`** (built-in `EventSourceLoggerProvider`): all `[LoggerMessage]` structured logs.
3. **`System.Diagnostics.Metrics`** (built-in): all `EtherBus.Service` counters, gauges, and histograms.
4. **`Microsoft-Diagnostics-DiagnosticSource`** (built-in): all `EtherBus.Service` `Activity` spans.

---

## 5. Local IPC & CLI Contract (Phase 1)

- **IPC Command**: `GET_METRICS` (read-only; permitted for non-root `etherbus` group and `INTERACTIVE` desktop users; `IpcPeerIdentity.RequiresAdmin("GET_METRICS") == false`).
- **CLI Command**: `etherbus-cli metrics [--json]`
- **JSON Response Payload** (`IpcResponse.Payload` serialized from `LocalMetricsSnapshot`, `MaxSeries = 512`, explicit `truncated` flag and fixed histogram buckets):

  ```json
  {
    "capturedAtUtc": "2026-12-16T20:00:00Z",
    "uptimeSeconds": 1842,
    "otlpExportActive": false,
    "truncated": false,
    "counters": [
      { "name": "etherbus.gamepad.packets", "unit": "{packet}", "tags": { "outcome": "accepted" }, "value": 124500 }
    ],
    "gauges": [
      { "name": "etherbus.hub.devices_bound", "unit": "{device}", "tags": {}, "value": 1 }
    ],
    "histograms": [
      {
        "name": "etherbus.ipc.request.duration",
        "unit": "ms",
        "tags": { "command": "GET_HEALTH" },
        "count": 42,
        "sum": 18.4,
        "min": 0.12,
        "max": 2.31,
        "bucketBoundsMs": [0.5, 1, 2, 5, 10, 25, 50, 100, 250, 500, 1000, 5000, 15000],
        "bucketCounts": [30, 8, 3, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
      }
    ]
  }
  ```

---

## 6. Opt-In External Export & Remote Host Counter Contract (Phase 2)

### Opt-In OTLP Configuration (Fail-Closed)

- **Activation**: Inactive unless administrator-owned `telemetry.json` (`/etc/etherbus/telemetry.json` or `%ProgramData%\EtherBus\telemetry.json`) sets `"enabled": true` AND specifies a validated `"otlpEndpoint"`. Inherited process environment variables (`OTEL_EXPORTER_OTLP_*`) never activate export on their own and cannot override validated per-signal endpoints.
- **Validation**: Rejects non-HTTP(S) schemes and any URI containing embedded credentials (`user:pass@host`); warns on non-loopback plaintext `http://`. Never logs exporter headers or secret-bearing query strings.
- **Per-Signal Transport & Shutdown Budget**:
  - Protocol explicitly set to `OtlpExportProtocol.HttpProtobuf` by default (`grpc` optional via validated config).
  - Traces & Logs: `BatchExportProcessorOptions` (`MaxQueueSize = 2048`, `MaxExportBatchSize = 512`, `ScheduledDelayMilliseconds = 5000`, `ExporterTimeoutMilliseconds = 2000`).
  - Metrics: `PeriodicExportingMetricReaderOptions` (`ExportIntervalMilliseconds = 15000`, `ExportTimeoutMilliseconds = 2000`).
  - Total shutdown flush capped at `2000 ms` (well within the 5-second stop SLA), dropping pending batches cleanly on timeout.

### Authenticated Remote Host Counters (TCP 3246)

- **Request**: `AUTH <token> METRICS\n`
- **Response** (`<= 4 KB`, single-line JSON; platform-unavailable fields omitted/`null` rather than zero):

  ```json
  {"status":"OK","platform":"android","uptimeSeconds":3600,"activeSessions":1,"exportedDevices":2,"gamepadPacketsSent":88000,"rumblePacketsHandled":140,"authRejections":0,"usbUrbErrors":0}
  ```

- **Backward Compatibility & Auth Preservation**: `RemoteControlClient` preserves distinct wire error statuses (`UNAUTHORIZED` always triggers credential cleanup; only `UNSUPPORTED_COMMAND` or legacy Android `ERROR` on the `METRICS` probe maps to `REMOTE_METRICS_UNSUPPORTED`). `RemoteControlClient` emits optional `TRACE <traceparent>` prefixes only to peers confirmed to support them (keeping legacy Android hosts 100% compatible).
