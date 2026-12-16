using System.Text;

namespace EtherBus.Core;

public enum DriverSetupTool { PnpUtil }

public sealed record DirectoryAccessEntry(string Sid, bool IsAllow, uint AccessMask, bool IsInheritOnly);

public static class WindowsInstallationPolicy
{
    public const string LocalSystemSid = "S-1-5-18";
    public const string BuiltinAdministratorsSid = "S-1-5-32-544";
    public const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    public const string CreatorOwnerSid = "S-1-3-0";
    public const string ProtectedDataDirectorySddl = "O:SYG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    public const string ProtectedDataFileSddl = "O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)";

    // FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_DELETE_CHILD | FILE_WRITE_ATTRIBUTES
    // | DELETE | WRITE_DAC | WRITE_OWNER | MAXIMUM_ALLOWED | GENERIC_ALL | GENERIC_WRITE
    public const uint NonAdminForbiddenWriteMask = 0x520D0156u;

    // MAX_DEVICE_ID_LEN (cfgmgr32.h) = 200 UTF-16 code units including null terminator.
    public const int MaxDeviceIdLength = 200;

    public static Result<bool> InterpretDriverResult(DriverSetupTool tool, int exitCode, string output, string error)
    {
        bool success = tool switch
        {
            DriverSetupTool.PnpUtil => exitCode is 0 or 259 or 3010,
            _ => false
        };
        if (!success)
        {
            return Result<bool>.Fail("DRIVER_INSTALL_ERROR",
                $"{tool} exited with {exitCode}: {(string.IsNullOrWhiteSpace(error) ? output : error)}");
        }

        return Result<bool>.Ok(exitCode == 3010);
    }

    public static Result<byte[]> BuildHardwareIdMultiSzBytes(string? hardwareId)
    {
        if (string.IsNullOrWhiteSpace(hardwareId))
        {
            return Result<byte[]>.Fail("INVALID_HARDWARE_ID", "Hardware ID must be non-empty.");
        }

        if (hardwareId.Contains('\0', StringComparison.Ordinal))
        {
            return Result<byte[]>.Fail("INVALID_HARDWARE_ID", "Hardware ID must not contain null characters.");
        }

        if (hardwareId.Length >= MaxDeviceIdLength)
        {
            return Result<byte[]>.Fail("INVALID_HARDWARE_ID",
                $"Hardware ID length ({hardwareId.Length}) must be less than {MaxDeviceIdLength} characters.");
        }

        // REG_MULTI_SZ requires UTF-16LE with a double null terminator (\0\0).
        return Result<byte[]>.Ok(Encoding.Unicode.GetBytes(hardwareId + "\0\0"));
    }

    public static Result<bool> InterpretSetupApiDriverResult(bool succeeded, int win32Error, bool rebootRequired)
    {
        if (succeeded)
        {
            return Result<bool>.Ok(rebootRequired);
        }

        return Result<bool>.Fail("DRIVER_INSTALL_ERROR",
            $"UpdateDriverForPlugAndPlayDevices failed with Win32 error {win32Error} (0x{unchecked((uint)win32Error):X8}).");
    }

    public static Result<int> SelectServiceStartType(int? requested, int? existing)
    {
        int value = requested ?? existing ?? 2;
        return value is 2 or 3 or 4
            ? Result<int>.Ok(value)
            : Result<int>.Fail("INVALID_START_TYPE", "Service startup must be automatic, manual, or disabled.");
    }

    public static bool IsSensitiveMachineStateFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (fileName.Contains('\\', StringComparison.Ordinal) || fileName.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        return fileName.Equals("state.json", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("gamepad.key", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("controllers.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTrustedAdminSid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
        {
            return false;
        }

        return sid.Equals(LocalSystemSid, StringComparison.OrdinalIgnoreCase)
            || sid.Equals(BuiltinAdministratorsSid, StringComparison.OrdinalIgnoreCase)
            || sid.Equals(TrustedInstallerSid, StringComparison.OrdinalIgnoreCase);
    }

    public static Result<bool> ValidateProtectedInstallDirectory(
        string? ownerSid,
        bool isReparsePoint,
        IReadOnlyList<DirectoryAccessEntry>? accessEntries)
    {
        if (isReparsePoint)
        {
            return Result<bool>.Fail("INSTALL_DIR_REPARSE_POINT",
                "Installation directory must not be a reparse point or symbolic link.");
        }

        if (!IsTrustedAdminSid(ownerSid))
        {
            return Result<bool>.Fail("INSTALL_DIR_UNTRUSTED_OWNER",
                "Installation directory must be owned by TrustedInstaller, SYSTEM, or Administrators.");
        }

        if (accessEntries is null)
        {
            return Result<bool>.Fail("INSTALL_DIR_ACL_MISSING",
                "Installation directory access control entries could not be read.");
        }

        foreach (var entry in accessEntries)
        {
            if (!entry.IsAllow)
            {
                continue;
            }

            if (IsTrustedAdminSid(entry.Sid))
            {
                continue;
            }

            if (string.Equals(entry.Sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase) && entry.IsInheritOnly)
            {
                continue;
            }

            if ((entry.AccessMask & NonAdminForbiddenWriteMask) != 0)
            {
                return Result<bool>.Fail("INSTALL_DIR_WRITABLE_BY_NON_ADMIN",
                    $"Installation directory grants write permissions to untrusted principal '{entry.Sid}'.");
            }
        }

        return Result<bool>.Ok(true);
    }

    public static Result<bool> ValidateArtifactHash(string artifactName, string? expectedSha256, string? actualSha256)
    {
        if (!IsSha256Hex(expectedSha256) || !IsSha256Hex(actualSha256))
        {
            return Result<bool>.Fail("ARTIFACT_HASH_INVALID", $"Invalid SHA-256 digest for '{artifactName}'.");
        }

        if (!string.Equals(expectedSha256, actualSha256, StringComparison.OrdinalIgnoreCase))
        {
            return Result<bool>.Fail("ARTIFACT_HASH_MISMATCH", $"SHA-256 mismatch for '{artifactName}'.");
        }

        return Result<bool>.Ok(true);
    }

    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char ch in value)
        {
            bool isHex = ch is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }
        return true;
    }
}
