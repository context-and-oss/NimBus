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

        var baseTime = new DateTime(2026, 6, 15, 10, 20, 30, 123, DateTimeKind.Utc).AddTicks(4567);
        var expectedUpdatedAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        for (var i = 0; i < cases.Length; i++)
        {
            var (id, sess, msgId, status) = cases[i];
            var updatedAt = baseTime.AddSeconds(i);
            expectedUpdatedAt[id] = updatedAt;
            var row = new UnresolvedEvent
            {
                EventId = id, SessionId = sess, EndpointId = endpointId,
                MessageType = status == ResolutionStatus.Deferred ? MessageType.DeferralResponse : MessageType.EventRequest,
                LastMessageId = msgId, EnqueuedTimeUtc = updatedAt, UpdatedAt = updatedAt, MessageContent = new MessageContent(),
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
            Assert.AreNotEqual(default, found.UpdatedAt, id);
            Assert.AreEqual(expectedUpdatedAt[id], found.UpdatedAt, id);
            Assert.IsTrue(await store.TryArchiveUnresolvedEvent(found.EventId, found.SessionId!, endpointId, found.ResolutionStatus, found.LastMessageId, found.UpdatedAt), id);
            Assert.IsNull(await store.GetEvent(endpointId, id), id);
        }

        var failId = "ev-race-fail";
        var raceUpdatedAt = baseTime.AddMinutes(1);
        Assert.IsTrue(await store.UploadPendingMessage(failId, "s-rf", endpointId, new UnresolvedEvent
        {
            EventId = failId, SessionId = "s-rf", EndpointId = endpointId,
            MessageType = MessageType.EventRequest, LastMessageId = "req-rf", EnqueuedTimeUtc = raceUpdatedAt, UpdatedAt = raceUpdatedAt, MessageContent = new MessageContent(),
        }));
        var snapFail = (await store.GetEventsByFilter(new EventFilter { EndPointId = endpointId, EventId = failId }, string.Empty, 10)).Events.Single();
        Assert.AreEqual(raceUpdatedAt, snapFail.UpdatedAt);
        Assert.IsTrue(await store.UploadFailedMessage(failId, "s-rf", endpointId, new UnresolvedEvent
        {
            EventId = failId, SessionId = "s-rf", EndpointId = endpointId,
            MessageType = MessageType.ErrorResponse, LastMessageId = "err-rf", ParentMessageId = "req-rf", EnqueuedTimeUtc = raceUpdatedAt.AddSeconds(1), UpdatedAt = raceUpdatedAt.AddSeconds(1), MessageContent = new MessageContent(),
        }));
        Assert.IsFalse(await store.TryArchiveUnresolvedEvent(snapFail.EventId, snapFail.SessionId!, endpointId, snapFail.ResolutionStatus, snapFail.LastMessageId, snapFail.UpdatedAt));
        Assert.IsNotNull(await store.GetFailedEvent(endpointId, failId, "s-rf"));

        var hfId = "ev-race-hf";
        var hfUpdatedAt = baseTime.AddMinutes(2);
        Assert.IsTrue(await store.UploadPendingMessage(hfId, "s-rh", endpointId, new UnresolvedEvent
        {
            EventId = hfId, SessionId = "s-rh", EndpointId = endpointId,
            MessageType = MessageType.EventRequest, LastMessageId = "req-rh", EnqueuedTimeUtc = hfUpdatedAt, UpdatedAt = hfUpdatedAt, MessageContent = new MessageContent(),
        }));
        var snapHf = (await store.GetEventsByFilter(new EventFilter { EndPointId = endpointId, EventId = hfId }, string.Empty, 10)).Events.Single();
        Assert.AreEqual(hfUpdatedAt, snapHf.UpdatedAt);
        Assert.IsTrue(await store.UploadPendingMessage(hfId, "s-rh", endpointId, new UnresolvedEvent
        {
            EventId = hfId, SessionId = "s-rh", EndpointId = endpointId,
            MessageType = MessageType.PendingHandoffResponse, PendingSubStatus = "Handoff", LastMessageId = "ph-rh", ParentMessageId = "req-rh", EnqueuedTimeUtc = hfUpdatedAt.AddSeconds(1), UpdatedAt = hfUpdatedAt.AddSeconds(1), MessageContent = new MessageContent(),
        }));
        Assert.IsFalse(await store.TryArchiveUnresolvedEvent(snapHf.EventId, snapHf.SessionId!, endpointId, snapHf.ResolutionStatus, snapHf.LastMessageId, snapHf.UpdatedAt));
        var keptHf = await store.GetPendingEvent(endpointId, hfId, "s-rh");
        Assert.IsNotNull(keptHf);
        Assert.IsTrue(BlockedEventRules.BlocksItsSession(keptHf));
    }

    [TestMethod]
    public async Task GetEventsByFilter_paging_with_kept_rows_archives_remaining_items_without_looping()
    {
        var store = CreateStore();
        var endpointId = $"ep-multipage-keep-{Guid.NewGuid():N}";
        var baseTime = new DateTime(2026, 6, 15, 11, 0, 0, 500, DateTimeKind.Utc);
        // GetEventsByFilter orders newest-first by UpdatedAt: place both kept blocking hand-offs on
        // page 1 (ev-p-3, ev-p-2) and both removable Pending rows on page 2 (ev-p-1, ev-p-0).
        var keptIds = new HashSet<string>(StringComparer.Ordinal) { "ev-p-2", "ev-p-3" };

        for (var i = 0; i < 4; i++)
        {
            var id = $"ev-p-{i}";
            var updatedAt = baseTime.AddSeconds(i);
            var isBlockingHandoff = keptIds.Contains(id);
            var row = new UnresolvedEvent
            {
                EventId = id,
                SessionId = $"s-{i}",
                EndpointId = endpointId,
                MessageType = isBlockingHandoff ? MessageType.PendingHandoffResponse : MessageType.EventRequest,
                PendingSubStatus = isBlockingHandoff ? "Handoff" : null,
                LastMessageId = $"msg-{i}",
                EnqueuedTimeUtc = updatedAt,
                UpdatedAt = updatedAt,
                MessageContent = new MessageContent(),
            };
            Assert.IsTrue(await store.UploadPendingMessage(id, row.SessionId, endpointId, row), id);
        }

        var archived = new List<string>();
        var kept = new List<string>();
        var pages = 0;
        string? token = string.Empty;
        do
        {
            pages++;
            Assert.IsLessThanOrEqualTo(20, pages, "Paging must terminate without looping on kept rows.");
            var page = await store.GetEventsByFilter(
                new EventFilter { EndPointId = endpointId, ResolutionStatus = [ResolutionStatus.Pending.ToString()] },
                token, 2);

            foreach (var ev in page.Events)
            {
                Assert.AreNotEqual(default, ev.UpdatedAt, ev.EventId);
                if (BlockedEventRules.BlocksItsSession(ev))
                {
                    kept.Add(ev.EventId);
                    continue;
                }

                Assert.IsTrue(await store.TryArchiveUnresolvedEvent(
                    ev.EventId, ev.SessionId!, endpointId, ev.ResolutionStatus, ev.LastMessageId, ev.UpdatedAt), ev.EventId);
                archived.Add(ev.EventId);
            }

            token = page.ContinuationToken;
        } while (!string.IsNullOrEmpty(token));

        Assert.IsGreaterThan(1, pages, "Expected deletion to span multiple pages.");
        CollectionAssert.AreEquivalent(keptIds.ToList(), kept);
        Assert.HasCount(2, archived);
        foreach (var id in keptIds)
            Assert.IsNotNull(await store.GetEvent(endpointId, id), id);
        foreach (var id in archived)
            Assert.IsNull(await store.GetEvent(endpointId, id), id);
    }
}
