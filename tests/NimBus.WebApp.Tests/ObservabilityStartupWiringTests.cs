#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.ApplicationInsights.AspNetCore.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry.Instrumentation.AspNetCore;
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
    [DataRow("/api/agent/receive", true)]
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

    private static IHost BuildHost(IDictionary<string, string?>? extraSettings = null)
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

        return new HostBuilder()
            .UseEnvironment(Environments.Development)
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(settings))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                    new Startup(context.Configuration, context.HostingEnvironment).ConfigureServices(services));
                web.Configure(_ => { });
            })
            .Build();
    }
}
