# Linux installation and operation

The uinput backend exposes buttons, sticks, triggers and D-pad input. IPC reports
rumble as unsupported. Linux force feedback requires the complete upload, erase
and playback event lifecycle before it can be advertised to games.

Suspend detachment is best effort. An operating system can suspend before a
userspace detach operation completes; the service reconciles live ports after
resume. Disconnect peripherals explicitly before sleep when a clean remote
release is required.

EtherBus's Debian package is framework-dependent. Install an APT-managed .NET 10
runtime before installing the package. A runtime installed with `dotnet-install.sh`
does not satisfy Debian package dependencies.

| Distribution | .NET runtime source |
|---|---|
| Debian 12/13, including corresponding 64-bit Raspberry Pi OS | [Microsoft's Debian feed](https://learn.microsoft.com/dotnet/core/install/linux-debian), x64 or arm64 |
| Ubuntu | [Ubuntu's archive or .NET backports feed](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install), according to the Ubuntu release |

Use one runtime feed. Microsoft no longer supplies .NET packages for current
Ubuntu releases. Install `dotnet-runtime-10.0`, or `aspnetcore-runtime-10.0` if it is
already used by other applications.

Install the matching `amd64` or `arm64` EtherBus package with `apt install ./...deb`.
On Debian, install `usbip` and `kmod` for raw USB forwarding. Ubuntu supplies USB/IP
through its kernel tools packages; use the tools matching the running kernel.
The package requests the `vhci-hcd` and `uinput` modules at boot. After a first
installation on an already-running system, load them with `modprobe vhci-hcd`
and `modprobe uinput`, then restart `etherbus.service`.

## Local control access

The daemon runs as root for kernel USB/IP and uinput operations. Its socket is
`/run/etherbus/control.sock`, mode `0660`, owned by `root:etherbus`. Grant a local
user control with `sudo adduser USER etherbus`, then start a fresh login session.
This group grants privileged USB/gamepad control, so add only trusted users.

Authorization checks the peer UID and primary or supplementary groups from the
kernel's connection-time credentials. A non-root standalone daemon accepts only
its own UID. Standalone sockets use `$XDG_RUNTIME_DIR/etherbus-runtime/control.sock`,
or a private directory below `$XDG_STATE_HOME/etherbus` when no runtime directory
is available. Health-check clients try the system service first.

The socket admits at most eight clients, with 15-second idle/frame reads and
five-second response writes. A process lock prevents a second daemon from taking
over a live socket. A manual root run without the package's group allows root
clients only.

## State and upgrades

Administrator-authored configuration belongs under `/etc/etherbus`. Mutable
`state.json`, `gamepad.key` and private pairing credentials (`controllers.json`) live under `$STATE_DIRECTORY`, normally
`/var/lib/etherbus`. The state directory is `0700` and files are `0600`; membership
in the control group does not grant direct key access.

Startup copies legacy state and keys from `/etc/etherbus` before constructing the
gamepad worker, tightening writable legacy secret files to mode `0600` when the
source mount permits it. Existing destination files must match during migration.
Conflicts stop startup and preserve both copies for administrator recovery. The
completion record stores each migrated filename and its SHA-256 digest so
subsequent startups reject missing migrated files and detect post-migration edits
made to `/etc/etherbus` after a downgrade. Non-root state moves from
`$XDG_CONFIG_HOME/etherbus` to `$XDG_STATE_HOME/etherbus`, with the usual
`~/.config` and `~/.local/state` defaults.

Legacy source copies remain available for rollback. They are a migration-time
backup: a downgrade requires stopping EtherBus and deliberately restoring the
desired state/key pair. Review compatibility before copying newer state into an
older release.

Docker deployments must persist `/var/lib/etherbus`. During upgrade, mount the old
`/etc/etherbus` volume read-only as well as the new writable state volume.

## Service and package checks

Remote gamepad and policy changes require [control pairing](CONTROL-PAIRING.md).
The Debian package installs `/usr/bin/etherbus-service` as a wrapper around
`/usr/lib/etherbus/EtherBus.Service`. Use `etherbus-service --pair HOST` through
the authorized local socket, compare the full Android fingerprint, then enter the
code on standard input. The `--list-paired`, `--unpair HOST` and
`--forget-local HOST` commands manage the service's credentials without exposing
them.

The unit preserves writable USB/IP connection records in `/run/vhci_hcd`.
Tmpfiles creates that directory via basename `etherbus.conf` so administrator
overrides in `/etc/tmpfiles.d/etherbus.conf` take precedence; it survives daemon
restarts so already-attached ports remain identifiable. The systemd sandbox leaves
USB sysfs and `/dev/uinput` available and permits netlink for network-interface
discovery.

Maintainer scripts preserve administrator disablement, guard optional systemd
helpers in `postrm` so removal and purge rely solely on Essential packages, and
use Debian's `deb-systemd-invoke` policy checks. Purging removes EtherBus
configuration/state but retains the system group and USB/IP runtime records.

`dev.ps1 linux-docker-test` runs portable .NET tests and checks root-service IPC
from a supplementary group member and an unrelated user. It also checks socket
permissions and key confidentiality. Real `systemd`, kernel attach/detach,
uinput, and suspend/resume acceptance require a suitable Linux test machine.

References: [systemd execution sandbox](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html),
[Unix socket credentials](https://man7.org/linux/man-pages/man7/unix.7.html),
[Debian service helpers](https://manpages.debian.org/trixie/init-system-helpers/deb-systemd-helper.1p.en.html),
[FHS variable state](https://refspecs.linuxfoundation.org/FHS_3.0/fhs/ch05s08.html).
