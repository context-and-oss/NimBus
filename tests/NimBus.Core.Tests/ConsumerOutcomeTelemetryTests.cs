#pragma warning disable CA1707, CA1515, CA2007
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.Testing;

namespace NimBus.Core.Tests;

/// <summary>
/// The consumer instrumentation reports the outcome the subscriber handler chain actually
/// settled, not <c>completed</c> for every delivery that returned normally. Each test drives
/// the real <see cref="StrictMessageHandler"/> and <see cref="MessageHandler"/> chain inside
/// <see cref="NimBusConsumerInstrumentation.RunAsync"/>, as <c>ServiceBusAdapter</c> does.
/// </summary>
public partial class StrictMessageHandlerTests
{
    [TestMethod]
    public async Task ConsumerOutcome_HandlerSucceeds_ReportsCompletedAndOk()
    {
        var result = await RunThroughInstrumentation(new FakeEventContextHandler());

        result.AssertOutcome(ConsumerOutcome.Completed, ActivityStatusCode.Ok, expectedErrorType: null);
        Assert.IsTrue(result.Context.IsCompleted);
    }

    [TestMethod]
    public async Task ConsumerOutcome_HandlerFails_ReportsFailedAndError()
    {
        var handler = new FakeEventContextHandler { ThrowOnHandle = new InvalidOperationException("handler failure") };

        var result = await RunThroughInstrumentation(handler);

        result.AssertOutcome(ConsumerOutcome.Failed, ActivityStatusCode.Error, typeof(InvalidOperationException).FullName);
    }

    [TestMethod]
    public async Task ConsumerOutcome_TransientFailure_ReportsAbandonedAndError()
    {
        var handler = new FakeEventContextHandler { ThrowOnHandle = new TransientException("broker hiccup", new TimeoutException("timed out")) };

        var result = await RunThroughInstrumentation(handler);

        result.AssertOutcome(ConsumerOutcome.Abandoned, ActivityStatusCode.Error, typeof(TimeoutException).FullName);
        Assert.IsTrue(result.Context.IsAbandoned);
    }

    [TestMethod]
    public async Task ConsumerOutcome_PermanentFailure_ReportsDeadLetteredAndError()
    {
        var handler = new FakeEventContextHandler { ThrowOnHandle = new PermanentFailureException(new FormatException("bad payload")) };

        var result = await RunThroughInstrumentation(handler);

        result.AssertOutcome(ConsumerOutcome.DeadLettered, ActivityStatusCode.Error, typeof(FormatException).FullName);
        Assert.IsTrue(result.Context.IsDeadLettered);
    }

    [TestMethod]
    public async Task ConsumerOutcome_SessionBlocked_ReportsDeferredAndOkWithoutErrorType()
    {
        var handler = new FakeEventContextHandler();
        var session = new InMemorySessionState { BlockedByEventId = "blocking-event" };

        var result = await RunThroughInstrumentation(handler, session: session);

        result.AssertOutcome(ConsumerOutcome.Deferred, ActivityStatusCode.Ok, expectedErrorType: null);
        Assert.AreEqual(0, handler.HandleCalls);
    }

    [TestMethod]
    public async Task ConsumerOutcome_ParkedBehindReplays_ReportsDeferredAndOk()
    {
        var handler = new FakeEventContextHandler();
        var session = new InMemorySessionState { NextDeferralSequence = 1, DeferredCount = 1 };

        var result = await RunThroughInstrumentation(handler, session: session);

        result.AssertOutcome(ConsumerOutcome.Deferred, ActivityStatusCode.Ok, expectedErrorType: null);
        Assert.AreEqual(0, handler.HandleCalls);
    }

    [TestMethod]
    public async Task ConsumerOutcome_InboxDuplicate_ReportsDuplicateAndOk()
    {
        var handler = new FakeEventContextHandler();

        var result = await RunThroughInstrumentation(handler, inboxStore: new FakeInboxStore { HasProcessed = true });

        result.AssertOutcome(ConsumerOutcome.Duplicate, ActivityStatusCode.Ok, expectedErrorType: null);
        Assert.AreEqual(0, handler.HandleCalls);
    }

