#pragma warning disable CA1707, CA2007
using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;

namespace NimBus.MessageStore.CosmosDb.Tests;

[TestClass]
public sealed class CosmosDbMessageTrackingStoreTests : MessageTrackingStoreConformanceTests
{
    protected override IMessageTrackingStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();

    // Cosmos DB expires data by TTL; PurgeExpiredData returns zeros.
    protected override bool DeletesExpiredDataByAge => false;

    [TestMethod]
    public async Task Duplicate_dead_letter_terminal_response_changes_nothing()
    {
        var store = CreateStore();
        var endpointId = Id("ep-duplicate-dlq");
        var eventId = Id("dt-dlq");

        var first = DeadLetterEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "t-dlq", parentMessageId: "req-1");
        first.Reason = "first";
        Assert.IsTrue(await store.UploadDeadletteredMessage(eventId, "s1", endpointId, first),
            "the first dead-letter ErrorResponse must apply");

        var second = DeadLetterEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "t-dlq", parentMessageId: "req-1");
        second.Reason = "second";
        Assert.IsFalse(await store.UploadDeadletteredMessage(eventId, "s1", endpointId, second),
            "a second delivery of the same dead-letter ErrorResponse must be refused");

        var row = (await store.GetEvent(endpointId, eventId))!;
        Assert.AreEqual(ResolutionStatus.DeadLettered, row.ResolutionStatus);
        Assert.AreEqual("t-dlq", row.LastMessageId);
        Assert.AreEqual("first", row.Reason, "the refused dead-letter ErrorResponse must not have been written");
    }

    [TestMethod]
    public async Task Late_dead_letter_copy_does_not_overwrite_a_resubmitted_success()
    {
        var store = CreateStore();
        var endpointId = Id("ep-late-dlq-resubmit");
        var eventId = Id("ld-resubmit");

        var deadLetter = DeadLetterEvent(endpointId, eventId, "s1", MessageType.ErrorResponse, "dlq-1", parentMessageId: "req-1");
        deadLetter.DeadLetterReason = "PermanentFailure";
        deadLetter.DeadLetterErrorDescription = "Permanent failure";

        Assert.IsTrue(await store.UploadPendingMessage(eventId, "s1", endpointId,
            DeadLetterEvent(endpointId, eventId, "s1", MessageType.EventRequest, "req-1")));
        Assert.IsTrue(await store.UploadDeadletteredMessage(eventId, "s1", endpointId, deadLetter));
        Assert.IsTrue(await store.UploadPendingMessage(eventId, "s1", endpointId,
            DeadLetterEvent(endpointId, eventId, "s1", MessageType.ResubmissionRequest, "rs-2", parentMessageId: "dlq-1")));

        // While the resubmission is in flight the duplicate dead-letter notification must be refused.
        Assert.IsFalse(await store.UploadDeadletteredMessage(eventId, "s1", endpointId, deadLetter),
            "a late copy of an applied dead-letter ErrorResponse must not settle a resubmission's Pending row");
        Assert.AreEqual(ResolutionStatus.Pending, (await store.GetEvent(endpointId, eventId))!.ResolutionStatus);

        Assert.IsTrue(await store.UploadCompletedMessage(eventId, "s1", endpointId,
            DeadLetterEvent(endpointId, eventId, "s1", MessageType.ResolutionResponse, "rsp-2", parentMessageId: "rs-2")));

        Assert.IsFalse(await store.UploadDeadletteredMessage(eventId, "s1", endpointId, deadLetter),
            "a late copy of an applied dead-letter ErrorResponse must not overwrite a later Completed resolution");

        var row = (await store.GetEvent(endpointId, eventId))!;
        Assert.AreEqual(ResolutionStatus.Completed, row.ResolutionStatus);
        Assert.AreEqual("rsp-2", row.LastMessageId);
        Assert.AreEqual(0, (await store.DownloadEndpointStateCount(endpointId)).DeadletterCount);
        Assert.IsNull(await store.GetDeadletteredEvent(endpointId, eventId, "s1"));
    }

    private static UnresolvedEvent DeadLetterEvent(
        string endpointId,
        string eventId,
        string sessionId,
        MessageType messageType,
        string lastMessageId,
        string? parentMessageId = null) => new()
    {
        EventId = eventId,
        SessionId = sessionId,
        EndpointId = endpointId,
        EventTypeId = "OrderPlaced",
        CorrelationId = "corr-1",
        MessageType = messageType,
        LastMessageId = lastMessageId,
        ParentMessageId = parentMessageId,
        OriginatingMessageId = "req-1",
        EnqueuedTimeUtc = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
}
