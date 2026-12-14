#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.ServiceBus.AsyncApi;
using NimBus.ServiceBus.Provisioning;

namespace NimBus.ServiceBus.Tests;

[TestClass]
[DoNotParallelize]
public sealed class AsyncApiExporterLoggingTests
{
    [TestMethod]
    public async Task ExportAsync_WithLogger_LogsStructuredPropertiesWithoutWritingToStdout()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-log-{Guid.NewGuid():N}.yaml");
        var logger = new CapturingLogger();
        var originalOut = Console.Out;
        using var stdout = new StringWriter();
        Console.SetOut(stdout);
        try
        {
            await AsyncApiExporter.ExportAsync(new MinimalPlatform(), path, AsyncApiFormat.Yaml, enrichment: null, logger: logger);

            Assert.IsTrue(File.Exists(path));
            Assert.AreEqual(string.Empty, stdout.ToString(), "The ILogger overload must not write to stdout.");
            var info = logger.Entries.Single(e => e.Level == LogLevel.Information);
            Assert.AreEqual(path, info.GetProperty("OutputPath"));
            Assert.AreEqual(1, info.GetProperty("EndpointCount"));
            Assert.AreEqual(0, info.GetProperty("EventCount"));
            Assert.AreEqual("YAML", info.GetProperty("Format"));
        }
        finally
        {
            Console.SetOut(originalOut);
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [TestMethod]
    public async Task ExportAsync_CompatibilityOverload_PreservesStdoutSummary()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-compat-{Guid.NewGuid():N}.json");
        var originalOut = Console.Out;
        using var stdout = new StringWriter();
        Console.SetOut(stdout);
        try
        {
            await AsyncApiExporter.ExportAsync(new MinimalPlatform(), path, AsyncApiFormat.Json);

            Assert.IsTrue(File.Exists(path));
            var written = stdout.ToString();
            StringAssert.Contains(written, path, StringComparison.Ordinal);
            StringAssert.Contains(written, "1 endpoints, 0 event types (JSON)", StringComparison.Ordinal);
        }
        finally
        {
            Console.SetOut(originalOut);
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [TestMethod]
    public void ServiceBusTopologyProvisioner_NullLogArgument_RemainsUnambiguousAndCreateWithLoggerWorks()
    {
        const string fakeConnectionString = "Endpoint=sb://localhost/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=dGVzdA==";
        var client = new ServiceBusAdministrationClient(fakeConnectionString);
        Func<IPlatform> factory = () => new MinimalPlatform();

        var fromConnectionString = new ServiceBusTopologyProvisioner(fakeConnectionString, factory, null);
        var fromClient = new ServiceBusTopologyProvisioner(client, factory, null);
        var withLoggerFromConn = ServiceBusTopologyProvisioner.CreateWithLogger(fakeConnectionString, factory, new CapturingLogger());
        var withLoggerFromClient = ServiceBusTopologyProvisioner.CreateWithLogger(client, factory, new CapturingLogger());

        Assert.IsNotNull(fromConnectionString);
        Assert.IsNotNull(fromClient);
        Assert.IsNotNull(withLoggerFromConn);
        Assert.IsNotNull(withLoggerFromClient);
    }

    private sealed class MinimalPlatform : Platform
    {
        public MinimalPlatform()
        {
            AddEndpoint(new BillingEndpoint());
        }
    }

    private sealed class BillingEndpoint : Endpoint;

    private sealed record LogRecord(LogLevel Level, Exception? Exception, string Message, IReadOnlyList<KeyValuePair<string, object?>> Properties)
    {
        public object? GetProperty(string key) => Properties.LastOrDefault(kv => kv.Key == key).Value;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<LogRecord> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var props = state is IEnumerable<KeyValuePair<string, object?>> pairs ? pairs.ToList() : [];
            Entries.Add(new LogRecord(logLevel, exception, formatter(state, exception), props));
        }
    }
}
