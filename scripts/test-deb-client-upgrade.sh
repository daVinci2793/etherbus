#!/usr/bin/env bash
# Spec 002 Installed Client-Only .deb Upgrade Verification (under running systemd)
# Usage: sudo ./scripts/test-deb-client-upgrade.sh <old-deb> <new-deb>
set -euo pipefail

OLD_DEB="${1:?Path to previous client-only etherbus-service .deb required}"
NEW_DEB="${2:?Path to new etherbus-service .deb required}"

if [ "$(id -u)" -ne 0 ]; then
  echo "ERROR: Run as root inside a systemd-capable Linux VM/container." >&2
  exit 1
fi

echo "=== 1. Install previous client-only .deb with no /etc/etherbus/hub.json and usbip-host unloaded ==="
rm -f /etc/etherbus/hub.json
modprobe -r usbip-host 2>/dev/null || true
if lsmod | grep -q '^usbip_host '; then
  echo "ERROR: Precondition failed: usbip_host module is still loaded." >&2
  exit 1
fi
dpkg -i "$OLD_DEB" || apt-get install -f -y
systemctl is-active --quiet etherbus.service

# Seed valid persisted client state and pairing key to verify byte-for-byte preservation across upgrade
mkdir -p /var/lib/etherbus
printf '{"favorites":[],"config":{"defaultHostIp":"192.0.2.10","sunshinePort":47998,"autoConnectFavorites":true,"autoDetachOnSleep":true,"sunshineHandoff":true,"gamepadSlots":[]}}\n' > /var/lib/etherbus/state.json
printf '0123456789abcdef0123456789abcdef' > /var/lib/etherbus/gamepad.key
chmod 0600 /var/lib/etherbus/state.json /var/lib/etherbus/gamepad.key
BEFORE_STATE="$(sha256sum /var/lib/etherbus/state.json | awk '{print $1}')"
BEFORE_KEY="$(sha256sum /var/lib/etherbus/gamepad.key | awk '{print $1}')"

echo "=== 2. Upgrade to new .deb and confirm clean client-mode restart without usbip-host ==="
dpkg -i "$NEW_DEB"
systemctl is-active --quiet etherbus.service
/usr/bin/etherbus-service --health-check
/usr/bin/etherbus-cli status --json

AFTER_STATE="$(sha256sum /var/lib/etherbus/state.json | awk '{print $1}')"
AFTER_KEY="$(sha256sum /var/lib/etherbus/gamepad.key | awk '{print $1}')"

if [ "$BEFORE_STATE" != "$AFTER_STATE" ] || [ "$BEFORE_KEY" != "$AFTER_KEY" ]; then
  echo "ERROR: /var/lib/etherbus state or key changed across client-only upgrade!" >&2
  exit 1
fi

echo "PASS: Client-only .deb upgrade preserved state/keys byte-for-byte and restarted cleanly without usbip-host."
