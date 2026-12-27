#pragma warning disable CA1707, CA1515, CA2007
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Extensions;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.Testing;

namespace NimBus.Core.Tests;

/// <summary>
/// A <see cref="TransientException"/> on the last delivery the subscription allows is
/// dead-lettered by NimBus with a notification to the Resolver, instead of being abandoned
/// into a broker <c>MaxDeliveryCountExceeded</c> dead-letter that the Resolver never hears of.
/// </summary>
public partial class StrictMessageHandlerTests
{
    private const string TransientRetriesExhausted = "TransientRetriesExhausted";

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_NotifiesResolverThenDeadLetters()
    {
        var trace = new OperationTrace();
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.Trace = trace;
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        var failure = new TransientException("database unavailable");
        var response = new FakeResponseService(trace);
        var sut = CreateHandler(new FakeEventContextHandler { ThrowOnHandle = failure }, response);

        await sut.Handle(ctx);

        Assert.AreEqual(1, response.DeadLetterCalls);
        Assert.AreEqual(TransientRetriesExhausted, response.LastDeadLetterReason);
        Assert.AreSame(failure, response.LastDeadLetterException);
        Assert.AreEqual(1, ctx.DeadLetterCalls);
        Assert.AreEqual(TransientRetriesExhausted, ctx.LastDeadLetterReason);
        Assert.AreSame(failure, ctx.LastDeadLetterException);
        Assert.AreEqual(0, ctx.AbandonCalls);
        trace.AssertInOrder("event-1.response-dead-letter", "event-1.dead-letter");
    }

    [TestMethod]
    public async Task TransientFailure_BelowLastDelivery_AbandonsWithoutDeadLetter()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount - 1;
        var failure = new TransientException("database unavailable");
        var response = new FakeResponseService();
        var sut = CreateHandler(new FakeEventContextHandler { ThrowOnHandle = failure }, response);

        await sut.Handle(ctx);

