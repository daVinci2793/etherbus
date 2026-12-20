using EtherBus.Core;

namespace EtherBus.Service.Observability;

/// <summary>
/// Compile-time source-generated structured log definitions ([LoggerMessage]) with stable
/// EventId ranges (1000..5999) and allowlisted structured parameters. Zero argument evaluation
/// or boxing when a log level is disabled (enabling CA1873 = warning across the solution).
/// </summary>
internal static partial class EtherBusLog
{
    // =========================================================================
    // 1000..1999: Service lifecycle, startup/shutdown, OS power, state storage
    // =========================================================================

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information, Message = "EtherBus Service active (PID {Pid}, ephemeral: {Ephemeral}).")]
    public static partial void ServiceActive(ILogger logger, int pid, bool ephemeral);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information, Message = "Owner {ParentPid} exited or requested shutdown; stopping ephemeral sidecar.")]
    public static partial void EphemeralOwnerExited(ILogger logger, int parentPid);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Critical, Message = "Fatal service worker failure; exiting with code 1 for SCM/systemd recovery.")]
    public static partial void FatalWorkerFailure(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "Invalid runtime logging environment variable ({Code}): {Message}; using defaults.")]
    public static partial void InvalidRuntimeLogConfig(ILogger logger, string code, string message);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning, Message = "Telemetry configuration rejected ({Code}): {Message}; external OTLP export remains disabled.")]
    public static partial void TelemetryConfigRejected(ILogger logger, string code, string message);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning, Message = "Telemetry configuration warning: {Message}")]
    public static partial void TelemetryConfigWarning(ILogger logger, string message);

    [LoggerMessage(EventId = 1006, Level = LogLevel.Information, Message = "Service token privileges: {Privileges}")]
    public static partial void ServicePrivileges(ILogger logger, string privileges);

    [LoggerMessage(EventId = 1007, Level = LogLevel.Warning, Message = "Service token privileges could not be read (Win32 error {ErrorCode}).")]
    public static partial void ServicePrivilegesUnavailable(ILogger logger, int errorCode);

    [LoggerMessage(EventId = 1010, Level = LogLevel.Warning, Message = "PowerRegisterSuspendResumeNotification failed with Win32 error {ErrorCode}")]
    public static partial void PowerRegistrationFailed(ILogger logger, uint errorCode);

    [LoggerMessage(EventId = 1011, Level = LogLevel.Information, Message = "System power suspend detected in Session 0 monitor.")]
    public static partial void PowerSuspendDetected(ILogger logger);

    [LoggerMessage(EventId = 1012, Level = LogLevel.Information, Message = "System power resume detected in Session 0 monitor.")]
    public static partial void PowerResumeDetected(ILogger logger);

    [LoggerMessage(EventId = 1020, Level = LogLevel.Error, Message = "Failed to update state at {Path}")]
    public static partial void StateUpdateFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1021, Level = LogLevel.Warning, Message = "Failed to load state from {Path}")]
    public static partial void StateLoadFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 1022, Level = LogLevel.Error, Message = "Failed to persist state to {Path}")]
    public static partial void StatePersistFailed(ILogger logger, Exception ex, string path);

    // =========================================================================
    // 2000..2999: Local IPC transport, SO_PEERCRED/ACL, TLS 3246 control plane
    // =========================================================================

    [LoggerMessage(EventId = 2000, Level = LogLevel.Information, Message = "Starting Named Pipe IPC server on {PipePath}")]
    public static partial void IpcNamedPipeStarting(ILogger logger, string pipePath);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Warning, Message = "Could not pre-create next Named Pipe listener instance; will retry on next accept.")]
    public static partial void IpcNamedPipePreCreateFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "Named Pipe accept loop error; backing off briefly.")]
    public static partial void IpcNamedPipeAcceptError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Information, Message = "Starting Unix Domain Socket IPC server on {SocketPath}")]
    public static partial void IpcUnixSocketStarting(ILogger logger, string socketPath);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Warning, Message = "The etherbus group is absent; IPC access is restricted to root.")]
    public static partial void IpcGroupAbsent(ILogger logger);

    [LoggerMessage(EventId = 2005, Level = LogLevel.Warning, Message = "Rejected Unix IPC peer: {Reason}")]
    public static partial void IpcUnixPeerRejected(ILogger logger, string reason);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Warning, Message = "Closing IPC client due to framing error {Code}: {Msg}")]
    public static partial void IpcFramingError(ILogger logger, string code, string msg);

    [LoggerMessage(EventId = 2007, Level = LogLevel.Warning, Message = "IPC command {Command} (request {RequestId}) timed out.")]
    public static partial void IpcCommandTimedOut(ILogger logger, string command, string requestId);

    [LoggerMessage(EventId = 2008, Level = LogLevel.Debug, Message = "IPC client disconnected.")]
    public static partial void IpcClientDisconnected(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2009, Level = LogLevel.Error, Message = "Unhandled error dispatching IPC command {Command}")]
    public static partial void IpcDispatchUnhandledError(ILogger logger, Exception ex, string command);

    [LoggerMessage(EventId = 2010, Level = LogLevel.Warning, Message = "Unix Domain Socket accept loop error; backing off briefly.")]
    public static partial void IpcUnixAcceptError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2034, Level = LogLevel.Warning, Message = "Rejected hub control connection from {RemoteIp}: source is outside allowedClientCidrs (suppressed {Suppressed}).")]
    public static partial void HubControlSourceRejected(ILogger logger, string remoteIp, long suppressed);

    [LoggerMessage(EventId = 2035, Level = LogLevel.Warning, Message = "Hub control connection from {RemoteIp} is outside the private address ranges; set allowedClientCidrs in hub.json to restrict sources (suppressed {Suppressed}).")]
    public static partial void HubControlSourceOutsidePrivateRanges(ILogger logger, string remoteIp, long suppressed);

    [LoggerMessage(EventId = 4068, Level = LogLevel.Warning, Message = "Rejected USB/IP connection from {RemoteIp}: source is outside allowedClientCidrs (suppressed {Suppressed}).")]
    public static partial void UsbIpSourceRejected(ILogger logger, string remoteIp, long suppressed);

    [LoggerMessage(EventId = 4069, Level = LogLevel.Warning, Message = "USB/IP connection from {RemoteIp} is outside the private address ranges; set allowedClientCidrs in hub.json to restrict sources (suppressed {Suppressed}).")]
    public static partial void UsbIpSourceOutsidePrivateRanges(ILogger logger, string remoteIp, long suppressed);

    [LoggerMessage(EventId = 2020, Level = LogLevel.Information, Message = "Generated single-use 6-digit hub pairing code (TTL {Ttl}s, max {Max} attempts).")]
    public static partial void HubPairingCodeGenerated(ILogger logger, int ttl, int max);

    [LoggerMessage(EventId = 2021, Level = LogLevel.Information, Message = "Hub pinned-TLS control plane listening on {Endpoint}.")]
    public static partial void HubControlPlaneListening(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 2022, Level = LogLevel.Warning, Message = "Hub control plane accept error; backing off briefly.")]
    public static partial void HubControlPlaneAcceptError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2023, Level = LogLevel.Debug, Message = "Hub control connection timed out for {RemoteIp}.")]
    public static partial void HubControlConnectionTimedOut(ILogger logger, string remoteIp);

    [LoggerMessage(EventId = 2024, Level = LogLevel.Debug, Message = "Hub control connection closed for {RemoteIp}.")]
    public static partial void HubControlConnectionClosed(ILogger logger, Exception ex, string remoteIp);

    [LoggerMessage(EventId = 2025, Level = LogLevel.Warning, Message = "Rejected unauthorized hub control request from {RemoteIp}.")]
    public static partial void HubControlUnauthorizedRequest(ILogger logger, string remoteIp);

    [LoggerMessage(EventId = 2026, Level = LogLevel.Warning, Message = "Rejected unauthenticated hub control command from {RemoteIp}.")]
    public static partial void HubControlUnauthenticatedCommand(ILogger logger, string remoteIp);

    [LoggerMessage(EventId = 2027, Level = LogLevel.Information, Message = "Peer {ClientName} ({ClientId}) unpaired from {RemoteIp}.")]
    public static partial void HubControlPeerUnpaired(ILogger logger, string clientName, string clientId, string remoteIp);

    [LoggerMessage(EventId = 2028, Level = LogLevel.Warning, Message = "Rejected hub PAIR attempt from {RemoteIp}: {Outcome}.")]
    public static partial void HubControlPairRejected(ILogger logger, string remoteIp, PairingVerificationOutcome outcome);

    [LoggerMessage(EventId = 2029, Level = LogLevel.Information, Message = "Paired new hub control client '{Name}' ({ClientId}) from {RemoteIp}.")]
    public static partial void HubControlPeerPaired(ILogger logger, string name, string clientId, string remoteIp);

    [LoggerMessage(EventId = 2030, Level = LogLevel.Error, Message = "Could not load existing hub TLS certificate; refusing to regenerate and overwrite.")]
    public static partial void HubCertLoadFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 2031, Level = LogLevel.Error, Message = "Could not parse existing hub peers file at {Path}; refusing to overwrite.")]
    public static partial void HubPeersParseFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 2032, Level = LogLevel.Information, Message = "Administrator revoked hub control peer {ClientId}.")]
    public static partial void HubPeerRevokedByAdmin(ILogger logger, string clientId);

    [LoggerMessage(EventId = 2033, Level = LogLevel.Warning, Message = "Rejected hub control connection from {RemoteIp}: concurrent client cap ({Max}) reached (suppressed {Suppressed}).")]
    public static partial void HubControlClientCapReached(ILogger logger, string remoteIp, int max, long suppressed);

    // =========================================================================
    // 3000..3999: USB/IP client attach/detach, reconciler, LAN discovery
    // =========================================================================

    [LoggerMessage(EventId = 3000, Level = LogLevel.Information, Message = "LAN scan completed in {ElapsedMs:F0} ms; found {Count} host(s).")]
    public static partial void LanScanCompleted(ILogger logger, double elapsedMs, int count);

    [LoggerMessage(EventId = 3010, Level = LogLevel.Debug, Message = "Authenticated TLS LIST on {Host} fell back to TCP {Port}: {Code}")]
    public static partial void ClientTlsListFallback(ILogger logger, string host, int port, string code);

    [LoggerMessage(EventId = 3011, Level = LogLevel.Debug, Message = "Authenticated TLS LIST on {Host} timed out; falling back to TCP {Port}.")]
    public static partial void ClientTlsListTimeout(ILogger logger, string host, int port);

    [LoggerMessage(EventId = 3012, Level = LogLevel.Debug, Message = "TCP {Port} query to {Host} timed out; falling back: {Message}")]
    public static partial void ClientTcpQueryTimeout(ILogger logger, int port, string host, string message);

    [LoggerMessage(EventId = 3013, Level = LogLevel.Debug, Message = "TCP {Port} query to {Host} fell back: {Message}")]
    public static partial void ClientTcpQueryFallback(ILogger logger, int port, string host, string message);

    [LoggerMessage(EventId = 3014, Level = LogLevel.Information, Message = "Device {Host}/{BusId} is already attached on VHCI port {Port}; skipping duplicate attach.")]
    public static partial void ClientDeviceAlreadyAttached(ILogger logger, string host, string busId, int port);

    [LoggerMessage(EventId = 3020, Level = LogLevel.Warning, Message = "Background reconcile cycle encountered an error.")]
    public static partial void ReconcilerCycleError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 3021, Level = LogLevel.Warning, Message = "Skipping reconciliation because the port snapshot is unknown: {Code}: {Message}")]
    public static partial void ReconcilerPortSnapshotUnknown(ILogger logger, string code, string message);

    [LoggerMessage(EventId = 3022, Level = LogLevel.Information, Message = "Reconciler detaching port {Port}.")]
    public static partial void ReconcilerDetachingPort(ILogger logger, int port);

    [LoggerMessage(EventId = 3023, Level = LogLevel.Warning, Message = "Detach of port {Port} failed: {Message}")]
    public static partial void ReconcilerDetachFailed(ILogger logger, int port, string message);

    [LoggerMessage(EventId = 3024, Level = LogLevel.Debug, Message = "Favorite '{Desc}' not attached: {Reason}")]
    public static partial void ReconcilerFavoriteSkipped(ILogger logger, string desc, string reason);

    [LoggerMessage(EventId = 3025, Level = LogLevel.Information, Message = "Reconciler attaching favorite '{Desc}' on {Ip} bus {BusId}.")]
    public static partial void ReconcilerAttachingFavorite(ILogger logger, string desc, string ip, string busId);

    [LoggerMessage(EventId = 3026, Level = LogLevel.Warning, Message = "Attach of {Host}/{BusId} failed: {Message}")]
    public static partial void ReconcilerAttachFailed(ILogger logger, string host, string busId, string message);

    [LoggerMessage(EventId = 3027, Level = LogLevel.Warning, Message = "Reconciliation of favorite {Host}/{BusId} failed; continuing with other favorites.")]
    public static partial void ReconcilerFavoriteException(ILogger logger, Exception ex, string host, string busId);

    // =========================================================================
    // 4000..4999: Linux USB/IP host, sysfs enumeration, kernel driver, netlink
    // =========================================================================

    [LoggerMessage(EventId = 4000, Level = LogLevel.Debug, Message = "Hub configuration file '{Path}' is absent; activating default Client role.")]
    public static partial void HubConfigFileAbsent(ILogger logger, string path);

    [LoggerMessage(EventId = 4001, Level = LogLevel.Debug, Message = "Hub configuration directory for '{Path}' is absent; activating default Client role.")]
    public static partial void HubConfigDirectoryAbsent(ILogger logger, string path);

    [LoggerMessage(EventId = 4002, Level = LogLevel.Error, Message = "Hub configuration '{Path}' failed validation ({Code}): {Message}")]
    public static partial void HubConfigValidationFailed(ILogger logger, string path, string code, string message);

    [LoggerMessage(EventId = 4003, Level = LogLevel.Information, Message = "Loaded validated hub configuration from '{Path}' (role {Role}, {RuleCount} rules, {BindCount} bind addresses).")]
    public static partial void HubConfigLoaded(ILogger logger, string path, NodeRole role, int ruleCount, int bindCount);

    [LoggerMessage(EventId = 4004, Level = LogLevel.Error, Message = "Failed to read or parse hub configuration '{Path}'.")]
    public static partial void HubConfigReadError(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 4010, Level = LogLevel.Information, Message = "Administrator initiated kernel detach for {BusId}; entering Reclaiming state.")]
    public static partial void HubAdminDetachRequested(ILogger logger, string busId);

    [LoggerMessage(EventId = 4011, Level = LogLevel.Error, Message = "Hub host role refused to start due to invalid configuration: {Error}")]
    public static partial void HubHostRefusedInvalidConfig(ILogger logger, string error);

    [LoggerMessage(EventId = 4012, Level = LogLevel.Information, Message = "EtherBus node role is Client; host exporter is inactive.")]
    public static partial void HubHostClientRoleInactive(ILogger logger);

    [LoggerMessage(EventId = 4013, Level = LogLevel.Error, Message = "EtherBus node role is {Role}, but Linux host driver is unavailable: {Diagnostic}")]
    public static partial void HubHostDriverUnavailable(ILogger logger, NodeRole role, string diagnostic);

    [LoggerMessage(EventId = 4014, Level = LogLevel.Information, Message = "EtherBus Linux USB/IP Host active (role {Role}, max {Max} bound devices, cert {Fingerprint}).")]
    public static partial void HubHostActive(ILogger logger, NodeRole role, int max, string fingerprint);

    [LoggerMessage(EventId = 4015, Level = LogLevel.Error, Message = "Hub host listener exited early; cancelling sibling tasks. {Error}")]
    public static partial void HubHostListenerExitedEarly(ILogger logger, string error);

    [LoggerMessage(EventId = 4016, Level = LogLevel.Error, Message = "Hub host task terminated with error.")]
    public static partial void HubHostTaskError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 4017, Level = LogLevel.Warning, Message = "Found {Count} persisted EtherBus-owned bus ID(s) while host role is inactive; releasing them cleanly.")]
    public static partial void HubInactiveOrphansFound(ILogger logger, int count);

    [LoggerMessage(EventId = 4018, Level = LogLevel.Warning, Message = "Detected orphaned kernel session on {BusId} at startup; writing -1 to usbip_sockfd.")]
    public static partial void HubStartupOrphanDetected(ILogger logger, string busId);

    [LoggerMessage(EventId = 4019, Level = LogLevel.Warning, Message = "Hub reconcile pass encountered an error.")]
    public static partial void HubReconcileError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 4020, Level = LogLevel.Warning, Message = "Retaining ownership of {BusId} to retry failed cleanup: {Error}")]
    public static partial void HubCleanupRetainingOwnership(ILogger logger, string busId, string error);

    [LoggerMessage(EventId = 4021, Level = LogLevel.Warning, Message = "Skipping {BusId}: already bound/registered externally in match_busid.")]
    public static partial void HubSkippingExternalBusId(ILogger logger, string busId);

    [LoggerMessage(EventId = 4022, Level = LogLevel.Warning, Message = "Adopted orphaned EtherBus-owned kernel session on {BusId}; writing -1 to usbip_sockfd.")]
    public static partial void HubAdoptedOrphanSession(ILogger logger, string busId);

    [LoggerMessage(EventId = 4023, Level = LogLevel.Warning, Message = "Cannot bind {BusId}: reached maxBoundDevices cap ({Max}, mainline Linux MAX_BUSID=16). {Detail}")]
    public static partial void HubMaxBoundDevicesReached(ILogger logger, string busId, int max, string detail);

    [LoggerMessage(EventId = 4024, Level = LogLevel.Information, Message = "Kernel state for {BusId}: {Prev} -> {Next} ({Error})")]
    public static partial void HubKernelStateChanged(ILogger logger, string busId, KernelDeviceStatus prev, KernelDeviceStatus next, string error);

    [LoggerMessage(EventId = 4025, Level = LogLevel.Warning, Message = "Blocked import of swapped/denied device at {BusId} ({Outcome}): {Reason}")]
    public static partial void HubBlockedSwappedDeviceImport(ILogger logger, string busId, HubPolicyOutcome outcome, string reason);

    [LoggerMessage(EventId = 4030, Level = LogLevel.Warning, Message = "Could not read {Path}")]
    public static partial void ExporterReadFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 4031, Level = LogLevel.Information, Message = "Bound physical USB device {BusId} to mainline usbip-host.")]
    public static partial void ExporterBoundDevice(ILogger logger, string busId);

    [LoggerMessage(EventId = 4032, Level = LogLevel.Error, Message = "Failed to bind {BusId} to usbip-host; rolling back match_busid and restoring generic driver.")]
    public static partial void ExporterBindFailed(ILogger logger, Exception ex, string busId);

    [LoggerMessage(EventId = 4033, Level = LogLevel.Warning, Message = "usbip-host rebind failed for {BusId}; falling back to generic usb bind.")]
    public static partial void ExporterRebindFallback(ILogger logger, Exception ex, string busId);

    [LoggerMessage(EventId = 4034, Level = LogLevel.Debug, Message = "Device {BusId} unbound, while kernel retains STUB_BUSID_ADDED until replug/rebind; retaining EtherBus ownership.")]
    public static partial void ExporterMatchStillPresent(ILogger logger, string busId);

    [LoggerMessage(EventId = 4035, Level = LogLevel.Information, Message = "Unbound physical USB device {BusId} from usbip-host and cleared match_busid.")]
    public static partial void ExporterUnboundDevice(ILogger logger, string busId);

    [LoggerMessage(EventId = 4036, Level = LogLevel.Debug, Message = "Best-effort sysfs write to {Path} failed.")]
    public static partial void ExporterBestEffortSysfsWriteFailed(ILogger logger, Exception ex, string path);

    [LoggerMessage(EventId = 4037, Level = LogLevel.Information, Message = "Restored USB configuration {ConfigValue} for usbip-host device {BusId}.")]
    public static partial void ExporterConfigRestored(ILogger logger, string busId, string configValue);

    [LoggerMessage(EventId = 4038, Level = LogLevel.Warning, Message = "Could not restore USB configuration {ConfigValue} for usbip-host device {BusId}; client must issue SET_CONFIGURATION.")]
    public static partial void ExporterConfigRestoreFailed(ILogger logger, Exception ex, string busId, string configValue);

    [LoggerMessage(EventId = 4040, Level = LogLevel.Warning, Message = "Skipping USB device {BusId}: could not resolve canonical sysfs path (fail-closed).")]
    public static partial void SysfsPathUnresolved(ILogger logger, string busId);

    [LoggerMessage(EventId = 4041, Level = LogLevel.Warning, Message = "Skipping USB device {BusId}: missing or invalid bDeviceClass (fail-closed).")]
    public static partial void SysfsInvalidDeviceClass(ILogger logger, string busId);

    [LoggerMessage(EventId = 4042, Level = LogLevel.Warning, Message = "Skipping USB device {BusId}: {Reason} (fail-closed).")]
    public static partial void SysfsInterfaceClassError(ILogger logger, string busId, string reason);

    [LoggerMessage(EventId = 4043, Level = LogLevel.Warning, Message = "Skipping USB device {BusId}: interface-defined device (class 0x00) has no readable interface classes (fail-closed).")]
    public static partial void SysfsMissingInterfaceClasses(ILogger logger, string busId);

    [LoggerMessage(EventId = 4044, Level = LogLevel.Debug, Message = "Skipping topology extraction for {BusId} ({Path}): {Reason}")]
    public static partial void SysfsTopologySkipped(ILogger logger, string busId, string path, string reason);

    [LoggerMessage(EventId = 4050, Level = LogLevel.Information, Message = "USB/IP host data plane listening on {Endpoint} (trusted LAN/WireGuard boundary).")]
    public static partial void UsbIpDataPlaneListening(ILogger logger, string endpoint);

    [LoggerMessage(EventId = 4051, Level = LogLevel.Warning, Message = "USB/IP accept loop error; backing off briefly.")]
    public static partial void UsbIpAcceptError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 4052, Level = LogLevel.Warning, Message = "Rejected USB/IP client {RemoteIp}: unsupported protocol version 0x{Version:X4}.")]
    public static partial void UsbIpUnsupportedVersion(ILogger logger, string remoteIp, ushort version);

    [LoggerMessage(EventId = 4053, Level = LogLevel.Warning, Message = "Rejected USB/IP client {RemoteIp}: unknown opcode 0x{OpCode:X4}.")]
    public static partial void UsbIpUnknownOpcode(ILogger logger, string remoteIp, ushort opCode);

    [LoggerMessage(EventId = 4054, Level = LogLevel.Debug, Message = "USB/IP handshake timed out for {RemoteIp}.")]
    public static partial void UsbIpHandshakeTimedOut(ILogger logger, string remoteIp);

    [LoggerMessage(EventId = 4055, Level = LogLevel.Debug, Message = "USB/IP handshake error for {RemoteIp}.")]
    public static partial void UsbIpHandshakeError(ILogger logger, Exception ex, string remoteIp);

    [LoggerMessage(EventId = 4056, Level = LogLevel.Information, Message = "Denied USB/IP import of '{BusId}' for {RemoteIp} ({Code}): {Message}")]
    public static partial void UsbIpImportDenied(ILogger logger, string busId, string remoteIp, string code, string message);

    [LoggerMessage(EventId = 4057, Level = LogLevel.Information, Message = "Handed USB/IP device '{BusId}' to kernel usbip-host for {RemoteIp}.")]
    public static partial void UsbIpImportHandedOff(ILogger logger, string busId, string remoteIp);

    [LoggerMessage(EventId = 4058, Level = LogLevel.Warning, Message = "Rejected USB/IP connection from {RemoteIp}: concurrent client cap ({Max}) reached (suppressed {Suppressed}).")]
    public static partial void UsbIpClientCapReached(ILogger logger, string remoteIp, int max, long suppressed);

    [LoggerMessage(EventId = 4059, Level = LogLevel.Error, Message = "Hub host role refused to start due to corrupted identity state: {Error}")]
    public static partial void HubHostRefusedCorruptIdentity(ILogger logger, string error);

    [LoggerMessage(EventId = 4060, Level = LogLevel.Warning, Message = "Could not open AF_NETLINK uevent socket (errno={Errno}); falling back to periodic sysfs polling.")]
    public static partial void NetlinkSocketOpenFailed(ILogger logger, int errno);

    [LoggerMessage(EventId = 4061, Level = LogLevel.Warning, Message = "Could not bind AF_NETLINK uevent socket (errno={Errno}); falling back to periodic sysfs polling.")]
    public static partial void NetlinkSocketBindFailed(ILogger logger, int errno);

    [LoggerMessage(EventId = 4062, Level = LogLevel.Information, Message = "Linux NETLINK_KOBJECT_UEVENT monitor active for sub-second USB hotplug.")]
    public static partial void NetlinkMonitorActive(ILogger logger);

    [LoggerMessage(EventId = 4063, Level = LogLevel.Warning, Message = "NETLINK_KOBJECT_UEVENT poll failed (errno={Errno}); falling back to periodic polling.")]
    public static partial void NetlinkPollFailed(ILogger logger, int errno);

    [LoggerMessage(EventId = 4064, Level = LogLevel.Warning, Message = "NETLINK_KOBJECT_UEVENT socket closed/invalid (revents=0x{Revents:X}); falling back to periodic polling.")]
    public static partial void NetlinkSocketClosed(ILogger logger, short revents);

    [LoggerMessage(EventId = 4065, Level = LogLevel.Warning, Message = "NETLINK_KOBJECT_UEVENT socket error/overflow (errno={Errno}); scheduling full sysfs reconcile.")]
    public static partial void NetlinkSocketOverflow(ILogger logger, int errno);

    [LoggerMessage(EventId = 4070, Level = LogLevel.Information, Message = "Linux gamepad sender lease updated by peer {ClientId} (action={Action}, slots={SlotCount}).")]
    public static partial void GamepadSenderLeaseUpdated(ILogger logger, string clientId, string action, int slotCount);

    [LoggerMessage(EventId = 4071, Level = LogLevel.Information, Message = "Linux gamepad sender lease revoked for peer {ClientId}.")]
    public static partial void GamepadSenderLeaseRevoked(ILogger logger, string clientId);

    [LoggerMessage(EventId = 4072, Level = LogLevel.Information, Message = "Linux gamepad sender lease expired cleanly; stopping active streams.")]
    public static partial void GamepadSenderLeaseExpired(ILogger logger);

    [LoggerMessage(EventId = 4073, Level = LogLevel.Information, Message = "Started Linux evdev gamepad stream for slot {Slot} ({DeviceKey} '{Name}', driver={KernelDriver}, layout={ButtonConvention} -> {Destination}).")]
    public static partial void GamepadSenderStreamStarted(ILogger logger, int slot, string deviceKey, string name, string kernelDriver, string buttonConvention, string destination);

    [LoggerMessage(EventId = 4074, Level = LogLevel.Information, Message = "Stopped Linux evdev gamepad stream for slot {Slot} ({DeviceKey}).")]
    public static partial void GamepadSenderStreamStopped(ILogger logger, int slot, string deviceKey);

    [LoggerMessage(EventId = 4066, Level = LogLevel.Warning, Message = "NETLINK_KOBJECT_UEVENT ENOBUFS overflow; scheduling full sysfs reconcile.")]
    public static partial void NetlinkEnobufsOverflow(ILogger logger);

    [LoggerMessage(EventId = 4067, Level = LogLevel.Warning, Message = "NETLINK_KOBJECT_UEVENT recv failed (errno={Errno}); falling back to periodic polling.")]
    public static partial void NetlinkRecvFailed(ILogger logger, int errno);

    // =========================================================================
    // 5000..5999: Virtual gamepad slots, UDP 3245, HIDMaestro, uinput, rumble
    // =========================================================================

    [LoggerMessage(EventId = 5000, Level = LogLevel.Debug, Message = "Failed flushing coalesced rumble for slot {Slot}")]
    public static partial void GamepadRumbleFlushFailed(ILogger logger, Exception ex, int slot);

    [LoggerMessage(EventId = 5001, Level = LogLevel.Debug, Message = "Gamepad lease sync to {Host} failed: {Code}")]
    public static partial void GamepadLeaseSyncFailed(ILogger logger, string host, string code);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Error, Message = "Persisted gamepad slots could not be configured: {ErrorCode} {ErrorMessage}")]
    public static partial void GamepadPersistedConfigFailed(ILogger logger, string errorCode, string errorMessage);

    [LoggerMessage(EventId = 5003, Level = LogLevel.Information, Message = "GamepadSlotWorker listening on UDP {Port} using {Backend}.")]
    public static partial void GamepadWorkerListening(ILogger logger, int port, string backend);

    [LoggerMessage(EventId = 5004, Level = LogLevel.Debug, Message = "Transient UDP socket error on port {Port}; continuing.")]
    public static partial void GamepadUdpTransientError(ILogger logger, Exception ex, int port);

    [LoggerMessage(EventId = 5005, Level = LogLevel.Warning, Message = "Dropped UDP gamepad frame ({Code}; suppressed {Suppressed} in last window).")]
    public static partial void GamepadUdpFrameDropped(ILogger logger, string code, long suppressed);

    [LoggerMessage(EventId = 5006, Level = LogLevel.Debug, Message = "Failed sending rumble packet to slot {Slot}")]
    public static partial void GamepadRumbleSendFailed(ILogger logger, Exception ex, int slot);

    [LoggerMessage(EventId = 5007, Level = LogLevel.Warning, Message = "Gamepad slot {Slot} exceeded dead-man timeout; neutralizing inputs and rumble.")]
    public static partial void GamepadDeadManTimeout(ILogger logger, int slot);

    [LoggerMessage(EventId = 5008, Level = LogLevel.Warning, Message = "Unexpected error syncing gamepad lease to {Host}.")]
    public static partial void GamepadLeaseSyncException(ILogger logger, Exception ex, string host);

    [LoggerMessage(EventId = 5010, Level = LogLevel.Warning, Message = "External XInput controller occupies OS slot {Expected}; mounting EtherBus slot {Slot} at next available OS slot {Actual}.")]
    public static partial void HidMaestroSlotConflict(ILogger logger, int expected, int slot, int actual);

    [LoggerMessage(EventId = 5011, Level = LogLevel.Information, Message = "Mounted HIDMaestro slot {Slot} ({Label}) using profile '{Profile}' (OS slot {OsSlot}).")]
    public static partial void HidMaestroMounted(ILogger logger, int slot, string label, VirtualGamepadProfile profile, int? osSlot);

    [LoggerMessage(EventId = 5012, Level = LogLevel.Warning, Message = "Failed to release incomplete HIDMaestro controller.")]
    public static partial void HidMaestroCleanupReleaseFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 5013, Level = LogLevel.Error, Message = "Error mounting HIDMaestro slot {Slot}")]
    public static partial void HidMaestroMountError(ILogger logger, Exception ex, int slot);

    [LoggerMessage(EventId = 5014, Level = LogLevel.Warning, Message = "Failed to unmount HIDMaestro slot {Slot}")]
    public static partial void HidMaestroUnmountFailed(ILogger logger, Exception ex, int slot);

    [LoggerMessage(EventId = 5015, Level = LogLevel.Warning, Message = "Failed to submit HIDMaestro state for slot {Slot}")]
    public static partial void HidMaestroSubmitFailed(ILogger logger, Exception ex, int slot);

    [LoggerMessage(EventId = 5016, Level = LogLevel.Debug, Message = "Could not subscribe to HIDMaestro rumble event for slot {Slot} ({Profile}).")]
    public static partial void HidMaestroRumbleSubscribeFailed(ILogger logger, Exception ex, int slot, VirtualGamepadProfile profile);

    [LoggerMessage(EventId = 5017, Level = LogLevel.Debug, Message = "Ignoring unrecognized HIDMaestro output for slot {Slot} ({Profile}): source {Source}, reportId 0x{ReportId:X2}, {Length} bytes.")]
    public static partial void HidMaestroUnrecognizedOutput(ILogger logger, int slot, VirtualGamepadProfile profile, byte source, byte reportId, int length);

    [LoggerMessage(EventId = 5018, Level = LogLevel.Warning, Message = "Failed to release HIDMaestro controller during shutdown.")]
    public static partial void HidMaestroShutdownControllerReleaseFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 5019, Level = LogLevel.Warning, Message = "Failed to release HIDMaestro context during shutdown.")]
    public static partial void HidMaestroShutdownContextReleaseFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 5020, Level = LogLevel.Information, Message = "Mounted Linux uinput virtual gamepad with EV_FF rumble for slot {Slot} ({Label}).")]
    public static partial void UinputMounted(ILogger logger, int slot, string label);

    [LoggerMessage(EventId = 5021, Level = LogLevel.Debug, Message = "uinput FF poll exited for slot {Slot} (errno {Errno}).")]
    public static partial void UinputFfPollExited(ILogger logger, int slot, int errno);

    [LoggerMessage(EventId = 5022, Level = LogLevel.Warning, Message = "Failed to submit uinput state for slot {Slot}")]
    public static partial void UinputSubmitFailed(ILogger logger, Exception ex, int slot);
}
