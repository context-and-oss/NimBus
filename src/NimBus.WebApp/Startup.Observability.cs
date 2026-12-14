using System.Globalization;
using Azure.Core;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.ApplicationInsights.AspNetCore.Extensions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.MessageStore.HealthChecks;
using NimBus.MessageStore.SqlServer;
using NimBus.OpenTelemetry;
using NimBus.ServiceBus.HealthChecks;
using NimBus.WebApp.Observability;
using NimBus.WebApp.Services.ApplicationInsights;
using NimBus.WebApp.Services.AzureCost;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace NimBus.WebApp;

public partial class Startup
{
    private const float DefaultTelemetrySamplingRatio = 0.2f;
    private static readonly string[] LiveHealthCheckTags = ["live"];
    private static readonly string[] ReadyHealthCheckTags = ["ready"];

    private void AddObservability(IServiceCollection services, string storageProvider)
    {
        // Typed HttpClient via IHttpClientFactory — pools the underlying
        // SocketsHttpHandler across calls, hooks into AddHttpClientInstrumentation
        // for OpenTelemetry, and leaves room for a future Polly retry policy.
        // The query API has accepted only Microsoft Entra tokens since API keys were
        // retired on 2026-03-31. DefaultAzureCredential resolves to the site's managed
        // identity when deployed and to the developer's credential locally; a leftover
        // AppInsights:ApiKey setting is ignored.
        services.TryAddSingleton<TokenCredential>(_ => new DefaultAzureCredential());
        services.AddHttpClient<IApplicationInsightsService, ApplicationInsightsService>((sp, http) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var appId = cfg.GetValue<string>("AppInsights:ApplicationId");
            if (!string.IsNullOrWhiteSpace(appId))
            {
                http.BaseAddress = new Uri($"https://api.applicationinsights.io/v1/apps/{appId}/");
            }
        })
        .AddHttpMessageHandler(sp => new ApplicationInsightsAuthenticationHandler(sp.GetRequiredService<TokenCredential>()));

        // Optional Azure Cost Management visibility (Spec 055): off by default, Site Owner only.
        services.AddNimBusAzureCostVisibility(Configuration);

        var backgroundJobTracePolicy = BackgroundJobTracePolicy.FromConfiguration(Configuration);
        services.AddSingleton(backgroundJobTracePolicy);

        // Register the background-job log processor BEFORE AddApplicationInsightsTelemetry so it
        // clears suppressed dependency trace context ahead of Azure Monitor's trace-based log filter.
        services.AddOpenTelemetry()
            .WithLogging(logging =>
                logging.AddProcessor(new BackgroundJobLogProcessor(backgroundJobTracePolicy)));

