using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using EtherBus.Core;

namespace EtherBus.Service;

/// <summary>
/// Atomic JSON state persistence for EtherBus.Service.
/// Stores machine-service state in %ProgramData%\EtherBus\state.json and per-user Windows
/// state in %LocalAppData%\EtherBus\state.json. Linux uses STATE_DIRECTORY or
/// /var/lib/etherbus for root, and XDG_STATE_HOME for per-user state.
/// </summary>
public sealed class ServiceStateStore
{
    private readonly ILogger<ServiceStateStore> _logger;
    private readonly string _statePath;
    private readonly Lock _ioLock = new();
    private string? _healthError;

    public ServiceStateStore(ILogger<ServiceStateStore> logger, string? explicitPath = null)
    {
        _logger = logger;
        _statePath = explicitPath ?? ResolveDefaultStatePath();
        if (explicitPath is null && OperatingSystem.IsLinux())
        {
            LinuxStateStorage.PrepareDirectory(
                LinuxStateStorage.ResolveLegacyDirectory(UnixIpcEndpoint.GetEffectiveUid() == 0),
                Path.GetDirectoryName(_statePath)!);
        }
        if (explicitPath is null && OperatingSystem.IsWindows() &&
            Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService())
        {
            EnsureMachineStateDirectorySecurity(Path.GetDirectoryName(_statePath)!);
        }
    }

    public string StatePath => _statePath;
    public string? HealthError { get { lock (_ioLock) { return _healthError; } } }

    public static string ResolveDefaultStatePath()
    {
        if (OperatingSystem.IsWindows())
        {
            bool isWindowsService = Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();
            return ResolveDefaultStatePath(isWindowsService);
        }

        if (OperatingSystem.IsLinux())
        {
            return Path.Combine(LinuxStateStorage.ResolveDirectory(UnixIpcEndpoint.GetEffectiveUid() == 0), "state.json");
        }

        throw new PlatformNotSupportedException("EtherBus supports Windows and Linux service hosts.");
    }

    internal static string ResolveDefaultStatePath(bool machineService)
    {
        if (!OperatingSystem.IsWindows())
        {
            return ResolveDefaultStatePath();
        }

        string baseDir = Environment.GetFolderPath(machineService
            ? Environment.SpecialFolder.CommonApplicationData
            : Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "EtherBus", "state.json");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EnsureMachineStateDirectorySecurity(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);

        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administratorsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(systemSid);
        security.AddAccessRule(new FileSystemAccessRule(
            systemSid, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            administratorsSid, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directoryPath).SetAccessControl(security);
    }

    public Result<PersistedServiceState> Load()
    {
        lock (_ioLock)
        {
            return LoadLocked();
        }
    }

    public Result<PersistedServiceState> Update(Func<PersistedServiceState, PersistedServiceState> update)
    {
        ArgumentNullException.ThrowIfNull(update);

        lock (_ioLock)
        {
            try
            {
                var current = LoadLocked();
                if (!current.IsSuccess)
                {
                    return Result<PersistedServiceState>.Fail(current.ErrorCode, current.ErrorMessage);
                }

                var next = update(current.Value!);
                var validation = ServiceConfigurationValidation.Validate(next);
                if (!validation.IsSuccess)
                {
                    return Result<PersistedServiceState>.Fail(validation.ErrorCode, validation.ErrorMessage);
                }

                var save = SaveLocked(next);
                return save.IsSuccess
                    ? Result<PersistedServiceState>.Ok(next)
                    : Result<PersistedServiceState>.Fail(save.ErrorCode, save.ErrorMessage);
            }
            catch (Exception ex)
            {
                _healthError = ex.Message;
                _logger.LogError(ex, "Failed to update state at {Path}", _statePath);
                return Result<PersistedServiceState>.Fail("STATE_UPDATE_ERROR", ex.Message);
            }
        }
    }

    private Result<PersistedServiceState> LoadLocked()
    {
        try
        {
            string json = File.ReadAllText(_statePath);
            var parsed = JsonSerializer.Deserialize<PersistedServiceState>(json, IpcFraming.JsonOptions) ?? throw new InvalidDataException("State file contained an empty document.");
            var validation = ServiceConfigurationValidation.Validate(parsed);
            if (!validation.IsSuccess)
            {
                _healthError = $"Persisted state was rejected: {validation.ErrorMessage}";
                return Result<PersistedServiceState>.Fail("STATE_LOAD_ERROR", _healthError);
            }
            _healthError = null;
            return Result<PersistedServiceState>.Ok(parsed);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _healthError = null;
            return Result<PersistedServiceState>.Ok(new PersistedServiceState([]));
        }
        catch (Exception ex)
        {
            _healthError = $"Persisted state could not be read: {ex.Message}";
            _logger.LogWarning(ex, "Failed to load state from {Path}", _statePath);
            return Result<PersistedServiceState>.Fail("STATE_LOAD_ERROR", ex.Message);
        }
    }

    private static readonly JsonSerializerOptions IndentedJsonOptions = new(IpcFraming.JsonOptions) { WriteIndented = true };

    private Result<string> SaveLocked(PersistedServiceState state)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir))
            {
                PrivateStateFile.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(state, IndentedJsonOptions);
            PrivateStateFile.WriteAtomic(_statePath, Encoding.UTF8.GetBytes(json), overwrite: true);
            _healthError = null;
            return Result<string>.Ok(_statePath);
        }
        catch (Exception ex)
        {
            _healthError = $"State could not be saved: {ex.Message}";
            _logger.LogError(ex, "Failed to persist state to {Path}", _statePath);
            return Result<string>.Fail("STATE_SAVE_ERROR", ex.Message);
        }
    }
}
