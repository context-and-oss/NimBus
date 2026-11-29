#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;

namespace NimBus.Core.Tests;

/// <summary>
/// The replay-ordering branches of <see cref="StrictMessageHandler.HandleEventRequest"/>
/// (review follow-up T10): RecordReplay, ParkBehindReplays and the legacy replay detected by its
/// InboxMessageId. They were covered only end to end (SessionOrderAfterUnblockTests).
/// </summary>
public partial class StrictMessageHandlerTests
{
    // ── RecordReplay ────────────────────────────────────────────────────

    [TestMethod]
    public async Task HandleEventRequest_SequencedReplay_MarksReplayedAndRunsHandlerDespiteUnreplayedMessages()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeferralSequence = 3;
        ctx.HasUnreplayedResult = true;
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await CreateHandler(handler, response).Handle(ctx);

        CollectionAssert.AreEqual(new[] { 3 }, ctx.ReplayedSequences);
        Assert.AreEqual(1, handler.HandleCalls, "A replay is not parked behind other replays.");
        Assert.AreEqual(1, response.ResolutionCalls);
        Assert.AreEqual(0, response.DeferralCalls);
        Assert.AreEqual(0, response.SendToDeferredSubscriptionCalls);
        Assert.AreEqual(0, response.ProcessDeferredCalls, "No drain request is pending.");
        Assert.AreEqual(1, ctx.CompletedCalls);
    }

    [TestMethod]
    [DataRow(5, DisplayName = "at the drain-request sequence")]
    [DataRow(8, DisplayName = "past the drain-request sequence")]
    public async Task HandleEventRequest_ReplayReachingTheDrainRequest_UnblockedWithMessagesLeft_RequestsADrainAndClearsTheRequest(int sequence)
    {
        var trace = new OperationTrace();
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.Trace = trace;
        ctx.DeferralSequence = sequence;
        ctx.HasUnreplayedResult = true;
        ctx.DrainRequest = new DeferredDrainRequest(5, DateTime.UtcNow.AddSeconds(-10));
        var handler = new FakeEventContextHandler(trace);
        var response = new FakeResponseService(trace);

        await CreateHandler(handler, response).Handle(ctx);

        Assert.AreEqual(1, response.ProcessDeferredCalls);
        Assert.IsNull(ctx.DrainRequest);
        Assert.AreEqual(1, handler.HandleCalls);
        trace.AssertInOrder(
            "event-1.mark-replayed",
            "event-1.response-process-deferred",
            "event-1.drain-request-clear",
            "event-1.handler",
            "event-1.complete");
    }

    [TestMethod]
    public async Task HandleEventRequest_ReplayReachingTheDrainRequest_SessionBlocked_ClearsTheRequestWithoutADrain()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeferralSequence = 5;
        ctx.HasUnreplayedResult = true;
        ctx.BlockedByEventId = "other-event";
        ctx.DrainRequest = new DeferredDrainRequest(5, DateTime.UtcNow.AddSeconds(-10));
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await Assert.ThrowsExactlyAsync<SessionBlockedException>(() => CreateHandler(handler, response).HandleEventRequest(ctx));

        Assert.AreEqual(0, response.ProcessDeferredCalls, "The unblock owns the drain.");
        Assert.IsNull(ctx.DrainRequest);
        CollectionAssert.AreEqual(new[] { 5 }, ctx.ReplayedSequences);
        Assert.AreEqual(0, handler.HandleCalls);
        Assert.AreEqual(1, response.SendToDeferredSubscriptionCalls, "The replay defers behind the blocker.");
    }

    [TestMethod]
    public async Task HandleEventRequest_ReplayReachingTheDrainRequest_NothingLeftToReplay_ClearsTheRequestWithoutADrain()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeferralSequence = 5;
        ctx.HasUnreplayedResult = false;
        ctx.DrainRequest = new DeferredDrainRequest(5, DateTime.UtcNow.AddSeconds(-10));
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await CreateHandler(handler, response).Handle(ctx);

        Assert.AreEqual(0, response.ProcessDeferredCalls);
        Assert.IsNull(ctx.DrainRequest);
        Assert.AreEqual(1, handler.HandleCalls);
        Assert.AreEqual(1, ctx.CompletedCalls);
    }

    [TestMethod]
    public async Task HandleEventRequest_ReplayBelowTheDrainRequest_LeavesTheRequestInPlace()
    {
        var pending = new DeferredDrainRequest(5, DateTime.UtcNow.AddSeconds(-10));
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeferralSequence = 4;
        ctx.HasUnreplayedResult = true;
        ctx.DrainRequest = pending;
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await CreateHandler(handler, response).Handle(ctx);

        Assert.AreSame(pending, ctx.DrainRequest);
        Assert.IsEmpty(ctx.DrainRequestWrites);
        Assert.AreEqual(0, response.ProcessDeferredCalls);
        CollectionAssert.AreEqual(new[] { 4 }, ctx.ReplayedSequences);
        Assert.AreEqual(1, handler.HandleCalls);
    }

    [TestMethod]
    public async Task HandleEventRequest_LegacyReplayWithOnlyAnInboxMessageId_RunsTheHandlerWithoutRecordingAReplayPosition()
    {
        // A drain from an earlier version strips DeferralSequence but keeps InboxMessageId.
        var pending = new DeferredDrainRequest(5, DateTime.UtcNow.AddSeconds(-10));
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.DeferralSequence = null;
        ctx.InboxMessageId = "original-message-1";
        ctx.HasUnreplayedResult = true;
        ctx.DrainRequest = pending;
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await CreateHandler(handler, response).Handle(ctx);

        Assert.AreEqual(1, handler.HandleCalls, "Not parked behind the replays.");
        Assert.AreEqual(1, response.ResolutionCalls);
        Assert.AreEqual(0, response.DeferralCalls);
        Assert.AreEqual(0, response.SendToDeferredSubscriptionCalls);
        Assert.IsEmpty(ctx.ReplayedSequences);
        Assert.IsEmpty(ctx.DrainRequestWrites);
        Assert.AreSame(pending, ctx.DrainRequest);
        Assert.AreEqual(1, ctx.CompletedCalls);
    }

    // ── ParkBehindReplays ───────────────────────────────────────────────

    [TestMethod]
    public async Task HandleEventRequest_NewEventBehindUnreplayedMessages_ParksAndRequestsADrainWhenNoneIsPending()
    {
        var trace = new OperationTrace();
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.Trace = trace;
        ctx.HasUnreplayedResult = true;
        ctx.NextDeferralSequenceResult = 7;
        var handler = new FakeEventContextHandler(trace);
        var response = new FakeResponseService(trace);
        var before = DateTime.UtcNow;

        await CreateHandler(handler, response).Handle(ctx);

        AssertParked(ctx, handler, response);
        Assert.AreEqual(1, response.ProcessDeferredCalls);
        Assert.IsNotNull(ctx.DrainRequest);
        Assert.AreEqual(7, ctx.DrainRequest.DeferralSequence, "The request is recorded at the parked sequence.");
        Assert.IsTrue(ctx.DrainRequest.RequestedAtUtc >= before && ctx.DrainRequest.RequestedAtUtc <= DateTime.UtcNow);
        trace.AssertInOrder(
            "event-1.response-deferral",
            "event-1.deferral-sequence",
            "event-1.response-deferred-forward",
            "event-1.deferred-count-increment",
            "event-1.response-process-deferred",
            "event-1.drain-request-set",
            "event-1.complete");
        trace.AssertAbsent("event-1.handler");
    }

    [TestMethod]
    public async Task HandleEventRequest_NewEventBehindUnreplayedMessages_WithAYoungDrainRequest_ParksWithoutANewDrain()
    {
        var pending = new DeferredDrainRequest(3, DateTime.UtcNow.AddSeconds(-30));
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.HasUnreplayedResult = true;
        ctx.NextDeferralSequenceResult = 7;
        ctx.DrainRequest = pending;
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await CreateHandler(handler, response).Handle(ctx);

        AssertParked(ctx, handler, response);
        Assert.AreEqual(0, response.ProcessDeferredCalls, "It relies on the pending request.");
        Assert.AreSame(pending, ctx.DrainRequest);
        Assert.IsEmpty(ctx.DrainRequestWrites);
    }

    [TestMethod]
    public async Task HandleEventRequest_NewEventBehindUnreplayedMessages_WithAnExpiredDrainRequest_RequestsADrainAgain()
    {
        var ctx = CreateContext(messageType: MessageType.EventRequest);
        ctx.HasUnreplayedResult = true;
        ctx.NextDeferralSequenceResult = 7;
        ctx.DrainRequest = new DeferredDrainRequest(3, DateTime.UtcNow.AddMinutes(-3));
        var handler = new FakeEventContextHandler();
        var response = new FakeResponseService();

        await CreateHandler(handler, response).Handle(ctx);

        AssertParked(ctx, handler, response);
        Assert.AreEqual(1, response.ProcessDeferredCalls);
        Assert.AreEqual(7, ctx.DrainRequest!.DeferralSequence, "The expired request is replaced.");
    }

    private static void AssertParked(FakeMessageContext ctx, FakeEventContextHandler handler, FakeResponseService response)
    {
        Assert.AreEqual(0, handler.HandleCalls, "No handler runs for a parked event.");
        Assert.AreEqual(HandlerOutcome.NotDispatched, ctx.HandlerOutcome);
        Assert.AreEqual(1, response.DeferralCalls);
        Assert.AreEqual(1, response.SendToDeferredSubscriptionCalls);
        Assert.AreEqual(1, ctx.IncrementDeferredCountCalls);
        Assert.AreEqual(1, ctx.CompletedCalls);
        Assert.AreEqual(0, response.ResolutionCalls);
        Assert.AreEqual(0, ctx.BlockSessionCalls, "Parking behind replays is not a block.");
        Assert.IsEmpty(ctx.ReplayedSequences);
    }
}
