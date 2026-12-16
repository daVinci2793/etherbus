# Feature Specification: Local-First Observability & Opt-In Fleet Telemetry

**Feature Branch**: `005-observability-telemetry`

**Created**: 2026-12-16

**Status**: Draft

**Input**: User description: "Logging, telemetry, trace, and instrumentation across two phases: Phase 1 local-first zero-egress structured logging, metrics, and tracing; Phase 2 strictly opt-in external telemetry export and remote host counter reporting."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Live Local Operational Metrics & Snapshot Inspection (Priority: P1, Phase 1)

An operator running EtherBus on a workstation or headless Linux hub needs immediate visibility into live runtime health without installing external monitoring infrastructure. They want to query live operational counters and latency distributions locally to diagnose choppy virtual gamepad input, unexpected authentication rejections, stalled peripheral reclaims, or hotplug event drops.

**Why this priority**: Operators currently lack quantitative visibility into packet drops, authentication failures, dead-man neutralizations, and peripheral reclaim timings. Local metrics deliver immediate troubleshooting value with zero network egress and zero external services.

**Independent Test**: Start the service under realistic gamepad, IPC, and USB/IP workloads, trigger known failure modes (an invalid authentication tag, a dead-man timeout, a hotplug cycle), and inspect both live local diagnostics and the CLI metrics snapshot to verify every expected counter, gauge, and latency distribution updates accurately.

**Acceptance Scenarios**:

1. **Given** a running EtherBus service with active virtual gamepad slots, **When** valid controller frames, malformed packets, authentication failures, dead-man neutralizations, and rumble outputs occur, **Then** local metrics reflect exact counts for each event category and remain queryable without enabling any external collector.
2. **Given** a running EtherBus Linux USB/IP host with exported peripherals, **When** devices attach, detach, reclaim, quarantine, or trigger hotplug overflow recovery, **Then** local metrics expose current bound/active gauges, attach/reclaim latency distributions, error counts, and hotplug overflow counts.
3. **Given** a local operator with read-only access to the control socket, **When** they run the CLI metrics command (human-readable or JSON), **Then** the service returns a bounded snapshot of current operational counters and gauges without exposing secrets, pairing tokens, or raw input payloads.

---

### User Story 2 - Correlated Structured Logs, Request Tracing & Runtime Log Controls (Priority: P1, Phase 1)

An operator or developer diagnosing a failed attach, pairing error, or slow reconnect wants every log entry and timing span produced during a single request or peripheral lifecycle operation to share a single correlation identifier. In containerized or automated environments, they also want structured machine-parseable log output and runtime log-level control without rebuilding the software.

**Why this priority**: Today, tracing a single user action from local control dispatch through remote control handshakes and kernel driver handoff requires manually correlating timestamps across disconnected log lines. Structured events with stable event identifiers and correlation scopes make root-cause diagnosis deterministic.

**Independent Test**: Issue a local control command that triggers a remote control call and peripheral state change, capture structured logs and local trace spans, and confirm every stage carries the same correlation identifier, stable event ID, accurate duration, and redacted sensitive fields.

**Acceptance Scenarios**:

1. **Given** a local control request carrying a request identifier, **When** the service dispatches the command across local state, remote control calls, and peripheral lifecycle operations, **Then** all resulting structured log entries and timing spans carry the same correlation context and record operation outcome and duration.
2. **Given** an operator running the service in a container or log-forwarding environment, **When** they configure structured JSON log output and a target minimum verbosity level via configuration or environment settings, **Then** all service logs emit valid single-line structured records at the configured level on startup without recompiling.
3. **Given** a Windows Service installation running in Session 0, **When** lifecycle milestones, security rejections, or operational errors occur, **Then** they appear in Windows Event Viewer under a dedicated EtherBus event source and emit to native Windows OS tracing (ETW) without throwing permission errors in non-elevated portable sidecar mode.
4. **Given** an uncollected default deployment where no trace listener is attached, **When** the service handles steady-state 1000 Hz controller input or idle USB/IP hosting, **Then** tracing and structured logging add negligible runtime overhead and preserve normal latency budgets.

---

### User Story 3 - Strictly Opt-In External Telemetry Export (Priority: P2, Phase 2)

A homelab or infrastructure administrator running a centralized observability stack wants EtherBus nodes across Windows and Linux to export metrics, distributed traces, and structured logs using open industry wire standards so they can monitor fleets on unified dashboards and alert on anomalies.

**Why this priority**: Standard external telemetry export unlocks fleet-wide dashboards and alerting for advanced operators while staying completely inert for privacy-conscious local users. Separating it into Phase 2 keeps Phase 1 lean and self-contained.

**Independent Test**: Start the service first with default settings and confirm zero outbound telemetry traffic; then configure an external collector endpoint pointing to a local test receiver and confirm metrics, traces, and logs arrive with correct service identity metadata, while stopping the receiver causes zero disruption to active USB/IP or gamepad sessions.

**Acceptance Scenarios**:

