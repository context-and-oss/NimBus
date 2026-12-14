#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry.Logs;

namespace NimBus.WebApp.Tests;

[TestClass]
public sealed class AspireLocalDevWiringTests
{
    [TestMethod]
    public void CreateHostBuilder_registers_OpenTelemetry_log_provider_for_Aspire_structured_logs()
    {
        var args = new[]
        {
            "--ENVIRONMENT=Development",
            "--EnableLocalDevAuthentication=true",
            "--NimBus:StorageProvider=sqlserver",
            "--SqlConnection=Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            "--ServiceBusNamespace=unit-test",
        };

        using var host = Program.CreateHostBuilder(args).Build();

        var providers = host.Services.GetServices<ILoggerProvider>();
        Assert.IsTrue(
            providers.OfType<OpenTelemetryLoggerProvider>().Any(),
            "NimBus.WebApp must register OpenTelemetryLoggerProvider so structured logs export to the Aspire dashboard.");
    }

    [TestMethod]
    public async Task LocalDevAuthHandler_logs_the_bypass_warning_once_across_multiple_requests()
    {
        LocalDevAuthHandler.ResetBypassWarningForTests();
        var collector = new CollectingLoggerFactory();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EnableLocalDevAuthentication"] = "true",
            })
            .Build();
        var env = new StubWebHostEnvironment { EnvironmentName = Environments.Development };
        var options = new StaticOptionsMonitor(new AuthenticationSchemeOptions());
        var scheme = new AuthenticationScheme(LocalDevAuthHandler.SchemeName, null, typeof(LocalDevAuthHandler));

        for (var i = 0; i < 3; i++)
        {
            var handler = new LocalDevAuthHandler(options, collector, UrlEncoder.Default, config, env);
            await handler.InitializeAsync(scheme, new DefaultHttpContext());
            var result = await handler.AuthenticateAsync();
            Assert.IsTrue(result.Succeeded);
        }

        var warningCount = collector.Entries.Count(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("Local development authentication bypass is ENABLED", StringComparison.Ordinal));
        Assert.AreEqual(1, warningCount, "Local-dev bypass warning should be emitted once per process, not on every request.");
    }

    [TestMethod]
    public async Task LocalDevAuthHandler_logs_critical_outside_development()
    {
        var collector = new CollectingLoggerFactory();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["EnableLocalDevAuthentication"] = "true" })
            .Build();
        var env = new StubWebHostEnvironment { EnvironmentName = Environments.Production };
        var options = new StaticOptionsMonitor(new AuthenticationSchemeOptions());
        var scheme = new AuthenticationScheme(LocalDevAuthHandler.SchemeName, null, typeof(LocalDevAuthHandler));

        var handler = new LocalDevAuthHandler(options, collector, UrlEncoder.Default, config, env);
        await handler.InitializeAsync(scheme, new DefaultHttpContext());
        var result = await handler.AuthenticateAsync();

        Assert.IsFalse(result.Succeeded);
        Assert.IsTrue(
            collector.Entries.Any(e => e.Level == LogLevel.Critical && e.Message.Contains("outside of Development", StringComparison.Ordinal)),
            "Invoking LocalDevAuthHandler outside Development must log at LogLevel.Critical.");
    }

    [TestMethod]
    [DataRow("/health", true)]
    [DataRow("/alive", true)]
    [DataRow("/ready", true)]
    [DataRow("/HEALTH", true)]
    [DataRow("/api/v1/admin/health/services", false)]
    [DataRow("/", false)]
    public void IsHealthProbePath_matches_only_exact_health_endpoints(string path, bool expected)
    {
        Assert.AreEqual(expected, Startup.IsHealthProbePath(new PathString(path)));
    }

    [TestMethod]
    public void Startup_registers_a_live_self_health_check()
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["ServiceBusNamespace"] = "unit-test",
            ["EnableLocalDevAuthentication"] = "true",
        };

        using var host = new HostBuilder()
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

        var options = host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        Assert.IsTrue(
            options.Registrations.Any(r => r.Name == "self" && r.Tags.Contains("live")),
            "WebApp should register a 'self' health check tagged 'live' so /alive executes a real liveness check.");
    }

    [TestMethod]
    public void Startup_throws_actionable_error_when_ServiceBus_is_not_configured()
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["EnableLocalDevAuthentication"] = "true",
        };

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var _ = new HostBuilder()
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
        });

        StringAssert.Contains(exception.Message, "ConnectionStrings:servicebus", StringComparison.Ordinal);
        StringAssert.Contains(exception.Message, "UseEmulator=true", StringComparison.Ordinal);
    }

    private sealed class CollectingLoggerFactory : ILoggerFactory
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(Entries);

        public void Dispose()
        {
        }

        private sealed class CollectingLogger(List<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class StaticOptionsMonitor(AuthenticationSchemeOptions value) : IOptionsMonitor<AuthenticationSchemeOptions>
    {
        public AuthenticationSchemeOptions CurrentValue => value;

        public AuthenticationSchemeOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AuthenticationSchemeOptions, string?> listener) => null;
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "NimBus.WebApp";
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ContentRootPath { get; set; } = string.Empty;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
