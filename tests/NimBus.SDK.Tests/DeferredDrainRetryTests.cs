#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.SDK.Hosting;
using NimBus.ServiceBus;

namespace NimBus.SDK.Tests;

/// <summary>
/// A drain trigger whose <c>Deferred</c> session another receiver holds
/// (<see cref="ServiceBusFailureReason.SessionCannotBeLocked"/>) is retried by a scheduled
/// trigger instead of being read as "nothing parked". Runs the real hosted-service callback,
/// <see cref="DeferredMessageDispatcher"/> and <see cref="DeferredMessageProcessor"/> over a
/// fake broker.
/// </summary>
public partial class DeferredMessageProcessorHostedServiceTests
{
    [TestMethod]
    public async Task ContendedTrigger_CompletesAndSchedulesOneRetryForTheSameSession()
    {
        var broker = new DrainBroker();
        broker.Lock("order-42");
        broker.Park("order-42", "E1", "E2");
        await using var drain = new DeferredMessageProcessor(broker);
        await using var harness = await TriggerHarness.StartAsync(drain);

        // A trigger without retry data, as every trigger sent today: the first attempt.
        await harness.RaiseAsync(Trigger("order-42", retries: null));

        Assert.AreEqual(1, harness.Receiver.Completed);
        Assert.AreEqual(0, harness.Receiver.Abandoned + harness.Receiver.DeadLettered);
        Assert.AreEqual(0, broker.Replayed.Count, "Nothing is replayed while another receiver holds the session.");
        var (retry, enqueueAt, topic) = broker.Scheduled.Single();
        Assert.AreEqual("orders", topic);
        Assert.AreEqual("order-42", retry.SessionId);
        Assert.AreEqual(Constants.DeferredProcessorId, retry.ApplicationProperties[nameof(UserPropertyName.To)]);
        Assert.AreEqual(nameof(MessageType.ProcessDeferredRequest), retry.ApplicationProperties[nameof(UserPropertyName.MessageType)]);
        Assert.AreEqual(1, retry.ApplicationProperties[DeferredDrainRetry.RetryCountPropertyName]);
        var ahead = enqueueAt - DateTimeOffset.UtcNow;
        Assert.IsTrue(ahead > TimeSpan.FromSeconds(5) && ahead <= TimeSpan.FromSeconds(15), $"Retry enqueued {ahead} ahead.");
    }

    [TestMethod]
    public async Task ContendedTrigger_OneStepBelowTheBound_IsRescheduled()
    {
        var broker = new DrainBroker();
        broker.Lock("order-42");
        var logger = new DrainLogger();
        await using var drain = new DeferredMessageProcessor(broker, null, logger);
        await using var harness = await TriggerHarness.StartAsync(drain);

        await harness.RaiseAsync(Trigger("order-42", retries: DeferredDrainRetry.MaxRetries - 1));

        Assert.AreEqual(1, harness.Receiver.Completed);
        Assert.AreEqual(0, harness.Receiver.DeadLettered);
        Assert.AreEqual(DeferredDrainRetry.MaxRetries, broker.Scheduled.Single().Message.ApplicationProperties[DeferredDrainRetry.RetryCountPropertyName]);
        Assert.AreEqual(0, logger.Entries.Count(e => e.Level >= LogLevel.Warning));
    }

    [TestMethod]
    public async Task ContendedTrigger_AtTheBound_IsDeadLetteredAsSessionBusyWithOneError()
    {
        var broker = new DrainBroker();
        broker.Lock("order-42");
        var logger = new DrainLogger();
        await using var drain = new DeferredMessageProcessor(broker, null, logger);
        await using var harness = await TriggerHarness.StartAsync(drain);

        // 30 retries of 10 s: five minutes of contention.
        await harness.RaiseAsync(Trigger("order-42", retries: DeferredDrainRetry.MaxRetries));

        Assert.AreEqual(1, harness.Receiver.DeadLettered);
        Assert.AreEqual("DeferredSessionBusy", harness.Receiver.LastDeadLetterReason);
        Assert.AreEqual(0, harness.Receiver.Completed + harness.Receiver.Abandoned);
        Assert.AreEqual(0, broker.Scheduled.Count, "No trigger is scheduled past the bound.");
        var error = logger.Entries.Single(e => e.Level >= LogLevel.Warning);
        Assert.AreEqual(LogLevel.Error, error.Level);
        StringAssert.Contains(error.Message, "orders");
        StringAssert.Contains(error.Message, "order-42");
    }

    [TestMethod]
    public async Task ContendedTrigger_WhenSchedulingTheRetryFails_IsAbandonedNotCompleted()
    {
        var broker = new DrainBroker { ScheduleFailure = new ServiceBusException("busy", ServiceBusFailureReason.ServiceBusy) };
        broker.Lock("order-42");
        await using var drain = new DeferredMessageProcessor(broker);
        await using var harness = await TriggerHarness.StartAsync(drain);

        await harness.RaiseAsync(Trigger("order-42", retries: 3));

        Assert.AreEqual(1, harness.Receiver.Abandoned, "A drain that could not be rescheduled must be redelivered, not lost.");
        Assert.AreEqual(0, harness.Receiver.Completed + harness.Receiver.DeadLettered);
    }

    [TestMethod]
    public async Task AcceptedEmptySession_CompletesTheTriggerWithoutRetryOrWarning()
    {
        var broker = new DrainBroker();
        var logger = new DrainLogger();
        var hostLogger = new DrainLogger<DeferredMessageProcessorHostedService>();
        await using var drain = new DeferredMessageProcessor(broker, null, logger);
        await using var harness = await TriggerHarness.StartAsync(drain, hostLogger);

        await harness.RaiseAsync(Trigger("order-42", retries: 4));

        Assert.AreEqual(1, harness.Receiver.Completed);
        Assert.AreEqual(0, harness.Receiver.Abandoned + harness.Receiver.DeadLettered);
        Assert.AreEqual(0, broker.Scheduled.Count);
        Assert.AreEqual(0, logger.Entries.Concat(hostLogger.Entries).Count(e => e.Level >= LogLevel.Warning));
    }

