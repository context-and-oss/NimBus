#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.MessageStore;

using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;
using MessageType = NimBus.Core.Messages.MessageType;
using ResolutionStatus = NimBus.MessageStore.ResolutionStatus;
using StoreEventFilter = NimBus.MessageStore.EventFilter;
using StoreSearchResponse = NimBus.MessageStore.States.SearchResponse;
using EventFilterCount = NimBus.MessageStore.States.EventFilterCount;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The Operations previews (delete by status, skip) count with the store's server-side
/// <c>CountEventsByFilter</c>. They used to page through every matching event 20 rows at a time,
/// which on an endpoint with a large Completed or Unsupported backlog meant thousands of
/// sequential store queries for one preview.
/// </summary>
[TestClass]
public sealed class AdminPreviewCountTests
{
    private const string Endpoint = "Crm";
    private const int Backlog = 250;
    private static readonly List<string> FailedPendingUnsupported = new() { "Failed", "Pending", "Unsupported" };

    [TestMethod]
    public async Task Delete_by_status_preview_counts_a_large_backlog_without_reading_its_rows()
    {
        var harness = await Harness.SeededAsync();

        var count = await harness.Sut.DeleteByStatusPreviewAsync(Endpoint, FailedPendingUnsupported);
        var blocking = await harness.Sut.CountSessionBlockingEventsAsync(Endpoint, FailedPendingUnsupported);

        Assert.AreEqual(Backlog + 1, count, "Every Unsupported event and the plain Pending one are deleted.");
        Assert.AreEqual(2, blocking, "The failure and the pending hand-off are kept.");
        Assert.AreEqual(0, harness.Store.UnsupportedRowsRead, "The Unsupported backlog is counted, not read.");
    }

    [TestMethod]
    public async Task Delete_by_status_preview_without_pending_reads_no_rows()
    {
        var harness = await Harness.SeededAsync();
        var statuses = new List<string> { "Failed", "Unsupported" };

        Assert.AreEqual(Backlog, await harness.Sut.DeleteByStatusPreviewAsync(Endpoint, statuses));
        Assert.AreEqual(1, await harness.Sut.CountSessionBlockingEventsAsync(Endpoint, statuses));
        Assert.AreEqual(0, harness.Store.FilterReads, "Without Pending, the blocking events are exactly the Failed ones.");
    }

    [TestMethod]
    public async Task Delete_by_status_preview_counts_hand_offs_only_among_the_chosen_statuses()
    {
        var harness = await Harness.SeededAsync();
        var statuses = new List<string> { "Pending" };

        Assert.AreEqual(1, await harness.Sut.DeleteByStatusPreviewAsync(Endpoint, statuses));
        Assert.AreEqual(1, await harness.Sut.CountSessionBlockingEventsAsync(Endpoint, statuses));
    }

    [TestMethod]
    public async Task Skip_preview_counts_without_reading_rows()
    {
        var harness = await Harness.SeededAsync();

        var count = await harness.Sut.SkipMessagesPreviewAsync(Endpoint, new List<string> { "Unsupported" }, before: null);

        Assert.AreEqual(Backlog, count);
        Assert.AreEqual(0, harness.Store.FilterReads);
    }

    [TestMethod]
    public async Task Skip_preview_applies_the_before_cut_to_the_last_update()
    {
        var harness = await Harness.SeededAsync();
        var cut = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await harness.SeedAsync("old-1", ResolutionStatus.Unsupported, cut.AddMinutes(-1));
        await harness.SeedAsync("at-cut", ResolutionStatus.Unsupported, cut);

        var count = await harness.Sut.SkipMessagesPreviewAsync(Endpoint, new List<string> { "Unsupported" }, cut);

        Assert.AreEqual(1, count, "Only events last updated strictly before the cut count; the seeded backlog is newer.");
        Assert.AreEqual(0, harness.Store.FilterReads);
    }

    [TestMethod]
    public async Task Delete_preview_does_not_shrink_when_a_failure_arrives_between_its_reads()
    {
        var harness = await Harness.SeededAsync();
        harness.Store.AfterFirstCount = () => harness.SeedAsync("failed-late", ResolutionStatus.Failed, DateTime.UtcNow);

        var count = await harness.Sut.DeleteByStatusPreviewAsync(Endpoint, new List<string> { "Failed", "Unsupported" });

        Assert.AreEqual(Backlog, count, "A delete removes every Unsupported event, however many failures arrive meanwhile.");
    }

