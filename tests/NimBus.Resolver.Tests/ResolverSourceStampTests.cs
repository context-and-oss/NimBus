#pragma warning disable CA1707, CA1515, CA2007
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Resolver.Services;
using CoreHeartbeat = NimBus.Core.Events.Heartbeat;
using FakeCosmosDbClient = NimBus.Resolver.Tests.ResolverServiceTests.FakeCosmosDbClient;
using RecordingAlertNotifier = NimBus.Resolver.Tests.ResolverAlertTests.RecordingAlertNotifier;
using RecordingNotifier = NimBus.Resolver.Tests.ResolverHeartbeatTests.RecordingNotifier;
using static NimBus.Resolver.Tests.ResolverTestMessages;

namespace NimBus.Resolver.Tests;

/// <summary>
/// Security finding M1: the fan-out rules stamp <c>NimBusSource</c> with the endpoint whose
/// topic a message was sent to, and the Resolver refuses a stamped message that claims a
/// different endpoint. An unstamped message is handled as before.
/// </summary>
[TestClass]
public class ResolverSourceStampTests
{
    private const string Attacker = "X";
    private const string Victim = "Billing";

    [TestMethod]
    [DataRow(MessageType.ErrorResponse)]
    [DataRow(MessageType.ResolutionResponse)]
    [DataRow(MessageType.SkipResponse)]
    [DataRow(MessageType.DeferralResponse)]
    [DataRow(MessageType.UnsupportedResponse)]
    [DataRow(MessageType.PendingHandoffResponse)]
    public async Task ForgedResponse_IsDeadLetteredWithNothingWritten(MessageType messageType)
    {
        // X sent To=X, From=Billing to its own topic; the to-X rule stamped NimBusSource=X.
        var message = CreateMessageContext(messageType, to: Attacker, from: Victim);
        message.NimBusSource = Attacker;

        var outcome = await Handle(message);

        outcome.AssertRejected(message, stamped: Attacker, claimed: Victim);
    }

    [TestMethod]
    [DataRow(MessageType.EventRequest)]
    [DataRow(MessageType.ResubmissionRequest)]
    [DataRow(MessageType.SkipRequest)]
    [DataRow(MessageType.HandoffCompletedRequest)]
    public async Task ForgedRequest_WhoseToDiffersFromTheStamp_IsDeadLetteredWithNothingWritten(MessageType messageType)
    {
        var message = CreateMessageContext(messageType, to: Victim, from: "Manager");
        message.NimBusSource = Attacker;

        var outcome = await Handle(message);

        outcome.AssertRejected(message, stamped: Attacker, claimed: Victim);
    }

    [TestMethod]
    public async Task StampedResponse_WithoutFrom_IsRejected()
    {
        var message = CreateMessageContext(MessageType.ErrorResponse, to: Constants.ResolverId, from: Victim);
        message.FromIsMissing = true;
        message.NimBusSource = Attacker;

        var outcome = await Handle(message);

        outcome.AssertRejected(message, stamped: Attacker, claimed: null);
    }

    [TestMethod]
    [DataRow(MessageType.ErrorResponse, "billing", ResolutionStatus.Failed)]
    [DataRow(MessageType.ResolutionResponse, "Billing", ResolutionStatus.Completed)]
    [DataRow(MessageType.PendingHandoffResponse, "BILLING", ResolutionStatus.Pending)]
    public async Task StampedResponse_FromTheStampedEndpoint_IsRecordedUnderTheStamp(MessageType messageType, string claimedFrom, ResolutionStatus expected)
    {
        // The claim matches the stamp case-insensitively; the record uses the stamp's
        // spelling, never the sender's, so history is not split across storage keys.
        var message = CreateMessageContext(messageType, to: Constants.ResolverId, from: claimedFrom);
        message.NimBusSource = Victim;

        var outcome = await Handle(message);

        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(1, message.CompletedCalls);
        var stored = Assert.ContainsSingle(outcome.Store.StoredMessages);
        Assert.AreEqual(Victim, stored.EndpointId);
        Assert.AreEqual(expected, outcome.AllUploads().Single().Content.ResolutionStatus);
        CollectionAssert.AreEqual(new[] { Victim }, outcome.Notifier.EndpointIds);
    }

