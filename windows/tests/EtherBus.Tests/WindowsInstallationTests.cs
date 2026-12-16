using EtherBus.Core;
using EtherBus.Service;
using Xunit;

namespace EtherBus.Tests;

public class WindowsInstallationTests
{
    [Theory]
    [InlineData(DriverSetupTool.PnpUtil, 0, "", true, false)]
    [InlineData(DriverSetupTool.PnpUtil, 259, "", true, false)]
    [InlineData(DriverSetupTool.PnpUtil, 3010, "", true, true)]
    [InlineData(DriverSetupTool.PnpUtil, 5, "", false, false)]
    public void DriverResults_DistinguishStagingRebootAndFailure(
        DriverSetupTool tool, int exitCode, string output, bool success, bool reboot)
    {
        var result = WindowsInstallationPolicy.InterpretDriverResult(tool, exitCode, output, "tool diagnostic");
        Assert.Equal(success, result.IsSuccess);
        if (success)
        {
            Assert.Equal(reboot, result.Value);
        }
        else
        {
            Assert.Contains("tool diagnostic", result.ErrorMessage);
        }
    }

    [Fact]
    public void BuildHardwareIdMultiSzBytes_EncodesDoubleNullTerminatedUtf16AndRejectsInvalidInputs()
    {
        var valid = WindowsInstallationPolicy.BuildHardwareIdMultiSzBytes(@"ROOT\USBIP_WIN2\UDE");
        Assert.True(valid.IsSuccess);
        byte[] bytes = valid.Value!;
        Assert.Equal((@"ROOT\USBIP_WIN2\UDE".Length + 2) * 2, bytes.Length);
        // Must end with two UTF-16LE null code units (00 00 00 00).
        Assert.Equal(0, bytes[^1]);
        Assert.Equal(0, bytes[^2]);
        Assert.Equal(0, bytes[^3]);
        Assert.Equal(0, bytes[^4]);

        Assert.False(WindowsInstallationPolicy.BuildHardwareIdMultiSzBytes(null).IsSuccess);
        Assert.False(WindowsInstallationPolicy.BuildHardwareIdMultiSzBytes("   ").IsSuccess);
        Assert.False(WindowsInstallationPolicy.BuildHardwareIdMultiSzBytes("ROOT\\BAD\0ID").IsSuccess);
        Assert.False(WindowsInstallationPolicy.BuildHardwareIdMultiSzBytes(new string('A', WindowsInstallationPolicy.MaxDeviceIdLength)).IsSuccess);
    }

    [Theory]
    [InlineData(true, 0, false, true, false)]
    [InlineData(true, 0, true, true, true)]
    [InlineData(false, 5, false, false, false)]
    public void SetupApiDriverResult_MapsSuccessRebootAndWin32Failure(
        bool succeeded, int win32Error, bool rebootRequired, bool expectSuccess, bool expectReboot)
    {
        var result = WindowsInstallationPolicy.InterpretSetupApiDriverResult(succeeded, win32Error, rebootRequired);
        Assert.Equal(expectSuccess, result.IsSuccess);
        if (expectSuccess)
        {
            Assert.Equal(expectReboot, result.Value);
        }
        else
        {
            Assert.Contains("0x00000005", result.ErrorMessage);
        }
    }

    [Theory]
    [InlineData(null, null, 2)]
    [InlineData(null, 4, 4)]
    [InlineData(null, 3, 3)]
    [InlineData(4, 2, 4)]
    public void ServiceRepair_PreservesAdministratorStartupChoice(int? requested, int? existing, int expected)
    {
        var result = WindowsInstallationPolicy.SelectServiceStartType(requested, existing);
        Assert.True(result.IsSuccess);
        Assert.Equal(expected, result.Value);
        Assert.False(WindowsInstallationPolicy.SelectServiceStartType(0, existing).IsSuccess);
    }

