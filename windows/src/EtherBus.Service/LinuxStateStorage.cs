using System.Security.Cryptography;
using System.Text;

namespace EtherBus.Service;

internal static class LinuxStateStorage
{
    private static readonly string[] MigratedFileNames = ["state.json", "gamepad.key"];

    internal static string ResolveDirectory(bool isRoot)
    {
        string? stateDirectory = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(stateDirectory))
        {
            if (!Path.IsPathFullyQualified(stateDirectory) || stateDirectory.Contains(Path.PathSeparator))
            {
                throw new IOException("STATE_DIRECTORY must name one absolute directory.");
            }

            return stateDirectory;
        }
        if (isRoot)
        {
            return "/var/lib/etherbus";
        }

        return Path.Combine(ResolveXdgBase("XDG_STATE_HOME", ".local", "state"), "etherbus");
    }

    internal static string ResolveLegacyDirectory(bool isRoot) => isRoot
        ? "/etc/etherbus"
        : Path.Combine(ResolveXdgBase("XDG_CONFIG_HOME", ".config"), "etherbus");

    private static string ResolveXdgBase(string variable, params string[] fallback)
    {
        string? configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
        {
            return configured;
        }

        return Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), .. fallback]);
    }

    internal static void PrepareDirectory(string sourceDirectory, string destinationDirectory) =>
        PrepareDirectory(sourceDirectory, destinationDirectory, setLegacySourceMode: null);

    internal static void PrepareDirectory(
        string sourceDirectory,
        string destinationDirectory,
        Action<string, UnixFileMode>? setLegacySourceMode)
    {
        PrivateStateFile.CreateDirectory(destinationDirectory);
        if (Path.GetFullPath(sourceDirectory) == Path.GetFullPath(destinationDirectory))
        {
            return;
        }

        string marker = Path.Combine(destinationDirectory, "migration-v1.complete");
        using var migrationLock = PrivateStateFile.Open(Path.Combine(destinationDirectory, "migration.lock"), FileMode.OpenOrCreate);
        if (File.Exists(marker))
        {
            VerifyCompletedMigration(sourceDirectory, destinationDirectory, marker);
            return;
        }

        var sources = MigratedFileNames
            .Select(name => (Name: name, SourcePath: Path.Combine(sourceDirectory, name)))
            .Where(item => File.Exists(item.SourcePath))
            .Select(item =>
            {
                byte[] bytes = File.ReadAllBytes(item.SourcePath);
                return (item.Name, item.SourcePath, Bytes: bytes, Sha256: ComputeSha256Hex(bytes));
            })
            .ToArray();
        if (sources.Length == 0)
        {
            return;
        }

        foreach (var (name, _, bytes, _) in sources)
        {
            string target = Path.Combine(destinationDirectory, name);
            if (File.Exists(target) && !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(target)))
            {
                throw new IOException($"Conflicting EtherBus migration file '{name}'; no existing files were replaced.");
            }
        }
        foreach (var (name, sourcePath, bytes, _) in sources)
        {
            string target = Path.Combine(destinationDirectory, name);
            if (!File.Exists(target))
            {
                PrivateStateFile.WriteAtomic(target, bytes, overwrite: false);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            TryTightenLegacySourcePermissions(sourcePath, setLegacySourceMode);
        }
        string markerContent = string.Join('\n', sources.Select(s => $"{s.Name}:{s.Sha256}"));
        PrivateStateFile.WriteAtomic(marker, Encoding.UTF8.GetBytes(markerContent), overwrite: false);
    }

    private static void VerifyCompletedMigration(string sourceDirectory, string destinationDirectory, string marker)
    {
        string[] lines = File.ReadAllLines(marker);
        if (lines.Length == 0)
        {
            throw new IOException("Migrated EtherBus state is incomplete; restore it before starting the service.");
        }

        var recorded = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            if (!TryParseMarkerEntry(line, out string name, out string? recordedHash) || !recorded.TryAdd(name, recordedHash))
            {
                throw new IOException("Migrated EtherBus state is incomplete; restore it before starting the service.");
            }

            string destinationPath = Path.Combine(destinationDirectory, name);
            if (!File.Exists(destinationPath))
            {
                throw new IOException("Migrated EtherBus state is incomplete; restore it before starting the service.");
            }

            string sourcePath = Path.Combine(sourceDirectory, name);
            if (recordedHash is not null && File.Exists(sourcePath))
            {
                string sourceHash = ComputeSha256Hex(File.ReadAllBytes(sourcePath));
                if (!string.Equals(sourceHash, recordedHash, StringComparison.OrdinalIgnoreCase))
                {
                    string destinationHash = ComputeSha256Hex(File.ReadAllBytes(destinationPath));
                    if (!string.Equals(sourceHash, destinationHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException(
                            $"Legacy EtherBus state file '{sourcePath}' changed after migration and differs from '{destinationPath}'; reconcile both directories before starting the service.");
                    }
                }
            }
        }

        foreach (string name in MigratedFileNames)
        {
            if (recorded.ContainsKey(name))
            {
                continue;
            }

            string sourcePath = Path.Combine(sourceDirectory, name);
            if (!File.Exists(sourcePath))
            {
                continue;
            }

            string destinationPath = Path.Combine(destinationDirectory, name);
            if (!File.Exists(destinationPath) ||
                !string.Equals(
                    ComputeSha256Hex(File.ReadAllBytes(sourcePath)),
                    ComputeSha256Hex(File.ReadAllBytes(destinationPath)),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"Legacy EtherBus state file '{sourcePath}' appeared after migration; reconcile '{sourceDirectory}' and '{destinationDirectory}' before starting the service.");
            }
        }
    }

    private static bool TryParseMarkerEntry(string line, out string name, out string? recordedHash)
    {
        int separator = line.IndexOf(':');
        if (separator < 0)
        {
            name = line;
            recordedHash = null;
            return IsMigratedFileName(name);
        }

        name = line[..separator];
        string hash = line[(separator + 1)..];
        if (!IsMigratedFileName(name) || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
        {
            recordedHash = null;
            return false;
        }

        recordedHash = hash;
        return true;
    }

    private static bool IsMigratedFileName(string name) => name is "state.json" or "gamepad.key";

    private static string ComputeSha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void TryTightenLegacySourcePermissions(string sourcePath, Action<string, UnixFileMode>? setLegacySourceMode)
    {
        const UnixFileMode privateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (setLegacySourceMode is null)
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            if (File.GetUnixFileMode(sourcePath) == privateFileMode)
            {
                return;
            }
        }

        try
        {
            if (setLegacySourceMode is not null)
            {
                setLegacySourceMode(sourcePath, privateFileMode);
            }
            else if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(sourcePath, privateFileMode);
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore when the legacy source cannot be chmodded by this account (for example, a read-only mount).
        }
        catch (IOException ex) when (IsReadOnlyFileSystemError(ex))
        {
            // Ignore when the legacy source resides on a read-only filesystem (for example, a Docker :ro bind mount).
        }
    }

    private static bool IsReadOnlyFileSystemError(IOException ex) =>
        ex.HResult is 30 or 95 or unchecked((int)0x80070013) ||
        ex.Message.Contains("read-only", StringComparison.OrdinalIgnoreCase);
}
