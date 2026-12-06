#pragma warning disable CA1707, CA1515, CA2007
using Microsoft.Extensions.Logging;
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
/// The Resolver never dead-letters a message because the store is unavailable. Past the
/// tenth logical attempt it keeps rescheduling at the backoff cap and raises the
/// store-unavailable signal (a Warning and <c>nimbus.resolver.store_unavailable</c>) instead.
/// </summary>
[TestClass]
public class ResolverStoreUnavailableTests
{
    private const string Endpoint = "AnalyticsEndpoint";
    private const string StoreUnavailableInstrument = "nimbus.resolver.store_unavailable";
    private const string StoreRetryInstrument = "nimbus.resolver.store_retry";
    private const string StoreUnavailableLogFragment = "Store unavailable";

    [TestMethod]
    [DataRow(StoreRetryReason.Throttled, 9, 1, 10)]
    [DataRow(StoreRetryReason.Throttled, 25, 1, 26)]
    [DataRow(StoreRetryReason.Throttled, 7, 3, 10)]
    [DataRow(StoreRetryReason.Transient, 9, 1, 10)]
    [DataRow(StoreRetryReason.Transient, 25, 1, 26)]
    [DataRow(StoreRetryReason.Transient, 7, 3, 10)]
    public async Task Handle_StoreFailureAtOrPastTheBudget_ReschedulesAtTheCapInsteadOfDeadLettering(
        string reason, int throttleRetryCount, int deliveryCount, int logicalAttempt)
    {
        using var capture = ResolverTelemetryCapture.Start();
        var logger = new RecordingLogger();
        var message = CreateMessageContext(MessageType.EventRequest, to: Endpoint, throttleRetryCount: throttleRetryCount, deliveryCount: deliveryCount);

        await CreateService(reason, logger).Handle(message);

        Assert.AreEqual(1, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(TimeSpan.FromSeconds(300), message.LastScheduledDelay);
        Assert.AreEqual(logicalAttempt, message.LastScheduledRetryCount);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.CompletedCalls);

        var retry = capture.Measurements.Single(m => m.Name == StoreRetryInstrument);
        Assert.AreEqual(1, retry.Value);
        Assert.AreEqual(RetryAction.Rescheduled, retry.Tags[MessagingAttributes.NimBusRetryAction]);
        Assert.AreEqual(reason, retry.Tags[MessagingAttributes.NimBusStoreReason]);

        AssertStoreUnavailableSignal(capture, logger, reason, logicalAttempt);
    }

    [TestMethod]
    [DataRow(StoreRetryReason.Throttled)]
    [DataRow(StoreRetryReason.Transient)]
    public async Task Handle_StoreFailurePastTheBudget_WhenSchedulingUnavailable_AbandonsAndStillSignals(string reason)
    {
        using var capture = ResolverTelemetryCapture.Start();
        var logger = new RecordingLogger();
        var message = CreateMessageContext(MessageType.EventRequest, to: Endpoint, throttleRetryCount: 9);
        message.ScheduleRedeliveryException = new TransientException("scheduler unavailable");

        await CreateService(reason, logger).Handle(message);

        Assert.AreEqual(1, message.AbandonCalls);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.CompletedCalls);
        Assert.AreEqual(RetryAction.Abandoned,
            capture.Measurements.Single(m => m.Name == StoreRetryInstrument).Tags[MessagingAttributes.NimBusRetryAction]);

        AssertStoreUnavailableSignal(capture, logger, reason, logicalAttempt: 10);
    }

    [TestMethod]
    [DataRow(StoreRetryReason.Throttled, 3)]
    [DataRow(StoreRetryReason.Throttled, 8)]
    [DataRow(StoreRetryReason.Transient, 3)]
    [DataRow(StoreRetryReason.Transient, 8)]
    public async Task Handle_StoreFailureBelowTheBudget_DoesNotSignalStoreUnavailable(string reason, int throttleRetryCount)
    {
        using var capture = ResolverTelemetryCapture.Start();
        var logger = new RecordingLogger();
        var message = CreateMessageContext(MessageType.EventRequest, to: Endpoint, throttleRetryCount: throttleRetryCount);

        await CreateService(reason, logger).Handle(message);

        Assert.AreEqual(1, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(0, capture.Sum(StoreUnavailableInstrument));
        Assert.IsFalse(logger.Entries.Any(e => e.Message.Contains(StoreUnavailableLogFragment, StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Handle_HeldMessageAfterTheStoreRecovers_IsStoredAndCompleted()
    {
        using var capture = ResolverTelemetryCapture.Start();
        var store = new FakeCosmosDbClient();
        var message = CreateMessageContext(MessageType.EventRequest, to: Endpoint, throttleRetryCount: 26);

        await new ResolverService(store).Handle(message);

        Assert.AreEqual(1, store.StoredMessages.Count);
        Assert.AreEqual(1, message.CompletedCalls);
        Assert.AreEqual(0, message.ScheduleRedeliveryCalls);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, capture.Sum(StoreUnavailableInstrument));
        Assert.AreEqual(0, capture.Sum(StoreRetryInstrument));
    }

    [TestMethod]
    public void RetryActionDeadLettered_RemainsPublicApi()
    {
        // No store failure records it any more, but it is public API of a published package.
        Assert.AreEqual("dead_lettered", RetryAction.DeadLettered);
    }

    internal static void AssertNoStoreUnavailableSignal(ResolverTelemetryCapture capture) =>
        Assert.AreEqual(0, capture.Sum(StoreUnavailableInstrument));

    private static void AssertStoreUnavailableSignal(ResolverTelemetryCapture capture, RecordingLogger logger, string reason, int logicalAttempt)
    {
        var signal = capture.Measurements.Single(m => m.Name == StoreUnavailableInstrument);
        Assert.AreEqual(1, signal.Value);
        Assert.AreEqual(Endpoint, signal.Tags[MessagingAttributes.NimBusEndpoint]);
        Assert.AreEqual(reason, signal.Tags[MessagingAttributes.NimBusStoreReason]);

        var warning = logger.Entries.Single(e => e.Message.Contains(StoreUnavailableLogFragment, StringComparison.Ordinal));
        Assert.AreEqual(LogLevel.Warning, warning.Level);
        StringAssert.Contains(warning.Message, Endpoint);
        StringAssert.Contains(warning.Message, "event-1");
        StringAssert.Contains(warning.Message, "session-1");
        StringAssert.Contains(warning.Message, $"LogicalAttempt:{logicalAttempt}");
        StringAssert.Contains(warning.Message, $"({reason})");

        Assert.IsFalse(logger.Entries.Any(e => e.Message.Contains("exhausted the delivery budget", StringComparison.Ordinal)));
    }

    private static ResolverService CreateService(string reason, RecordingLogger logger)
    {
        var store = new FakeCosmosDbClient
        {
            StoreMessageException = reason == StoreRetryReason.Throttled
                ? new RequestLimitException(TimeSpan.FromSeconds(1))
                : new StorageProviderTransientException("temporarily unavailable", retryAfter: null),
        };
        return new ResolverService(store, logger: logger);
    }

    internal sealed class RecordingLogger : ILogger<ResolverService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
