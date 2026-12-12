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
    [InlineData(DriverSetupTool.Devnode, 0, "Reboot is required to finish setup.", true, true)]
    [InlineData(DriverSetupTool.Devnode, 1, "", false, false)]
    public void DriverResults_DistinguishStagingRebootAndFailure(
        DriverSetupTool tool, int exitCode, string output, bool success, bool reboot)
    {
        var result = WindowsInstallationPolicy.InterpretDriverResult(tool, exitCode, output, "tool diagnostic");
        Assert.Equal(success, result.IsSuccess);
        if (success) Assert.Equal(reboot, result.Value);
        else Assert.Contains("tool diagnostic", result.ErrorMessage);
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

    [Fact]
    [Trait("Platform", "Windows")]
    public void NativeDeviceEnumeration_CompletesWithoutInstallingAnything()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6)) return;
        _ = WindowsInstallation.HubExists();
        _ = WindowsInstallation.HubExists(requireStarted: true);
    }
}
