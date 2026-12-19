namespace EtherBus.Service.Gamepads;

/// <summary>
/// Thread-safe 30 Hz rumble rate-limiter. Motor stops are sent immediately; non-zero updates
/// inside the interval are coalesced so the latest requested level is sent when it elapses.
/// </summary>
public sealed class RumbleRateLimiter(int maxHz = 30)
{
    private readonly TimeSpan _minInterval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(maxHz, 1, 120));
    private readonly Dictionary<int, TimeSpan> _lastSent = new();
    private readonly Dictionary<int, (byte Large, byte Small)> _pending = new();
    private readonly Lock _gate = new();

    /// <summary>
    /// Returns <see cref="RumbleSubmission.SendNow"/> when the update may be sent immediately.
    /// Otherwise the update becomes the slot's pending level; <see cref="RumbleSubmission.FlushAfter"/>
    /// is set only when the caller must schedule a flush for a newly pending slot.
    /// </summary>
    public RumbleSubmission Submit(int slotIndex, byte largeMotor, byte smallMotor, TimeSpan elapsed)
    {
        lock (_gate)
        {
            if ((largeMotor != 0 || smallMotor != 0) &&
                _lastSent.TryGetValue(slotIndex, out var prev) && elapsed - prev < _minInterval)
            {
                bool flushNeeded = !_pending.ContainsKey(slotIndex);
                _pending[slotIndex] = (largeMotor, smallMotor);
                return new(false, flushNeeded ? _minInterval - (elapsed - prev) : null);
            }

            _pending.Remove(slotIndex);
            _lastSent[slotIndex] = elapsed;
            return new(true, null);
        }
    }

    /// <summary>Takes the slot's pending level once its interval has elapsed.</summary>
    public RumbleFlush TakeDue(int slotIndex, TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(slotIndex, out var pending))
            {
                return new(false, false, default);
            }

            if (_lastSent.TryGetValue(slotIndex, out var prev) && elapsed - prev < _minInterval)
            {
                return new(true, false, default);
            }

            _pending.Remove(slotIndex);
            _lastSent[slotIndex] = elapsed;
            return new(true, true, pending);
        }
    }

    /// <summary>
    /// Evaluates whether a slot has a pending rumble frame ready to send or returns the exact
    /// remaining delay until the rate-limit interval elapses.
    /// </summary>
    internal bool TryTakeDueOrGetDelay(
        int slotIndex,
        TimeSpan elapsed,
        out (byte Large, byte Small) level,
        out TimeSpan remainingDelay)
    {
        lock (_gate)
        {
            level = default;
            remainingDelay = TimeSpan.Zero;
            if (!_pending.TryGetValue(slotIndex, out var pending))
            {
                return false;
            }

            if (_lastSent.TryGetValue(slotIndex, out var prev))
            {
                var sincePrev = elapsed - prev;
                if (sincePrev < _minInterval)
                {
                    remainingDelay = _minInterval - sincePrev;
                    return true;
                }
            }

            _pending.Remove(slotIndex);
            _lastSent[slotIndex] = elapsed;
            level = pending;
            return true;
        }
    }

    public void Cancel(int slotIndex)
    {
        lock (_gate)
        {
            _pending.Remove(slotIndex);
        }
    }
}

public readonly record struct RumbleSubmission(bool SendNow, TimeSpan? FlushAfter);

public readonly record struct RumbleFlush(bool Pending, bool Due, (byte Large, byte Small) Level);

