using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using EtherBus.Core;
using EtherBus.Service;
using Xunit;

namespace EtherBus.Tests;

public sealed class ProtectedDirectoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "etherbus-protdir-" + Guid.NewGuid().ToString("N"));

    public ProtectedDirectoryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (string entry in Directory.EnumerateDirectories(_root))
            {
                if ((new DirectoryInfo(entry).Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(entry);
                }
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows6.0")]
    public void Secure_RejectsJunctionWithoutChangingTheTarget()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            return;
        }

        string target = Path.Combine(_root, "target");
        string junction = Path.Combine(_root, "EtherBus");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "x");
        CreateJunction(junction, target);
        string before = Sddl(target);

        var ex = Assert.Throws<IOException>(() => Secure(junction));

        Assert.Contains("reparse point", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, Sddl(target));
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
    }

    [Fact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows6.0")]
    public void Secure_RejectsSymbolicLinkWhenTheCallerMayCreateOne()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            return;
        }

        string target = Path.Combine(_root, "target");
        string link = Path.Combine(_root, "EtherBusLink");
        Directory.CreateDirectory(target);
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;
        }

        string before = Sddl(target);

        Assert.Throws<IOException>(() => Secure(link));

        Assert.Equal(before, Sddl(target));
    }

    [Fact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows6.0")]
    public void Secure_RejectsRegularFilePath()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            return;
        }

        string file = Path.Combine(_root, "file.tmp");
        File.WriteAllText(file, "x");

        Assert.Throws<IOException>(() => Secure(file));
    }

    [SupportedOSPlatform("windows6.0")]
    private static void Secure(string path) =>
        ProtectedDirectory.Secure(path, WindowsInstallationPolicy.ProtectedDataDirectorySddl);

    [SupportedOSPlatform("windows")]
    private static string Sddl(string path) =>
        new DirectoryInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);

    private static void CreateJunction(string junction, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
