# Quickstart Validation Guide: Spec 006 Linux Headless Gamepad Sender

---

## 1. Portable Unit Tests (Windows & Linux)

Run the pure domain tests covering `GamepadLeaseEngine` (lease renewal, monotonic expiry, multi-PC `LEASE_BUSY`, `UNPAIR` revocation, serial-aware disambiguation, fail-closed ambiguity), `LinuxEvdevGamepadMapper` (Xbox/8BitDo/DualSense/Switch Pro axis calibration, Y-axis inversion, hat & digital D-pad, `SYN_REPORT` batching), and `LinuxEvdevEnumerator` anti-loopback sysfs filtering:

```powershell
dotnet test windows\EtherBus.slnx -c Release --verbosity minimal
.\dev.ps1 linux-docker-test
```

**Expected**: All Windows and Linux portable tests pass with 0 warnings; `shellcheck`, `lintian`, and Unix IPC smoke checks pass with zero leftover Docker images.

---

## 2. Hyper-V Debian 13 Automated Loopback Validation (No Physical Controller Needed)

Using the existing `EtherBus-Linux-HIL` golden checkpoint (`etherbus-linux-clean`), verify:
1. A locally mounted `/dev/uinput` receiver slot (`/sys/devices/virtual/input/...`) is **excluded** (0% loopback) by `LinuxEvdevEnumerator`.
2. `SET_GAMEPAD_SLOTS` over pinned TLS `3246` creates an in-memory lease, rejects a second peer with `LEASE_BUSY`, honors `NOOP_RENEW`, expires cleanly after `leaseTtlMs`, and revokes immediately on `UNPAIR` / `etherbus-cli peers revoke`.
3. End-to-end `EBGP` input + `EBRB` rumble loopback between the sender worker and `GamepadSlotWorker` over localhost UDP `3245` with verified HMAC-SHA256 authentication.

---

## 3. Physical Hardware-in-the-Loop Validation (Raspberry Pi 4B -> Windows 11)

**Prerequisites**:
- Raspberry Pi 4B (`etherbus-pi`) running the updated `arm64` `.deb` and paired with your Windows 11 workstation.
- One wired USB controller (e.g., 8BitDo Wired `2dc8:3106`) and/or a Bluetooth controller paired to the Pi via `bluetoothctl`.

**Steps**:
1. Plug the controller into the Pi (no `hub.json` edits required!).
2. On the Pi, run `etherbus-cli status` and confirm the controller appears under `Gamepads: 1 detected`.
3. On Windows 11, open **EtherBus -> Gamepads**, select Slot 1, choose the Pi host and detected controller, and save.
4. Open a gamepad tester (e.g., `hardwaretester.com/gamepad` or Windows `joy.cpl`):
   - Verify all face buttons, shoulders, triggers (`0..255`), D-pad, and dual analog sticks (with proper UP/DOWN Y-axis polarity).
   - Trigger heavy and light rumble tests and verify physical motor vibration starts immediately and stops cleanly when released.
5. Unplug the controller for 3 seconds (confirm Slot 1 neutralizes immediately and rumble stops), then plug it back in (confirm streaming resumes within 3 seconds).
6. Stop `EtherBusService` on Windows (or revoke the Windows peer on the Pi) and verify `etherbus-cli status` transitions the lease to `Idle`/`Expired` cleanly.