    [Theory]
    [InlineData("state.json", true)]
    [InlineData("STATE.JSON", true)]
    [InlineData("gamepad.key", true)]
    [InlineData("controllers.json", true)]
    [InlineData("state.json.0123456789abcdef.tmp", true)]
    [InlineData("orphan.TMP", true)]
    [InlineData("readme.txt", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("..\\state.json", false)]
    [InlineData("sub/state.json", false)]
    public void SensitiveMachineStateFileNames_MatchExpectedFilesOnly(string? fileName, bool expected)
    {
        Assert.Equal(expected, WindowsInstallationPolicy.IsSensitiveMachineStateFileName(fileName));
    }

    [Fact]
    public void ProtectedInstallDirectory_AcceptsStandardProgramFilesAcl()
    {
        var entries = new[]
        {
            new DirectoryAccessEntry(WindowsInstallationPolicy.TrustedInstallerSid, IsAllow: true, AccessMask: 0x001F01FFu, IsInheritOnly: false),
            new DirectoryAccessEntry(WindowsInstallationPolicy.LocalSystemSid, IsAllow: true, AccessMask: 0x001301BFu, IsInheritOnly: false),
            new DirectoryAccessEntry(WindowsInstallationPolicy.BuiltinAdministratorsSid, IsAllow: true, AccessMask: 0x001301BFu, IsInheritOnly: false),
            new DirectoryAccessEntry(WindowsInstallationPolicy.CreatorOwnerSid, IsAllow: true, AccessMask: 0x10000000u, IsInheritOnly: true),
            new DirectoryAccessEntry("S-1-5-32-545", IsAllow: true, AccessMask: 0x001200A9u, IsInheritOnly: false),
            new DirectoryAccessEntry("S-1-5-32-545", IsAllow: true, AccessMask: 0xA0000000u, IsInheritOnly: true),
            new DirectoryAccessEntry("S-1-15-2-1", IsAllow: true, AccessMask: 0x001200A9u, IsInheritOnly: false),
            // Explicit Deny ACEs for non-admin users do not grant write access.
            new DirectoryAccessEntry("S-1-5-32-545", IsAllow: false, AccessMask: 0x00000002u, IsInheritOnly: false)
        };

        var result = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(
            WindowsInstallationPolicy.TrustedInstallerSid,
            isReparsePoint: false,
            entries);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void ProtectedInstallDirectory_RejectsReparsePointUntrustedOwnerAndNonAdminWrite()
    {
        var safeEntries = new[]
        {
            new DirectoryAccessEntry(WindowsInstallationPolicy.LocalSystemSid, IsAllow: true, AccessMask: 0x001F01FFu, IsInheritOnly: false),
            new DirectoryAccessEntry("S-1-5-32-545", IsAllow: true, AccessMask: 0x001200A9u, IsInheritOnly: false)
        };

        var reparse = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(
            WindowsInstallationPolicy.LocalSystemSid, isReparsePoint: true, safeEntries);
        Assert.False(reparse.IsSuccess);
        Assert.Equal("INSTALL_DIR_REPARSE_POINT", reparse.ErrorCode);

        var untrustedOwner = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(
            "S-1-5-21-1000-2000-3000-1001", isReparsePoint: false, safeEntries);
        Assert.False(untrustedOwner.IsSuccess);
        Assert.Equal("INSTALL_DIR_UNTRUSTED_OWNER", untrustedOwner.ErrorCode);

        var userWritable = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(
            WindowsInstallationPolicy.BuiltinAdministratorsSid,
            isReparsePoint: false,
            [new DirectoryAccessEntry("S-1-5-32-545", IsAllow: true, AccessMask: 0x00000002u, IsInheritOnly: false)]);
        Assert.False(userWritable.IsSuccess);
        Assert.Equal("INSTALL_DIR_WRITABLE_BY_NON_ADMIN", userWritable.ErrorCode);

        var inheritedUserWrite = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(
            WindowsInstallationPolicy.BuiltinAdministratorsSid,
            isReparsePoint: false,
            [new DirectoryAccessEntry("S-1-5-32-545", IsAllow: true, AccessMask: 0x40000000u, IsInheritOnly: true)]);
        Assert.False(inheritedUserWrite.IsSuccess);
        Assert.Equal("INSTALL_DIR_WRITABLE_BY_NON_ADMIN", inheritedUserWrite.ErrorCode);

        var effectiveCreatorOwner = WindowsInstallationPolicy.ValidateProtectedInstallDirectory(
            WindowsInstallationPolicy.BuiltinAdministratorsSid,
            isReparsePoint: false,
            [new DirectoryAccessEntry(WindowsInstallationPolicy.CreatorOwnerSid, IsAllow: true, AccessMask: 0x10000000u, IsInheritOnly: false)]);
        Assert.False(effectiveCreatorOwner.IsSuccess);
        Assert.Equal("INSTALL_DIR_WRITABLE_BY_NON_ADMIN", effectiveCreatorOwner.ErrorCode);
    }

    [Fact]
    public void ArtifactHashValidation_EnforcesExactSha256HexDigest()
    {
        string digest = new string('a', 64);
        Assert.True(WindowsInstallationPolicy.ValidateArtifactHash("devnode.exe", digest, digest.ToUpperInvariant()).IsSuccess);

        var mismatch = WindowsInstallationPolicy.ValidateArtifactHash("devnode.exe", digest, new string('b', 64));
        Assert.False(mismatch.IsSuccess);
        Assert.Equal("ARTIFACT_HASH_MISMATCH", mismatch.ErrorCode);

        var invalid = WindowsInstallationPolicy.ValidateArtifactHash("devnode.exe", "not-a-hash", digest);
        Assert.False(invalid.IsSuccess);
        Assert.Equal("ARTIFACT_HASH_INVALID", invalid.ErrorCode);
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public void NativeDeviceEnumeration_CompletesWithoutInstallingAnything()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            return;
        }

        _ = WindowsInstallation.HubExists();
        _ = WindowsInstallation.HubExists(requireStarted: true);
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public void ProtectedDirectoryValidation_AcceptsSystemProgramFiles()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            return;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        WindowsInstallation.ValidateProtectedDirectory(programFiles);
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public void MachineStateHardening_RejectsRegularFileAtDirectoryPath()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            return;
        }

        string tempFile = Path.Combine(Path.GetTempPath(), "etherbus-test-" + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(tempFile, "not-a-directory");
        try
        {
            Assert.Throws<IOException>(() =>
            {
                if (OperatingSystem.IsWindowsVersionAtLeast(6))
                {
                    WindowsInstallation.SecureMachineStateDirectory(tempFile);
                }
            });
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
