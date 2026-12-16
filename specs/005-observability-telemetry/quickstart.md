# Quickstart & Validation Scenarios: Observability & Telemetry

**Feature**: `005-observability-telemetry` | **Date**: 2026-12-16

---

## Scenario 1: Local CLI Metrics & Zero-Egress Verification (Phase 1, Linux & Windows)

1. Start `EtherBus.Service` with default settings (no `OTEL_EXPORTER_OTLP_ENDPOINT` set).
2. Run read-only snapshot commands:
   ```bash
   etherbus-cli metrics
   etherbus-cli metrics --json
   ```
3. Verify:
   - `otlpExportActive` is `false`.
   - `etherbus.ipc.requests` increments for `GET_METRICS` and `GET_HEALTH`.
   - Triggering a malformed UDP 3245 packet increments `etherbus.gamepad.packets{outcome="malformed"}` without flooding logs at packet rate.
   - Verify zero outbound network traffic (TCP, UDP, and DNS) from the `EtherBus.Service` process in an isolated network namespace or packet capture, even if `OTEL_EXPORTER_OTLP_ENDPOINT` is injected in the environment without administrator `telemetry.json` enablement.

## Scenario 2: Live `dotnet-counters` & `dotnet-trace` Collection (Phase 1, Cross-Platform)

1. Attach live counters with zero service restart:
   ```bash
   dotnet-counters monitor --name EtherBus.Service --counters EtherBus.Service
   ```
2. Capture an EventPipe / ETW trace covering `EtherBus-Service`, `Microsoft-Extensions-Logging`, and `Microsoft-Diagnostics-DiagnosticSource`:
   ```bash
   dotnet-trace collect --name EtherBus.Service \
     --providers "EtherBus-Service:0:5,Microsoft-Extensions-Logging:4:4,Microsoft-Diagnostics-DiagnosticSource:0:5:FilterAndPayloadSpecs=EtherBus.Service"
   ```
3. Trigger an attach/detach or `etherbus-cli reload`, stop the trace, and confirm `etherbus.ipc.dispatch`, `etherbus.hub.reconcile`, and `EtherBus-Service` events appear with matching correlation IDs.

## Scenario 3: Windows Event Log & ETW Verification (Phase 1, Windows 11 Session 0)

1. Install or repair the Windows Service elevated (`EtherBus.Service.exe --install`).
2. Verify Event Viewer shows startup and lifecycle entries under the **Application** log with **Source = `EtherBusService`** (`Get-WinEvent -FilterHashtable @{ LogName='Application'; ProviderName='EtherBusService' } -MaxEvents 10`).
3. Verify Windows ETW capture via `logman` or `PerfView` receives events from provider `EtherBus-Service`.
4. Launch `EtherBus.Service.exe --ephemeral --parent-pid <pid>` non-elevated and confirm clean startup with zero `SecurityException` errors.

## Scenario 4: Container JSON Logging & Runtime Verbosity (Phase 1, Linux / Docker)

1. Start the container with `ETHERBUS_LOG_FORMAT=json` and `ETHERBUS_LOG_LEVEL=Debug`.
2. Verify every stdout line parses as valid single-line JSON with `EventId`, `Category`, `Scopes` (`RequestId`), and zero secret fields.

## Scenario 5: Linux VM Idle CPU & Hotplug Overhead Regression Gate (Phase 1)

1. Run the 15-second idle CPU & RSS baseline on Debian 12/13 (`systemctl show -p CPUUsageNSec`, `/proc/$PID/status` `VmRSS`) with Phase 1 enabled and no external collector attached.
2. Confirm 15s idle CPU remains `< 150 ms` (`< 1%` of 1 vCPU) and RSS delta stays `< 5 MB` above the pre-observability baseline (`63.8 MB` on Debian 13).

## Scenario 6: Opt-In OTLP Export & Collector Blackhole Resilience (Phase 2)

1. Write administrator-owned `telemetry.json` (`"enabled": true`, `"otlpEndpoint": "http://127.0.0.1:4318"`) pointing at a local OTLP test receiver (such as the standalone .NET Aspire Dashboard or an in-test HTTP listener) and verify metrics, traces, and logs arrive with `service.name = etherbus-service` and zero secret fields.
2. Confirm `--ephemeral` desktop sidecar mode ignores inherited `OTEL_EXPORTER_OTLP_*` environment variables when admin `telemetry.json` is absent or disabled.
3. Stop/blackhole the local collector for 60 seconds during active USB/IP and virtual gamepad traffic; confirm zero dropped USB/IP sessions, bounded memory, and clean service stop within 5 seconds (2-second telemetry flush cap).

## Scenario 7: Authenticated Remote Host Counters (Phase 2)

1. Send `AUTH <token> METRICS` over pinned TLS `3246` to a paired Linux hub and Android TV host; confirm bounded JSON response with `status = "OK"`.
2. Send unauthenticated `METRICS` and confirm rejection plus increment of `authRejections`.