    [TestMethod]
    public async Task Delete_preview_counts_nothing_when_only_kept_statuses_are_chosen()
    {
        var harness = await Harness.SeededAsync();
        harness.Store.AfterFirstCount = async () => await harness.Store.RemoveMessage("failed-1", "sess-failed-1", Endpoint);

        var count = await harness.Sut.DeleteByStatusPreviewAsync(Endpoint, new List<string> { "Failed" });

        Assert.AreEqual(0, count, "A delete of Failed events keeps every one of them.");
    }

    private sealed class Harness
    {
        private Harness()
        {
            Sut = new AdminService(
                platform: new SingleEndpointPlatform(),
                messageStore: Store,
                capabilities: null!,
                sbAdmin: null!,
                sbClient: null!,
                managerClient: null!,
                subscriptionAdmin: null!,
                logger: NullLogger<AdminService>.Instance);
        }

        public CountingStore Store { get; } = new();

        public AdminService Sut { get; }

        /// <summary>
        /// A large Unsupported backlog, plus one failure, one plain Pending event and one pending
        /// hand-off, each in a session of its own.
        /// </summary>
        public static async Task<Harness> SeededAsync()
        {
            var harness = new Harness();
            var now = DateTime.UtcNow;
            for (var i = 0; i < Backlog; i++)
                await harness.SeedAsync($"unsupported-{i}", ResolutionStatus.Unsupported, now);
            await harness.SeedAsync("failed-1", ResolutionStatus.Failed, now);
            await harness.SeedAsync("pending-1", ResolutionStatus.Pending, now);
            await harness.SeedAsync("handoff-1", ResolutionStatus.Pending, now, pendingSubStatus: "Handoff");
            harness.Store.ResetReads();
            return harness;
        }

        public async Task SeedAsync(string eventId, ResolutionStatus status, DateTime updatedAt, string? pendingSubStatus = null)
        {
            var row = new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = $"sess-{eventId}",
                EndpointId = Endpoint,
                LastMessageId = $"msg-{eventId}",
                MessageType = pendingSubStatus is null ? MessageType.ErrorResponse : MessageType.PendingHandoffResponse,
                ResolutionStatus = status,
                PendingSubStatus = pendingSubStatus,
                UpdatedAt = updatedAt,
                EnqueuedTimeUtc = updatedAt,
                MessageContent = new MessageContent(),
            };

            _ = status switch
            {
                ResolutionStatus.Failed => await Store.UploadFailedMessage(eventId, row.SessionId, Endpoint, row),
                ResolutionStatus.Pending => await Store.UploadPendingMessage(eventId, row.SessionId, Endpoint, row),
                ResolutionStatus.Unsupported => await Store.UploadUnsupportedMessage(eventId, row.SessionId, Endpoint, row),
                _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
            };

            // The store stamps UpdatedAt on write; GetEvent hands out the stored row, so set the
            // time the test needs on it directly.
            var stored = await Store.GetEvent(Endpoint, eventId)
                ?? throw new InvalidOperationException($"{eventId} was not stored.");
            stored.UpdatedAt = updatedAt;
        }
    }

    /// <summary>Counts the row reads the previews make through <c>GetEventsByFilter</c>.</summary>
    private sealed class CountingStore : InMemoryMessageStore
    {
        public int FilterReads { get; private set; }

        public int UnsupportedRowsRead { get; private set; }

        public void ResetReads()
        {
            FilterReads = 0;
            UnsupportedRowsRead = 0;
        }

        /// <summary>Runs once, after the first <c>CountEventsByFilter</c> call has counted.</summary>
        public Func<Task>? AfterFirstCount { get; set; }

        public override async Task<EventFilterCount> CountEventsByFilter(StoreEventFilter filter, DateTime updatedBeforeUtc)
        {
            var counted = await base.CountEventsByFilter(filter, updatedBeforeUtc);
            if (AfterFirstCount is { } hook)
            {
                AfterFirstCount = null;
                await hook();
            }

            return counted;
        }

        public override async Task<StoreSearchResponse> GetEventsByFilter(StoreEventFilter filter, string continuationToken, int maxSearchItemsCount)
        {
            FilterReads++;
            var response = await base.GetEventsByFilter(filter, continuationToken, maxSearchItemsCount);
            foreach (var ev in response.Events)
            {
                if (ev.ResolutionStatus == ResolutionStatus.Unsupported)
                    UnsupportedRowsRead++;
            }

            return response;
        }
    }

    private sealed class SingleEndpointPlatform : Platform
    {
        public SingleEndpointPlatform() => AddEndpoint(new Crm());
    }

    private sealed class Crm : NimBus.Core.Endpoints.Endpoint
    {
    }
}