        // Telemetry is optional and always has been: the app runs locally and in
        // any environment that simply doesn't configure it. Application Insights
        // 3.x turned a missing connection string from "collect nothing" into a
        // throw from AddApplicationInsightsTelemetry, which takes the whole host
        // down at startup. Gate on the same variable ServiceDefaults uses for
        // Azure Monitor, and that deploy.webapp.bicep sets, so a configured
        // environment is unaffected and an unconfigured one still boots.
        var hasAzureMonitor = !string.IsNullOrWhiteSpace(Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"])
            || !string.IsNullOrWhiteSpace(Configuration["ApplicationInsights:ConnectionString"]);

        if (hasAzureMonitor)
        {
            services.AddApplicationInsightsTelemetry(options =>
                ApplyApplicationInsightsOptions(options, Configuration));
            // ApplicationInsights.AspNetCore 3.x wraps Azure.Monitor.OpenTelemetry.Exporter,
            // but does not forward every option (e.g. EnablePerformanceCounterCollectionModule
            // -> AzureMonitorExporterOptions.EnablePerformanceCounters) to the underlying
            // exporter options. Configure AzureMonitorExporterOptions directly as well so the
            // exporter actually honors them.
            services.Configure<AzureMonitorExporterOptions>(options =>
                ApplyAzureMonitorExporterOptions(options, Configuration));
        }

        var exportInfrastructureMetrics = ShouldExportInfrastructureMetrics(Configuration, hasAzureMonitor);

        services.AddNimBusInstrumentation();
        services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                if (exportInfrastructureMetrics)
                {
                    metrics.AddAspNetCoreInstrumentation()
                        .AddHttpClientInstrumentation()
                        .AddRuntimeInstrumentation();
                }

                metrics.AddNimBusInstrumentation()
                    .AddMeter(NimBusIntelligenceTelemetry.Name)
                    .AddMeter(Services.AlertRules.AlertRuleTelemetry.Name)
                    .AddMeter(Services.AgentApiKeys.AgentApiAnomalyTelemetry.Name);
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
                    .AddSource(NimBusIntelligenceTelemetry.Name)
                    .AddNimBusInstrumentation()
                    .AddProcessor(new BackgroundJobTraceProcessor(backgroundJobTracePolicy));

                backgroundJobTracePolicy.RegisterEnabledSources(tracing);
            });

        var useOtlpExporter = !string.IsNullOrWhiteSpace(Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        if (useOtlpExporter)
        {
            services.AddOpenTelemetry().UseOtlpExporter();
        }

        var healthChecks = services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), LiveHealthCheckTags)
            .AddServiceBusHealthCheck();
        if (string.Equals(storageProvider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            healthChecks.AddCheck<SqlServerMessageStoreHealthCheck>(
                "sqlserver-messagestore",
                failureStatus: HealthStatus.Unhealthy,
                tags: ReadyHealthCheckTags);
        }
        else
        {
            healthChecks.AddCosmosDbHealthCheck();
        }
    }

    internal static bool ShouldExportInfrastructureMetrics(IConfiguration configuration, bool hasAzureMonitor) =>
        ReadTelemetryBool(configuration, "NimBus:Telemetry:ExportInfrastructureMetrics")
        ?? ReadTelemetryBool(configuration, "NimBus:Telemetry:ExportRuntimeMetrics")
        ?? !hasAzureMonitor;

    internal static void ApplyApplicationInsightsOptions(
        ApplicationInsightsServiceOptions options,
        IConfiguration configuration)
    {
        options.EnableQuickPulseMetricStream =
            ReadTelemetryBool(configuration, "NimBus:Telemetry:EnableLiveMetrics") ?? false;
        options.EnablePerformanceCounterCollectionModule =
            ReadTelemetryBool(configuration, "NimBus:Telemetry:EnablePerformanceCounters") ?? false;
        // Keep AppTraces (including NimBus.EventId audit/event logs queried by the WebApp)
        // unsampled by default while distributed trace spans are sampled.
        options.EnableTraceBasedLogsSampler =
            ReadTelemetryBool(configuration, "NimBus:Telemetry:EnableTraceBasedLogsSampler") ?? false;

        var tracesPerSecond = ReadTelemetryDouble(configuration, "NimBus:Telemetry:TracesPerSecond");
        if (tracesPerSecond is >= 0)
        {
            options.TracesPerSecond = tracesPerSecond;
            options.SamplingRatio = null;
        }
        else
        {
            var samplingRatio = ReadTelemetryFloat(configuration, "NimBus:Telemetry:SamplingRatio")
                ?? DefaultTelemetrySamplingRatio;
            options.TracesPerSecond = null;
            options.SamplingRatio = Math.Clamp(samplingRatio, 0.0f, 1.0f);
        }
    }

    internal static void ApplyAzureMonitorExporterOptions(
        AzureMonitorExporterOptions options,
        IConfiguration configuration)
    {
        options.EnableLiveMetrics =
            ReadTelemetryBool(configuration, "NimBus:Telemetry:EnableLiveMetrics") ?? false;
        options.EnablePerformanceCounters =
            ReadTelemetryBool(configuration, "NimBus:Telemetry:EnablePerformanceCounters") ?? false;
        options.EnableTraceBasedLogsSampler =
            ReadTelemetryBool(configuration, "NimBus:Telemetry:EnableTraceBasedLogsSampler") ?? false;

        var tracesPerSecond = ReadTelemetryDouble(configuration, "NimBus:Telemetry:TracesPerSecond");
        if (tracesPerSecond is >= 0)
        {
            options.TracesPerSecond = tracesPerSecond;
        }
        else
        {
            var samplingRatio = ReadTelemetryFloat(configuration, "NimBus:Telemetry:SamplingRatio")
                ?? DefaultTelemetrySamplingRatio;
            options.TracesPerSecond = null;
            options.SamplingRatio = Math.Clamp(samplingRatio, 0.0f, 1.0f);
        }
    }

    private static bool? ReadTelemetryBool(IConfiguration configuration, string key) =>
        bool.TryParse(configuration[key], out var parsed) ? parsed : null;

    private static float? ReadTelemetryFloat(IConfiguration configuration, string key) =>
        float.TryParse(configuration[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !float.IsNaN(parsed)
            ? parsed
            : null;

    private static double? ReadTelemetryDouble(IConfiguration configuration, string key) =>
        double.TryParse(configuration[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            ? parsed
            : null;
}
