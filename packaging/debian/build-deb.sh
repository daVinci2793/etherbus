#!/usr/bin/env bash
# Builds a Debian Policy v4.7 & FHS 3.0 compliant .deb package for EtherBus.Service
# Usage: ./packaging/debian/build-deb.sh <version> <amd64|arm64> <publish-dir> <output-dir>
set -euo pipefail

VERSION="${1:?Version required (e.g. 1.1.1)}"
DEB_ARCH="${2:?Debian arch required (amd64 or arm64)}"
PUBLISH_DIR="${3:?Published EtherBus.Service directory required}"
OUT_DIR="${4:?Output directory required}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PKG_NAME="etherbus-service"
STAGE="$(mktemp -d)"
chmod 0755 "$STAGE"
trap 'rm -rf "$STAGE"' EXIT

mkdir -p \
  "$STAGE/DEBIAN" \
  "$STAGE/usr/lib/etherbus" \
  "$STAGE/usr/lib/systemd/system" \
  "$STAGE/usr/share/doc/$PKG_NAME" \
  "$OUT_DIR"

# 1. Install FHS binaries (strip debug PDBs) & merged-/usr systemd unit
cp -a "$PUBLISH_DIR"/. "$STAGE/usr/lib/etherbus/"
rm -f "$STAGE/usr/lib/etherbus/"*.pdb
chmod 0755 "$STAGE/usr/lib/etherbus/EtherBus.Service"
install -m 0644 "$SCRIPT_DIR/etherbus.service" "$STAGE/usr/lib/systemd/system/etherbus.service"

# 2. DEP-5 copyright + compressed Debian changelog
install -m 0644 "$SCRIPT_DIR/copyright" "$STAGE/usr/share/doc/$PKG_NAME/copyright"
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
Depends: dotnet-runtime-10.0 | aspnetcore-runtime-10.0, libc6
Recommends: usbip, kmod
Description: Open-Source USB over IP and Persistent Virtual Gamepad daemon
 EtherBus provides least-privilege USB/IP client management and always-mounted
 persistent virtual gamepads via Linux /dev/uinput driven over authenticated
 HMAC-SHA256 UDP (port 3245).
EOF
chmod 0644 "$STAGE/DEBIAN/control"

# 5. Maintainer scripts (Debian Policy Section 6 compliant: POSIX sh, set -e, respects admin enablement & policy-rc.d)
cat <<'EOF' > "$STAGE/DEBIAN/postinst"
#!/bin/sh
set -e
case "$1" in
  configure)
    if [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1; then
      systemctl daemon-reload >/dev/null 2>&1 || true
      # Enable only on fresh install ($2 empty) so administrator disablement is preserved across upgrades
      if [ -z "$2" ]; then
        systemctl enable etherbus.service >/dev/null 2>&1 || true
      fi
      if [ ! -x /usr/sbin/policy-rc.d ] || /usr/sbin/policy-rc.d etherbus start >/dev/null 2>&1; then
        if systemctl is-enabled --quiet etherbus.service 2>/dev/null; then
          systemctl restart etherbus.service >/dev/null 2>&1 || true
        fi
      fi
    fi
    ;;
esac
exit 0
EOF
chmod 0755 "$STAGE/DEBIAN/postinst"

cat <<'EOF' > "$STAGE/DEBIAN/prerm"
#!/bin/sh
set -e
case "$1" in
  remove|upgrade|deconfigure)
    if [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1; then
      systemctl stop etherbus.service >/dev/null 2>&1 || true
    fi
    ;;
esac
exit 0
EOF
chmod 0755 "$STAGE/DEBIAN/prerm"

cat <<'EOF' > "$STAGE/DEBIAN/postrm"
#!/bin/sh
set -e
case "$1" in
  purge)
    rm -rf /var/lib/etherbus /etc/etherbus /run/etherbus
    ;;
esac
if [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1; then
  systemctl daemon-reload >/dev/null 2>&1 || true
fi
exit 0
EOF
chmod 0755 "$STAGE/DEBIAN/postrm"

# 6. Build deterministic root-owned .deb
DEB_FILE="$OUT_DIR/${PKG_NAME}_${VERSION}-1_${DEB_ARCH}.deb"
dpkg-deb --root-owner-group --build "$STAGE" "$DEB_FILE"
echo "Built Debian package: $DEB_FILE"
