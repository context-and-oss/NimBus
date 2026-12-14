#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Extensions;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.Core.Pipeline;
using NimBus.Testing;

namespace NimBus.Core.Tests.Messages;

[TestClass]
public sealed class MessageHandlerLoggingTests
{
    [TestMethod]
    public async Task Handle_OpensMessageLogScope_WithCorrelationPropertiesAndNoPayload()
    {
        var logger = new ScopeCapturingLogger();
        IReadOnlyDictionary<string, object?>? observedInHandler = null;
        var handler = new CapturingMessageHandler(logger, () => observedInHandler = logger.CurrentScope);

        var context = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-123",
                MessageId = "msg-456",
                SessionId = "sess-789",
                CorrelationId = "corr-012",
                EventTypeId = "OrderPlaced",
                From = "Storefront",
                To = "Billing",
                MessageType = MessageType.EventRequest,
                DeferralSequence = 1,
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{\"secret\":\"pii\"}" },
                },
            },
            new InMemorySessionState());

        await handler.Handle(context);

        Assert.IsNotNull(observedInHandler, "Handler execution should run inside a BeginScope.");
        Assert.AreEqual("evt-123", observedInHandler[MessageLogScope.EventIdKey]);
        Assert.AreEqual("msg-456", observedInHandler[MessageLogScope.MessageIdKey]);
        Assert.AreEqual("sess-789", observedInHandler[MessageLogScope.SessionIdKey]);
        Assert.AreEqual("corr-012", observedInHandler[MessageLogScope.CorrelationIdKey]);
        Assert.AreEqual("OrderPlaced", observedInHandler[MessageLogScope.EventTypeIdKey]);
        Assert.AreEqual("Storefront", observedInHandler[MessageLogScope.FromKey]);
        Assert.AreEqual("Billing", observedInHandler[MessageLogScope.ToKey]);
        Assert.AreEqual(nameof(MessageType.EventRequest), observedInHandler[MessageLogScope.MessageTypeKey]);
        Assert.AreEqual(true, observedInHandler[MessageLogScope.IsDeferredKey]);
        Assert.IsFalse(observedInHandler.ContainsKey("NimBus.EventJson"), "Raw payload must never enter log scopes.");
        Assert.IsNull(logger.CurrentScope, "Scope must be disposed after Handle completes.");
    }

    [TestMethod]
    public async Task Handle_PermanentFailureWithMissingEventId_StillDeadLettersWithoutThrowingInLogging()
    {
        var logger = new ScopeCapturingLogger();
        var handler = new ThrowingMessageHandler(
            logger,
            new PermanentFailureException(new InvalidOperationException("missing source")));
        var context = new MissingEventIdMessageContext();

        await handler.Handle(context);

        Assert.IsTrue(context.IsDeadLettered, "Malformed message missing EventId must still be dead-lettered.");
        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("Permanent failure", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Handle_AlreadyDeadLetteredWithMissingEventId_LogsWithoutThrowing()
    {
        var logger = new ScopeCapturingLogger();
        var handler = new ThrowingMessageHandler(
            logger,
            new MessageAlreadyDeadLetteredException("ValidationFailed"));
        var context = new MissingEventIdMessageContext();

        await handler.Handle(context);

        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("already dead-lettered", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Handle_PermanentFailure_DeadLetterObserverThrows_LogsObserverWarningNotDeadLetterFailure()
    {
        var logger = new ScopeCapturingLogger();
        var observer = new ThrowingDeadLetterObserver();
        var handler = new ThrowingMessageHandler(
            logger,
            new PermanentFailureException(new FormatException("bad json")),
            new MessageLifecycleNotifier([observer]));
        var context = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-obs-1",
                MessageId = "msg-obs-1",
                SessionId = "sess-obs-1",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.EventRequest,
            },
            new InMemorySessionState());

        await handler.Handle(context);

        Assert.IsTrue(context.IsDeadLettered);
        Assert.IsFalse(
            logger.Entries.Any(e => e.Message.Contains("Failed to dead-letter permanent failure message", StringComparison.Ordinal)),
            "Observer failure after a successful dead-letter must not log a dead-letter failure error.");
        Assert.IsTrue(
            logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("lifecycle observer failed", StringComparison.Ordinal)),
            "Observer failure after dead-lettering should log a dedicated warning.");
    }

    private sealed class CapturingMessageHandler(ILogger logger, Action onHandle) : MessageHandler(logger)
    {
        public override Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
        {
            onHandle();
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingMessageHandler(
        ILogger logger,
        Exception exception,
        MessageLifecycleNotifier? lifecycleNotifier = null)
        : MessageHandler(logger, pipeline: null, lifecycleNotifier: lifecycleNotifier)
    {
        public override Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
            throw exception;
    }

    private sealed class ThrowingDeadLetterObserver : IMessageLifecycleObserver
    {
        public Task OnMessageDeadLettered(MessageLifecycleContext context, string reason, Exception? exception, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("observer blew up");
    }

    private sealed class MissingEventIdMessageContext : InMemoryMessageContext, IMessage
    {
        public MissingEventIdMessageContext()
            : base(
                new Message
                {
                    MessageId = "msg-no-event-id",
                    SessionId = "sess-1",
                    EventTypeId = "Unknown",
                    MessageType = MessageType.EventRequest,
                },
                new InMemorySessionState())
        {
        }

        string IMessage.EventId => throw new InvalidMessageException("EventId is not defined.");
    }

    private sealed class ScopeCapturingLogger : ILogger
    {
        private readonly Stack<IReadOnlyDictionary<string, object?>> _scopes = new();

        public IReadOnlyDictionary<string, object?>? CurrentScope => _scopes.Count > 0 ? _scopes.Peek() : null;

        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                var dict = pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                _scopes.Push(dict);
                return new ScopePop(_scopes);
            }

            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));

        private sealed class ScopePop(Stack<IReadOnlyDictionary<string, object?>> scopes) : IDisposable
        {
            public void Dispose()
            {
                if (scopes.Count > 0)
                {
                    scopes.Pop();
                }
            }
        }
    }
}
