namespace EtherBus.Core;

public readonly record struct RumbleLevels(byte LargeMotor, byte SmallMotor);

/// <summary>
/// Pure functional force-feedback effect scheduler for Linux /dev/uinput EV_FF (FF_RUMBLE) slots.
/// Tracks uploaded effects, replay length/delay/repeat timing, concurrent max aggregation,
/// and periodic watchdog refreshes for sustained non-zero rumble.
/// </summary>
public sealed class UinputForceFeedbackState
{
    public const ushort FfRumbleType = 0x50;
    public static readonly TimeSpan SustainedRefreshInterval = TimeSpan.FromMilliseconds(250);

    private readonly record struct UploadedEffect(
        byte LargeMotor,
        byte SmallMotor,
        ushort LengthMs,
        ushort DelayMs);

    private readonly record struct PlaybackWindow(
        TimeSpan ActiveFrom,
        TimeSpan? ExpiresAt);

    private readonly Dictionary<int, UploadedEffect> _effects = new();
    private readonly Dictionary<int, PlaybackWindow> _playing = new();
    private RumbleLevels _lastEmitted;
    private TimeSpan? _lastEmitAt;

    public int EffectCount => _effects.Count;

    public static byte ScaleMagnitude(ushort magnitude) => (byte)(magnitude >> 8);

    /// <summary>
    /// Stores or updates an uploaded FF_RUMBLE effect. Returns a new rumble level if the effect
    /// is currently active at <paramref name="now"/> and the aggregate output changed.
    /// </summary>
    public RumbleLevels? UploadEffect(
        int effectId,
        ushort effectType,
        ushort strongMagnitude,
        ushort weakMagnitude,
        ushort lengthMs = 0,
        ushort delayMs = 0,
        TimeSpan now = default)
    {
        if (effectType != FfRumbleType)
        {
            return null;
        }

        _effects[effectId] = new UploadedEffect(
            ScaleMagnitude(strongMagnitude),
            ScaleMagnitude(weakMagnitude),
            lengthMs,
            delayMs);

        if (!_playing.ContainsKey(effectId))
        {
            return null;
        }

        return Evaluate(now, allowRefresh: false);
    }

    /// <summary>
    /// Erases a stored effect. If it was playing, recomputes active rumble and emits the new level
    /// (or 0,0 when no other active effects remain).
    /// </summary>
    public RumbleLevels? EraseEffect(int effectId, TimeSpan now = default)
    {
        _effects.Remove(effectId);
        if (!_playing.Remove(effectId))
        {
            return null;
        }

        return Evaluate(now, allowRefresh: false);
    }

    /// <summary>
    /// Handles an EV_FF play/stop event (value &gt; 0 starts playback for that repeat count;
    /// value == 0 stops it).
    /// </summary>
    public RumbleLevels? HandlePlay(int effectId, int repeatCount, TimeSpan now = default)
    {
        if (repeatCount > 0)
        {
            if (!_effects.TryGetValue(effectId, out var eff))
            {
                return null;
            }

            var startAt = now + TimeSpan.FromMilliseconds(eff.DelayMs);
            TimeSpan? expiresAt = eff.LengthMs == 0
                ? null
                : startAt + TimeSpan.FromMilliseconds((long)eff.LengthMs * repeatCount);
            _playing[effectId] = new PlaybackWindow(startAt, expiresAt);
        }
        else
        {
            _playing.Remove(effectId);
        }

        return Evaluate(now, allowRefresh: false);
    }

    /// <summary>
    /// Advances monotonic time: activates delayed effects, expires completed effects,
    /// and periodically refreshes sustained non-zero rumble before remote motor watchdogs expire.
    /// </summary>
    public RumbleLevels? Tick(TimeSpan now) => Evaluate(now, allowRefresh: true);

    /// <summary>
    /// Computes the poll timeout (1..maxWaitMs) until the next delayed activation, finite effect
    /// expiration, or sustained watchdog refresh.
    /// </summary>
    public int GetNextPollTimeoutMs(TimeSpan now, int maxWaitMs = 50)
    {
        int minDelayMs = maxWaitMs;
        bool hasActiveNonZero = false;

        foreach (var (id, window) in _playing)
        {
            if (now < window.ActiveFrom)
            {
                int ms = (int)Math.Ceiling((window.ActiveFrom - now).TotalMilliseconds);
                if (ms < minDelayMs)
                {
                    minDelayMs = ms;
                }

                continue;
            }

            if (window.ExpiresAt is { } end)
            {
                int ms = (int)Math.Ceiling((end - now).TotalMilliseconds);
                if (ms < minDelayMs)
                {
                    minDelayMs = ms;
                }
            }

            if (_effects.TryGetValue(id, out var eff) && (eff.LargeMotor > 0 || eff.SmallMotor > 0))
            {
                hasActiveNonZero = true;
            }
        }

        if (hasActiveNonZero && _lastEmitAt is { } last)
        {
            var refreshAt = last + SustainedRefreshInterval;
            int ms = (int)Math.Ceiling((refreshAt - now).TotalMilliseconds);
            if (ms < minDelayMs)
            {
                minDelayMs = ms;
            }
        }

        return Math.Clamp(minDelayMs, 1, maxWaitMs);
    }

    public void Reset()
    {
        _effects.Clear();
        _playing.Clear();
        _lastEmitted = default;
        _lastEmitAt = null;
    }

    private RumbleLevels? Evaluate(TimeSpan now, bool allowRefresh)
    {
        List<int>? expired = null;
        byte maxLarge = 0;
        byte maxSmall = 0;

        foreach (var (id, window) in _playing)
        {
            if (window.ExpiresAt is { } end && now >= end)
            {
                (expired ??= []).Add(id);
                continue;
            }

            if (now < window.ActiveFrom)
            {
                continue;
            }

            if (_effects.TryGetValue(id, out var eff))
            {
                if (eff.LargeMotor > maxLarge)
                {
                    maxLarge = eff.LargeMotor;
                }

                if (eff.SmallMotor > maxSmall)
                {
                    maxSmall = eff.SmallMotor;
                }
            }
        }

        if (expired is not null)
        {
            foreach (int id in expired)
            {
                _playing.Remove(id);
            }
        }

        var next = new RumbleLevels(maxLarge, maxSmall);
        if (next != _lastEmitted)
        {
            _lastEmitted = next;
            _lastEmitAt = now;
            return next;
        }

        if (allowRefresh &&
            (next.LargeMotor > 0 || next.SmallMotor > 0) &&
            (_lastEmitAt is null || now - _lastEmitAt.Value >= SustainedRefreshInterval))
        {
            _lastEmitAt = now;
            return next;
        }

        return null;
    }
}
