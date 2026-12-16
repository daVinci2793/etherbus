using System.Runtime.CompilerServices;
using EtherBus.Core;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace EtherBus.Service.Observability;

public sealed record TelemetryRuntimeState(bool OtlpExportActive);

/// <summary>
/// Strictly opt-in Phase 2 OpenTelemetry OTLP exporter registration.
/// Activation requires an administrator-owned telemetry.json with enabled=true and a validated
/// endpoint; inherited process environment variables (OTEL_EXPORTER_OTLP_*) never enable export
/// on their own and cannot override validated per-signal endpoints.
/// </summary>
public static class OpenTelemetrySetup
{
    public static string GetDefaultConfigPath() => TelemetryConfigLoader.GetDefaultConfigPath();

    public static TelemetryConfigValidationResult LoadValidatedConfig(string? configPath = null, bool isEphemeral = false) =>
        TelemetryConfigLoader.LoadValidatedConfig(configPath, isEphemeral);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool ConfigureOptIn(HostApplicationBuilder builder, TelemetryExportConfig config)
    {
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.OtlpEndpoint))
        {
            return false;
        }

        var protocol = config.Protocol == TelemetryExportProtocol.Grpc
            ? OtlpExportProtocol.Grpc
            : OtlpExportProtocol.HttpProtobuf;

        Uri tracesEndpoint = ResolveSignalEndpoint(config.OtlpEndpoint, protocol, "v1/traces");
        Uri metricsEndpoint = ResolveSignalEndpoint(config.OtlpEndpoint, protocol, "v1/metrics");
        Uri logsEndpoint = ResolveSignalEndpoint(config.OtlpEndpoint, protocol, "v1/logs");
        // Bound per-signal export timeout to <= 1500 ms so worst-case sequential shutdown + disposal of all 3 signals fits inside 5 s.
        int timeoutMs = Math.Min(config.ExportTimeoutSeconds * 1000, 1500);
        int maxBatchSize = Math.Min(512, config.MaxQueueSize);
        string instanceId = config.ServiceInstanceId ?? Environment.MachineName;

        builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: config.ServiceName,
                serviceInstanceId: instanceId))
            .WithTracing(tracing => tracing
                .AddSource(TelemetryConstants.ActivitySourceName)
                .SetSampler(new TraceIdRatioBasedSampler(config.TraceSamplingRatio))
                .AddOtlpExporter(options =>
                {
                    options.Endpoint = tracesEndpoint;
                    options.Protocol = protocol;
                    options.Headers = string.Empty;
                    options.TimeoutMilliseconds = timeoutMs;
                    options.ExportProcessorType = ExportProcessorType.Batch;
                    options.BatchExportProcessorOptions = new BatchExportActivityProcessorOptions
                    {
                        MaxQueueSize = config.MaxQueueSize,
                        MaxExportBatchSize = maxBatchSize,
                        ScheduledDelayMilliseconds = 5000,
                        ExporterTimeoutMilliseconds = timeoutMs
                    };
                }))
            .WithMetrics(metrics => metrics
                .AddMeter(TelemetryConstants.MeterName)
                .AddView(instrument =>
                    string.Equals(instrument.Meter.Name, TelemetryConstants.MeterName, StringComparison.Ordinal) &&
                    instrument.Name.EndsWith(".duration", StringComparison.Ordinal)
                        ? new ExplicitBucketHistogramConfiguration
                        {
                            Boundaries = TelemetryConstants.DefaultHistogramBucketsMs
                        }
                        : null)
                .AddOtlpExporter((options, readerOptions) =>
                {
                    options.Endpoint = metricsEndpoint;
                    options.Protocol = protocol;
                    options.Headers = string.Empty;
                    options.TimeoutMilliseconds = timeoutMs;
                    readerOptions.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = config.MetricExportIntervalSeconds * 1000;
                    readerOptions.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds = timeoutMs;
                }));

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.ParseStateValues = true;
            logging.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(
                serviceName: config.ServiceName,
                serviceInstanceId: instanceId));
            logging.AddProcessor(new RedactingLogRecordProcessor());
            logging.AddOtlpExporter((options, processorOptions) =>
            {
                options.Endpoint = logsEndpoint;
                options.Protocol = protocol;
                options.Headers = string.Empty;
                options.TimeoutMilliseconds = timeoutMs;
                processorOptions.ExportProcessorType = ExportProcessorType.Batch;
                processorOptions.BatchExportProcessorOptions = new BatchExportLogRecordProcessorOptions
                {
                    MaxQueueSize = config.MaxQueueSize,
                    MaxExportBatchSize = maxBatchSize,
                    ScheduledDelayMilliseconds = 5000,
                    ExporterTimeoutMilliseconds = timeoutMs
                };
            });
        });

        builder.Services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = TimeSpan.FromSeconds(5);
        });

        return true;
    }

    internal static Uri ResolveSignalEndpoint(string baseEndpoint, OtlpExportProtocol protocol, string signalSuffix)
    {
        var baseUri = new Uri(baseEndpoint, UriKind.Absolute);
        if (protocol == OtlpExportProtocol.Grpc)
        {
            return baseUri;
        }

        string trimmed = baseUri.AbsoluteUri.TrimEnd('/');
        if (trimmed.EndsWith("/" + signalSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return baseUri;
        }

        return new Uri($"{trimmed}/{signalSuffix}", UriKind.Absolute);
    }

    private sealed class RedactingLogRecordProcessor : BaseProcessor<LogRecord>
    {
        public override void OnEnd(LogRecord data)
        {
            if (!string.IsNullOrEmpty(data.FormattedMessage))
            {
                data.FormattedMessage = TelemetryRedaction.ScrubDiagnosticText(data.FormattedMessage);
            }

            if (data.Attributes is { Count: > 0 } attrs)
            {
                var scrubbed = new List<KeyValuePair<string, object?>>(attrs.Count);
                foreach (var kv in attrs)
                {
                    scrubbed.Add(kv.Value is string s
                        ? new KeyValuePair<string, object?>(kv.Key, TelemetryRedaction.ScrubDiagnosticText(s))
                        : kv);
                }
                data.Attributes = scrubbed;
            }
        }
    }
}
