#!/usr/bin/env bash
# Spec 002 Virtual-USB Kernel Loopback HIL Harness (Linux VM with mainline dummy_hcd + configfs)
# Exercises:
#   1. CDC-ACM virtual serial gadget (with /dev/ttyGS0 echo responder) -> usbip-host -> TCP 3240 -> vhci-hcd -> /dev/ttyACM0
#   2. Stale match_busid gadget-swap safety (allowed CDC-ACM replaced by denied Mass Storage 0x08 at same bus ID)
#   3. /vhci_hcd. anti-recursion invariant on a `both`-role node
#   4. Silent network partition (nftables/iptables packet blackhole) -> TCP keepalive detection -> Reclaiming -> Available
#   5. Non-root etherbus-group IPC denial on root-only admin commands
set -euo pipefail

if [ "$(id -u)" -ne 0 ]; then
  echo "ERROR: Run as root inside a Linux VM with dummy_hcd, libcomposite, usbip-host, and vhci-hcd." >&2
  exit 1
fi

GADGET_ROOT="/sys/kernel/config/usb_gadget/etherbus_hil"
TMP_DIR="$(mktemp -d -t etherbus-hil.XXXXXX)"
chmod 0700 "$TMP_DIR"
IMG_FILE="$TMP_DIR/storage.img"
ECHO_PID=""

