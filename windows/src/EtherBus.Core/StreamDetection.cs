namespace EtherBus.Core;

/// <summary>
/// Pure functional detection of active game-streaming sessions (Sunshine, Apollo, Vibepollo, Parsec, Steam Remote Play).
/// Distinguishes live Moonlight/Artemis streams (bound UDP media ports basePort+9..11) from idle background daemons.
/// </summary>
public static class StreamDetection
{
    public const int DefaultGameStreamBasePort = 47989;

    public static int[] ComputeGameStreamUdpPorts(int basePort = DefaultGameStreamBasePort)
    {
        int p = basePort is >= 1024 and <= 65520 ? basePort : DefaultGameStreamBasePort;
        return [p + 9, p + 10, p + 11];
    }

    public static string? DetectActiveStreamingProvider(
        IEnumerable<string> runningProcessNames,
        IEnumerable<int> activeLocalUdpPorts,
        int gameStreamBasePort = DefaultGameStreamBasePort)
    {
        var names = new HashSet<string>(
            runningProcessNames.Select(n => Path.GetFileNameWithoutExtension(n).Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (names.Contains("streaming_client"))
        {
            return "steam_remote_play";
        }

        string? daemon = null;
        if (names.Contains("vibepollo") || names.Contains("vibepollosvc"))
        {
            daemon = "vibepollo";
        }
        else if (names.Contains("apollo") || names.Contains("apollosvc"))
        {
            daemon = "apollo";
        }
        else if (names.Contains("vibeshine"))
        {
            daemon = "vibeshine";
        }
        else if (names.Contains("sunshine") || names.Contains("sunshinesvc"))
        {
            daemon = "sunshine";
        }

        var udpSet = activeLocalUdpPorts as HashSet<int> ?? [.. activeLocalUdpPorts];
        int matchedPorts = ComputeGameStreamUdpPorts(gameStreamBasePort).Count(udpSet.Contains);

        if (daemon is not null && matchedPorts >= 1)
        {
            return daemon;
        }

        if (daemon is null && matchedPorts >= 2)
        {
            return "sunshine";
        }

        if (names.Contains("parsec"))
        {
            return "parsec";
        }

        return null;
    }
}
