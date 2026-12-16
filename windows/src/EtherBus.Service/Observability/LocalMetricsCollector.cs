using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using EtherBus.Core;

namespace EtherBus.Service.Observability;

/// <summary>
/// Eager, lock-free in-process MeterListener subscribed strictly to "EtherBus.Service".
/// Uses stack-allocated SeriesKey lookups and Interlocked slot updates so high-rate 1000 Hz
/// UDP measurements incur zero per-packet heap allocations or snapshot lock contention.
/// </summary>
public sealed class LocalMetricsCollector : IDisposable
{
    private readonly MeterListener _listener;
    private readonly TimeProvider _clock;
    private readonly long _startedAt;
    private readonly ConcurrentDictionary<SeriesKey, MetricSlot> _slots = new();
    private int _seriesCount;
    private int _truncated;

    private readonly struct SeriesKey(
        string instrumentName,
        string? tag0Key,
        string? tag0Val,
        string? tag1Key,
        string? tag1Val) : IEquatable<SeriesKey>
    {
        public readonly string InstrumentName = instrumentName;
        public readonly string? Tag0Key = tag0Key;
        public readonly string? Tag0Val = tag0Val;
        public readonly string? Tag1Key = tag1Key;
        public readonly string? Tag1Val = tag1Val;

        public bool Equals(SeriesKey other) =>
            string.Equals(InstrumentName, other.InstrumentName, StringComparison.Ordinal) &&
            string.Equals(Tag0Key, other.Tag0Key, StringComparison.Ordinal) &&
            string.Equals(Tag0Val, other.Tag0Val, StringComparison.Ordinal) &&
            string.Equals(Tag1Key, other.Tag1Key, StringComparison.Ordinal) &&
            string.Equals(Tag1Val, other.Tag1Val, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is SeriesKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(InstrumentName, Tag0Key, Tag0Val, Tag1Key, Tag1Val);
    }

    private enum SlotKind
    {
        Counter,
        Gauge,
        Histogram
    }

    private sealed class MetricSlot
    {
        public required SlotKind Kind { get; init; }
        public required string Name { get; init; }
        public required string Unit { get; init; }
        public required IReadOnlyDictionary<string, string> Tags { get; init; }

        public long CounterValue;
        public long GaugeBits;

        public long HistogramCount;
        public long HistogramSumBits;
        public long HistogramMinBits = BitConverter.DoubleToInt64Bits(double.PositiveInfinity);
        public long HistogramMaxBits = BitConverter.DoubleToInt64Bits(double.NegativeInfinity);
        public long[]? BucketCounts;
    }

    public LocalMetricsCollector(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _startedAt = _clock.GetTimestamp();

        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, TelemetryConstants.MeterName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };

        _listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _listener.SetMeasurementEventCallback<int>(OnIntMeasurement);
        _listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _listener.Start();
    }

