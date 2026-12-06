#pragma warning disable CA1707, CA1515, CA2007
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Resolver.Services;
using FakeCosmosDbClient = NimBus.Resolver.Tests.ResolverServiceTests.FakeCosmosDbClient;
using static NimBus.Resolver.Tests.ResolverTestMessages;

namespace NimBus.Resolver.Tests;

/// <summary>
/// The consumer instrumentation around <see cref="ResolverService"/> reports the outcome the
/// Resolver settled. A store failure is a failure even when a later copy was scheduled.
/// </summary>
[TestClass]
public class ResolverConsumerOutcomeTests
{
    [TestMethod]
    public async Task StoredMessage_ReportsCompletedAndOk()
    {
        var result = await Run(new FakeCosmosDbClient());

        result.AssertOutcome(ConsumerOutcome.Completed, ActivityStatusCode.Ok, expectedErrorType: null);
    }

    [TestMethod]
    public async Task ThrottledStoreFailure_Rescheduled_ReportsDeferredWithErrorAndStoreExceptionType()
    {
        var store = new FakeCosmosDbClient { StoreMessageException = new RequestLimitException(TimeSpan.FromSeconds(1)) };

        var result = await Run(store);

        Assert.AreEqual(1, result.Message.ScheduleRedeliveryCalls);
        result.AssertOutcome(ConsumerOutcome.Deferred, ActivityStatusCode.Error, typeof(RequestLimitException).FullName);
    }

    [TestMethod]
    public async Task TransientStoreFailure_Rescheduled_ReportsDeferredWithErrorAndStoreExceptionType()
    {
        var store = new FakeCosmosDbClient { StoreMessageException = new StorageProviderTransientException("unavailable", retryAfter: null) };

        var result = await Run(store);

        Assert.AreEqual(1, result.Message.ScheduleRedeliveryCalls);
        result.AssertOutcome(ConsumerOutcome.Deferred, ActivityStatusCode.Error, typeof(StorageProviderTransientException).FullName);
    }

    [TestMethod]
    public async Task StoreFailure_PastTheBudget_IsRescheduledAndReportsDeferredWithStoreExceptionType()
    {
        var store = new FakeCosmosDbClient { StoreMessageException = new StorageProviderTransientException("unavailable", retryAfter: null) };

        var result = await Run(store, throttleRetryCount: 9);

        Assert.AreEqual(0, result.Message.DeadLetterCalls);
        Assert.AreEqual(1, result.Message.ScheduleRedeliveryCalls);
        result.AssertOutcome(ConsumerOutcome.Deferred, ActivityStatusCode.Error, typeof(StorageProviderTransientException).FullName);
    }

    [TestMethod]
    public async Task StoreFailure_SchedulingFails_ReportsAbandonedWithStoreExceptionType()
    {
        var store = new FakeCosmosDbClient { StoreMessageException = new RequestLimitException(TimeSpan.FromSeconds(1)) };

        var result = await Run(store, configure: m => m.ScheduleRedeliveryException = new TransientException("scheduler down"));

        Assert.AreEqual(1, result.Message.AbandonCalls);
        result.AssertOutcome(ConsumerOutcome.Abandoned, ActivityStatusCode.Error, typeof(RequestLimitException).FullName);
    }

    [TestMethod]
    public async Task UnexpectedFailure_ReportsDeadLetteredAndError()
    {
        var store = new FakeCosmosDbClient();

        var result = await Run(store, configure: m => m.MessageContentIsMissing = true);

        Assert.AreEqual(1, result.Message.DeadLetterCalls);
        result.AssertOutcome(ConsumerOutcome.DeadLettered, ActivityStatusCode.Error, typeof(InvalidMessageException).FullName);
    }

    [TestMethod]
    public async Task TransientException_ReportsAbandonedWithInnerExceptionType()
    {
        var store = new FakeCosmosDbClient { StoreMessageException = new TransientException("bus hiccup", new TimeoutException("timed out")) };

        var result = await Run(store);

        Assert.AreEqual(1, result.Message.AbandonCalls);
        result.AssertOutcome(ConsumerOutcome.Abandoned, ActivityStatusCode.Error, typeof(TimeoutException).FullName);
    }

    [TestMethod]
    public async Task ForgedSource_ReportsDeadLetteredAndError()
    {
        var result = await Run(new FakeCosmosDbClient(), configure: m => m.NimBusSource = "SomeoneElse");

        Assert.AreEqual(1, result.Message.DeadLetterCalls);
        result.AssertOutcome(ConsumerOutcome.DeadLettered, ActivityStatusCode.Error, typeof(InvalidMessageException).FullName);
    }

    private static async Task<Result> Run(
        FakeCosmosDbClient store,
        int throttleRetryCount = 0,
        Action<FakeMessageContext>? configure = null)
    {
        using var capture = new Capture();
        var message = CreateMessageContext(MessageType.EventRequest, to: capture.Destination, throttleRetryCount: throttleRetryCount);
        configure?.Invoke(message);
        var service = new ResolverService(store);

        await NimBusConsumerInstrumentation.RunAsync(message, MessagingSystem.ServiceBus, ct => service.Handle(message, ct));

        return new Result(capture, message);
    }

    private sealed class Result(Capture capture, FakeMessageContext message)
    {
        public FakeMessageContext Message { get; } = message;

        public void AssertOutcome(string expectedOutcome, ActivityStatusCode expectedStatus, string? expectedErrorType)
        {
            var processed = capture.Measurements.Where(m => m.Name == "nimbus.message.processed").ToList();
            Assert.HasCount(1, processed);
            Assert.AreEqual(expectedOutcome, processed[0].Tags[MessagingAttributes.NimBusOutcome]);

            var span = capture.Activities.Single();
            Assert.AreEqual(expectedOutcome, span.GetTagItem(MessagingAttributes.NimBusOutcome));
            Assert.AreEqual(expectedStatus, span.Status);
            Assert.AreEqual(expectedErrorType, span.GetTagItem(MessagingAttributes.ErrorType));
        }
    }

    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener _activityListener;
        private readonly MeterListener _meterListener;
        private readonly List<Activity> _activities = new();
        private readonly List<(string Name, Dictionary<string, object?> Tags)> _measurements = new();

        public Capture()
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

        public IReadOnlyList<(string Name, Dictionary<string, object?> Tags)> Measurements
        {
            get { lock (_measurements) return _measurements.ToList(); }
        }

        private void Record(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dict = new Dictionary<string, object?>(tags.Length);
            foreach (var tag in tags) dict[tag.Key] = tag.Value;
            if (!Equals(dict.GetValueOrDefault(MessagingAttributes.DestinationName), Destination))
                return;
            lock (_measurements) _measurements.Add((name, dict));
        }

        public void Dispose()
        {
            _activityListener.Dispose();
            _meterListener.Dispose();
        }
    }
}