    [TestMethod]
    public async Task ContendedSession_DoesNotHoldTheSlot_ASecondSessionDrainsWhileItsRetryIsPending()
    {
        // MaxConcurrentCalls = 1 (the harness default): a handler that waited out the retry
        // delay would hold the only slot for 10 s and stall every other session's drain.
        var broker = new DrainBroker();
        broker.Lock("order-1");
        broker.Park("order-2", "E1", "E2");
        await using var drain = new DeferredMessageProcessor(broker);
        await using var harness = await TriggerHarness.StartAsync(drain);

        var clock = Stopwatch.StartNew();
        await harness.RaiseAsync(Trigger("order-1", retries: null));
        var contendedHandlerTime = clock.Elapsed;
        await harness.RaiseAsync(Trigger("order-2", retries: null));

        Assert.IsTrue(contendedHandlerTime < DeferredDrainRetry.RetryDelay / 2,
            $"The contended trigger's handler took {contendedHandlerTime}; it must not wait for the retry.");
        Assert.AreEqual("order-1", broker.Scheduled.Single().Message.SessionId, "The first session's retry is pending.");
        CollectionAssert.AreEqual(new[] { "E1", "E2" }, broker.Replayed.Select(m => m.ApplicationProperties[nameof(UserPropertyName.EventId)]).ToArray());
        Assert.AreEqual(2, harness.Receiver.Completed);
    }

    private static ServiceBusReceivedMessage Trigger(string sessionId, int? retries)
    {
        var properties = new Dictionary<string, object>
        {
            [nameof(UserPropertyName.To)] = Constants.DeferredProcessorId,
            [nameof(UserPropertyName.MessageType)] = nameof(MessageType.ProcessDeferredRequest),
        };
        if (retries is { } count)
            properties[DeferredDrainRetry.RetryCountPropertyName] = count;
        return ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: Guid.NewGuid().ToString(), sessionId: sessionId, properties: properties);
    }

    /// <summary>
    /// Fake broker for the drain: sessions on the <c>Deferred</c> subscription that are either
    /// locked by another receiver or hold parked messages, and a topic sender that records
    /// replays and scheduled retry triggers.
    /// </summary>
    private sealed class DrainBroker : ServiceBusClient
    {
        private readonly HashSet<string> _locked = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ServiceBusReceivedMessage>> _parked = new(StringComparer.Ordinal);

        public DrainBroker()
            : base("Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=ZmFrZQ==")
        {
        }

        public ConcurrentQueue<Azure.Messaging.ServiceBus.ServiceBusMessage> Replayed { get; } = new();
        public List<(Azure.Messaging.ServiceBus.ServiceBusMessage Message, DateTimeOffset EnqueueAt, string Topic)> Scheduled { get; } = new();
        public Exception? ScheduleFailure { get; init; }

        public void Lock(string sessionId) => _locked.Add(sessionId);

        public void Park(string sessionId, params string[] eventIds) =>
            _parked[sessionId] = eventIds.Select((eventId, i) => ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: BinaryData.FromString("{}"),
                sessionId: sessionId,
                properties: new Dictionary<string, object>
                {
                    [nameof(UserPropertyName.EventId)] = eventId,
                    [nameof(UserPropertyName.DeferralSequence)] = i + 1,
                })).ToList();

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(
            string topicName, string subscriptionName, string sessionId, ServiceBusSessionReceiverOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (_locked.Contains(sessionId))
                throw new ServiceBusException($"Session '{sessionId}' is locked by another receiver.", ServiceBusFailureReason.SessionCannotBeLocked);
            var parked = _parked.TryGetValue(sessionId, out var messages) ? messages : new List<ServiceBusReceivedMessage>();
            _parked.Remove(sessionId);
            return Task.FromResult<ServiceBusSessionReceiver>(new DrainReceiver(parked));
        }

        public override ServiceBusSender CreateSender(string queueOrTopicName) => new DrainSender(this, queueOrTopicName);

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        private sealed class DrainSender(DrainBroker broker, string topic) : ServiceBusSender
        {
            public override Task SendMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, CancellationToken cancellationToken = default)
            {
                broker.Replayed.Enqueue(message);
                return Task.CompletedTask;
            }

            public override Task<long> ScheduleMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
            {
                if (broker.ScheduleFailure is not null)
                    return Task.FromException<long>(broker.ScheduleFailure);
                broker.Scheduled.Add((message, scheduledEnqueueTime, topic));
                return Task.FromResult(1L);
            }

            public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        private sealed class DrainReceiver(List<ServiceBusReceivedMessage> parked) : ServiceBusSessionReceiver
        {
            private bool _received;

            public override DateTimeOffset SessionLockedUntil => DateTimeOffset.UtcNow.AddSeconds(30);

            public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default)
            {
                IReadOnlyList<ServiceBusReceivedMessage> batch = _received ? Array.Empty<ServiceBusReceivedMessage>() : parked;
                _received = true;
                return Task.FromResult(batch);
            }

            public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed record DrainLogEntry(LogLevel Level, string Message);

    private class DrainLogger : ILogger
    {
        private readonly ConcurrentQueue<DrainLogEntry> _entries = new();

        public IReadOnlyList<DrainLogEntry> Entries => _entries.ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new DrainLogEntry(logLevel, formatter(state, exception)));
    }

    private sealed class DrainLogger<T> : DrainLogger, ILogger<T>;
}
