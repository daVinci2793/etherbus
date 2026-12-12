using System.Text;

namespace EtherBus.Service;

internal static class LinuxStateStorage
{
    internal static string ResolveDirectory(bool isRoot)
    {
        var stateDirectory = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(stateDirectory))
        {
            if (!Path.IsPathFullyQualified(stateDirectory) || stateDirectory.Contains(Path.PathSeparator))
                throw new IOException("STATE_DIRECTORY must name one absolute directory.");
            return stateDirectory;
        }
        if (isRoot)
            return "/var/lib/etherbus";

        return Path.Combine(ResolveXdgBase("XDG_STATE_HOME", ".local", "state"), "etherbus");
    }

    internal static string ResolveLegacyDirectory(bool isRoot) => isRoot
        ? "/etc/etherbus"
        : Path.Combine(ResolveXdgBase("XDG_CONFIG_HOME", ".config"), "etherbus");

    private static string ResolveXdgBase(string variable, params string[] fallback)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
            return configured;
        return Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), .. fallback]);
    }

    internal static void PrepareDirectory(string sourceDirectory, string destinationDirectory)
    {
        PrivateStateFile.CreateDirectory(destinationDirectory);
        if (Path.GetFullPath(sourceDirectory) == Path.GetFullPath(destinationDirectory))
            return;

        string marker = Path.Combine(destinationDirectory, "migration-v1.complete");
        using var migrationLock = PrivateStateFile.Open(Path.Combine(destinationDirectory, "migration.lock"), FileMode.OpenOrCreate);
        if (File.Exists(marker))
        {
            var migratedFiles = File.ReadAllLines(marker);
            if (migratedFiles.Length == 0 || migratedFiles.Any(name =>
                name is not ("state.json" or "gamepad.key") || !File.Exists(Path.Combine(destinationDirectory, name))))
                throw new IOException("Migrated EtherBus state is incomplete; restore it before starting the service.");
            return;
        }

        var sources = new[] { "state.json", "gamepad.key" }
            .Where(name => File.Exists(Path.Combine(sourceDirectory, name)))
            .Select(name => (Name: name, Bytes: File.ReadAllBytes(Path.Combine(sourceDirectory, name))))
            .ToArray();
        if (sources.Length == 0)
            return;

        foreach (var (name, bytes) in sources)
        {
            string target = Path.Combine(destinationDirectory, name);
            if (File.Exists(target) && !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                throw new IOException($"Conflicting EtherBus migration file '{name}'; no existing files were replaced.");
        }
        foreach (var (name, bytes) in sources)
        {
            string target = Path.Combine(destinationDirectory, name);
            if (!File.Exists(target))
                PrivateStateFile.WriteAtomic(target, bytes, overwrite: false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        PrivateStateFile.WriteAtomic(marker, Encoding.UTF8.GetBytes(string.Join('\n', sources.Select(s => s.Name))), overwrite: false);
    }
}
