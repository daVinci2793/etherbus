# Data Model: Android Functional-Core (`android:core`)

## CoreResult<T>

- `Ok(val value: T)`
- `Fail(val errorCode: String, val errorMessage: String)`
- **Constraint**: `errorCode` MUST be non-blank uppercase snake_case (e.g., `INVALID_KEY`, `INVALID_SLOT`, `MALFORMED_REPORT`).

## BoundGamepadSlotSpec

- `slotIndex: Int`: constrained to `1..4`
- `hardwareId: String`: lowercase `vid:pid` (4 hex digits each)
- `label: String`: non-blank, default `"Virtual Pad $slotIndex"`
- `profile: String`: non-blank, defaults to `"Xbox360"`
- `serial: String?`: optional USB serial for distinguishing identical controllers (`FR-010` in the [gamepad slot spec](../001-persistent-gamepad-slots/spec.md#functional-requirements))

## GamepadLeaseSnapshot

- `status: GamepadLeaseStatus`: `IDLE | SYNCED | EXPIRED`
- `hostIp: String?`: authenticated PC peer address (IPv4 or IPv6)
- `udpPort: Int`: default `3245`
- `configHash: String`: SHA-256 hex digest for `NOOP_RENEW` idempotency
- `leaseExpiresAtMs: Long`: elapsed-realtime deadline; the requested TTL is clamped to `MIN_LEASE_TTL_MS (10_000)` .. `MAX_LEASE_TTL_MS (120_000)`
- `lastSyncedAtMs: Long`: elapsed-realtime observation; neither clock value is persisted or interpreted as UTC

## UsbExportDecision (Storage Safety Policy)

- `allowedDefaultShare: Boolean`: MUST be `false` for USB Mass Storage class `0x08` or `STORAGE` category (Constitution Article III.1)
- `allowRemoteBind: Boolean`: MUST be `false` when `isStorage && !isLocallyShared`