    [TestMethod]
    [DataRow("Billing")]
    [DataRow("billing")]
    public async Task StampedRequest_ToTheStampedEndpoint_IsRecordedPendingUnderTheStamp(string claimedTo)
    {
        var message = CreateMessageContext(MessageType.EventRequest, to: claimedTo, from: "Storefront");
        message.NimBusSource = Victim;

        var outcome = await Handle(message);

        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(Victim, Assert.ContainsSingle(outcome.Store.StoredMessages).EndpointId);
        Assert.AreEqual(Victim, Assert.ContainsSingle(outcome.Store.PendingUploads).EndpointId);
    }

    [TestMethod]
    public void DetermineEndpoint_PrefersTheStampOverTheClaimedSpelling()
    {
        var response = CreateMessageContext(MessageType.ErrorResponse, to: Constants.ResolverId, from: "billing");
        response.NimBusSource = Victim;
        var request = CreateMessageContext(MessageType.EventRequest, to: "BILLING", from: "Storefront");
        request.NimBusSource = Victim;

        Assert.AreEqual(Victim, ResolverService.DetermineEndpoint(response).endpointId);
        Assert.AreEqual(Victim, ResolverService.DetermineEndpoint(request).endpointId);
    }

    [TestMethod]
    public async Task UnstampedResponse_IsAttributedByFromAsBefore()
    {
        var message = CreateMessageContext(MessageType.ErrorResponse, to: Attacker, from: Victim);

        var outcome = await Handle(message);

        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(Victim, Assert.ContainsSingle(outcome.Store.FailedUploads).EndpointId);
    }

    // ── Heartbeats ─────────────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(null)]
    [DataRow("Billing")]
    [DataRow("BILLING")]
    public async Task StampedHeartbeat_NamingNoneOrTheStampedEndpoint_IsRecordedForTheStamp(string? bodyEndpoint)
    {
        var store = new FakeCosmosDbClient();
        var message = ResolverHeartbeatTests.CreateHeartbeatContext(
            MessageType.ResolutionResponse, to: Constants.ResolverId, from: Victim,
            payload: new CoreHeartbeat { Endpoint = bodyEndpoint! });
        message.NimBusSource = Victim;

        await HeartbeatService(store).Handle(message);

        Assert.AreEqual(Victim, Assert.ContainsSingle(store.WrittenHeartbeats).EndpointId);
        Assert.AreEqual(1, message.CompletedCalls);
    }

