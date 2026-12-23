#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// What is particular to SQL Server about exact event ids: <c>=</c> ignores trailing spaces, and
/// two ids the collation calls equal share one tracking row when they are in the same session.
/// Skipped automatically when <c>NIMBUS_SQL_TEST_CONNECTION</c> is unset.
/// </summary>
[TestClass]
public sealed class SqlServerExactEventIdTests
{
    private const string Endpoint = "ep";

    [ClassInitialize]
    public static Task ClassInit(TestContext context)
        => SqlServerStoreTestHarness.InitializeAsync(typeof(SqlServerExactEventIdTests));

    [TestInitialize]
    public Task ResetSchema()
        => SqlServerStoreTestHarness.ResetAsync(typeof(SqlServerExactEventIdTests));

    [TestMethod]
    public async Task A_trailing_space_makes_another_event_id()
    {
        var store = CreateStore();
        await FailAsync(store, "order-a", "s1", "error-1");

        Assert.IsNull(await store.GetEvent(Endpoint, "order-a "));
        Assert.IsNull(await store.GetMessage("order-a ", "error-1"));
        Assert.IsFalse(await store.RemoveMessage("order-a ", "s1", Endpoint));
        Assert.IsNotNull(await store.GetEvent(Endpoint, "order-a"));
    }

    [TestMethod]
    public async Task Shared_row_carries_the_id_of_the_event_whose_content_it_holds()
    {
        var store = CreateStore();
        await FailAsync(store, "order-a", "s1", "error-a");
        await FailAsync(store, "ORDER-A", "s1", "error-b");

        Assert.IsNull(await store.GetEvent(Endpoint, "order-a"));
        var row = await store.GetEvent(Endpoint, "ORDER-A");
        Assert.AreEqual("ORDER-A", row?.EventId);
        Assert.AreEqual("error-b", row?.LastMessageId);

        await FailAsync(store, "order-a", "s1", "error-c");
        Assert.AreEqual("error-c", (await store.GetEvent(Endpoint, "order-a"))?.LastMessageId);
        Assert.IsNull(await store.GetEvent(Endpoint, "ORDER-A"));
    }

    [TestMethod]
    public async Task Erase_removes_a_shared_row_only_with_the_event_whose_content_it_holds()
    {
        var store = CreateStore();
        await UploadAsync(store, "order-a", "s1", "error-a", ResolutionStatus.DeadLettered);
        await UploadAsync(store, "ORDER-A", "s1", "error-b", ResolutionStatus.DeadLettered);

        var first = await EraseAsync(store, "order-a");
        Assert.AreEqual(ErasurePlaceState.AlreadyAbsent, first[ErasurePlace.TrackingRow].State);
        Assert.IsNotNull(await store.GetEvent(Endpoint, "ORDER-A"));

        var second = await EraseAsync(store, "ORDER-A");
        Assert.AreEqual(ErasurePlaceState.Removed, second[ErasurePlace.TrackingRow].State);
        Assert.IsTrue(second.IsComplete);
        Assert.IsNull(await store.GetEvent(Endpoint, "ORDER-A"));
        Assert.IsFalse((await store.GetEventHistory("ORDER-A")).Any());
    }

    private static INimBusMessageStore CreateStore()
        => SqlServerStoreTestHarness.CreateStore(typeof(SqlServerExactEventIdTests));

    private static Task<EventErasureResult> EraseAsync(INimBusMessageStore store, string eventId)
        => store.EraseEventCopyAsync(new EventErasureRequest(Endpoint, eventId, "erasure", null, null, ComposeConfirmed: true));

    private static Task FailAsync(INimBusMessageStore store, string eventId, string sessionId, string messageId)
        => UploadAsync(store, eventId, sessionId, messageId, ResolutionStatus.Failed);

    private static async Task UploadAsync(INimBusMessageStore store, string eventId, string sessionId, string messageId, ResolutionStatus status)
    {
        var content = new MessageContent
        {
            EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = $"{{\"message\":\"{messageId}\"}}" },
        };
        await store.StoreMessage(new MessageEntity
        {
            EventId = eventId,
            MessageId = messageId,
            EndpointId = Endpoint,
            SessionId = sessionId,
            EventTypeId = "OrderPlaced",
            MessageType = MessageType.ErrorResponse,
            EnqueuedTimeUtc = DateTime.UtcNow,
            MessageContent = content,
        });
        var row = new UnresolvedEvent
        {
            EventId = eventId,
            SessionId = sessionId,
            EndpointId = Endpoint,
            EnqueuedTimeUtc = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            EndpointRole = EndpointRole.Subscriber,
            MessageType = MessageType.ErrorResponse,
            LastMessageId = messageId,
            EventTypeId = "OrderPlaced",
            MessageContent = content,
        };
        Assert.IsTrue(status == ResolutionStatus.Failed
            ? await store.UploadFailedMessage(eventId, sessionId, Endpoint, row)
            : await store.UploadDeadletteredMessage(eventId, sessionId, Endpoint, row));
    }
}
