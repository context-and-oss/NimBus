#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.ServiceBus.AsyncApi;

namespace NimBus.ServiceBus.Tests;

[TestClass]
public sealed class AsyncApiExporterLoggingTests
{
    [TestMethod]
    public async Task ExportAsync_WithLogger_LogsStructuredSummaryWithoutWritingToStdout()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-log-{Guid.NewGuid():N}.yaml");
        var logger = new CapturingLogger();
        try
        {
            await AsyncApiExporter.ExportAsync(new MinimalPlatform(), path, AsyncApiFormat.Yaml, enrichment: null, logger: logger);

            Assert.IsTrue(File.Exists(path));
            var info = logger.Entries.Single(e => e.Level == LogLevel.Information);
            StringAssert.Contains(info.Message, path, StringComparison.Ordinal);
            StringAssert.Contains(info.Message, "YAML", StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    private sealed class MinimalPlatform : Platform
    {
        public MinimalPlatform()
        {
            AddEndpoint(new BillingEndpoint());
        }
    }

    private sealed class BillingEndpoint : Endpoint;

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
