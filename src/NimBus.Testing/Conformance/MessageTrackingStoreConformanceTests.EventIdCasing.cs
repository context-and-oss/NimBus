#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;

namespace NimBus.Testing.Conformance;

// Event ids are compared exactly: two ids that differ only in casing are two events, so every
// read, removal and erase by event id acts on its own event. Pinned for every provider.
public abstract partial class MessageTrackingStoreConformanceTests
{
    // Two events on one endpoint, each in a session of its own.
    private async Task<(string Endpoint, string Mine, string Other)> StoreTwoCasings(IMessageTrackingStore store, bool otherIsNewer)
    {
        var endpointId = Id("ep-casing");
        var mine = Id("order-a");
        var other = Id("ORDER-A");
        Assert.AreEqual(mine, other, ignoreCase: true);
        Assert.AreNotEqual(mine, other);

        foreach (var eventId in otherIsNewer ? new[] { mine, other } : new[] { other, mine })
        {
            var suffix = eventId == mine ? "mine" : "other";
            var row = EventWithPayload(endpointId, eventId, "s-" + suffix);
            row.UpdatedAt = DateTime.UtcNow;
            Assert.IsTrue(await store.UploadDeadletteredMessage(eventId, "s-" + suffix, endpointId, row));
            await StoreHistory(store, endpointId, eventId, Id("request-" + suffix));
            await StoreHistory(store, endpointId, eventId, Id("error-" + suffix), MessageType.ErrorResponse);
            await store.StoreMessageAudit(eventId, Audit(MessageAuditType.Comment, data: null, comment: suffix), endpointId, ErasedType);
            await Task.Delay(20);
        }

        return (endpointId, mine, other);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task EventIdCasing_GetEvent_returns_the_event_with_exactly_that_id(bool otherIsNewer)
    {
        var store = CreateStore();
        var (endpointId, mine, other) = await StoreTwoCasings(store, otherIsNewer);

        Assert.AreEqual((mine, "s-mine"), await FindAsync(mine));
        Assert.AreEqual((other, "s-other"), await FindAsync(other));
        Assert.IsNull(await FindAsync(Id("Order-A")));

        async Task<(string, string?)?> FindAsync(string eventId) =>
            await store.GetEvent(endpointId, eventId) is { } row ? (row.EventId, row.SessionId) : null;
    }

    [TestMethod]
    public async Task EventIdCasing_GetMessage_returns_only_a_message_of_exactly_that_event()
    {
        var store = CreateStore();
        var (_, mine, other) = await StoreTwoCasings(store, otherIsNewer: true);

        Assert.AreEqual(mine, (await store.GetMessage(mine, Id("request-mine")))?.EventId);
        Assert.AreEqual(other, (await store.GetMessage(other, Id("request-other")))?.EventId);
        Assert.IsNull(await store.GetMessage(mine, Id("request-other")));
        Assert.IsNull(await store.GetMessage(other, Id("request-mine")));
    }

    [TestMethod]
    public async Task EventIdCasing_GetEventHistory_returns_only_the_messages_of_exactly_that_event()
    {
        var store = CreateStore();
        var (_, mine, other) = await StoreTwoCasings(store, otherIsNewer: true);

        await AssertHistory(store, mine, "error-mine", "request-mine");
        await AssertHistory(store, other, "error-other", "request-other");
        Assert.IsEmpty(await store.GetEventHistory(Id("Order-A")));
    }

    [TestMethod]
    public async Task EventIdCasing_RemoveMessage_removes_only_the_event_with_exactly_that_id()
    {
        var store = CreateStore();
        var (endpointId, mine, other) = await StoreTwoCasings(store, otherIsNewer: true);

        Assert.IsFalse(await store.RemoveMessage(mine, "s-other", endpointId));
        Assert.IsNotNull(await store.GetEvent(endpointId, other));

        Assert.IsTrue(await store.RemoveMessage(mine, "s-mine", endpointId));
        Assert.IsNull(await store.GetEvent(endpointId, mine));
        Assert.AreEqual("s-other", (await store.GetEvent(endpointId, other))?.SessionId);
    }

    [TestMethod]
    public async Task EventIdCasing_Erase_erases_only_the_event_with_exactly_that_id()
    {
        var store = CreateStore();
        var (endpointId, mine, other) = await StoreTwoCasings(store, otherIsNewer: true);
        await store.SetEventReport(endpointId, other, true, "operator@example.com", "T-1");

        var result = await store.EraseEventCopyAsync(EraseRequest(endpointId, mine, composeConfirmed: true));

        AssertPlace(result, ErasurePlace.TrackingRow, ErasurePlaceState.Removed, count: 1);
        AssertPlace(result, ErasurePlace.MessageHistory, ErasurePlaceState.Removed, count: 2);
        AssertPlace(result, ErasurePlace.EventAudits, ErasurePlaceState.Redacted, count: 1);
        AssertPlace(result, ErasurePlace.EventReport, ErasurePlaceState.AlreadyAbsent, count: 0);
        Assert.IsNull(await store.GetEvent(endpointId, mine));
        Assert.IsEmpty(await store.GetEventHistory(mine));

        Assert.AreEqual("s-other", (await store.GetEvent(endpointId, other))?.SessionId);
        await AssertHistory(store, other, "error-other", "request-other");
        Assert.IsTrue((await store.GetMessageAudits(other)).Any(a => a.Comment == "other"));
        Assert.HasCount(1, await store.GetEventReports(endpointId, [other]));
    }

    [TestMethod]
    public async Task EventIdCasing_Erase_is_not_held_back_by_the_other_event_blocking_its_session()
    {
        var store = CreateStore();
        var (endpointId, mine, other) = await StoreTwoCasings(store, otherIsNewer: true);
        await store.UploadFailedMessage(other, "s-other", endpointId, EventWithPayload(endpointId, other, "s-other"));

        var result = await store.EraseEventCopyAsync(EraseRequest(endpointId, mine, composeConfirmed: true));

        Assert.IsTrue(result.IsComplete);
        AssertPlace(result, ErasurePlace.TrackingRow, ErasurePlaceState.Removed, count: 1);
        Assert.AreEqual(ResolutionStatus.Failed, (await store.GetEvent(endpointId, other))?.ResolutionStatus);
    }

    private async Task AssertHistory(IMessageTrackingStore store, string eventId, params string[] messageIds)
    {
        var history = (await store.GetEventHistory(eventId)).ToList();
        CollectionAssert.AreEqual(
            messageIds.Select(Id).ToList(),
            history.Select(m => m.MessageId).Order(StringComparer.Ordinal).ToList());
        Assert.IsTrue(history.All(m => m.EventId == eventId));
    }
}
