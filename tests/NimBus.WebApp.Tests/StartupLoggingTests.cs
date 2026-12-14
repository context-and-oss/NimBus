#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

[TestClass]
public sealed class StartupLoggingTests
{
    [TestMethod]
    public async Task LocalDevAuthBypassWarning_ReflectsRegisteredSchemeEvenIfConfigFlipsBeforeConfigure()
    {
        var enabledEntries = await RunStartupAsync(initialFlag: "true", flagBeforeConfigure: "false");
        Assert.IsTrue(
            enabledEntries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("Local development authentication bypass is ENABLED", StringComparison.Ordinal)),
            "Warning must still be logged when bypass scheme was registered, even if configuration flips before Configure runs.");

        var disabledEntries = await RunStartupAsync(initialFlag: "false", flagBeforeConfigure: "true");
        Assert.IsFalse(
            disabledEntries.Any(e => e.Message.Contains("Local development authentication bypass is ENABLED", StringComparison.Ordinal)),
            "Warning must not be logged when bypass scheme was never registered, even if configuration flips before Configure runs.");
    }

    private static async Task<List<(LogLevel Level, string Message)>> RunStartupAsync(string initialFlag, string flagBeforeConfigure)
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var configValues = new Dictionary<string, string?>
        {
            ["EnableLocalDevAuthentication"] = initialFlag,
            ["AzureWebJobsServiceBus"] = "Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=dGVzdA==",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000002",
            ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000001",
            ["Storage:Provider"] = "SqlServer",
            ["Storage:SqlServer:ConnectionString"] = "Server=localhost;Database=unused;Integrated Security=true",
        };

        Startup? startup = null;
        using var host = await new HostBuilder()
            .UseEnvironment("Development")
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(configValues))
            .ConfigureLogging(logging => logging.AddProvider(new CapturingLoggerProvider(entries)))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((context, services) =>
                {
                    startup = new Startup(context.Configuration, context.HostingEnvironment);
                    startup.ConfigureServices(services);
                    services.Replace(ServiceDescriptor.Singleton<IMessageTrackingStore>(new InMemoryMessageStore()));
                    services.Replace(ServiceDescriptor.Singleton<IPlatform>(new EmptyPlatform()));
                    services.RemoveAll<IHostedService>();
                });
                web.Configure((context, app) =>
                {
                    context.Configuration["EnableLocalDevAuthentication"] = flagBeforeConfigure;
                    startup!.Configure(app, context.HostingEnvironment);
                });
            })
            .StartAsync();

        await host.StopAsync();
        return entries;
    }

    private sealed class EmptyPlatform : Platform
    {
        public EmptyPlatform() => AddEndpoint(new BillingEndpoint());
    }

    private sealed class BillingEndpoint : NimBus.Core.Endpoints.Endpoint;

    private sealed class CapturingLoggerProvider(List<(LogLevel Level, string Message)> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(entries);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
