#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using System.Diagnostics;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.ApplicationInsights.AspNetCore.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.WebApp.Observability;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace NimBus.WebApp.Tests;

[TestClass]
public sealed class ObservabilityStartupWiringTests
{
    private const string DummyAppInsightsConnectionString =
        "InstrumentationKey=00000000-0000-0000-0000-000000000000";

    [TestMethod]
    [DataRow("/health", false)]
    [DataRow("/alive", false)]
    [DataRow("/ready", false)]
    [DataRow("/HEALTH", false)]
    [DataRow("/", true)]
    [DataRow("/api/v1/admin/health/services", true)]
    [DataRow("/api/v1/agent/receive", true)]
    public void Startup_configures_AspNetCore_tracing_filter_for_health_probes(string path, bool expectedSampled)
    {
        using var host = BuildHost();

        Assert.IsNotNull(host.Services.GetService<TracerProvider>(), "TracerProvider");
        Assert.IsNotNull(host.Services.GetService<MeterProvider>(), "MeterProvider");

        var traceOptions = host.Services.GetRequiredService<IOptions<AspNetCoreTraceInstrumentationOptions>>().Value;
        Assert.IsNotNull(traceOptions.Filter, "AspNetCore trace filter should be configured.");

        var context = new DefaultHttpContext();
        context.Request.Path = new PathString(path);
        Assert.AreEqual(expectedSampled, traceOptions.Filter(context), $"Unexpected filter outcome for '{path}'.");
    }

    [TestMethod]
    public void Startup_with_AppInsights_disables_live_metrics_perf_counters_and_log_sampling_by_default()
    {
        using var host = BuildHost(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = DummyAppInsightsConnectionString,
        });

        var aiOptions = host.Services.GetRequiredService<IOptions<ApplicationInsightsServiceOptions>>().Value;
        Assert.IsFalse(aiOptions.EnableQuickPulseMetricStream, "QuickPulse / Live Metrics should default to off.");
        Assert.IsFalse(aiOptions.EnablePerformanceCounterCollectionModule, "Performance counters should default to off.");
        Assert.AreEqual(false, aiOptions.EnableTraceBasedLogsSampler, "Trace-based log sampling must default to off so AppTraces are preserved.");
        Assert.IsNull(aiOptions.TracesPerSecond);
        Assert.AreEqual(0.2f, aiOptions.SamplingRatio!.Value, 0.0001f);