cleanup() {
  set +e
  if [ -n "$ECHO_PID" ]; then
    pkill -P "$ECHO_PID" 2>/dev/null || true
    kill "$ECHO_PID" 2>/dev/null || true
  fi
  if [ -d "$GADGET_ROOT" ]; then
    echo "" > "$GADGET_ROOT/UDC" 2>/dev/null || true
    rm -f "$GADGET_ROOT/configs/c.1/acm.usb0" "$GADGET_ROOT/configs/c.1/mass_storage.usb0" 2>/dev/null || true
    rmdir "$GADGET_ROOT/configs/c.1/strings/0x409" "$GADGET_ROOT/configs/c.1" 2>/dev/null || true
    rmdir "$GADGET_ROOT/functions/acm.usb0" "$GADGET_ROOT/functions/mass_storage.usb0/lun.0" "$GADGET_ROOT/functions/mass_storage.usb0" 2>/dev/null || true
    rmdir "$GADGET_ROOT/strings/0x409" "$GADGET_ROOT" 2>/dev/null || true
  fi
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT

echo "=== 1. Loading mainline Linux kernel modules ==="
for mod in dummy_hcd libcomposite usbip-core usbip-host vhci-hcd; do
  modprobe "$mod"
done
mountpoint -q /sys/kernel/config || mount -t configfs none /sys/kernel/config

UDC_NAME=""
for udc_path in /sys/class/udc/dummy_udc*; do
  if [ -e "$udc_path" ]; then
    UDC_NAME="$(basename "$udc_path")"
    break
  fi
done
if [ -z "$UDC_NAME" ]; then
  echo "ERROR: dummy_udc not found under /sys/class/udc." >&2
  exit 1
fi
echo "Using virtual UDC: $UDC_NAME"

create_acm_gadget() {
  mkdir -p "$GADGET_ROOT/strings/0x409" "$GADGET_ROOT/configs/c.1/strings/0x409" "$GADGET_ROOT/functions/acm.usb0"
  echo 0x1d6b > "$GADGET_ROOT/idVendor"
  echo 0x0104 > "$GADGET_ROOT/idProduct"
  echo "EB-HIL-ACM-001" > "$GADGET_ROOT/strings/0x409/serialnumber"
  echo "EtherBus HIL" > "$GADGET_ROOT/strings/0x409/manufacturer"
  echo "Virtual Serial Adapter" > "$GADGET_ROOT/strings/0x409/product"
  ln -sf "$GADGET_ROOT/functions/acm.usb0" "$GADGET_ROOT/configs/c.1/acm.usb0"
  echo "$UDC_NAME" > "$GADGET_ROOT/UDC"
}

swap_to_storage_gadget() {
  echo "" > "$GADGET_ROOT/UDC"
  rm -f "$GADGET_ROOT/configs/c.1/acm.usb0"
  dd if=/dev/zero of="$IMG_FILE" bs=1M count=2 status=none
  mkdir -p "$GADGET_ROOT/functions/mass_storage.usb0"
  echo "$IMG_FILE" > "$GADGET_ROOT/functions/mass_storage.usb0/lun.0/file"
  echo 0x0781 > "$GADGET_ROOT/idVendor"
  echo 0x5583 > "$GADGET_ROOT/idProduct"
  echo "EB-HIL-DISK-001" > "$GADGET_ROOT/strings/0x409/serialnumber"
  ln -sf "$GADGET_ROOT/functions/mass_storage.usb0" "$GADGET_ROOT/configs/c.1/mass_storage.usb0"
  echo "$UDC_NAME" > "$GADGET_ROOT/UDC"
}

echo "=== 2. Instantiating CDC-ACM virtual serial gadget + echo responder ==="
create_acm_gadget
sleep 2

if [ -e /dev/ttyGS0 ]; then
  # Keep the gadget echo responder alive across USB resets (e.g. usbip-host bind/attach re-enumeration)
  # where /dev/ttyGS0 delivers HUP/EOF before the host re-opens /dev/ttyACM0.
  (
    while :; do
      if [ -e /dev/ttyGS0 ]; then
        stty -F /dev/ttyGS0 raw -echo 2>/dev/null || true
        cat /dev/ttyGS0 > /dev/ttyGS0 2>/dev/null || true
      fi
      sleep 0.2
    done
  ) &
  ECHO_PID=$!
  echo "Gadget echo responder loop active on /dev/ttyGS0 (PID $ECHO_PID)."
fi

echo "=== 3. Checking etherbus-cli status, devices, and etherbus-group non-root IPC gate ==="
etherbus-cli status --json
DEVICES_JSON="$(etherbus-cli devices --json)"
echo "$DEVICES_JSON"
echo "$DEVICES_JSON" | grep -q '"vendorId":"1d6b"' || { echo "ERROR: Virtual CDC-ACM gadget 1d6b:0104 not enumerated!" >&2; exit 1; }

# Verify an authorized non-root etherbus group member can read status/devices but is rejected on admin pair/detach
GROUP_USER="$(getent group etherbus | cut -d: -f4 | cut -d, -f1)"
if [ -n "$GROUP_USER" ]; then
  su -s /bin/sh "$GROUP_USER" -c 'etherbus-cli status --json' >/dev/null
  if su -s /bin/sh "$GROUP_USER" -c 'etherbus-cli pair' >/dev/null 2>&1; then
    echo "ERROR: Non-root etherbus group user '$GROUP_USER' unexpectedly succeeded on root-only 'etherbus-cli pair'!" >&2
    exit 1
  fi
  echo "PASS: Non-root etherbus group user '$GROUP_USER' allowed read-only status and rejected on admin command."
fi

echo "=== 4. Testing USB/IP attach + serial echo over vhci-hcd + anti-recursion ==="
command -v usbip >/dev/null 2>&1 || { echo "ERROR: usbip CLI is required for HIL attach verification." >&2; exit 1; }
ACM_BUSID="$(echo "$DEVICES_JSON" | grep -oE '"busId":"[0-9]+-[0-9.]+"[^}]*"vendorId":"1d6b"' | head -n1 | sed -E 's/.*"busId":"([^"]+)".*/\1/')"
[ -n "$ACM_BUSID" ] || { echo "ERROR: Could not resolve busId for CDC-ACM gadget." >&2; exit 1; }
BIND_IP="$(etherbus-cli status --json | grep -oE '"bindAddresses":\["[^"]+"' | sed -E 's/.*"([^"]+)"/\1/')"
[ -n "$BIND_IP" ] || { echo "ERROR: Hub bindAddresses is empty." >&2; exit 1; }

usbip attach -r "$BIND_IP" -b "$ACM_BUSID"
sleep 2
ATTACHED_JSON="$(etherbus-cli devices --json)"
# The imported vhci copy shares VID 1d6b:0104 on a different busId and must stay ExcludedInvariant
if [ "$(echo "$ATTACHED_JSON" | grep -o '"vendorId":"1d6b"[^}]*"policyOutcome":"Allowed"' | wc -l)" -ne 1 ]; then
  echo "ERROR: Expected exactly 1 Allowed 1d6b:0104 device (imported vhci copy must be ExcludedInvariant)!" >&2
  exit 1
fi
[ -e /dev/ttyACM0 ] || { echo "ERROR: /dev/ttyACM0 did not appear after usbip attach!" >&2; exit 1; }
stty -F /dev/ttyACM0 raw -echo 2>/dev/null || true
timeout 5 head -n 1 /dev/ttyACM0 > "$TMP_DIR/readback.txt" &
RPID=$!
sleep 0.3
printf 'ETHERBUS-HIL-OK\n' > /dev/ttyACM0
wait "$RPID"
READBACK="$(tr -d '\r\n' < "$TMP_DIR/readback.txt")"
[ "$READBACK" = "ETHERBUS-HIL-OK" ] || { echo "ERROR: Serial echo mismatch (got '$READBACK')!" >&2; exit 1; }
echo "PASS: Bidirectional CDC-ACM serial echo and /vhci_hcd. anti-recursion verified."

echo "=== 5. Testing SIGKILL crash orphan recovery & silent iptables DROP keepalive recovery ==="
OLD_PID="$(systemctl show -p MainPID --value etherbus.service)"
kill -9 "$OLD_PID"
sleep 6
usbip detach -p 0 2>/dev/null || true
sleep 2
[ "$(cat "/sys/bus/usb/devices/$ACM_BUSID/usbip_status")" = "1" ] || { echo "ERROR: SIGKILL orphan recovery failed!" >&2; exit 1; }
echo "PASS: SIGKILL orphan session recovered to usbip_status=1."

usbip attach -r "$BIND_IP" -b "$ACM_BUSID"
sleep 2
iptables -I INPUT -p tcp --dport 3240 -j DROP
iptables -I INPUT -p tcp --sport 3240 -j DROP
RECOVERED=0
for _ in $(seq 1 30); do
  if [ "$(cat "/sys/bus/usb/devices/$ACM_BUSID/usbip_status")" = "1" ]; then
    RECOVERED=1
    break
  fi
  sleep 1
done
iptables -D INPUT -p tcp --dport 3240 -j DROP
iptables -D INPUT -p tcp --sport 3240 -j DROP
usbip detach -p 0 2>/dev/null || true
[ "$RECOVERED" = "1" ] || { echo "ERROR: TCP keepalive did not recover blackholed session!" >&2; exit 1; }
echo "PASS: Silent packet blackhole detected by TCP keepalives and recovered to usbip_status=1."

echo "=== 6. Testing stale match_busid swap protection (ACM -> denied Mass Storage) ==="
swap_to_storage_gadget
sleep 3
AFTER_SWAP_JSON="$(etherbus-cli devices --json)"
echo "$AFTER_SWAP_JSON"
echo "$AFTER_SWAP_JSON" | grep -q '"vendorId":"0781"' || { echo "ERROR: Swapped Mass Storage gadget 0781:5583 not enumerated!" >&2; exit 1; }
if echo "$AFTER_SWAP_JSON" | grep -q '"vendorId":"0781"[^}]*"policyOutcome":"Allowed"'; then
  echo "ERROR: Denied Mass Storage gadget was unexpectedly marked Allowed!" >&2
  exit 1
fi
if [ -f "/sys/bus/usb/devices/$ACM_BUSID/usbip_status" ]; then
  echo "ERROR: Denied Mass Storage gadget at '$ACM_BUSID' was hijacked by usbip-host!" >&2
  exit 1
fi
echo "PASS: Denied Mass Storage gadget stayed local and was NOT hijacked by usbip-host."
echo "=== Virtual-USB HIL harness completed successfully ==="
