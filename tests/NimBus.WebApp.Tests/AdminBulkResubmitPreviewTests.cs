#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The bulk-resubmit preview answers with one store-side count instead of paging through
/// every failed row.
/// </summary>
[TestClass]
public sealed class AdminBulkResubmitPreviewTests
{
    private const string EndpointId = "Billing";
    private const int AgeThresholdMinutes = 10;

    [TestMethod]
    public async Task Preview_makes_one_count_call_and_reads_no_rows()
    {
        var store = new RecordingStore();
        await SeedAsync(store);
        var before = DateTime.UtcNow;

        await CreateAdminService(store).PreviewFailedMessagesAsync(EndpointId);

        var after = DateTime.UtcNow;
        Assert.AreEqual(1, store.CountCalls.Count, "Exactly one count call.");
        Assert.AreEqual(0, store.GetEventsByFilterCalls, "The preview reads no rows.");
        var (filter, cutoff) = store.CountCalls.Single();
        Assert.AreEqual(EndpointId, filter.EndPointId);
        CollectionAssert.AreEqual(new[] { nameof(ResolutionStatus.Failed) }, filter.ResolutionStatus);
        Assert.IsTrue(
            cutoff >= before.AddMinutes(-AgeThresholdMinutes) && cutoff <= after.AddMinutes(-AgeThresholdMinutes),
            $"The cutoff is UtcNow - {AgeThresholdMinutes} minutes; got {cutoff:O}.");
    }

    [TestMethod]
    public async Task Preview_counts_match_the_seed_and_the_old_paging_tally()
    {
        var store = new InMemoryMessageStore();
        await SeedAsync(store);

        var preview = await CreateAdminService(store).PreviewFailedMessagesAsync(EndpointId);

        Assert.AreEqual(25, preview.TotalFailedCount);
        Assert.AreEqual(15, preview.EligibleCount);
        Assert.AreEqual(AgeThresholdMinutes, preview.AgeThresholdMinutes);

        // The algorithm the preview used before: drain GetEventsByFilter 20 rows at a time.
        var cutoff = DateTime.UtcNow.AddMinutes(-AgeThresholdMinutes);
        var (total, eligible, tokens) = await OldPagingTally(store, cutoff);
        Assert.IsTrue(tokens > 0, "The tally crosses at least one page boundary.");
        Assert.AreEqual(preview.TotalFailedCount, total);
        Assert.AreEqual(preview.EligibleCount, eligible);
    }

    private static async Task<(int Total, int Eligible, int Tokens)> OldPagingTally(IMessageTrackingStore store, DateTime cutoff)
    {
        int total = 0, eligible = 0, tokens = 0;
        string? continuationToken = string.Empty;
        do
        {
            var response = await store.GetEventsByFilter(
                new EventFilter { EndPointId = EndpointId, ResolutionStatus = new List<string> { nameof(ResolutionStatus.Failed) } },
                continuationToken, 20);
            foreach (var ev in response.Events)
            {
                total++;
                if (ev.UpdatedAt < cutoff)
                    eligible++;
            }

            continuationToken = response.ContinuationToken;
            if (continuationToken != null)
                tokens++;
        }
        while (continuationToken != null);

        return (total, eligible, tokens);
    }

    // 25 Failed events on the endpoint (15 older than the threshold, 10 newer), other statuses on
    // it, and Failed events on other endpoints, one of them a prefix-sibling. The in-memory store
    // stamps UpdatedAt on upload and keeps the caller's instance, so the age is set afterwards.
    private static async Task SeedAsync(InMemoryMessageStore store)
    {
        var now = DateTime.UtcNow;
        for (var i = 0; i < 25; i++)
        {
            var updatedAt = i < 15 ? now.AddMinutes(-AgeThresholdMinutes - 5 - i) : now.AddMinutes(-(i - 15) * 0.5);
            await UploadAsync(store, EndpointId, $"failed-{i}", ResolutionStatus.Failed, updatedAt);
        }

        await UploadAsync(store, EndpointId, "pending", ResolutionStatus.Pending, now.AddHours(-1));
        await UploadAsync(store, EndpointId, "deferred", ResolutionStatus.Deferred, now.AddHours(-1));
        await UploadAsync(store, EndpointId, "dead-lettered", ResolutionStatus.DeadLettered, now.AddHours(-1));
        await UploadAsync(store, EndpointId, "completed", ResolutionStatus.Completed, now.AddHours(-1));
        await UploadAsync(store, EndpointId + "V2", "sibling-failed", ResolutionStatus.Failed, now.AddHours(-1));
        await UploadAsync(store, "Shipping", "other-failed", ResolutionStatus.Failed, now.AddHours(-1));
    }

    private static async Task UploadAsync(InMemoryMessageStore store, string endpointId, string eventId, ResolutionStatus status, DateTime updatedAt)
    {
        var ev = new UnresolvedEvent { EventId = eventId, SessionId = "s1", EndpointId = endpointId };
        switch (status)
        {
            case ResolutionStatus.Failed: await store.UploadFailedMessage(eventId, "s1", endpointId, ev); break;
            case ResolutionStatus.Pending: await store.UploadPendingMessage(eventId, "s1", endpointId, ev); break;
            case ResolutionStatus.Deferred: await store.UploadDeferredMessage(eventId, "s1", endpointId, ev); break;
            case ResolutionStatus.DeadLettered: await store.UploadDeadletteredMessage(eventId, "s1", endpointId, ev); break;
            case ResolutionStatus.Completed: await store.UploadCompletedMessage(eventId, "s1", endpointId, ev); break;
            default: throw new ArgumentOutOfRangeException(nameof(status));
        }

        ev.UpdatedAt = updatedAt;
    }

    private static AdminService CreateAdminService(IMessageTrackingStore store) =>
        new(
            platform: null!,
            messageStore: store,
            capabilities: null!,
            sbAdmin: null!,
            sbClient: null!,
            managerClient: null!,
            subscriptionAdmin: null!,
            logger: NullLogger<AdminService>.Instance,
            rawCosmosClient: null);

    /// <summary>Records the search and count calls the preview makes.</summary>
    private sealed class RecordingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public List<(EventFilter Filter, DateTime UpdatedBeforeUtc)> CountCalls { get; } = new();

        public int GetEventsByFilterCalls { get; private set; }

        Task<SearchResponse> IMessageTrackingStore.GetEventsByFilter(EventFilter filter, string continuationToken, int maxSearchItemsCount)
        {
            GetEventsByFilterCalls++;
            return GetEventsByFilter(filter, continuationToken, maxSearchItemsCount);
        }

        Task<EventFilterCount> IMessageTrackingStore.CountEventsByFilter(EventFilter filter, DateTime updatedBeforeUtc)
        {
            CountCalls.Add((filter, updatedBeforeUtc));
            return CountEventsByFilter(filter, updatedBeforeUtc);
        }
    }
}