    [TestMethod]
    public async Task StampedHeartbeat_NamingAnotherEndpoint_IsCompletedAndRecordedForNoEndpoint()
    {
        var store = new FakeCosmosDbClient();
        var logger = new RecordingLogger();
        var message = ResolverHeartbeatTests.CreateHeartbeatContext(
            MessageType.ResolutionResponse, to: Constants.ResolverId, from: Attacker,
            payload: new CoreHeartbeat { Endpoint = Victim });
        message.NimBusSource = Attacker;

        await HeartbeatService(store, logger).Handle(message);

        Assert.IsEmpty(store.WrittenHeartbeats);
        Assert.AreEqual(1, message.CompletedCalls);
        Assert.AreEqual(0, message.DeadLetterCalls);
        Assert.AreEqual(0, message.AbandonCalls);
        var warning = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        StringAssert.Contains(warning.Message, Attacker, StringComparison.Ordinal);
        StringAssert.Contains(warning.Message, Victim, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Heartbeat_SentTimeAfterEnqueue_IsClampedToTheEnqueuedTime(bool stamped)
    {
        var store = new FakeCosmosDbClient();
        var message = ResolverHeartbeatTests.CreateHeartbeatContext(
            MessageType.ResolutionResponse, to: Constants.ResolverId, from: Victim,
            payload: new CoreHeartbeat { Endpoint = Victim, ForwardSendTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        message.NimBusSource = stamped ? Victim : null;

        await HeartbeatService(store).Handle(message);

        Assert.AreEqual(message.EnqueuedTimeUtc, Assert.ContainsSingle(store.WrittenHeartbeats).Heartbeat.StartTime);
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 0)]
    [DataRow(true, -30)]
    [DataRow(false, -30)]
    public async Task Heartbeat_SentTimeAtOrBeforeEnqueue_IsKept(bool stamped, int secondsBeforeEnqueue)
    {
        var store = new FakeCosmosDbClient();
        var enqueued = new DateTime(2026, 08, 12, 09, 00, 00, DateTimeKind.Utc);
        var sentAt = enqueued.AddSeconds(secondsBeforeEnqueue);
        var message = ResolverHeartbeatTests.CreateHeartbeatContext(
            MessageType.ResolutionResponse, to: Constants.ResolverId, from: Victim,
            payload: new CoreHeartbeat { Endpoint = Victim, ForwardSendTime = sentAt });
        message.EnqueuedTimeUtc = enqueued;
        message.NimBusSource = stamped ? Victim : null;

        await HeartbeatService(store).Handle(message);

        Assert.AreEqual(sentAt, Assert.ContainsSingle(store.WrittenHeartbeats).Heartbeat.StartTime);
    }

    [TestMethod]
    public async Task Heartbeat_WithoutEnqueuedTime_IsClampedToTheResolverClock()
    {
        var store = new FakeCosmosDbClient();
        var message = ResolverHeartbeatTests.CreateHeartbeatContext(
            MessageType.ResolutionResponse, to: Constants.ResolverId, from: Victim,
            payload: new CoreHeartbeat { Endpoint = Victim, ForwardSendTime = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        message.EnqueuedTimeUtc = default;
        var before = DateTime.UtcNow;

        await HeartbeatService(store).Handle(message);

        var startTime = Assert.ContainsSingle(store.WrittenHeartbeats).Heartbeat.StartTime;
        Assert.IsTrue(startTime >= before && startTime <= DateTime.UtcNow, $"StartTime {startTime:o} is not the Resolver's clock.");
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────

    private static ResolverService HeartbeatService(FakeCosmosDbClient store, RecordingLogger? logger = null) =>
        new(store, new NoopMessageStateChangeNotifier(), logger, metadataStore: store, serviceHealthStore: store);

    private static async Task<Outcome> Handle(FakeMessageContext message)
    {
        var outcome = new Outcome();
        var service = new ResolverService(outcome.Store, outcome.Notifier, outcome.Logger, alertNotifier: outcome.Alerts);
        await service.Handle(message);
        return outcome;
    }

    private sealed class Outcome
    {
        public FakeCosmosDbClient Store { get; } = new();
        public RecordingNotifier Notifier { get; } = new();
        public RecordingAlertNotifier Alerts { get; } = new();
        public RecordingLogger Logger { get; } = new();

        public IEnumerable<ResolverServiceTests.UploadCall> AllUploads() =>
            Store.PendingUploads.Concat(Store.DeferredUploads).Concat(Store.FailedUploads)
                .Concat(Store.DeadLetteredUploads).Concat(Store.UnsupportedUploads)
                .Concat(Store.CompletedUploads).Concat(Store.SkippedUploads);

        public void AssertRejected(FakeMessageContext message, string stamped, string? claimed)
        {
            Assert.IsEmpty(Store.StoredMessages, "No message row.");
            Assert.IsEmpty(AllUploads(), "No state change.");
            Assert.IsEmpty(Store.StoredAudits, "No audit entry.");
            Assert.IsEmpty(Notifier.EndpointIds, "No state-change notification.");
            Assert.IsEmpty(Alerts.Contexts, "No alert notification.");
            Assert.AreEqual(1, message.DeadLetterCalls);
            Assert.AreEqual(0, message.CompletedCalls);
            Assert.AreEqual(ResolverService.SourceMismatchDeadLetterReason, message.LastDeadLetterReason);

            var warning = Logger.Entries.Single(e => e.Level == LogLevel.Warning);
            StringAssert.Contains(warning.Message, $"stamped source '{stamped}'", StringComparison.Ordinal);
            StringAssert.Contains(warning.Message, $"claimed endpoint '{claimed}'", StringComparison.Ordinal);
            StringAssert.Contains(warning.Message, message.MessageType.ToString(), StringComparison.Ordinal);
            StringAssert.Contains(warning.Message, message.EventId, StringComparison.Ordinal);
        }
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
