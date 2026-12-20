#!/usr/bin/env bash
# Builds the EtherBus.Service Debian package.
# Usage: ./packaging/debian/build-deb.sh <version> <amd64|arm64> <publish-dir> <output-dir>
set -euo pipefail

VERSION="${1:?Version required (e.g. 1.1.1 or 1.1.2~dev.1)}"
DEB_ARCH="${2:?Debian arch required (amd64 or arm64)}"
PUBLISH_DIR="${3:?Published EtherBus.Service directory required}"
OUT_DIR="${4:?Output directory required}"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(~[a-z0-9.]+)?$ ]] || { echo "Invalid release version" >&2; exit 1; }
case "$DEB_ARCH" in amd64|arm64) ;; *) echo "Unsupported architecture" >&2; exit 1 ;; esac

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PKG_NAME="etherbus-service"
STAGE="$(mktemp -d)"
chmod 0755 "$STAGE"
trap 'rm -rf "$STAGE"' EXIT

mkdir -p \
  "$STAGE/DEBIAN" \
  "$STAGE/usr/bin" \
  "$STAGE/usr/lib/etherbus" \
  "$STAGE/usr/lib/systemd/system" \
  "$STAGE/usr/lib/tmpfiles.d" \
  "$STAGE/usr/lib/modules-load.d" \
  "$STAGE/usr/share/doc/$PKG_NAME" \
  "$OUT_DIR"

# 1. Install FHS binaries (strip debug PDBs), CLI wrapper & merged-/usr systemd unit
cp -a "$PUBLISH_DIR"/. "$STAGE/usr/lib/etherbus/"
rm -f "$STAGE/usr/lib/etherbus/"*.pdb
chmod 0755 "$STAGE/usr/lib/etherbus/EtherBus.Service"
cat <<'EOF' > "$STAGE/usr/bin/etherbus-service"
#!/bin/sh
exec /usr/lib/etherbus/EtherBus.Service "$@"
EOF
chmod 0755 "$STAGE/usr/bin/etherbus-service"
cat <<'EOF' > "$STAGE/usr/bin/etherbus-cli"
#!/bin/sh
exec /usr/lib/etherbus/EtherBus.Service --hub-cli "$@"
EOF
chmod 0755 "$STAGE/usr/bin/etherbus-cli"
install -m 0644 "$SCRIPT_DIR/etherbus.service" "$STAGE/usr/lib/systemd/system/etherbus.service"
install -m 0644 "$SCRIPT_DIR/etherbus.tmpfiles" "$STAGE/usr/lib/tmpfiles.d/etherbus.conf"
install -m 0644 "$SCRIPT_DIR/etherbus.modules" "$STAGE/usr/lib/modules-load.d/etherbus.conf"

# 1b. Example read-only hub configuration under /usr/share/doc (client-only upgrades stay untouched)
cat <<'EOF' > "$STAGE/usr/share/doc/$PKG_NAME/hub.json.example"
{
  "schemaVersion": 1,
  "role": "host",
  "bindAddresses": ["192.0.2.10"],
  "allowedClientCidrs": ["192.0.2.0/24"],
  "tcpKeepAliveIdleSeconds": 10,
  "tcpKeepAliveIntervalSeconds": 3,
  "tcpKeepAliveRetryCount": 3,
  "reclaimTimeoutSeconds": 15,
  "maxBoundDevices": 16,
  "staticPeers": [],
  "allowlistRules": [
    {
      "id": "example-serial-port",
      "controllerPath": "pci0000:00/0000:00:14.0",
      "portChain": "1.3",
      "allowMassStorage": false,
      "label": "Serial-Port-3"
    }
  ]
}
EOF
chmod 0644 "$STAGE/usr/share/doc/$PKG_NAME/hub.json.example"

# 2. DEP-5 copyright + compressed Debian changelog
install -m 0644 "$SCRIPT_DIR/copyright" "$STAGE/usr/share/doc/$PKG_NAME/copyright"
install -m 0644 "$SCRIPT_DIR/../../THIRD-PARTY-NOTICES.md" "$STAGE/usr/share/doc/$PKG_NAME/THIRD-PARTY-NOTICES.md"
cat <<EOF | gzip -9n > "$STAGE/usr/share/doc/$PKG_NAME/changelog.Debian.gz"
$PKG_NAME ($VERSION-1) unstable; urgency=medium

  * Release EtherBus v$VERSION (USB over IP & Persistent Virtual Gamepad Slots).

 -- EtherBus Contributors <etherbus@users.noreply.github.com>  $(date -R)
EOF

# 3. Compute Installed-Size (KiB) and DEBIAN/md5sums
INSTALLED_SIZE="$(du -sk "$STAGE/usr" | awk '{sum+=$1} END {print sum}')"
(cd "$STAGE" && find usr -type f -print0 | LC_ALL=C sort -z | xargs -0 md5sum > "$STAGE/DEBIAN/md5sums")
chmod 0644 "$STAGE/DEBIAN/md5sums"

# 4. DEBIAN/control
cat <<EOF > "$STAGE/DEBIAN/control"
Package: $PKG_NAME
Version: $VERSION-1
Section: net
Priority: optional
Architecture: $DEB_ARCH
Installed-Size: $INSTALLED_SIZE
Maintainer: EtherBus Contributors <etherbus@users.noreply.github.com>
Homepage: https://github.com/daVinci2793/etherbus
Depends: dotnet-runtime-10.0 | aspnetcore-runtime-10.0, libc6, adduser, init-system-helpers (>= 1.54)
Recommends: usbip, kmod
Description: Open-Source USB over IP and Persistent Virtual Gamepad daemon
 EtherBus provides USB/IP client management and always-mounted
 persistent virtual gamepads via Linux /dev/uinput driven over authenticated
 HMAC-SHA256 UDP (port 3245). The daemon runs as root inside a systemd
 sandbox.
EOF
chmod 0644 "$STAGE/DEBIAN/control"

# 5. Checked POSIX maintainer scripts.
for script in postinst prerm postrm; do
  install -m 0755 "$SCRIPT_DIR/$script" "$STAGE/DEBIAN/$script"
done

# 6. Build deterministic root-owned .deb
DEB_FILE="$OUT_DIR/${PKG_NAME}_${VERSION}-1_${DEB_ARCH}.deb"
dpkg-deb --root-owner-group --build "$STAGE" "$DEB_FILE"
echo "Built Debian package: $DEB_FILE"
