#pragma warning disable CA1707, CA2007
using System.Reflection;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Issue #288: <c>nb container delete</c> and <c>nb container event delete</c> must keep a stored
/// event that blocks its session (a failure, or a pending hand-off). Deleting it left the session
/// blocked by an event no one could see, and nothing left to skip.
/// </summary>
[DoNotParallelize]
[TestClass]
public sealed class ContainerDeleteTests
{
    private const string Endpoint = "Crm";

    [TestMethod]
    public async Task Delete_by_status_keeps_events_that_block_their_session()
    {
        var store = RecordingStore.Create();
        store.Seed("failed-1", ResolutionStatus.Failed);
        store.Seed("handoff-1", ResolutionStatus.Pending, pendingSubStatus: "Handoff");
        store.Seed("dead-1", ResolutionStatus.DeadLettered);

        var outcome = await Container.RemoveMessagesFromCosmosDB(
            store.Store, Endpoint, new List<string> { "Failed", "Pending", "DeadLettered" });

        Assert.AreEqual(2, outcome.Kept);
        Assert.AreEqual(ExitCodes.Success, outcome.ExitCode);
        Assert.AreSequenceEqual(new[] { "dead-1" }, store.Removed);
    }

    [TestMethod]
    public async Task Event_delete_keeps_an_event_that_blocks_its_session()
    {
        var store = RecordingStore.Create();
        store.Seed("failed-1", ResolutionStatus.Failed);

        var outcome = await Container.RemoveMessageFromCosmosDB(store.Store, Endpoint, "failed-1");

        Assert.AreEqual(1, outcome.Kept);
        Assert.IsEmpty(store.Removed);
    }

    [TestMethod]
    public async Task Event_delete_removes_an_event_that_does_not_block_its_session()
    {
        var store = RecordingStore.Create();
        store.Seed("dead-1", ResolutionStatus.DeadLettered);

        var outcome = await Container.RemoveMessageFromCosmosDB(store.Store, Endpoint, "dead-1");

        Assert.AreEqual(0, outcome.Kept);
        Assert.AreSequenceEqual(new[] { "dead-1" }, store.Removed);
    }

    [TestMethod]
    public async Task Delete_by_status_counts_a_failed_removal_carries_on_and_exits_non_zero()
    {
        var store = RecordingStore.Create();
        store.Seed("dead-1", ResolutionStatus.DeadLettered);
        store.Seed("dead-2", ResolutionStatus.DeadLettered);
        store.Seed("dead-3", ResolutionStatus.DeadLettered);
        store.ThrowFor = "dead-1";
        store.NotFoundFor = "dead-2";

        var outcome = await Container.RemoveMessagesFromCosmosDB(
            store.Store, Endpoint, new List<string> { "DeadLettered" });

        Assert.AreSequenceEqual(new[] { "dead-3" }, store.Removed);
        Assert.AreEqual(1, outcome.Succeeded);
        Assert.AreEqual(2, outcome.Failed, "A throw and a 'nothing removed' result both count as failed.");
        Assert.AreEqual(ExitCodes.PartialFailure, outcome.ExitCode);
    }

    /// <summary>
    /// An <see cref="IMessageTrackingStore"/> that serves one page of rows by status or event id,
    /// records each <c>RemoveMessage</c>, and throws on every other call.
    /// </summary>
    public class RecordingStore : DispatchProxy
    {
        private readonly List<UnresolvedEvent> _rows = new();

        public IMessageTrackingStore Store { get; private set; } = null!;

        public List<string> Removed { get; } = new();

        /// <summary>An event id whose removal throws.</summary>
        public string? ThrowFor { get; set; }

        /// <summary>An event id whose removal reports that nothing was removed.</summary>
        public string? NotFoundFor { get; set; }

        public static RecordingStore Create()
        {
            var store = Create<IMessageTrackingStore, RecordingStore>();
            var recording = (RecordingStore)(object)store;
            recording.Store = store;
            return recording;
        }

        public void Seed(string eventId, ResolutionStatus status, string? pendingSubStatus = null) =>
            _rows.Add(new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = "sess-" + eventId,
                EndpointId = Endpoint,
                ResolutionStatus = status,
                PendingSubStatus = pendingSubStatus,
                UpdatedAt = DateTime.UtcNow,
                MessageContent = new MessageContent(),
            });

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IMessageTrackingStore.GetEventsByFilter):
                    var filter = (EventFilter)args![0]!;
                    var page = _rows
                        .Where(row => row.EndpointId == filter.EndPointId
                            && (filter.ResolutionStatus is null || filter.ResolutionStatus.Contains(row.ResolutionStatus.ToString()))
                            && (filter.EventId is null || row.EventId == filter.EventId))
                        .ToList();
                    return Task.FromResult(new SearchResponse { Events = page, ContinuationToken = null });
                case nameof(IMessageTrackingStore.RemoveMessage):
                    var eventId = (string)args![0]!;
                    if (eventId == ThrowFor)
                        return Task.FromException<bool>(new InvalidOperationException("Cosmos DB unavailable"));
                    if (eventId == NotFoundFor)
                        return Task.FromResult(false);
                    Removed.Add(eventId);
                    return Task.FromResult(true);
                default:
                    throw new InvalidOperationException($"Delete must not call {targetMethod?.Name} on the store.");
            }
        }
    }
}
