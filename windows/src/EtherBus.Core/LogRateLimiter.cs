namespace EtherBus.Core;

/// <summary>
/// Pure deterministic error-storm rate limiter (clock-injected in monotonic milliseconds).
/// Keeps high-frequency error paths (such as 1000 Hz malformed UDP gamepad frames) from flooding
/// OS logs while reporting exact suppressed counts on the next permitted log emission.
/// </summary>
public sealed class LogRateLimiter
{
    public const int DefaultMaxKeys = 64;
    public const long DefaultWindowMs = 5_000;

    private readonly Lock _gate = new();
    private readonly int _maxKeys;
    private readonly long _windowMs;
    private readonly Dictionary<string, Entry> _entries;

    private sealed class Entry
    {
        public long LastEmittedMs;
        public long SuppressedSinceLast;
        public long LastTouchedMs;
    }

    public LogRateLimiter(long windowMs = DefaultWindowMs, int maxKeys = DefaultMaxKeys)
    {
        if (windowMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowMs), "Window duration must be positive.");
        }
        if (maxKeys <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeys), "Maximum tracked key count must be positive.");
        }

        _windowMs = windowMs;
        _maxKeys = maxKeys;
        _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
    }

    public bool TryAcquire(string key, long nowMonotonicMs, out long suppressedSinceLast)
    {
        string normalizedKey = string.IsNullOrWhiteSpace(key) ? "default" : key;

        lock (_gate)
        {
            if (_entries.TryGetValue(normalizedKey, out var entry))
            {
                entry.LastTouchedMs = nowMonotonicMs;
                long elapsed = nowMonotonicMs - entry.LastEmittedMs;
                if (elapsed >= _windowMs)
                {
                    suppressedSinceLast = entry.SuppressedSinceLast;
                    entry.SuppressedSinceLast = 0;
                    entry.LastEmittedMs = nowMonotonicMs;
                    return true;
                }

                entry.SuppressedSinceLast++;
                suppressedSinceLast = 0;
                return false;
            }

            if (_entries.Count >= _maxKeys)
            {
                EvictOldestLocked();
            }

            _entries[normalizedKey] = new Entry
            {
                LastEmittedMs = nowMonotonicMs,
                SuppressedSinceLast = 0,
                LastTouchedMs = nowMonotonicMs
            };

            suppressedSinceLast = 0;
            return true;
        }
    }

    private void EvictOldestLocked()
    {
        string? oldestKey = null;
        long oldestTick = long.MaxValue;
        foreach (var pair in _entries)
        {
            if (pair.Value.LastTouchedMs < oldestTick)
            {
                oldestTick = pair.Value.LastTouchedMs;
                oldestKey = pair.Key;
            }
        }

        if (oldestKey is not null)
        {
            _entries.Remove(oldestKey);
        }
    }
}