        var exporterOptions = host.Services.GetRequiredService<IOptions<AzureMonitorExporterOptions>>().Value;
        Assert.IsFalse(exporterOptions.EnableLiveMetrics);
        Assert.IsFalse(exporterOptions.EnablePerformanceCounters);
        Assert.IsFalse(exporterOptions.EnableTraceBasedLogsSampler);
        Assert.IsNull(exporterOptions.TracesPerSecond, "Exporter TracesPerSecond must be null when ratio sampling is active.");
        Assert.AreEqual(0.2f, exporterOptions.SamplingRatio, 0.0001f);
    }

    [TestMethod]
    public void Startup_with_AppInsights_honors_telemetry_configuration_overrides()
    {
        using var host = BuildHost(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = DummyAppInsightsConnectionString,
            ["NimBus:Telemetry:EnableLiveMetrics"] = "true",
            ["NimBus:Telemetry:EnablePerformanceCounters"] = "true",
            ["NimBus:Telemetry:EnableTraceBasedLogsSampler"] = "true",
            ["NimBus:Telemetry:TracesPerSecond"] = "3.5",
        });

        var aiOptions = host.Services.GetRequiredService<IOptions<ApplicationInsightsServiceOptions>>().Value;
        Assert.IsTrue(aiOptions.EnableQuickPulseMetricStream);
        Assert.IsTrue(aiOptions.EnablePerformanceCounterCollectionModule);
        Assert.AreEqual(true, aiOptions.EnableTraceBasedLogsSampler);
        Assert.AreEqual(3.5, aiOptions.TracesPerSecond);
        Assert.IsNull(aiOptions.SamplingRatio);
    }

    [TestMethod]
    public void ShouldExportInfrastructureMetrics_defaults_off_for_Azure_Monitor_and_honors_overrides()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.IsTrue(Startup.ShouldExportInfrastructureMetrics(empty, hasAzureMonitor: false));
        Assert.IsFalse(Startup.ShouldExportInfrastructureMetrics(empty, hasAzureMonitor: true));

        var enabledViaPrimary = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NimBus:Telemetry:ExportInfrastructureMetrics"] = "true" })
            .Build();
        var enabledViaAlias = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NimBus:Telemetry:ExportRuntimeMetrics"] = "true" })
            .Build();

        Assert.IsTrue(Startup.ShouldExportInfrastructureMetrics(enabledViaPrimary, hasAzureMonitor: true));
        Assert.IsTrue(Startup.ShouldExportInfrastructureMetrics(enabledViaAlias, hasAzureMonitor: true));
    }

    [TestMethod]
    public void Startup_wires_background_job_trace_suppression_by_default_and_honors_opt_in()
    {
        var defaultExported = new List<Activity>();
        using (var host = BuildHost(configureServices: services =>
                   services.ConfigureOpenTelemetryTracerProvider((_, builder) =>
                       builder.AddProcessor(new SimpleActivityExportProcessor(new TestActivityExporter(defaultExported))))))
        {
            var provider = host.Services.GetRequiredService<TracerProvider>();
            var policy = host.Services.GetRequiredService<BackgroundJobTracePolicy>();
            Assert.IsFalse(policy.IsEnabled(NimBusBackgroundJobs.Heartbeat));

            using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Heartbeat))
            {
                using (NimBusActivitySources.Store.StartActivity("NimBus.Store.GetHeartbeatSettings", ActivityKind.Internal)) { }
            }

            using (NimBusActivitySources.Store.StartActivity("NimBus.Store.GetEvent", ActivityKind.Internal)) { }

            provider.ForceFlush();
        }

        Assert.HasCount(1, defaultExported);
        Assert.AreEqual("NimBus.Store.GetEvent", defaultExported[0].DisplayName);

        var optInExported = new List<Activity>();
        using (var host = BuildHost(
                   extraSettings: new Dictionary<string, string?>
                   {
                       ["NimBus:Telemetry:TraceBackgroundJobs:Heartbeat"] = "true",
                   },
                   configureServices: services =>
                       services.ConfigureOpenTelemetryTracerProvider((_, builder) =>
                           builder.AddProcessor(new SimpleActivityExportProcessor(new TestActivityExporter(optInExported))))))
        {
            var provider = host.Services.GetRequiredService<TracerProvider>();
            var policy = host.Services.GetRequiredService<BackgroundJobTracePolicy>();
            Assert.IsTrue(policy.IsEnabled(NimBusBackgroundJobs.Heartbeat));
            Assert.IsFalse(policy.IsEnabled(NimBusBackgroundJobs.Approvals));

            using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Heartbeat))
            {
                using (NimBusActivitySources.Store.StartActivity("NimBus.Store.GetHeartbeatSettings", ActivityKind.Internal)) { }
            }

            using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.Approvals))
            {
                using (NimBusActivitySources.Store.StartActivity("NimBus.Store.ListDueApprovalRequests", ActivityKind.Internal)) { }
            }

            provider.ForceFlush();
        }

        Assert.HasCount(2, optInExported);
        Assert.AreEqual("NimBus.Store.GetHeartbeatSettings", optInExported[0].DisplayName);
        Assert.AreEqual("NimBus.BackgroundJob.Heartbeat", optInExported[1].DisplayName);
    }

    [TestMethod]
    public void Startup_with_AppInsights_and_trace_based_log_sampling_preserves_logs_inside_suppressed_dependencies()
    {
        var capturedLogs = new List<(string? Message, ActivityTraceId TraceId, ActivityTraceFlags Flags)>();
        var logInnerWarning = LoggerMessage.Define(
            LogLevel.Warning, new EventId(1, "SqlRetry"), "SQL retention warning inside dependency span.");

        using var host = BuildHost(
            extraSettings: new Dictionary<string, string?>
            {
                ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = DummyAppInsightsConnectionString,
                ["NimBus:Telemetry:EnableTraceBasedLogsSampler"] = "true",
                ["NimBus:Telemetry:SamplingRatio"] = "1.0",
            },
            configureServices: services =>
                services.ConfigureOpenTelemetryLoggerProvider((_, builder) =>
                    builder.AddProcessor(new SimpleLogRecordExportProcessor(new TestLogExporter(capturedLogs)))),
            configureLogging: logging =>
                logging.AddOpenTelemetry(options =>
                {
                    options.IncludeFormattedMessage = true;
                    options.IncludeScopes = true;
                }));

        _ = host.Services.GetRequiredService<TracerProvider>();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("NimBus.SqlServerRetention.Test");

        using (NimBusBackgroundJobTelemetry.BeginTick(NimBusBackgroundJobs.SqlServerRetention))
        {
            using (var storeActivity = NimBusActivitySources.Store.StartActivity("NimBus.Store.PurgeExpiredData", ActivityKind.Internal))
            {
                Assert.IsNotNull(storeActivity);
                Assert.IsFalse(storeActivity.Recorded);
                logInnerWarning(logger, null);
            }
        }

        host.Services.GetRequiredService<LoggerProvider>().ForceFlush();

        var match = capturedLogs.Find(l => l.Message == "SQL retention warning inside dependency span.");
        Assert.AreEqual("SQL retention warning inside dependency span.", match.Message);
        Assert.AreEqual(default, match.TraceId,
            "Startup's BackgroundJobLogProcessor must clear the suppressed dependency TraceId before downstream processors run.");
    }

    private sealed class TestLogExporter(List<(string? Message, ActivityTraceId TraceId, ActivityTraceFlags Flags)> target)
        : BaseExporter<LogRecord>
    {
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var item in batch)
                target.Add((item.FormattedMessage, item.TraceId, item.TraceFlags));
            return ExportResult.Success;
        }
    }

    private sealed class TestActivityExporter(List<Activity> target) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var item in batch)
                target.Add(item);
            return ExportResult.Success;
        }
    }

    private static IHost BuildHost(
        IDictionary<string, string?>? extraSettings = null,
        System.Action<IServiceCollection>? configureServices = null,
        System.Action<ILoggingBuilder>? configureLogging = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["ServiceBusNamespace"] = "unit-test",
            ["EnableLocalDevAuthentication"] = "true",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = string.Empty,
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = string.Empty,
            ["ApplicationInsights:ConnectionString"] = string.Empty,
        };

        if (extraSettings is not null)
        {
            foreach (var (key, value) in extraSettings)
                settings[key] = value;
        }

        var builder = new HostBuilder()
            .UseEnvironment(Environments.Development)
            .ConfigureAppConfiguration(cfg => cfg.AddInMemoryCollection(settings))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                {
                    new Startup(context.Configuration, context.HostingEnvironment).ConfigureServices(services);
                    configureServices?.Invoke(services);
                });
                web.Configure(_ => { });
            });

        if (configureLogging is not null)
        {
            builder.ConfigureLogging(configureLogging);
        }

        return builder.Build();
    }
}
