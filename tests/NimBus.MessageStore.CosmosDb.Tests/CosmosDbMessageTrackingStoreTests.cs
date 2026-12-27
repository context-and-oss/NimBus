#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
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
    public async Task GetEventsByFilter_projection_matches_TryArchiveUnresolvedEvent_and_refuses_concurrent_transitions()
    {
        var store = CreateStore();
        var endpointId = $"ep-filter-archive-{Guid.NewGuid():N}";
        var cases = new (string Id, string? SessionId, string? LastMessageId, ResolutionStatus Status)[]
        {
            ("ev-normal", "s1", "req-1", ResolutionStatus.Pending),
            ("ev-null-id", "s2", null, ResolutionStatus.Pending),
            ("ev-empty-id", "s3", string.Empty, ResolutionStatus.Deferred),
            ("ev-null-sess", null, "req-4", ResolutionStatus.Pending),
        };

        foreach (var (id, sess, msgId, status) in cases)
        {
            var row = new UnresolvedEvent
            {
                EventId = id, SessionId = sess, EndpointId = endpointId,
                MessageType = status == ResolutionStatus.Deferred ? MessageType.DeferralResponse : MessageType.EventRequest,
                LastMessageId = msgId, EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new MessageContent(),
            };
            Assert.IsTrue(status == ResolutionStatus.Deferred
                ? await store.UploadDeferredMessage(id, sess!, endpointId, row)
                : await store.UploadPendingMessage(id, sess!, endpointId, row));
        }

        var collected = new List<UnresolvedEvent>();
        string? token = string.Empty;
        do
        {
            var page = await store.GetEventsByFilter(
                new EventFilter { EndPointId = endpointId, ResolutionStatus = [ResolutionStatus.Pending.ToString(), ResolutionStatus.Deferred.ToString()] },
                token, 2);
            collected.AddRange(page.Events);
            token = page.ContinuationToken;
        } while (!string.IsNullOrEmpty(token));

        foreach (var (id, sess, msgId, _) in cases)
        {
            var found = collected.Single(e => e.EventId == id);
            Assert.AreEqual(msgId, found.LastMessageId);
            Assert.AreEqual(sess, found.SessionId);
            Assert.IsTrue(await store.TryArchiveUnresolvedEvent(found.EventId, found.SessionId!, endpointId, found.ResolutionStatus, found.LastMessageId, found.UpdatedAt), id);
            Assert.IsNull(await store.GetEvent(endpointId, id), id);
        }

        var failId = "ev-race-fail";
        Assert.IsTrue(await store.UploadPendingMessage(failId, "s-rf", endpointId, new UnresolvedEvent
        {
            EventId = failId, SessionId = "s-rf", EndpointId = endpointId,
            MessageType = MessageType.EventRequest, LastMessageId = "req-rf", EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new MessageContent(),
        }));
        var snapFail = (await store.GetEventsByFilter(new EventFilter { EndPointId = endpointId, EventId = failId }, string.Empty, 10)).Events.Single();
        Assert.IsTrue(await store.UploadFailedMessage(failId, "s-rf", endpointId, new UnresolvedEvent
        {
            EventId = failId, SessionId = "s-rf", EndpointId = endpointId,
            MessageType = MessageType.ErrorResponse, LastMessageId = "err-rf", ParentMessageId = "req-rf", EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new MessageContent(),
        }));
        Assert.IsFalse(await store.TryArchiveUnresolvedEvent(snapFail.EventId, snapFail.SessionId!, endpointId, snapFail.ResolutionStatus, snapFail.LastMessageId, snapFail.UpdatedAt));
        Assert.IsNotNull(await store.GetFailedEvent(endpointId, failId, "s-rf"));

        var hfId = "ev-race-hf";
        Assert.IsTrue(await store.UploadPendingMessage(hfId, "s-rh", endpointId, new UnresolvedEvent
        {
            EventId = hfId, SessionId = "s-rh", EndpointId = endpointId,
            MessageType = MessageType.EventRequest, LastMessageId = "req-rh", EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new MessageContent(),
        }));
        var snapHf = (await store.GetEventsByFilter(new EventFilter { EndPointId = endpointId, EventId = hfId }, string.Empty, 10)).Events.Single();
        Assert.IsTrue(await store.UploadPendingMessage(hfId, "s-rh", endpointId, new UnresolvedEvent
        {
            EventId = hfId, SessionId = "s-rh", EndpointId = endpointId,
            MessageType = MessageType.PendingHandoffResponse, PendingSubStatus = "Handoff", LastMessageId = "ph-rh", ParentMessageId = "req-rh", EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new MessageContent(),
        }));
        Assert.IsFalse(await store.TryArchiveUnresolvedEvent(snapHf.EventId, snapHf.SessionId!, endpointId, snapHf.ResolutionStatus, snapHf.LastMessageId, snapHf.UpdatedAt));
        var keptHf = await store.GetPendingEvent(endpointId, hfId, "s-rh");
        Assert.IsNotNull(keptHf);
        Assert.IsTrue(BlockedEventRules.BlocksItsSession(keptHf));
    }
}