        Assert.AreEqual(1, ctx.AbandonCalls);
        Assert.AreSame(failure, ctx.LastAbandonException);
        Assert.AreEqual(0, response.DeadLetterCalls);
        Assert.AreEqual(0, ctx.DeadLetterCalls);
    }

    [TestMethod]
    public async Task TransientFailure_WithoutDeliveryCount_AbandonsWithoutDeadLetter()
    {
        var ctx = new InMemoryMessageContext(
            new Message
            {
                EventId = "event-1",
                MessageId = "message-1",
                SessionId = "session-1",
                To = "AnalyticsEndpoint",
                EventTypeId = "OrderPlaced",
                MessageType = MessageType.EventRequest,
                MessageContent = new MessageContent
                {
                    EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{}" },
                },
            },
            new InMemorySessionState());
        Assert.IsNotInstanceOfType<IMessageDeliveryContext>(ctx);
        var response = new FakeResponseService();
        var sut = CreateHandler(new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") }, response);

        await sut.Handle(ctx);

        Assert.IsTrue(ctx.IsAbandoned);
        Assert.IsFalse(ctx.IsDeadLettered);
        Assert.AreEqual(0, response.DeadLetterCalls);
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_NotificationFails_StillDeadLettersAndLogsOneError()
    {
        var logger = new RecordingLogger();
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        var notificationFailure = new InvalidOperationException("resolver topic unavailable");
        var response = new FakeResponseService { ThrowOnDeadLetter = notificationFailure };
        var sut = new StrictMessageHandler(
            new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") }, response, logger);

        await sut.Handle(ctx);

        Assert.AreEqual(1, ctx.DeadLetterCalls);
        Assert.AreEqual(TransientRetriesExhausted, ctx.LastDeadLetterReason);
        Assert.AreEqual(0, ctx.AbandonCalls);
        var notificationErrors = logger.Entries
            .Where(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, notificationFailure))
            .ToList();
        Assert.HasCount(1, notificationErrors);
        StringAssert.Contains(notificationErrors[0].Message, "event-1");
        StringAssert.Contains(notificationErrors[0].Message, "message-1");
        StringAssert.Contains(notificationErrors[0].Message, "session-1");
        Assert.IsFalse(logger.Entries.Any(e => e.Level == LogLevel.Warning && ReferenceEquals(e.Exception, notificationFailure)));
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_DeadLetterFails_LogsErrorWithoutThrowingOrNotifyingObservers()
    {
        var logger = new RecordingLogger();
        var observer = new RecordingLifecycleObserver();
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        ctx.ThrowOnDeadLetter = new TimeoutException("dead-letter timed out");
        var sut = new StrictMessageHandler(
            new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") },
            new FakeResponseService(),
            logger,
            lifecycleNotifier: new MessageLifecycleNotifier([observer]));

        await sut.Handle(ctx);

        Assert.AreEqual(0, observer.DeadLetteredCalls);
        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Error && e.Exception is TimeoutException));
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_WithoutResponseService_StillDeadLetters()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        var sut = new ThrowingTransientMessageHandler();

        await sut.Handle(ctx);

        Assert.AreEqual(1, ctx.DeadLetterCalls);
        Assert.AreEqual(TransientRetriesExhausted, ctx.LastDeadLetterReason);
        Assert.AreEqual(0, ctx.AbandonCalls);
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_ReleasesSessionBlockBeforeDeadLetter()
    {
        var trace = new OperationTrace();
        var ctx = CreateContext(messageType: MessageType.RetryRequest);
        ctx.Trace = trace;
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        ctx.IsSessionBlockedByThisResult = true;
        ctx.HasUnreplayedResult = true;
        var response = new FakeResponseService(trace);
        var sut = CreateHandler(new FakeEventContextHandler(trace) { ThrowOnHandle = new TransientException("transient") }, response);

        await sut.Handle(ctx);

        Assert.AreEqual(1, ctx.UnblockSessionCalls);
        Assert.AreEqual(1, response.ProcessDeferredCalls);
        Assert.AreEqual(0, ctx.BlockSessionCalls);
        Assert.AreEqual(1, ctx.DeadLetterCalls);
        Assert.AreEqual(0, ctx.AbandonCalls);
        trace.AssertInOrder(
            "event-1.handler",
            "event-1.unblock",
            "event-1.response-process-deferred",
            "event-1.response-dead-letter",
            "event-1.dead-letter");
    }

    [TestMethod]
    [DataRow(MessageType.RetryRequest)]
    [DataRow(MessageType.ResubmissionRequest)]
    public async Task TransientFailure_OnLastDelivery_DrainRequestFails_StillNotifiesResolverAndDeadLettersAndLogsOneError(MessageType messageType)
    {
        var trace = new OperationTrace();
        var logger = new RecordingLogger();
        var observer = new RecordingLifecycleObserver();
        var ctx = CreateContext(
            messageType: messageType,
            from: messageType == MessageType.ResubmissionRequest ? Constants.ManagerId : "StorefrontEndpoint");
        ctx.Trace = trace;
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        ctx.IsSessionBlockedByThisResult = true;
        ctx.HasUnreplayedResult = true;
        var failure = new TransientException("transient");
        var drainFailure = new TransientException("drain topic unavailable");
        var response = new FakeResponseService(trace) { ThrowOnProcessDeferred = drainFailure };
        var sut = new StrictMessageHandler(
            new FakeEventContextHandler(trace) { ThrowOnHandle = failure },
            response,
            logger,
            lifecycleNotifier: new MessageLifecycleNotifier([observer]));

        await sut.Handle(ctx);

        Assert.AreEqual(1, ctx.UnblockSessionCalls);
        Assert.AreEqual(1, response.ProcessDeferredCalls);
        Assert.AreEqual(1, response.DeadLetterCalls);
        Assert.AreEqual(TransientRetriesExhausted, response.LastDeadLetterReason);
        Assert.AreSame(failure, response.LastDeadLetterException);
        Assert.AreEqual(1, ctx.DeadLetterCalls);
        Assert.AreEqual(TransientRetriesExhausted, ctx.LastDeadLetterReason);
        Assert.AreSame(failure, ctx.LastDeadLetterException);
        Assert.AreEqual(0, ctx.AbandonCalls);
        Assert.AreEqual(1, observer.DeadLetteredCalls);
        trace.AssertInOrder(
            "event-1.handler",
            "event-1.unblock",
            "event-1.response-process-deferred",
            "event-1.response-dead-letter",
            "event-1.dead-letter");

        var drainErrors = logger.Entries
            .Where(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, drainFailure))
            .ToList();
        Assert.HasCount(1, drainErrors);
        StringAssert.Contains(drainErrors[0].Message, "event-1", StringComparison.Ordinal);
        StringAssert.Contains(drainErrors[0].Message, "message-1", StringComparison.Ordinal);
        StringAssert.Contains(drainErrors[0].Message, "session-1", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_UnblockFails_DoesNotNotifyResolverOrDeadLetter()
    {
        var logger = new RecordingLogger();
        var observer = new RecordingLifecycleObserver();
        var ctx = CreateContext(messageType: MessageType.RetryRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        ctx.IsSessionBlockedByThisResult = true;
        ctx.HasUnreplayedResult = true;
        var unblockFailure = new TransientException("session lock lost");
        ctx.ThrowOnUnblockSession = unblockFailure;
        var response = new FakeResponseService();
        var sut = new StrictMessageHandler(
            new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") },
            response,
            logger,
            lifecycleNotifier: new MessageLifecycleNotifier([observer]));

        await sut.Handle(ctx);

        Assert.AreEqual(1, ctx.UnblockSessionCalls);
        Assert.AreEqual(0, response.ProcessDeferredCalls);
        Assert.AreEqual(0, response.DeadLetterCalls);
        Assert.AreEqual(0, ctx.DeadLetterCalls);
        Assert.AreEqual(0, ctx.AbandonCalls);
        Assert.AreEqual(0, observer.DeadLetteredCalls);
        Assert.IsTrue(logger.Entries.Any(e => e.Level == LogLevel.Error && ReferenceEquals(e.Exception, unblockFailure)));
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_DrainRequestCancelledByCaller_RethrowsWithoutDeadLetter()
    {
        using var cts = new CancellationTokenSource();
        var ctx = CreateContext(messageType: MessageType.RetryRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        ctx.IsSessionBlockedByThisResult = true;
        ctx.HasUnreplayedResult = true;
        var response = new FakeResponseService
        {
            OnProcessDeferred = () => cts.Cancel(),
            ThrowOnProcessDeferred = new OperationCanceledException(cts.Token),
        };
        var sut = CreateHandler(new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") }, response);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => sut.Handle(ctx, cts.Token));

        Assert.AreEqual(1, ctx.UnblockSessionCalls);
        Assert.AreEqual(1, response.ProcessDeferredCalls);
        Assert.AreEqual(0, response.DeadLetterCalls);
        Assert.AreEqual(0, ctx.DeadLetterCalls);
    }

    [TestMethod]
    public async Task TransientFailure_OnLastDelivery_SessionNotBlockedByThis_DoesNotUnblock()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount;
        ctx.IsSessionBlockedByThisResult = false;
        var response = new FakeResponseService();
        var sut = CreateHandler(new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") }, response);

        await sut.Handle(ctx);

        Assert.AreEqual(0, ctx.UnblockSessionCalls);
        Assert.AreEqual(0, ctx.BlockSessionCalls);
        Assert.AreEqual(0, response.ProcessDeferredCalls);
        Assert.AreEqual(1, ctx.DeadLetterCalls);
    }

    [TestMethod]
    public async Task TransientFailure_BelowLastDelivery_LeavesSessionBlockUntouched()
    {
        var ctx = CreateContext(messageType: MessageType.RetryRequest);
        ctx.DeliveryCount = Constants.ServiceBusMaxDeliveryCount - 1;
        ctx.IsSessionBlockedByThisResult = true;
        ctx.HasUnreplayedResult = true;
        var response = new FakeResponseService();
        var sut = CreateHandler(new FakeEventContextHandler { ThrowOnHandle = new TransientException("transient") }, response);

        await sut.Handle(ctx);

        Assert.AreEqual(0, ctx.UnblockSessionCalls);
        Assert.AreEqual(0, ctx.BlockSessionCalls);
        Assert.AreEqual(0, response.ProcessDeferredCalls);
        Assert.AreEqual(1, ctx.AbandonCalls);
        Assert.AreEqual(0, ctx.DeadLetterCalls);
    }

    [TestMethod]
    [DataRow(Constants.ServiceBusMaxDeliveryCount, true)]
    [DataRow(Constants.ServiceBusMaxDeliveryCount - 1, false)]
    public async Task TransientFailure_NotifiesLifecycleObservers(int deliveryCount, bool lastDelivery)
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeliveryCount = deliveryCount;
        var failure = new TransientException("transient");
        var observer = new RecordingLifecycleObserver();
        var sut = new StrictMessageHandler(
            new FakeEventContextHandler { ThrowOnHandle = failure },
            new FakeResponseService(),
            NullLogger.Instance,
            lifecycleNotifier: new MessageLifecycleNotifier([observer]));

        await sut.Handle(ctx);

        Assert.AreEqual(1, observer.FailedCalls);
        Assert.AreSame(failure, observer.LastFailure);
        Assert.AreEqual(lastDelivery ? 1 : 0, observer.DeadLetteredCalls);
        if (lastDelivery)
        {
            Assert.AreEqual(TransientRetriesExhausted, observer.LastDeadLetterReason);
            Assert.AreSame(failure, observer.LastDeadLetterException);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, exception, formatter(state, exception)));
    }

    private sealed class ThrowingTransientMessageHandler() : MessageHandler(NullLogger.Instance)
    {
        public override Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
            throw new TransientException("transient");
    }
}
