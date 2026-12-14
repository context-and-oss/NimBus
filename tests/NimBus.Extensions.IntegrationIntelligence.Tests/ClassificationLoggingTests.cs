#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.Extensions.IntegrationIntelligence.Controllers;
using NimBus.Extensions.IntegrationIntelligence.Storage;

namespace NimBus.Extensions.IntegrationIntelligence.Tests;

[TestClass]
public sealed class ClassificationLoggingTests
{
    [TestMethod]
    public async Task RetentionWorker_CandidateFailure_LogsCaughtExceptionAndIdentifiers()
    {
        var logger = new CapturingLogger();
        var store = new InMemoryClassificationStore();
        var fixture = new ServiceFixture(store);
        await store.ReserveAsync(
            "fail-msg-99",
            Guid.NewGuid().ToString("D"),
            false,
            DateTimeOffset.UtcNow,
            new ClassificationScope("fail-msg-99", "evt-99", "Billing", null));
        fixture.Source.Throw = true;

        await ClassificationRetentionWorker.ReconcileAsync(store, fixture.Messages, logger, CancellationToken.None);

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreEqual(2, warning.EventId.Id, "Candidate retention failures must preserve the RetentionRetry EventId.");
        Assert.AreEqual("RetentionRetry", warning.EventId.Name, "Candidate retention failures must preserve the RetentionRetry EventName.");
        Assert.IsNotNull(warning.Exception, "Retention retry log must preserve the caught exception.");
        StringAssert.Contains(warning.Message, "Billing", StringComparison.Ordinal);
        StringAssert.Contains(warning.Message, "evt-99", StringComparison.Ordinal);
        StringAssert.Contains(warning.Message, "fail-msg-99", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ReadController_UnexpectedFailure_LogsErrorAndReturns503()
    {
        var logger = new CapturingLogger<IntegrationIntelligenceReadController>();
        var fixture = new ServiceFixture();
        fixture.Source.Throw = true;
        var controller = new IntegrationIntelligenceReadController(fixture.Reader, logger);

        var result = await controller.GetClassification("evt-503", "msg-503", CancellationToken.None);

        var objectResult = result as ObjectResult;
        Assert.IsNotNull(objectResult);
        Assert.AreEqual(503, objectResult.StatusCode);
        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        Assert.IsNotNull(error.Exception);
        StringAssert.Contains(error.Message, "evt-503", StringComparison.Ordinal);
        StringAssert.Contains(error.Message, "msg-503", StringComparison.Ordinal);
    }

    private class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, EventId EventId, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, eventId, exception, formatter(state, exception)));
    }

    private sealed class CapturingLogger<T> : CapturingLogger, ILogger<T>;
}