1. **Given** a fresh or upgraded installation with default settings, **When** the service starts and operates normally, **Then** external telemetry export remains inactive and makes zero outbound telemetry connections.
2. **Given** an administrator configures an external collector endpoint and optional service metadata, **When** the service handles IPC, USB/IP, and gamepad workloads, **Then** the collector receives correlated metrics, traces, and structured logs conforming to open wire conventions, with all secrets redacted.
3. **Given** an external collector endpoint is configured but temporarily unreachable, slow, or rejecting batches, **When** active USB/IP peripherals and virtual gamepads are in use, **Then** telemetry export drops or backs off cleanly inside bounded memory limits and peripheral/gamepad operations continue unaffected.

---

### User Story 4 - Cross-Node Remote Host Counter Inspection (Priority: P3, Phase 2)

An operator managing paired remote hosts (including resource-constrained TV or embedded hosts) wants to inspect sanitized runtime counters from those remote hosts over the existing authenticated control channel so they can distinguish remote USB/network issues from local client issues without installing heavy collector agents on every remote host.

**Why this priority**: Resource-constrained hosts benefit from lightweight, on-demand counter reporting over an already-authenticated control channel rather than running a full telemetry export pipeline on-device.

**Independent Test**: Query a paired remote host over the authenticated control channel for its runtime counters, confirm unauthorized callers are rejected, and verify the returned snapshot includes bounded packet, session, and error counts without leaking device secrets or unbounded label sets.

**Acceptance Scenarios**:

1. **Given** a paired remote host supporting runtime counter inspection, **When** an authenticated client requests remote metrics, **Then** the host returns a bounded JSON snapshot of active sessions, packet/transfer counts, and error counters.
2. **Given** an unauthenticated or revoked client, **When** it requests remote metrics from a host, **Then** the host denies the request and increments its unauthorized-request counter.
3. **Given** a paired legacy remote host that predates remote counter reporting, **When** a newer client queries it, **Then** the client handles the unsupported command gracefully without disrupting pairing, listing, or peripheral attachment.

---

### Edge Cases

- **Unbounded label cardinality**: Metric labels MUST remain strictly bounded (for example command category, policy outcome, error code, slot index 1 to 4, or bounded bus port count) and MUST NOT embed arbitrary remote IP addresses, raw user strings, or dynamic serial numbers as high-cardinality metric tags that grow memory over long uptimes.
- **Secret and PII leakage across all three signals**: Pairing tokens, shared HMAC keys, TLS private key material, and six-digit pairing codes MUST never appear in log messages, structured log fields, trace attributes, metric labels, or CLI snapshots.
- **Collector blackhole or misconfigured endpoint**: An invalid endpoint URL, DNS failure, TLS failure, or unreachable collector MUST fail cleanly during configuration validation or drop batches asynchronously without blocking worker loops or exhausting process memory.
- **High-rate error storms**: Repeated malformed UDP packets or reconnect failures MUST be counted in metrics without flooding disk logs at 1000 lines per second (rate-limited or aggregated warning logs alongside exact monotonic counters).
- **Ephemeral/portable service lifecycle**: When running in ephemeral desktop sidecar mode, telemetry listeners and optional exporters MUST flush and shut down cleanly within the existing stop timeout when the parent desktop UI closes.
- **Upgrade compatibility**: Upgrading from an earlier release with no telemetry configuration MUST preserve existing behavior with zero required manual changes and zero new outbound network connections.

## Requirements *(mandatory)*

### Functional Requirements

#### Phase 1: Local-First, Zero-Egress Observability

- **FR-001**: The pure domain logic MUST remain free of logging, metric, and tracing side effects; all telemetry emission MUST occur at service shell boundaries based on returned domain results and state transitions.
- **FR-002**: The service MUST expose local operational metrics covering virtual gamepad transport (received frames, accepted frames, authentication rejections, replay/malformed drops, dead-man neutralizations, rumble packets sent and coalesced), Linux USB/IP host operations (bound and active device gauges, attach attempts and failures, reclaim duration, quarantine events, hotplug latency, hotplug buffer overflows), and control/IPC operations (command count, error count, duration, unauthorized attempts, identity-change rejections).
- **FR-003**: Every metric name, unit, and attribute set MUST follow consistent naming conventions with strictly bounded label cardinality so process memory remains flat across multi-week uptimes.
- **FR-004**: The service MUST emit timing spans for primary cross-boundary operations: local control command dispatch, periodic reconciliation passes, remote control requests, USB/IP device import handoffs, USB/IP hotplug reconciliations, and gamepad lease renewals.
- **FR-005**: The service MUST propagate a shared correlation identifier across structured logs and timing spans for each local control request and peripheral session lifecycle.
- **FR-006**: All service log events MUST use compile-time structured event definitions with stable numeric event identifiers and named fields rather than ad-hoc string interpolation, avoiding unnecessary argument evaluation when a log level is disabled.
- **FR-007**: High-frequency rejection and error paths (including malformed or unauthenticated UDP gamepad frames) MUST increment exact counters while rate-limiting warning log emission so error storms cannot flood OS logs.
- **FR-008**: Operators MUST be able to configure minimum log verbosity and select between native OS/console formatting and single-line structured JSON formatting via configuration or environment settings without recompiling.
- **FR-009**: Operators with read-only control socket access MUST be able to retrieve a local metrics snapshot via the CLI in human-readable and JSON formats.
- **FR-010**: All telemetry signals (logs, traces, metrics, and CLI snapshots) MUST redact or omit secrets, authentication tokens, private key material, and pairing codes.
- **FR-015**: When running as a Windows Service, the service MUST emit lifecycle, security, and error records to the Windows Event Log under a dedicated service source registered during privileged installation (avoiding source-creation permission errors in non-elevated portable sidecar runs) and MUST emit structured diagnostic events to native OS tracing (ETW on Windows, EventPipe/journald on Linux).

