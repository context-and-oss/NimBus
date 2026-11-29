#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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
        Assert.ThrowsExactly<ArgumentNullException>(() => ServiceDefaultsExtensions.AddDefaultHealthChecks(null!));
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