    [TestMethod]
    public async Task ConsumerOutcome_DiscardedFailure_ReportsFailedAndError()
    {
        var handler = new FakeEventContextHandler { ThrowOnHandle = new InvalidOperationException("ignore me") };

        var result = await RunThroughInstrumentation(handler, classifier: new DiscardEverythingClassifier());

        result.AssertOutcome(ConsumerOutcome.Failed, ActivityStatusCode.Error, typeof(InvalidOperationException).FullName);
    }

    [TestMethod]
    public async Task ConsumerOutcome_FailedRetryRequest_ReportsFailedAndError()
    {
        var handler = new FakeEventContextHandler { ThrowOnHandle = new InvalidOperationException("still failing") };
        var session = new InMemorySessionState { BlockedByEventId = "event-1" };

        var result = await RunThroughInstrumentation(handler, session: session, messageType: MessageType.RetryRequest, from: Constants.ManagerId);

        result.AssertOutcome(ConsumerOutcome.Failed, ActivityStatusCode.Error, typeof(InvalidOperationException).FullName);
    }

    [TestMethod]
    public async Task ConsumerOutcome_UnexpectedFailure_ReportsDeadLetteredAndError()
    {
        // An unknown message type is not handled by StrictMessageHandler: MessageHandler
        // dead-letters the UnsupportedMessageTypeException it throws.
        var result = await RunThroughInstrumentation(new FakeEventContextHandler(), messageType: MessageType.ProcessDeferredRequest);

        result.AssertOutcome(ConsumerOutcome.DeadLettered, ActivityStatusCode.Error, typeof(UnsupportedMessageTypeException).FullName);
    }

    [TestMethod]
    public async Task ConsumerOutcome_HandlerReturnsWithoutRecording_ReportsCompleted()
    {
        using var capture = ConsumerTelemetryCapture.Start();
        var context = NewInMemoryContext(MessageType.EventRequest, "StorefrontEndpoint", new InMemorySessionState(), capture.Destination);

        await NimBusConsumerInstrumentation.RunAsync(context, MessagingSystem.InMemory, _ => Task.CompletedTask);

        new OutcomeResult(capture, context).AssertOutcome(ConsumerOutcome.Completed, ActivityStatusCode.Ok, expectedErrorType: null);
    }

    [TestMethod]
    public async Task ConsumerOutcome_EscapedException_OverridesRecordedOutcome()
    {
        using var capture = ConsumerTelemetryCapture.Start();
        var context = NewInMemoryContext(MessageType.EventRequest, "StorefrontEndpoint", new InMemorySessionState(), capture.Destination);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NimBusConsumerInstrumentation.RunAsync(context, MessagingSystem.InMemory, _ =>
            {
                context.SettledOutcome = ConsumerOutcome.Duplicate;
                throw new InvalidOperationException("escaped");
            }));

