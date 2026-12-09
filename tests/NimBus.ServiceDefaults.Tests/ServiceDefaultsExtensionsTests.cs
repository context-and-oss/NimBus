#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace NimBus.ServiceDefaults.Tests;

/// <summary>
/// Smoke tests for <see cref="ServiceDefaultsExtensions"/>. They pin what the defaults register
/// and map today. The exporter settings are forced empty, so the runner's environment can't switch
/// on the OTLP or Azure Monitor exporters and nothing leaves the process.
/// </summary>
[TestClass]
public class ServiceDefaultsExtensionsTests
{
    private static readonly Dictionary<string, string?> NoExporters = new()
    {
        ["OTEL_EXPORTER_OTLP_ENDPOINT"] = string.Empty,
        ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = string.Empty,
    };

    private static WebApplicationBuilder CreateWebBuilder(string environment = "Production")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environment,
            Args = [],
        });
        builder.Configuration.AddInMemoryCollection(NoExporters);
        return builder;
    }

    [TestMethod]
    public async Task AddServiceDefaults_on_web_builder_registers_health_checks_and_otel()
    {
        var builder = CreateWebBuilder();

        var returned = builder.AddServiceDefaults();

        Assert.AreSame(builder, returned);
        await using var app = builder.Build();
        await AssertDefaultsRegistered(app.Services);
    }

    [TestMethod]
    public async Task AddServiceDefaults_on_host_builder_registers_health_checks_and_otel()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = "Production",
            Args = [],
        });
        builder.Configuration.AddInMemoryCollection(NoExporters);

        var returned = builder.AddServiceDefaults();

        Assert.AreSame(builder, returned);
        using var host = builder.Build();
        await AssertDefaultsRegistered(host.Services);
    }

    private static async Task AssertDefaultsRegistered(IServiceProvider services)
    {
        var healthChecks = services.GetRequiredService<HealthCheckService>();
        Assert.IsNotNull(services.GetService<TracerProvider>(), "TracerProvider");
        Assert.IsNotNull(services.GetService<MeterProvider>(), "MeterProvider");

        var options = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var self = options.Registrations.Single(r => r.Name == "self");
        CollectionAssert.AreEquivalent(new[] { "live" }, self.Tags.ToArray());

        var report = await healthChecks.CheckHealthAsync();
        Assert.AreEqual(HealthStatus.Healthy, report.Status);
        Assert.AreEqual(HealthStatus.Healthy, report.Entries["self"].Status);
    }

    [TestMethod]
    public void Builder_extensions_reject_a_null_builder()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => ServiceDefaultsExtensions.AddServiceDefaults(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => ServiceDefaultsExtensions.ConfigureOpenTelemetry(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => ServiceDefaultsExtensions.ConfigureOpenTelemetry(null!, _ => { }));
        Assert.ThrowsExactly<ArgumentNullException>(() => CreateWebBuilder().ConfigureOpenTelemetry(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => ServiceDefaultsExtensions.AddDefaultHealthChecks(null!));
    }

    [TestMethod]
    [DataRow("/health", false)]
    [DataRow("/alive", false)]
    [DataRow("/ready", false)]
    [DataRow("/HEALTH", false)]
    [DataRow("/Ready", false)]
    [DataRow("/", true)]
    [DataRow("/api/orders", true)]
    [DataRow("/api/v1/admin/health/services", true)]
    [DataRow("/healthcare", true)]
    public async Task Tracing_filter_excludes_health_probes_and_keeps_application_routes(string path, bool expectedSampled)
    {
        var builder = CreateWebBuilder();
        builder.AddServiceDefaults();
        await using var app = builder.Build();

        var traceOptions = app.Services.GetRequiredService<IOptions<AspNetCoreTraceInstrumentationOptions>>().Value;
        Assert.IsNotNull(traceOptions.Filter, "AspNetCore trace filter should be configured.");

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = new PathString(path);
        Assert.AreEqual(expectedSampled, traceOptions.Filter(httpContext), $"Unexpected filter outcome for '{path}'.");
    }

    [TestMethod]
    public void ShouldExportInfrastructureMetrics_defaults_off_for_Azure_Monitor_and_on_for_local_OTLP()
    {
        var emptyConfig = new ConfigurationBuilder().Build();
        var defaults = new NimBusServiceDefaultsOptions();

        Assert.IsTrue(ServiceDefaultsExtensions.ShouldExportInfrastructureMetrics(emptyConfig, defaults, hasAzureMonitor: false));
        Assert.IsFalse(ServiceDefaultsExtensions.ShouldExportInfrastructureMetrics(emptyConfig, defaults, hasAzureMonitor: true));
    }

    [TestMethod]
    public void ShouldExportInfrastructureMetrics_honors_configuration_and_programmatic_override()
    {
        var configInfraTrue = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NimBus:Telemetry:ExportInfrastructureMetrics"] = "true" })
            .Build();
        var configRuntimeAlias = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NimBus:Telemetry:ExportRuntimeMetrics"] = "true" })
            .Build();

        Assert.IsTrue(ServiceDefaultsExtensions.ShouldExportInfrastructureMetrics(configInfraTrue, new NimBusServiceDefaultsOptions(), hasAzureMonitor: true));
        Assert.IsTrue(ServiceDefaultsExtensions.ShouldExportInfrastructureMetrics(configRuntimeAlias, new NimBusServiceDefaultsOptions(), hasAzureMonitor: true));

        // Explicit programmatic option overrides configuration.
        var explicitFalse = new NimBusServiceDefaultsOptions { ExportInfrastructureMetrics = false };
        Assert.IsFalse(ServiceDefaultsExtensions.ShouldExportInfrastructureMetrics(configInfraTrue, explicitFalse, hasAzureMonitor: false));
    }

    [TestMethod]
    public async Task Azure_Monitor_defaults_disable_live_metrics_perf_counters_and_log_sampling_and_use_ratio_sampling()
    {
        var builder = CreateWebBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = "InstrumentationKey=00000000-0000-0000-0000-000000000000",
        });

        builder.AddServiceDefaults();
        await using var app = builder.Build();

        var azureMonitor = app.Services.GetRequiredService<IOptions<AzureMonitorOptions>>().Value;
        Assert.IsFalse(azureMonitor.EnableLiveMetrics, "Live Metrics should be off by default.");
        Assert.IsFalse(azureMonitor.EnablePerformanceCounters, "Performance Counters should be off by default.");
        Assert.IsFalse(azureMonitor.EnableTraceBasedLogsSampler, "Trace-based log sampling must be off by default so AppTraces are preserved.");
        Assert.IsNull(azureMonitor.TracesPerSecond, "TracesPerSecond must be cleared so SamplingRatio takes effect.");
        Assert.AreEqual(ServiceDefaultsExtensions.DefaultAzureMonitorSamplingRatio, azureMonitor.SamplingRatio, 0.0001f);
    }

    [TestMethod]
    public async Task Azure_Monitor_options_honor_configuration_and_programmatic_overrides()
    {
        var builder = CreateWebBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = "InstrumentationKey=00000000-0000-0000-0000-000000000000",
            ["NimBus:Telemetry:EnableLiveMetrics"] = "true",
            ["NimBus:Telemetry:EnablePerformanceCounters"] = "true",
            ["NimBus:Telemetry:EnableTraceBasedLogsSampler"] = "true",
            ["NimBus:Telemetry:TracesPerSecond"] = "2.5",
        });

        builder.AddServiceDefaults();
        await using var app = builder.Build();

        var azureMonitor = app.Services.GetRequiredService<IOptions<AzureMonitorOptions>>().Value;
        Assert.IsTrue(azureMonitor.EnableLiveMetrics);
        Assert.IsTrue(azureMonitor.EnablePerformanceCounters);
        Assert.IsTrue(azureMonitor.EnableTraceBasedLogsSampler);
        Assert.AreEqual(2.5, azureMonitor.TracesPerSecond);
    }

    [TestMethod]
    public async Task ConfigureOpenTelemetry_overload_applies_programmatic_Azure_Monitor_options()
    {
        var builder = CreateWebBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = "InstrumentationKey=00000000-0000-0000-0000-000000000000",
        });

        builder.ConfigureOpenTelemetry(o =>
        {
            o.AzureMonitorSamplingRatio = 0.75f;
            o.EnableLiveMetrics = true;
        });
        await using var app = builder.Build();

        var azureMonitor = app.Services.GetRequiredService<IOptions<AzureMonitorOptions>>().Value;
        Assert.IsTrue(azureMonitor.EnableLiveMetrics);
        Assert.IsNull(azureMonitor.TracesPerSecond);
        Assert.AreEqual(0.75f, azureMonitor.SamplingRatio, 0.0001f);
    }

    // The endpoints are mapped in every environment (Production here), not only in Development.
    // /ready has no check tagged "ready", so it runs nothing and reports Healthy.
    [TestMethod]
    [DataRow("/health")]
    [DataRow("/alive")]
    [DataRow("/ready")]
    public async Task MapDefaultEndpoints_serves_healthy_outside_development(string path)
    {
        var builder = CreateWebBuilder("Production");
        builder.WebHost.UseTestServer();
        builder.AddServiceDefaults();
        await using var app = builder.Build();
        app.MapDefaultEndpoints();
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("Healthy", await response.Content.ReadAsStringAsync());

        await app.StopAsync();
    }
}