#### Phase 2: Opt-In External Export & Cross-Node Health

- **FR-011**: External telemetry export MUST be disabled by default and activate only when an administrator explicitly configures a collector endpoint.
- **FR-012**: When enabled, external telemetry export MUST transmit metrics, traces, and structured logs using standard open wire protocols with configurable service identity attributes and explicit endpoint validation (rejecting malformed URLs and warning on plaintext non-loopback endpoints).
- **FR-013**: External telemetry export MUST run asynchronously with bounded queues and drop-on-overload backpressure so collector outages never block, delay, or crash USB/IP or virtual gamepad workers.
- **FR-014**: Paired remote hosts supporting Phase 2 MUST expose a bounded, sanitized runtime counter snapshot over the existing authenticated control channel, requiring valid authentication and degrading gracefully when queried against older hosts that lack the command.

### Key Entities

- **Telemetry Signal Catalog**: The versioned set of metric instruments (counters, histograms, gauges), trace span names, and structured log event ID ranges emitted by EtherBus nodes.
- **Correlation Context**: The per-operation identifier linking a local control request, remote control RPC, and peripheral or gamepad state transition across logs and timing spans.
- **Local Metrics Snapshot**: A point-in-time, bounded read-only view of current metric values returned over local IPC to the CLI.
- **Export Configuration**: Administrator-authored opt-in settings governing external collector endpoint, protocol, export interval, sampling rate, and service identity metadata, validated fail-closed before activation.
- **Remote Host Counter Summary**: A compact, sanitized payload of session, packet, and error counters served by a paired remote host over its authenticated control channel.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: In default uncollected operation, Phase 1 instrumentation adds less than 1% CPU overhead during idle Linux host operation and keeps 15-second idle CPU under 150 ms and resident memory growth under 5 MB relative to the pre-instrumentation baseline.
- **SC-002**: Under 1000 Hz virtual gamepad packet load with default Info logging, structured logging and metric recording introduce zero measurable frame loss and zero per-packet string allocation for disabled Debug/Trace log levels.
- **SC-003**: 100% of primary cross-boundary operations (local control dispatch, remote control requests, USB/IP import handoffs, hotplug reconciliations, and gamepad lease renewals) produce correlated structured logs and timing spans sharing a single request or session identifier.
- **SC-004**: 100% of security-relevant rejection paths (UDP HMAC failures, TLS unauthorized requests, host identity mismatches, non-root admin IPC denials, and mass-storage policy denials) increment an observable counter while emitting no secret values in any log, trace, or metric output.
- **SC-005**: With default settings, zero outbound network packets are emitted to any external telemetry endpoint across both fresh installations and upgrades.
- **SC-006**: When Phase 2 external export is pointed at a blackholed or unreachable collector for 60 seconds during active USB/IP and gamepad workloads, zero active peripheral sessions drop, service memory stabilizes within bounded queue limits, and service shutdown completes within 5 seconds.
- **SC-007**: An operator can diagnose a simulated authentication failure, dead-man timeout, or stalled USB/IP reclaim in under 60 seconds using only local CLI metrics and correlated logs.

## Assumptions

- **Privacy-first default**: EtherBus is a local/LAN infrastructure tool; telemetry export is strictly opt-in and administrator-configured, with zero vendor phone-home or default external endpoints.
- **Two-phase delivery**: Phase 1 (US1, US2, FR-001 through FR-010, FR-015) delivers complete local observability with zero additional runtime dependencies and is shippable independently before Phase 2 (US3, US4, FR-011 through FR-014).
- **Binary size discipline**: Phase 2 opt-in export packaging overhead will be measured explicitly during planning so single-file Windows and Debian package footprints remain reasonable for embedded SBC targets.
- **Resource-constrained remote hosts**: Android TV hosts expose lightweight counters over the existing authenticated control channel rather than running a full external telemetry exporter on-device.
- **Local-only log retention**: EtherBus relies on native OS log facilities (journald on Linux, Event Log on Windows, stdout/stderr in containers) for log rotation and retention rather than implementing custom file rotation.
