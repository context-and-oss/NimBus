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
        var debugEntries = logger.Entries.Where(e => e.Level == LogLevel.Debug).ToList();
        Assert.AreEqual(2, debugEntries.Count);
        Assert.AreEqual(
            "Handling EventRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}",
            debugEntries[0].OriginalFormat);
        Assert.AreEqual(
            "Successfully processed EventRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}",
            debugEntries[1].OriginalFormat);
    }

    [TestMethod]
    public async Task HandleEventRequest_Heartbeat_LogsCompletionAtDebugNotInformation()
    {
        var logger = new CapturingLogger();
        var sut = new StrictMessageHandler(new NoopEventContextHandler(), new NoopResponseService(), logger);
        var ctx = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-hb-1",
                MessageId = "msg-hb-1",
                SessionId = "sess-hb-1",
                EventTypeId = NimBus.Core.Events.Heartbeat.EventTypeId,
                MessageType = MessageType.EventRequest,
            },
            new InMemorySessionState());

        await sut.Handle(ctx);

        Assert.IsFalse(logger.Entries.Any(e => e.Level >= LogLevel.Information), "Heartbeat completion should not emit Information+ logs.");
        var debugEntries = logger.Entries.Where(e => e.Level == LogLevel.Debug).ToList();
        Assert.AreEqual(2, debugEntries.Count);
        Assert.AreEqual(
            "Handling EventRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}",
            debugEntries[0].OriginalFormat);
        Assert.AreEqual(
            "Successfully processed Heartbeat. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}",
            debugEntries[1].OriginalFormat);
    }

    [TestMethod]
    public async Task HandleRetryRequest_SessionNotBlocked_WhenInformationDisabled_SkipsEventTypeIdEvaluationAndCompletes()
    {
        var logger = new CapturingLogger(minLevel: LogLevel.Warning);
        var sut = new StrictMessageHandler(new NoopEventContextHandler(), new NoopResponseService(), logger);
        var inner = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-retry-unblocked",
                MessageId = "msg-retry-unblocked",
                SessionId = "sess-retry-unblocked",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.RetryRequest,
            },
            new InMemorySessionState());
        var ctx = new ThrowingEventTypeIdContext(inner);

        await sut.Handle(ctx);

        Assert.IsTrue(inner.IsCompleted, "Retry settlement must complete even when EventTypeId throws and Information logging is disabled.");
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

    private sealed class ThrowingEventTypeIdContext(InMemoryMessageContext inner) : IMessageContext
    {
        public string EventId => inner.EventId;
        public string To => inner.To;
        public string SessionId => inner.SessionId;
        public string? CorrelationId => inner.CorrelationId;
        public string MessageId => inner.MessageId;
        public MessageType MessageType => inner.MessageType;
        public MessageContent MessageContent => inner.MessageContent;
        public string? ParentMessageId => inner.ParentMessageId;
        public string? OriginatingMessageId => inner.OriginatingMessageId;
        public int? RetryCount => inner.RetryCount;
        public string? From => inner.From;
        public string? OriginatingFrom => inner.OriginatingFrom;
        public string EventTypeId => throw new InvalidOperationException("Corrupted EventTypeId");
        public string? OriginalSessionId => inner.OriginalSessionId;
        public int? DeferralSequence => inner.DeferralSequence;
        public string? ReplyTo => inner.ReplyTo;
        public string? ReplyToSessionId => inner.ReplyToSessionId;
        public string? InboxMessageId => inner.InboxMessageId;
        public string? RoutingKey => inner.RoutingKey;
        public DateTime EnqueuedTimeUtc => inner.EnqueuedTimeUtc;
        public string? DeadLetterReason => inner.DeadLetterReason;
        public string? DeadLetterErrorDescription => inner.DeadLetterErrorDescription;
        public bool IsDeferred => inner.IsDeferred;
        public int ThrottleRetryCount => inner.ThrottleRetryCount;
        public string? HandoffReason => inner.HandoffReason;
        public string? ExternalJobId => inner.ExternalJobId;
        public DateTime? ExpectedBy => inner.ExpectedBy;
        public long? QueueTimeMs { get => inner.QueueTimeMs; set => inner.QueueTimeMs = value; }
        public long? ProcessingTimeMs { get => inner.ProcessingTimeMs; set => inner.ProcessingTimeMs = value; }
        public DateTime? HandlerStartedAtUtc { get => inner.HandlerStartedAtUtc; set => inner.HandlerStartedAtUtc = value; }
        public HandlerOutcome HandlerOutcome { get => inner.HandlerOutcome; set => inner.HandlerOutcome = value; }
        public HandoffMetadata? HandoffMetadata { get => inner.HandoffMetadata; set => inner.HandoffMetadata = value; }
        public Exception? HandledFailure { get => inner.HandledFailure; set => inner.HandledFailure = value; }
        public Task Complete(CancellationToken cancellationToken = default) => inner.Complete(cancellationToken);
        public Task Abandon(TransientException exception) => inner.Abandon(exception);
        public Task DeadLetter(string reason, Exception? exception = null, CancellationToken cancellationToken = default) => inner.DeadLetter(reason, exception, cancellationToken);
        public Task BlockSession(CancellationToken cancellationToken = default) => inner.BlockSession(cancellationToken);
        public Task UnblockSession(CancellationToken cancellationToken = default) => inner.UnblockSession(cancellationToken);
        public Task<bool> IsSessionBlocked(CancellationToken cancellationToken = default) => inner.IsSessionBlocked(cancellationToken);
        public Task<bool> IsSessionBlockedByThis(CancellationToken cancellationToken = default) => inner.IsSessionBlockedByThis(cancellationToken);
        public Task<bool> IsSessionBlockedByEventId(CancellationToken cancellationToken = default) => inner.IsSessionBlockedByEventId(cancellationToken);
        public Task IncrementDeferredCount(CancellationToken cancellationToken = default) => inner.IncrementDeferredCount(cancellationToken);
        public Task DecrementDeferredCount(CancellationToken cancellationToken = default) => inner.DecrementDeferredCount(cancellationToken);
        public Task<int> GetDeferredCount(CancellationToken cancellationToken = default) => inner.GetDeferredCount(cancellationToken);
        public Task<bool> HasDeferredMessages(CancellationToken cancellationToken = default) => inner.HasDeferredMessages(cancellationToken);
        public Task<string?> GetBlockedByEventId(CancellationToken cancellationToken = default) => inner.GetBlockedByEventId(cancellationToken);
        public Task<int> GetNextDeferralSequenceAndIncrement(CancellationToken cancellationToken = default) => inner.GetNextDeferralSequenceAndIncrement(cancellationToken);
        public Task ResetDeferredCount(CancellationToken cancellationToken = default) => inner.ResetDeferredCount(cancellationToken);
        public Task ScheduleRedelivery(TimeSpan delay, int attempt, CancellationToken cancellationToken = default) => inner.ScheduleRedelivery(delay, attempt, cancellationToken);
    }

    private sealed class CapturingLogger(LogLevel minLevel = LogLevel.Trace) : ILogger
    {
        public List<(LogLevel Level, string? OriginalFormat, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            string? format = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> kvs)
            {
                format = kvs.FirstOrDefault(k => k.Key == "{OriginalFormat}").Value?.ToString();
            }

            Entries.Add((logLevel, format, formatter(state, exception)));
        }
    }
}
