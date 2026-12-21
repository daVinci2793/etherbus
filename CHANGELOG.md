# Changelog

## [2.6.0](https://github.com/daVinci2793/etherbus/compare/v2.5.0...v2.6.0) (2026-12-20)


### Features

* **android:** signer preflight before install and Gradle dependency verification ([0735c11](https://github.com/daVinci2793/etherbus/commit/0735c111c0a85826f599a9ede6bd61c464da5653))
* **debian:** empty capability bounding set and closed device policy ([1617181](https://github.com/daVinci2793/etherbus/commit/1617181338f86a8eb4ab05d5b05d71b78e1cb3aa))
* **hub:** classify match_busid capacity and warn once per change ([6f22fcb](https://github.com/daVinci2793/etherbus/commit/6f22fcba6a3b77b8a3da7ad00239ff9df974d51d))
* **hub:** enforce allowedClientCidrs and harden hub pairing state ([518b942](https://github.com/daVinci2793/etherbus/commit/518b94294ff56a81d6f95d736d3b798d0dd543bc))
* **ui:** PerMonitorV2 DPI awareness and UI Automation names ([959708e](https://github.com/daVinci2793/etherbus/commit/959708eac140c3e3c63cfdf3aef349481c573013))
* **windows:** install the gamepad driver from the elevated installer and gate runtime installs ([fbbc118](https://github.com/daVinci2793/etherbus/commit/fbbc118e64e6cab5b8d3b6d2f9c0f510e27c1205))
* **windows:** verify pipe servers, trim service privileges, secure state dir without following links ([af0bb79](https://github.com/daVinci2793/etherbus/commit/af0bb79607f4427cafc660d15f1059c028549128))


### Bug Fixes

* **android:** validate update asset names, bound downloads, unexport receivers ([b8fb1cd](https://github.com/daVinci2793/etherbus/commit/b8fb1cd80d2b5da9c47d49fc6c0c5bb51931a815))
* **android:** verify the Linux and macOS aapt2 artifacts ([48abf9a](https://github.com/daVinci2793/etherbus/commit/48abf9a80557625e8f4d54da7c89fabe9c589427))
* **diagnostics:** classify redundant disconnect bursts and add per-peer backoff ([#39](https://github.com/daVinci2793/etherbus/issues/39)) ([ec23cbc](https://github.com/daVinci2793/etherbus/commit/ec23cbca0c7d034454ba4670e6a94b4815c1212d))
* **service:** bound IPC replies and harden state persistence and receive loops ([7db16dc](https://github.com/daVinci2793/etherbus/commit/7db16dc5f3c6a186ab3539ac225db1de1e45c9a3))
* **windows:** enable SeRestorePrivilege before assigning the state directory owner ([1c7fbb4](https://github.com/daVinci2793/etherbus/commit/1c7fbb4e55976fa93b4ad9f323f132648c59171e))


### Documentation

* document the hardened trust boundaries and installer driver step ([7171864](https://github.com/daVinci2793/etherbus/commit/71718642d37fb0f9df6b882489c9679b1f8dab95))
* refresh README, topology schematics, and v2.5.0 screenshots ([#37](https://github.com/daVinci2793/etherbus/issues/37)) ([46c7399](https://github.com/daVinci2793/etherbus/commit/46c7399d75f06aad6b9c8b10cef8385e575c6d30))
* **security:** document pipe identity, service privileges, state dir handling and Android port trust ([65a613a](https://github.com/daVinci2793/etherbus/commit/65a613a90472a5872974ec87ff46f18d4df377a7))

## [2.5.0](https://github.com/daVinci2793/etherbus/compare/v2.4.1...v2.5.0) (2026-12-19)


### Features

* **ui:** Diagnostics tab, Host Nicknames, and verified Peer IP Migration ([#36](https://github.com/daVinci2793/etherbus/issues/36)) ([7d03832](https://github.com/daVinci2793/etherbus/commit/7d03832abc6517e587de37f89d78fa71543b6832))
* **ui:** inline Live Input Tester, Rumble Bench, and responsive Fluent layout ([#35](https://github.com/daVinci2793/etherbus/issues/35)) ([2536972](https://github.com/daVinci2793/etherbus/commit/253697246d68a77eb657f4a7dfb5f2233cb2bdda))


### Bug Fixes

* **linux:** use POSIX realpath(3) for sysfs evdev and USB canonicalization ([#33](https://github.com/daVinci2793/etherbus/issues/33)) ([cc71e53](https://github.com/daVinci2793/etherbus/commit/cc71e53c2c35b1797226eb0f9593d02b9ec5e931))

## [2.4.1](https://github.com/daVinci2793/etherbus/compare/v2.4.0...v2.4.1) (2026-12-19)


### Bug Fixes

* **linux:** resolve xpad vs gamepad.rst X/Y button codes by kernel driver ([#31](https://github.com/daVinci2793/etherbus/issues/31)) ([52a121b](https://github.com/daVinci2793/etherbus/commit/52a121b905d0959483d4b4f6d954b365c82ae05f))

## [2.4.0](https://github.com/daVinci2793/etherbus/compare/v2.3.3...v2.4.0) (2026-12-18)


### Features

* **linux-hub:** add headless evdev gamepad sender, EV_FF rumble, and Fluent UI polish ([#29](https://github.com/daVinci2793/etherbus/issues/29)) ([8a20c79](https://github.com/daVinci2793/etherbus/commit/8a20c794f63629b6e8df2ac869cc6cd44534f463))

## [2.3.3](https://github.com/daVinci2793/etherbus/compare/v2.3.2...v2.3.3) (2026-12-18)


### Bug Fixes

* install usbip2_filter on Windows and harden Linux Hub binding/config restore ([#25](https://github.com/daVinci2793/etherbus/issues/25)) ([3868a7f](https://github.com/daVinci2793/etherbus/commit/3868a7fea6877c26d096bee4cf7027d78fe3357e))

## [2.3.2](https://github.com/daVinci2793/etherbus/compare/v2.3.1...v2.3.2) (2026-12-17)


### Bug Fixes

* harden Linux Hub listeners/identity, Android JNI/discovery, and service hot paths ([#24](https://github.com/daVinci2793/etherbus/issues/24)) ([dcc0575](https://github.com/daVinci2793/etherbus/commit/dcc05758ea0b984e3dead46797cf6b688b778790))


### Documentation

* **readme:** overhaul README with quickstart, PCB topology schematic, and sanitized screenshots ([#22](https://github.com/daVinci2793/etherbus/issues/22)) ([14a1fa6](https://github.com/daVinci2793/etherbus/commit/14a1fa6fe6447524e6eb678e2f9b1ec6ccf37cfe))

## [2.3.1](https://github.com/daVinci2793/etherbus/compare/v2.3.0...v2.3.1) (2026-12-17)


### Bug Fixes

* Android TLS LIST status, offline slot controller names, HIDMaestro LED noise, and LGTM stack ([#20](https://github.com/daVinci2793/etherbus/issues/20)) ([230e334](https://github.com/daVinci2793/etherbus/commit/230e334382509006004dd07b2048acfebf258ded))

## [2.3.0](https://github.com/daVinci2793/etherbus/compare/v2.2.0...v2.3.0) (2026-12-16)


### Features

* **linux-hub:** add netlink hotplug, RFC 5482 TCP_USER_TIMEOUT, and kernel ABI hardening ([#17](https://github.com/daVinci2793/etherbus/issues/17)) ([8828f61](https://github.com/daVinci2793/etherbus/commit/8828f61ef345c8d4f61e1b0bb000f17ee4d81e9b))
* **linux-hub:** add symmetric node roles and Linux USB/IP host support ([#16](https://github.com/daVinci2793/etherbus/issues/16)) ([e5d377b](https://github.com/daVinci2793/etherbus/commit/e5d377bb71627b1e94d338c9131faa280f261ea0))
* **observability:** implement Spec 005 local-first observability and opt-in OTLP telemetry ([#19](https://github.com/daVinci2793/etherbus/issues/19)) ([a3d7b34](https://github.com/daVinci2793/etherbus/commit/a3d7b34770ec53e44750b64cfe7e70bab334a831))


### CI/CD

* add Gradle dependency caching, warmup retries, and build optimizations ([#13](https://github.com/daVinci2793/etherbus/issues/13)) ([65113ee](https://github.com/daVinci2793/etherbus/commit/65113eefffd3fa50d9e34187b66b21570b767fcc))
* skip redundant Gradle warmup JVM when setup-java cache hits ([#15](https://github.com/daVinci2793/etherbus/issues/15)) ([5096c01](https://github.com/daVinci2793/etherbus/commit/5096c01c7e533e5c653741a675202a3fcb1f6fcf))

## [2.2.0](https://github.com/daVinci2793/etherbus/compare/v2.1.0...v2.2.0) (2026-12-15)


### Features

* **gamepads:** Linux uinput EV_FF rumble, 4-profile Windows rumble, and USB/IP FFB tuning ([#10](https://github.com/daVinci2793/etherbus/issues/10)) ([9e52df6](https://github.com/daVinci2793/etherbus/commit/9e52df6228f49a2b830e17558a81c28358452a3b))


### Documentation

* **release:** document repository rulesets, public v2.1.0 attestation evidence, and WinGet deferral ([#9](https://github.com/daVinci2793/etherbus/issues/9)) ([a361d2b](https://github.com/daVinci2793/etherbus/commit/a361d2b02dbf082fe47bb6a74fd2c041425f41bb))
* **specs:** finalize lean Spec 002 symmetric node and Linux USB/IP host plan ([#12](https://github.com/daVinci2793/etherbus/issues/12)) ([9c446c5](https://github.com/daVinci2793/etherbus/commit/9c446c5f763d3ae414349412dc715f2ae22569c6))
* **specs:** update spec 002 HIL scope and pause planned spec 003 ([#11](https://github.com/daVinci2793/etherbus/issues/11)) ([c38c31e](https://github.com/daVinci2793/etherbus/commit/c38c31eff4e1ff652415289020c5e963216fc238))


### CI/CD

* **codeql:** pin Kotlin to 2.4.21 for CodeQL extractor compatibility and tighten Dependabot ignores ([#5](https://github.com/daVinci2793/etherbus/issues/5)) ([e49b32b](https://github.com/daVinci2793/etherbus/commit/e49b32b4e23efce555948f5b268f0ed5f3fc9436))

## [2.1.0](https://github.com/daVinci2793/etherbus/compare/v2.0.0...v2.1.0) (2026-12-15)


### Features

* **installer:** add WiX v5 Burn bootstrapper for VC++ x64 prerequisite ([b799d31](https://github.com/daVinci2793/etherbus/commit/b799d3137cd088fdc9b18ec6f7ca2d1cdba419eb)), closes [#14](https://github.com/daVinci2793/etherbus/issues/14)
* **installer:** WiX v5 Burn bootstrapper and native SetupAPI root-hub registration ([e24a859](https://github.com/daVinci2793/etherbus/commit/e24a859186a0009d9d7022c0fc62f228e0d7a826))
* **ui:** clarify virtual gamepad slot vs raw USB/IP modes and profile hints ([7ec2b1b](https://github.com/daVinci2793/etherbus/commit/7ec2b1bb502f071581c8db5f62ed974e04c31569))
* **ui:** clarify virtual slot vs raw USB/IP modes and pre-public doc scrub ([6698390](https://github.com/daVinci2793/etherbus/commit/669839055c5d73e73c66392b6370909c23bbcd3c))


### Code Refactoring

* **service:** replace devnode.exe with native SetupAPI root-hub registration ([6854e7c](https://github.com/daVinci2793/etherbus/commit/6854e7c26b47ab250bc559f3156d8dbe63746513))


### Documentation

* **scrub:** replace personal LAN IPs in tests, remove em dashes, and update docs ([768cc64](https://github.com/daVinci2793/etherbus/commit/768cc642909dd68201ed0159f80dced8d2a87dca))

## [2.0.0](https://github.com/daVinci2793/etherbus/compare/v1.2.2...v2.0.0) (2026-12-13)


### ⚠ BREAKING CHANGES

* **linux:** Mutable Linux service state and Docker mounts move from /etc/etherbus to /var/lib/etherbus. Local control requires the authorized peer user/group; preserve legacy state and keys during migration.
* **windows:** Windows installation requires the release MSI; legacy script-only installations require explicit migration. Routed gamepad peers require an approved firewall scope.
* **service:** Remote configuration requires the paired Android TLS endpoint. Portable state no longer inherits machine state; Linux control and migration now enforce private state and explicit peer authorization.
* **android:** Remote mutations require paired TLS on TCP 3246. Upgrade the PC and Android together and pair before provisioning gamepad leases; plaintext mutation fallback is removed.

### Features

* **android:** require paired PC control and bound USB sessions ([7c1eefa](https://github.com/daVinci2793/etherbus/commit/7c1eefaf907f94323cfcc781f8378a09ed7d5255))
* **control:** add symmetric revocation verification and host dismissal ([5470484](https://github.com/daVinci2793/etherbus/commit/5470484c777a74b9ffc8af73881fa53a3a7f42fd))
* **ui:** overhaul Fluent and Android TV pairing and Gamepad slot UX ([dc1bb05](https://github.com/daVinci2793/etherbus/commit/dc1bb05d6244f25b783bd178c92f3fe927bd3a61))


### Bug Fixes

* **android:** coordinate USB ownership, harden control listeners, and split server shells ([37a5274](https://github.com/daVinci2793/etherbus/commit/37a527494bff08a0e6d6cba9287feb1a294dbac4))
* **android:** request initial TV focus after layout ([b020900](https://github.com/daVinci2793/etherbus/commit/b02090071a478f6c15218bb466b404fc44d0122c))
* **ci:** bind dual loopback in TLS tests and pin Dependabot major versions ([15ef5eb](https://github.com/daVinci2793/etherbus/commit/15ef5eb08546bf5f2d471860de1f8113a51c8b87))
* **control:** allow cold Schannel handshake headroom in RemoteControlClient ([5b1fbda](https://github.com/daVinci2793/etherbus/commit/5b1fbdad4cfa3d5b8e7596838f7f59f3100dd272))
* **desktop:** defer final close until WPF closing returns ([52fc964](https://github.com/daVinci2793/etherbus/commit/52fc964346bfddfdb552e31fa1f15def10786414))
* **gamepads:** decode HIDMaestro rumble and coalesce updates ([c26179a](https://github.com/daVinci2793/etherbus/commit/c26179aebfc76a1eaa1e1847d31938bb63e569f0))
* **installer:** harden Windows MSI firewall rollback, artifact pinning, and ACLs ([0c71e5a](https://github.com/daVinci2793/etherbus/commit/0c71e5a0934e9ab21fa424a4c16fcf439ee56193))
* **installer:** load Windows custom actions in the x64 CLR shim ([952374e](https://github.com/daVinci2793/etherbus/commit/952374ebf5830939f2b51364f8ae4668df737394))
* **installer:** require Visual C++ x64 redistributable before MSI setup ([2dc3066](https://github.com/daVinci2793/etherbus/commit/2dc3066d128ce30962a52cfb741ad04812069ae9))
* **installer:** resolve ProgramFiles64Folder before costing and add MSI progress text ([3254cad](https://github.com/daVinci2793/etherbus/commit/3254cad0fae27309a2ea511529d795cd38703946))
* **linux:** fix Unix IPC fallback, downgrade migration checks, and Debian scripts ([8ad1873](https://github.com/daVinci2793/etherbus/commit/8ad18737473e965ef07157694a431c9c15ffa6db))
* **linux:** harden daemon packaging and private state deployment ([08d60b2](https://github.com/daVinci2793/etherbus/commit/08d60b211a7aeb56944907a47c62bb7034b09483))
* require VC++ x64 redistributable in MSI, stabilize CI TLS test, and record VM acceptance ([f8bee43](https://github.com/daVinci2793/etherbus/commit/f8bee43c1d52f0d59ad0c2498837d9fcbc9abbc9))
* **service:** authenticate control and harden engine lifecycles ([e57381d](https://github.com/daVinci2793/etherbus/commit/e57381df4b6e300618b3ca9bb88c7d858fe28fa2))
* **service:** harden IPC, control leases, and rumble dispatch ([777dce6](https://github.com/daVinci2793/etherbus/commit/777dce662f0e2403bd60a5e21ff18301c349e3f5))
* **windows:** make MSI servicing transactional and authoritative ([604ce66](https://github.com/daVinci2793/etherbus/commit/604ce66d22c9b59fb724d4b551b9004007d14a45))


### Code Refactoring

* **ui:** decompose MainWindow and fix sidecar restart and degraded snapshots ([4ca4b0e](https://github.com/daVinci2793/etherbus/commit/4ca4b0ea4d2426a9c55cdf9348e4dfc5119037d7))


### Documentation

* **audit:** record live pairing, symmetric revocation, and 1.2.2.9 acceptance ([719cb77](https://github.com/daVinci2793/etherbus/commit/719cb77a4a7dbbaba87c3df565a2a0fba785684f))
* **audit:** record Windows and Shield acceptance results ([0bdc713](https://github.com/daVinci2793/etherbus/commit/0bdc713cd167776aec709e5ec9668045c6fb2da3))
* reconcile audit decisions and deployment acceptance ([6633b29](https://github.com/daVinci2793/etherbus/commit/6633b2951542cdd36f86fda28d4f2b9ea9e44e7d))


### CI/CD

* automate PR-driven releases with Release Please and hardened CI ([#1](https://github.com/daVinci2793/etherbus/issues/1)) ([0901625](https://github.com/daVinci2793/etherbus/commit/0901625b30b07b99024bd02f5215d4d4f8b21e99))
* enforce reproducible validation and release provenance ([1f23b12](https://github.com/daVinci2793/etherbus/commit/1f23b127928c6b9a33edffe28784432658342761))
* **release:** serialize release publication, gate on CI checks, and update docs ([bc3b431](https://github.com/daVinci2793/etherbus/commit/bc3b43184bcd64ae6c31b9335f3a70334d51d6e4))
