namespace EtherBus.Core;

public enum DriverSetupTool { PnpUtil, Devnode }

public static class WindowsInstallationPolicy
{
    public static Result<bool> InterpretDriverResult(DriverSetupTool tool, int exitCode, string output, string error)
    {
        var success = tool switch
        {
            DriverSetupTool.PnpUtil => exitCode is 0 or 259 or 3010,
            DriverSetupTool.Devnode => exitCode == 0,
            _ => false
        };
        if (!success)
            return Result<bool>.Fail("DRIVER_INSTALL_ERROR",
                $"{tool} exited with {exitCode}: {(string.IsNullOrWhiteSpace(error) ? output : error)}");

        // Bundled devnode 0.9.8.1 reports reboot through this message, not its exit code.
        return Result<bool>.Ok(exitCode == 3010 ||
            (tool == DriverSetupTool.Devnode && output.Contains("Reboot is required to finish setup.", StringComparison.Ordinal)));
    }

    public static Result<int> SelectServiceStartType(int? requested, int? existing)
    {
        var value = requested ?? existing ?? 2;
        return value is 2 or 3 or 4
            ? Result<int>.Ok(value)
            : Result<int>.Fail("INVALID_START_TYPE", "Service startup must be automatic, manual, or disabled.");
    }
}
