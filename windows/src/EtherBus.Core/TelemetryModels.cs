using System.Text.Json.Serialization;

namespace EtherBus.Core;

public enum TelemetryExportProtocol
{
    HttpProtobuf,
    Grpc
}

public sealed record LogRuntimeOptions(
    string MinimumLevel = "Information",
    bool UseJsonConsole = false);

public sealed record TelemetryExportConfig(
    bool Enabled = false,
    string? OtlpEndpoint = null,
    TelemetryExportProtocol Protocol = TelemetryExportProtocol.HttpProtobuf,
    string ServiceName = "etherbus-service",
    string? ServiceInstanceId = null,
    double TraceSamplingRatio = 1.0,
    int MetricExportIntervalSeconds = 15,
    int ExportTimeoutSeconds = 2,
    int MaxQueueSize = 2048);

public sealed record TelemetryConfigValidationResult(
    Result<TelemetryExportConfig> Config,
    IReadOnlyList<string> Warnings);

public sealed record MetricCounterEntry(
    string Name,
    string Unit,
    IReadOnlyDictionary<string, string> Tags,
    long Value);

public sealed record MetricGaugeEntry(
    string Name,
    string Unit,
    IReadOnlyDictionary<string, string> Tags,
    double Value);

public sealed record MetricHistogramEntry(
    string Name,
    string Unit,
    IReadOnlyDictionary<string, string> Tags,
    long Count,
    double Sum,
    double Min,
    double Max,
    IReadOnlyList<double> BucketBoundsMs,
    IReadOnlyList<long> BucketCounts);

public sealed record LocalMetricsSnapshot(
    DateTimeOffset CapturedAtUtc,
    long UptimeSeconds,
    bool OtlpExportActive,
    bool Truncated,
    IReadOnlyList<MetricCounterEntry> Counters,
    IReadOnlyList<MetricGaugeEntry> Gauges,
    IReadOnlyList<MetricHistogramEntry> Histograms);

public sealed record RemoteHostMetricsSummary(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("uptimeSeconds")] long UptimeSeconds,
    [property: JsonPropertyName("activeSessions")] int ActiveSessions,
    [property: JsonPropertyName("exportedDevices")] int ExportedDevices,
    [property: JsonPropertyName("gamepadPacketsSent")] long? GamepadPacketsSent = null,
    [property: JsonPropertyName("gamepadPacketsReceived")] long? GamepadPacketsReceived = null,
    [property: JsonPropertyName("rumblePacketsHandled")] long RumblePacketsHandled = 0,
    [property: JsonPropertyName("authRejections")] long AuthRejections = 0,
    [property: JsonPropertyName("usbUrbErrors")] long? UsbUrbErrors = null,
    [property: JsonPropertyName("kernelReclaimErrors")] long? KernelReclaimErrors = null,
    [property: JsonPropertyName("detectedGamepads")] int? DetectedGamepads = null,
    [property: JsonPropertyName("activeGamepadStreams")] int? ActiveGamepadStreams = null);

public static class TelemetryConstants
{
    public const string MeterName = "EtherBus.Service";
    public const string ActivitySourceName = "EtherBus.Service";
    public const string EventSourceName = "EtherBus-Service";
    public const string WindowsEventLogName = "Application";
    public const string WindowsEventLogSourceName = "EtherBusService";
    public const int MaxLocalMetricsSeries = 512;

    public static readonly double[] DefaultHistogramBucketsMs =
    [
        0.5, 1.0, 2.0, 5.0, 10.0, 25.0, 50.0, 100.0, 250.0, 500.0, 1000.0, 5000.0, 15000.0
    ];
}