    public LocalMetricsSnapshot CaptureSnapshot(bool otlpExportActive)
    {
        // Invoke observable gauge callbacks outside any collector lock.
        _listener.RecordObservableInstruments();

        var counters = new List<MetricCounterEntry>();
        var gauges = new List<MetricGaugeEntry>();
        var histograms = new List<MetricHistogramEntry>();

        foreach (var slot in _slots.Values)
        {
            switch (slot.Kind)
            {
                case SlotKind.Counter:
                    counters.Add(new MetricCounterEntry(
                        slot.Name,
                        slot.Unit,
                        slot.Tags,
                        Volatile.Read(ref slot.CounterValue)));
                    break;
                case SlotKind.Gauge:
                    gauges.Add(new MetricGaugeEntry(
                        slot.Name,
                        slot.Unit,
                        slot.Tags,
                        BitConverter.Int64BitsToDouble(Volatile.Read(ref slot.GaugeBits))));
                    break;
                case SlotKind.Histogram:
                    long count = Volatile.Read(ref slot.HistogramCount);
                    double sum = BitConverter.Int64BitsToDouble(Volatile.Read(ref slot.HistogramSumBits));
                    double rawMin = BitConverter.Int64BitsToDouble(Volatile.Read(ref slot.HistogramMinBits));
                    double rawMax = BitConverter.Int64BitsToDouble(Volatile.Read(ref slot.HistogramMaxBits));
                    double min = count > 0 && double.IsFinite(rawMin) ? rawMin : 0.0;
                    double max = count > 0 && double.IsFinite(rawMax) ? rawMax : 0.0;
                    long[] srcBuckets = slot.BucketCounts!;
                    long[] bucketCopy = new long[srcBuckets.Length];
                    for (int i = 0; i < srcBuckets.Length; i++)
                    {
                        bucketCopy[i] = Volatile.Read(ref srcBuckets[i]);
                    }
                    histograms.Add(new MetricHistogramEntry(
                        slot.Name,
                        slot.Unit,
                        slot.Tags,
                        count,
                        double.IsFinite(sum) ? sum : 0.0,
                        min,
                        max,
                        TelemetryConstants.DefaultHistogramBucketsMs,
                        bucketCopy));
                    break;
            }
        }

        counters.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
        gauges.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
        histograms.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));

        long uptimeSeconds = Math.Max(0, (long)_clock.GetElapsedTime(_startedAt).TotalSeconds);
        return new LocalMetricsSnapshot(
            CapturedAtUtc: _clock.GetUtcNow(),
            UptimeSeconds: uptimeSeconds,
            OtlpExportActive: otlpExportActive,
            Truncated: Volatile.Read(ref _truncated) != 0,
            Counters: counters,
            Gauges: gauges,
            Histograms: histograms);
    }

    private void OnLongMeasurement(
        Instrument instrument,
        long measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var slot = GetOrCreateSlot(instrument, SlotKind.Counter, tags);
        if (slot is not null)
        {
            Interlocked.Add(ref slot.CounterValue, measurement);
        }
    }

    private void OnIntMeasurement(
        Instrument instrument,
        int measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var slot = GetOrCreateSlot(instrument, SlotKind.Gauge, tags);
        if (slot is not null)
        {
            Volatile.Write(ref slot.GaugeBits, BitConverter.DoubleToInt64Bits(measurement));
        }
    }

    private void OnDoubleMeasurement(
        Instrument instrument,
        double measurement,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state)
    {
        var kind = instrument is Histogram<double> ? SlotKind.Histogram : SlotKind.Gauge;
        var slot = GetOrCreateSlot(instrument, kind, tags);
        if (slot is null)
        {
            return;
        }

        if (kind == SlotKind.Gauge)
        {
            Volatile.Write(ref slot.GaugeBits, BitConverter.DoubleToInt64Bits(measurement));
            return;
        }

        AtomicMinDouble(ref slot.HistogramMinBits, measurement);
        AtomicMaxDouble(ref slot.HistogramMaxBits, measurement);
        AtomicAddDouble(ref slot.HistogramSumBits, measurement);

        double[] bounds = TelemetryConstants.DefaultHistogramBucketsMs;
        int bucketIdx = bounds.Length;
        for (int i = 0; i < bounds.Length; i++)
        {
            if (measurement <= bounds[i])
            {
                bucketIdx = i;
                break;
            }
        }
        Interlocked.Increment(ref slot.BucketCounts![bucketIdx]);
        // Publish count last so concurrent readers seeing count > 0 always observe finite min/max/sum.
        Interlocked.Increment(ref slot.HistogramCount);
    }

    private MetricSlot? GetOrCreateSlot(
        Instrument instrument,
        SlotKind kind,
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        SeriesKey key = BuildKey(instrument.Name, tags);
        if (_slots.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (Volatile.Read(ref _seriesCount) >= TelemetryConstants.MaxLocalMetricsSeries)
        {
            Volatile.Write(ref _truncated, 1);
            return null;
        }

        var tagMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (key.Tag0Key is not null && key.Tag0Val is not null)
        {
            tagMap[key.Tag0Key] = key.Tag0Val;
        }
        if (key.Tag1Key is not null && key.Tag1Val is not null)
        {
            tagMap[key.Tag1Key] = key.Tag1Val;
        }

        var created = new MetricSlot
        {
            Kind = kind,
            Name = instrument.Name,
            Unit = instrument.Unit ?? string.Empty,
            Tags = tagMap,
            BucketCounts = kind == SlotKind.Histogram
                ? new long[TelemetryConstants.DefaultHistogramBucketsMs.Length + 1]
                : null
        };

        if (_slots.TryAdd(key, created))
        {
            int nextCount = Interlocked.Increment(ref _seriesCount);
            if (nextCount > TelemetryConstants.MaxLocalMetricsSeries)
            {
                _slots.TryRemove(key, out _);
                Interlocked.Decrement(ref _seriesCount);
                Volatile.Write(ref _truncated, 1);
                return null;
            }
            return created;
        }

        return _slots.TryGetValue(key, out var raceWinner) ? raceWinner : null;
    }

    private static SeriesKey BuildKey(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string? k0 = null;
        string? v0 = null;
        string? k1 = null;
        string? v1 = null;

        if (tags.Length >= 1)
        {
            k0 = tags[0].Key;
            v0 = tags[0].Value as string ?? tags[0].Value?.ToString();
        }
        if (tags.Length >= 2)
        {
            k1 = tags[1].Key;
            v1 = tags[1].Value as string ?? tags[1].Value?.ToString();
        }

        return new SeriesKey(name, k0, v0, k1, v1);
    }

    private static void AtomicAddDouble(ref long locationBits, double delta)
    {
        long current = Volatile.Read(ref locationBits);
        while (true)
        {
            double updated = BitConverter.Int64BitsToDouble(current) + delta;
            long desired = BitConverter.DoubleToInt64Bits(updated);
            long observed = Interlocked.CompareExchange(ref locationBits, desired, current);
            if (observed == current)
            {
                return;
            }
            current = observed;
        }
    }

    private static void AtomicMinDouble(ref long locationBits, double candidate)
    {
        long current = Volatile.Read(ref locationBits);
        while (candidate < BitConverter.Int64BitsToDouble(current))
        {
            long desired = BitConverter.DoubleToInt64Bits(candidate);
            long observed = Interlocked.CompareExchange(ref locationBits, desired, current);
            if (observed == current)
            {
                return;
            }
            current = observed;
        }
    }

    private static void AtomicMaxDouble(ref long locationBits, double candidate)
    {
        long current = Volatile.Read(ref locationBits);
        while (candidate > BitConverter.Int64BitsToDouble(current))
        {
            long desired = BitConverter.DoubleToInt64Bits(candidate);
            long observed = Interlocked.CompareExchange(ref locationBits, desired, current);
            if (observed == current)
            {
                return;
            }
            current = observed;
        }
    }

    public void Dispose() => _listener.Dispose();
}
