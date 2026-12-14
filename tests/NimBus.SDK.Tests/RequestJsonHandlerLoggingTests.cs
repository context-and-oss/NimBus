#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.SDK.EventHandlers;
using NimBus.Testing;

namespace NimBus.SDK.Tests;

[TestClass]
public sealed class RequestJsonHandlerLoggingTests
{
    [TestMethod]
    public async Task Handle_ErrorReplyDispatchFails_LogsWarningAndRethrowsOriginalFailure()
    {
        var handlerFailure = new InvalidOperationException("business rule failed");
        var replyFailure = new TimeoutException("broker unreachable");
        var logger = new CapturingLogger();
        var sut = new RequestJsonHandler<SampleRequest, SampleResponse>(
            new ThrowingRequestHandler(handlerFailure),
            new ThrowingReplyDispatcher(replyFailure),
            logger);

        var context = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-req-1",
                MessageId = "msg-req-1",
                SessionId = "sess-req-1",
                CorrelationId = "corr-req-1",
                To = "Billing",
                ReplyTo = "Storefront",
                ReplyToSessionId = "reply-sess-1",
                EventTypeId = nameof(SampleRequest),
                MessageType = MessageType.EventRequest,
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = nameof(SampleRequest), EventJson = "{}" },
                },
            },
            new InMemorySessionState());

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => sut.Handle(context));
        Assert.AreSame(handlerFailure, thrown);

        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.AreSame(replyFailure, warning.Exception);
        StringAssert.Contains(warning.Message, nameof(SampleRequest), StringComparison.Ordinal);
        StringAssert.Contains(warning.Message, "Storefront", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Handle_ErrorReplyDispatchFailsAndLoggerThrows_StillRethrowsOriginalFailure()
    {
        var handlerFailure = new InvalidOperationException("business rule failed");
        var replyFailure = new TimeoutException("broker unreachable");
        var sut = new RequestJsonHandler<SampleRequest, SampleResponse>(
            new ThrowingRequestHandler(handlerFailure),
            new ThrowingReplyDispatcher(replyFailure),
            new ThrowingLogger());

        var context = new InMemoryMessageContext(
            new Message
            {
                EventId = "evt-req-2",
                MessageId = "msg-req-2",
                SessionId = "sess-req-2",
                CorrelationId = "corr-req-2",
                To = "Billing",
                ReplyTo = "Storefront",
                ReplyToSessionId = "reply-sess-2",
                EventTypeId = nameof(SampleRequest),
                MessageType = MessageType.EventRequest,
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = nameof(SampleRequest), EventJson = "{}" },
                },
            },
            new InMemorySessionState());

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => sut.Handle(context));
        Assert.AreSame(handlerFailure, thrown, "A failing logger must never replace the original handler failure.");
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("sink crashed");
    }

    private sealed class SampleRequest : Event;

    private sealed class SampleResponse;

    private sealed class ThrowingRequestHandler(Exception ex) : IRequestHandler<SampleRequest, SampleResponse>
    {
        public Task<SampleResponse> Handle(SampleRequest request, CancellationToken cancellationToken = default) =>
            throw ex;
    }

    private sealed class ThrowingReplyDispatcher(Exception ex) : IReplyDispatcher
    {
        public Task SendReplyAsync(ReplyMessage reply, CancellationToken cancellationToken = default) => throw ex;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