        var result = new OutcomeResult(capture, context);
        result.AssertOutcome(ConsumerOutcome.Failed, ActivityStatusCode.Error, typeof(InvalidOperationException).FullName);
        Assert.IsTrue(result.Span.Events.Any(e => e.Name == "exception"));
    }

    [TestMethod]
    public async Task ConsumerOutcome_UnknownRecordedValue_IsNotEmitted()
    {
        using var capture = ConsumerTelemetryCapture.Start();
        var context = NewInMemoryContext(MessageType.EventRequest, "StorefrontEndpoint", new InMemorySessionState(), capture.Destination);

        await NimBusConsumerInstrumentation.RunAsync(context, MessagingSystem.InMemory, _ =>
        {
            context.SettledOutcome = "made_up";
            return Task.CompletedTask;
        });

        new OutcomeResult(capture, context).AssertOutcome(ConsumerOutcome.Completed, ActivityStatusCode.Ok, expectedErrorType: null);
    }

    private static async Task<OutcomeResult> RunThroughInstrumentation(
        FakeEventContextHandler handler,
        InMemorySessionState? session = null,
        FakeInboxStore? inboxStore = null,
        IFailureDispositionClassifier? classifier = null,
        MessageType messageType = MessageType.EventRequest,
        string from = "StorefrontEndpoint")
    {
        using var capture = ConsumerTelemetryCapture.Start();
        var context = NewInMemoryContext(messageType, from, session ?? new InMemorySessionState(), capture.Destination);
        var sut = new StrictMessageHandler(
            handler,
            new FakeResponseService(),
            NullLogger.Instance,
            retryPolicyProvider: null,
            pipeline: null,
            lifecycleNotifier: null,
            failureDispositionClassifier: classifier,
            inboxDuplicateDetector: inboxStore is null ? null : new NimBus.Core.Inbox.InboxDuplicateDetector(inboxStore));

        await NimBusConsumerInstrumentation.RunAsync(context, MessagingSystem.InMemory, ct => sut.Handle(context, ct));

        return new OutcomeResult(capture, context);
    }

    private static InMemoryMessageContext NewInMemoryContext(MessageType messageType, string from, InMemorySessionState session, string destination) =>
        new(new Message
        {
            EventId = "event-1",
            MessageId = "message-1",
            CorrelationId = "correlation-1",
            SessionId = "session-1",
            ParentMessageId = "self",
            OriginatingMessageId = "self",
            OriginatingFrom = from,
            From = from,
            To = destination,
            EventTypeId = "OrderPlaced",
            MessageType = messageType,
            MessageContent = new MessageContent
            {
                EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{}" },
            },
        }, session);

    private sealed class DiscardEverythingClassifier : IFailureDispositionClassifier
    {
        public FailureDisposition Classify(Exception exception, string eventTypeId, string? endpointName) => FailureDisposition.Discard;
    }

    private sealed class OutcomeResult(ConsumerTelemetryCapture capture, InMemoryMessageContext context)
    {
        public InMemoryMessageContext Context { get; } = context;

        public Activity Span { get; } = capture.Activities.Single();

        public void AssertOutcome(string expectedOutcome, ActivityStatusCode expectedStatus, string? expectedErrorType)
        {
            var processed = capture.Measurements.Where(m => m.Name == "nimbus.message.processed").ToList();
            Assert.HasCount(1, processed);
            Assert.AreEqual(expectedOutcome, processed[0].Tags[MessagingAttributes.NimBusOutcome]);

            var duration = capture.Measurements.Where(m => m.Name == "nimbus.message.process.duration").ToList();
            Assert.HasCount(1, duration);
            Assert.AreEqual(expectedOutcome, duration[0].Tags[MessagingAttributes.NimBusOutcome]);
            Assert.IsFalse(duration[0].Tags.ContainsKey(MessagingAttributes.ErrorType));

            Assert.AreEqual(expectedOutcome, Span.GetTagItem(MessagingAttributes.NimBusOutcome));
            Assert.AreEqual(expectedStatus, Span.Status);
            Assert.AreEqual(expectedErrorType, Span.GetTagItem(MessagingAttributes.ErrorType));
        }
    }
}

/// <summary>
/// Captures the consumer span and the consumer meter's measurements for one destination, so
/// a test only sees the delivery it ran.
/// </summary>
internal sealed class ConsumerTelemetryCapture : IDisposable
{
    private readonly ActivityListener _activityListener;
    private readonly MeterListener _meterListener;
    private readonly List<Activity> _activities = new();
    private readonly List<ConsumerMeasurement> _measurements = new();

    private ConsumerTelemetryCapture()
    {
        _activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NimBusInstrumentation.ConsumerActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(MessagingAttributes.DestinationName), Destination))
                    lock (_activities) _activities.Add(activity);
            },
        };
        ActivitySource.AddActivityListener(_activityListener);

        _meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == NimBusInstrumentation.ConsumerMeterName)
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument.Name, tags));
        _meterListener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument.Name, tags));
        _meterListener.Start();
    }

    public string Destination { get; } = "outcome-" + Guid.NewGuid().ToString("N");

    public IReadOnlyList<Activity> Activities
    {
        get { lock (_activities) return _activities.ToList(); }
    }

    public IReadOnlyList<ConsumerMeasurement> Measurements
    {
        get { lock (_measurements) return _measurements.ToList(); }
    }

    public static ConsumerTelemetryCapture Start() => new();

    private void Record(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, object?>(tags.Length);
        foreach (var tag in tags) dict[tag.Key] = tag.Value;
        if (!Equals(dict.GetValueOrDefault(MessagingAttributes.DestinationName), Destination))
            return;
        lock (_measurements) _measurements.Add(new ConsumerMeasurement(name, dict));
    }

    public void Dispose()
    {
        _activityListener.Dispose();
        _meterListener.Dispose();
    }
}

internal sealed record ConsumerMeasurement(string Name, IReadOnlyDictionary<string, object?> Tags);
