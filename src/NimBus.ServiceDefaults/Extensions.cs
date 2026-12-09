using System.Globalization;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NimBus.OpenTelemetry;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Aspire service defaults for NimBus hosts and adapters: OpenTelemetry with NimBus instrumentation,
/// health checks and service discovery.
/// </summary>
public static class ServiceDefaultsExtensions
{
    internal const float DefaultAzureMonitorSamplingRatio = 0.2f;

    /// <summary>
    /// Adds OpenTelemetry (with NimBus instrumentation), the default health checks and service
    /// discovery, and makes every <c>IHttpClientFactory</c> client resolve service-discovery names.
    /// </summary>
    /// <remarks>
    /// The standard HTTP resilience handler is not added unless
    /// <see cref="NimBusServiceDefaultsOptions.UseStandardResilienceHandler"/> is set. An adapter's
    /// external-system client should usually leave it off, so that NimBus retry rules are the only
    /// retry layer and each delivery attempt stays within the message lock.
    /// </remarks>
    /// <param name="builder">The host builder.</param>
    /// <param name="configure">Optional configuration of the defaults.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IHostApplicationBuilder AddServiceDefaults(
        this IHostApplicationBuilder builder,
        Action<NimBusServiceDefaultsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new NimBusServiceDefaultsOptions();
        configure?.Invoke(options);

        ConfigureOpenTelemetryCore(builder, options);

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            if (options.UseStandardResilienceHandler)
            {
                http.AddStandardResilienceHandler();
            }

