package com.usbanywhere.server

// Re-export pure functional domain models and reducer from android:core (zero android.*
// dependencies).
typealias GamepadLeaseStatus = com.etherbus.core.GamepadLeaseStatus

typealias SlotStreamStatus = com.etherbus.core.SlotStreamStatus

typealias BoundGamepadSlotSpec = com.etherbus.core.BoundGamepadSlotSpec

typealias AttachedUsbIdentity = com.etherbus.core.AttachedUsbIdentity

typealias DeviceMatchResult = com.etherbus.core.DeviceMatchResult

typealias SlotRuntimeTelemetry = com.etherbus.core.SlotRuntimeTelemetry

typealias GamepadLeaseSnapshot = com.etherbus.core.GamepadLeaseSnapshot

typealias LeaseApplyAction = com.etherbus.core.LeaseApplyAction

typealias LeaseApplyResult = com.etherbus.core.LeaseApplyResult

typealias LeaseExpiryResult = com.etherbus.core.LeaseExpiryResult

typealias GamepadLeaseReducer = com.etherbus.core.GamepadLeaseReducer