/// <summary>
/// Serializes rumble rate-limiting decisions and packet transmission under a single lock so
/// a delayed nonzero flush can never overtake a (0, 0) motor stop, and flushes pending updates
/// using exact remaining-delay calculations until due or canceled.
/// </summary>
internal sealed class RumbleDispatcher(
    TimeProvider clock,
    long startedAt,
    Action<int, byte, byte> sendLocked,
    Action<int, Exception>? onFlushError = null,
    int maxHz = 30,
    Action? onCoalesced = null) : IDisposable
{
    private readonly RumbleRateLimiter _limiter = new(maxHz);
    private readonly TimeProvider _clock = clock;
    private readonly long _startedAt = startedAt;
    private readonly Action<int, byte, byte> _sendLocked = sendLocked;
    private readonly Action<int, Exception>? _onFlushError = onFlushError;
    private readonly Action? _onCoalesced = onCoalesced;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, CancellationTokenSource> _flushCts = new();
    private readonly Dictionary<int, long> _generations = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _disposed;

    public void Submit(int slotIndex, byte largeMotor, byte smallMotor) =>
        _ = SubmitAndAdvanceGeneration(slotIndex, largeMotor, smallMotor);

    public long SubmitAndAdvanceGeneration(int slotIndex, byte largeMotor, byte smallMotor)
    {
        TimeSpan? flushAfter;
        CancellationTokenSource? flushCts;
        bool coalesced;
        long generation;

        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }

            generation = AdvanceGenerationLocked(slotIndex);
            SubmitCoreLocked(slotIndex, largeMotor, smallMotor, out coalesced, out flushAfter, out flushCts);
        }

        CompletePostSubmit(slotIndex, coalesced, flushAfter, flushCts);
        return generation;
    }

    public bool SubmitIfGenerationMatches(int slotIndex, long expectedGeneration, byte largeMotor, byte smallMotor)
    {
        TimeSpan? flushAfter;
        CancellationTokenSource? flushCts;
        bool coalesced;

        lock (_gate)
        {
            if (_disposed || !_generations.TryGetValue(slotIndex, out long current) || current != expectedGeneration)
            {
                return false;
            }

            SubmitCoreLocked(slotIndex, largeMotor, smallMotor, out coalesced, out flushAfter, out flushCts);
        }

        CompletePostSubmit(slotIndex, coalesced, flushAfter, flushCts);
        return true;
    }

    private void SubmitCoreLocked(
        int slotIndex,
        byte largeMotor,
        byte smallMotor,
        out bool coalesced,
        out TimeSpan? flushAfter,
        out CancellationTokenSource? flushCts)
    {
        coalesced = false;
        flushAfter = null;
        flushCts = null;

        var elapsed = _clock.GetElapsedTime(_startedAt);
        var submission = _limiter.Submit(slotIndex, largeMotor, smallMotor, elapsed);
        if (submission.SendNow)
        {
            CancelFlushLocked(slotIndex);
            _sendLocked(slotIndex, largeMotor, smallMotor);
            return;
        }

        coalesced = true;
        if (submission.FlushAfter is { } delay)
        {
            flushAfter = delay;
            flushCts = CreateFlushCtsLocked(slotIndex);
        }
    }

    private void CompletePostSubmit(int slotIndex, bool coalesced, TimeSpan? flushAfter, CancellationTokenSource? flushCts)
    {
        if (coalesced)
        {
            _onCoalesced?.Invoke();
        }

        if (flushAfter is { } initialDelay && flushCts is not null)
        {
            _ = FlushPendingAsync(slotIndex, initialDelay, flushCts);
        }
    }

    private long AdvanceGenerationLocked(int slotIndex)
    {
        long next = _generations.TryGetValue(slotIndex, out long prev) ? prev + 1 : 1;
        _generations[slotIndex] = next;
        return next;
    }

    public void StopAndRunLocked(int slotIndex, Action? afterStopLocked = null)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            AdvanceGenerationLocked(slotIndex);
            CancelFlushLocked(slotIndex);
            _limiter.Cancel(slotIndex);
            _sendLocked(slotIndex, 0, 0);
            afterStopLocked?.Invoke();
        }
    }

    public void RunLocked(Action action)
    {
        lock (_gate)
        {
            action();
        }
    }

    private CancellationTokenSource CreateFlushCtsLocked(int slotIndex)
    {
        CancelFlushLocked(slotIndex);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _flushCts[slotIndex] = cts;
        return cts;
    }

    private void CancelFlushLocked(int slotIndex)
    {
        if (_flushCts.Remove(slotIndex, out var existing))
        {
            existing.Cancel();
        }
    }

    private async Task FlushPendingAsync(int slotIndex, TimeSpan initialDelay, CancellationTokenSource flushCts)
    {
        var ct = flushCts.Token;
        try
        {
            var delay = initialDelay;
            while (!ct.IsCancellationRequested)
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    if (_disposed || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    var elapsed = _clock.GetElapsedTime(_startedAt);
                    if (!_limiter.TryTakeDueOrGetDelay(slotIndex, elapsed, out var level, out var remaining))
                    {
                        return;
                    }

                    if (remaining <= TimeSpan.Zero)
                    {
                        _sendLocked(slotIndex, level.Large, level.Small);
                        return;
                    }

                    delay = remaining < TimeSpan.FromMilliseconds(1)
                        ? TimeSpan.FromMilliseconds(1)
                        : remaining;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Canceled by a newer stop/send or dispatcher disposal.
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (!ct.IsCancellationRequested)
                {
                    _limiter.Cancel(slotIndex);
                }
            }
            _onFlushError?.Invoke(slotIndex, ex);
        }
        finally
        {
            lock (_gate)
            {
                if (_flushCts.TryGetValue(slotIndex, out var current) && ReferenceEquals(current, flushCts))
                {
                    _flushCts.Remove(slotIndex);
                }
            }
            flushCts.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _flushCts.Clear();
        }
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }
}