            http.AddServiceDiscovery();
        });

        return builder;
    }

    /// <summary>
    /// Adds OpenTelemetry logging, metrics and tracing with NimBus instrumentation, exporting over OTLP
    /// when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set and to Azure Monitor when
    /// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> is set.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IHostApplicationBuilder ConfigureOpenTelemetry(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return ConfigureOpenTelemetryCore(builder, new NimBusServiceDefaultsOptions());
    }

    /// <summary>
    /// Adds OpenTelemetry logging, metrics and tracing with NimBus instrumentation using the supplied
    /// <see cref="NimBusServiceDefaultsOptions"/>, exporting over OTLP when
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set and to Azure Monitor when
    /// <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> is set.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="configure">Configures OpenTelemetry and Azure Monitor defaults.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IHostApplicationBuilder ConfigureOpenTelemetry(
        this IHostApplicationBuilder builder,
        Action<NimBusServiceDefaultsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new NimBusServiceDefaultsOptions();
        configure(options);

        return ConfigureOpenTelemetryCore(builder, options);
    }

    private static IHostApplicationBuilder ConfigureOpenTelemetryCore(
        IHostApplicationBuilder builder,
        NimBusServiceDefaultsOptions options)
    {
        var hasAzureMonitor = !string.IsNullOrWhiteSpace(
            builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]);
        var exportInfrastructureMetrics = ShouldExportInfrastructureMetrics(
            builder.Configuration, options, hasAzureMonitor);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddNimBusInstrumentation();
        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                if (exportInfrastructureMetrics)
                {
                    metrics.AddAspNetCoreInstrumentation()
                        .AddHttpClientInstrumentation()
                        .AddRuntimeInstrumentation();
                }

                metrics.AddNimBusInstrumentation();
            })
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation(aspNetCore =>
                    {
                        aspNetCore.Filter = static httpContext => !IsHealthProbePath(httpContext.Request.Path);
                    })
                    .AddHttpClientInstrumentation()
                    .AddSource("Azure.Cosmos.Operation")
                    .AddSource("Azure.Messaging.ServiceBus")
                    .AddNimBusInstrumentation();
            });

        AddOpenTelemetryExporters(builder, options, hasAzureMonitor);

        return builder;
    }

    private static void AddOpenTelemetryExporters(
        IHostApplicationBuilder builder,
        NimBusServiceDefaultsOptions options,
        bool hasAzureMonitor)
    {
        var useOtlpExporter = !string.IsNullOrWhiteSpace(
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        if (useOtlpExporter)
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        // When running in Azure, also export to Azure Monitor
        if (hasAzureMonitor)
        {
            builder.Services.AddOpenTelemetry().UseAzureMonitor(azureMonitor =>
            {
                ApplyAzureMonitorOptions(azureMonitor, builder.Configuration, options);
            });
        }
    }

    internal static bool ShouldExportInfrastructureMetrics(
        IConfiguration configuration,
        NimBusServiceDefaultsOptions options,
        bool hasAzureMonitor) =>
        options.ExportInfrastructureMetrics
        ?? ReadBool(configuration, "NimBus:Telemetry:ExportInfrastructureMetrics")
        ?? ReadBool(configuration, "NimBus:Telemetry:ExportRuntimeMetrics")
        ?? !hasAzureMonitor;

    internal static void ApplyAzureMonitorOptions(
        AzureMonitorOptions azureMonitor,
        IConfiguration configuration,
        NimBusServiceDefaultsOptions options)
    {
        azureMonitor.EnableLiveMetrics =
            options.EnableLiveMetrics
            ?? ReadBool(configuration, "NimBus:Telemetry:EnableLiveMetrics")
            ?? false;

        azureMonitor.EnablePerformanceCounters =
            options.EnablePerformanceCounters
            ?? ReadBool(configuration, "NimBus:Telemetry:EnablePerformanceCounters")
            ?? false;

        // Azure Monitor SDK 1.6 defaults EnableTraceBasedLogsSampler to true, which drops
        // ILogger AppTraces emitted inside unsampled spans (including NimBus.EventId entries
        // queried by the management WebApp). Default to false so logs stay complete while
        // distributed traces are sampled.
        azureMonitor.EnableTraceBasedLogsSampler =
            options.EnableTraceBasedLogsSampler
            ?? ReadBool(configuration, "NimBus:Telemetry:EnableTraceBasedLogsSampler")
            ?? false;

        // AzureMonitorOptions defaults TracesPerSecond to 5 and gives it precedence over
        // SamplingRatio. Clear TracesPerSecond when ratio-based sampling is active so
        // SamplingRatio actually takes effect.
        var tracesPerSecond =
            options.AzureMonitorTracesPerSecond
            ?? ReadDouble(configuration, "NimBus:Telemetry:TracesPerSecond");

        if (tracesPerSecond is >= 0)
        {
            azureMonitor.TracesPerSecond = tracesPerSecond;
        }
        else
        {
            var samplingRatio =
                options.AzureMonitorSamplingRatio
                ?? ReadFloat(configuration, "NimBus:Telemetry:SamplingRatio")
                ?? DefaultAzureMonitorSamplingRatio;

            azureMonitor.TracesPerSecond = null;
            azureMonitor.SamplingRatio = Math.Clamp(samplingRatio, 0.0f, 1.0f);
        }
    }

    internal static bool IsHealthProbePath(PathString path) =>
        path.Equals("/health", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/alive", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/ready", StringComparison.OrdinalIgnoreCase);

    private static bool? ReadBool(IConfiguration configuration, string key) =>
        bool.TryParse(configuration[key], out var parsed) ? parsed : null;

    private static float? ReadFloat(IConfiguration configuration, string key) =>
        float.TryParse(configuration[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !float.IsNaN(parsed)
            ? parsed
            : null;

    private static double? ReadDouble(IConfiguration configuration, string key) =>
        double.TryParse(configuration[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            ? parsed
            : null;

    /// <summary>
    /// Adds a <c>self</c> health check tagged <c>live</c>.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IHostApplicationBuilder AddDefaultHealthChecks(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    /// <summary>
    /// Maps <c>/health</c> (every check), <c>/alive</c> (checks tagged <c>live</c>) and <c>/ready</c>
    /// (checks tagged <c>ready</c>).
    /// </summary>
    /// <param name="app">The web application.</param>
    /// <returns>The application, for chaining.</returns>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health");

        app.MapHealthChecks("/alive", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("live")
        });

        app.MapHealthChecks("/ready", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains("ready")
        });

        return app;
    }
}
