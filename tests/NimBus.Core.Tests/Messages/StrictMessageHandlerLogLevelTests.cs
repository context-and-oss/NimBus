#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.Testing;

namespace NimBus.Core.Tests.Messages;

[TestClass]
public sealed class StrictMessageHandlerLogLevelTests
{
    [TestMethod]
    public async Task HandleEventRequest_RoutineSuccess_LogsAtDebugNotInformation()
    {
        var logger = new CapturingLogger();
        var sut = new StrictMessageHandler(new NoopEventContextHandler(), new NoopResponseService(), logger);
        var ctx = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-1",
                MessageId = "msg-1",
                SessionId = "sess-1",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.EventRequest,
            },
            new InMemorySessionState());

        await sut.Handle(ctx);

        Assert.IsFalse(logger.Entries.Any(e => e.Level >= LogLevel.Information), "Routine EventRequest success should not emit Information+ logs.");
        Assert.AreEqual(2, logger.Entries.Count(e => e.Level == LogLevel.Debug));
        var formats = logger.Entries.Select(e => e.OriginalFormat).Distinct(StringComparer.Ordinal).ToList();
        Assert.AreEqual(2, formats.Count, "Start and completion should use distinct message templates, not a shared {Prefix} template.");
    }

    [TestMethod]
    public async Task Handle_TransientException_LogsAtWarningNotError()
    {
        var logger = new CapturingLogger();
        var handler = new TransientThrowingHandler(logger);
        var ctx = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-tr-1",
                MessageId = "msg-tr-1",
                SessionId = "sess-tr-1",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.EventRequest,
            },
            new InMemorySessionState());

        await handler.Handle(ctx);

        Assert.IsFalse(logger.Entries.Any(e => e.Level == LogLevel.Error), "Recoverable transient retries should log at Warning, not Error.");
        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("Transient Error", StringComparison.Ordinal)));
    }

    private sealed class TransientThrowingHandler(ILogger logger) : MessageHandler(logger)
    {
        public override Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
            throw new TransientException("blip", new TimeoutException("timeout"));
    }

    private sealed class NoopEventContextHandler : IEventContextHandler
    {
        public Task Handle(IMessageContext messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopResponseService : IResponseService
    {
        public Task SendResolutionResponse(IMessageContext messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendErrorResponse(IMessageContext messageContext, Exception exception, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendDeadLetterResponse(IMessageContext messageContext, string reason, Exception? exception, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendDeferralResponse(IMessageContext messageContext, SessionBlockedException exception, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendContinuationRequestToSelf(IMessageContext deferredMessageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendUnsupportedResponse(IMessageContext messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendSkipResponse(IMessageContext messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendRetryResponse(IMessageContext messageContext, int messageDelayMinutes, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendToDeferredSubscription(IMessageContext messageContext, int deferralSequence, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendProcessDeferredRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendPendingHandoffResponse(IMessageContext messageContext, HandoffMetadata handoff, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string? OriginalFormat, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string? format = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> kvs)
            {
                format = kvs.FirstOrDefault(k => k.Key == "{OriginalFormat}").Value?.ToString();
            }

            Entries.Add((logLevel, format, formatter(state, exception)));
        }
    }
}
