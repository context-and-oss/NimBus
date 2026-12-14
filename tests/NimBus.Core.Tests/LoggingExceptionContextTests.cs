#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.CircuitBreaker;
using NimBus.Core.Inbox;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.Testing;

namespace NimBus.Core.Tests;

[TestClass]
public sealed class LoggingExceptionContextTests
{
    [TestMethod]
    public async Task MessageHandler_PermanentFailure_LogsInnerExceptionObject()
    {
        var logger = new CapturingLogger();
        var inner = new FormatException("invalid payload schema");
        var handler = new ThrowingHandler(logger, new PermanentFailureException(inner));
        var context = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-perm-1",
                MessageId = "msg-perm-1",
                SessionId = "sess-perm-1",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.EventRequest,
            },
            new InMemorySessionState());

        await handler.Handle(context);

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning && e.Message.Contains("Permanent failure", StringComparison.Ordinal));
        Assert.AreSame(inner, warning.Exception, "PermanentFailure log must preserve the inner exception object.");
    }

    [TestMethod]
    public async Task InboxDuplicateDetector_StoreFailure_LogsExceptionTypeWithoutLeakingSecretMessage()
    {
        var logger = new CapturingLogger();
        var detector = new InboxDuplicateDetector(new ThrowingInboxStore("Password=super-secret-value"), logger: logger);
        var context = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-inbox-1",
                MessageId = "msg-inbox-1",
                SessionId = "sess-1",
                To = "Billing",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.EventRequest,
            },
            new InMemorySessionState());

        await Assert.ThrowsExactlyAsync<InboxStoreException>(() => detector.IsDuplicateAsync(context));

        var error = logger.Entries.Single(e => e.Level == LogLevel.Error);
        StringAssert.Contains(error.Message, nameof(TimeoutException), StringComparison.Ordinal);
        Assert.IsFalse(error.Message.Contains("super-secret-value", StringComparison.Ordinal), "Provider exception message must remain sanitized.");
    }

    [TestMethod]
    public void EndpointCircuitBreaker_ThrowingObserver_LogsWarningWithException()
    {
        var logger = new CapturingLogger<EndpointCircuitBreaker>();
        var breaker = new EndpointCircuitBreaker(
            "Billing",
            new CircuitBreakerOptions
            {
                MinimumThroughput = 1,
                FailurePercentageThreshold = 50,
                SamplingWindow = TimeSpan.FromMinutes(1),
                BreakDuration = TimeSpan.FromSeconds(30),
            },
            TimeProvider.System,
            logger);
        var observerFailure = new InvalidOperationException("observer crashed");
        breaker.StateChanged += _ => throw observerFailure;

        breaker.RecordFailure(new TransientException("downstream 503"));

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreSame(observerFailure, warning.Exception);
        StringAssert.Contains(warning.Message, "Billing", StringComparison.Ordinal);
    }

    private sealed class ThrowingHandler(ILogger logger, Exception ex) : MessageHandler(logger)
    {
        public override Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) => throw ex;
    }

    private sealed class ThrowingInboxStore(string secretMessage) : IInboxStore
    {
        public Task<bool> HasProcessedAsync(string endpointId, string messageId, CancellationToken cancellationToken = default) =>
            throw new TimeoutException(secretMessage);

        public Task RecordProcessedAsync(string endpointId, string messageId, CancellationToken cancellationToken = default) =>
            throw new TimeoutException(secretMessage);

        public Task<int> PurgeExpiredAsync(string endpointId, DateTimeOffset olderThan, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    private class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }

    private sealed class CapturingLogger<T> : CapturingLogger, ILogger<T>;
}
