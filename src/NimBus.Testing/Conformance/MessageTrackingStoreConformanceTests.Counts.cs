#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.Testing.Conformance;

// GetEventsByFilter paging and CountEventsByFilter, pinned for every provider. SQL Server and the
// in-memory store stamp UpdatedAt with their own clock while Cosmos DB keeps the caller's value,
// so every expectation is computed from the UpdatedAt values read back after seeding.
public abstract partial class MessageTrackingStoreConformanceTests
{
    private static readonly List<string> FailedOnly = new() { nameof(ResolutionStatus.Failed) };

    [TestMethod]
    public async Task GetEventsByFilter_drain_returns_every_matching_row_exactly_once()
    {
        var store = CreateStore();
        var endpointId = Id("pg-a");
        var expected = new List<string>();
        for (var i = 0; i < 9; i++)
        {
            var eventId = Id($"pg{i}");
            await store.UploadFailedMessage(eventId, $"s{i % 2}", endpointId, FailureEvent(endpointId, eventId, $"s{i % 2}"));
            expected.Add(eventId);
        }

        await store.UploadPendingMessage(Id("pg-p"), "s0", endpointId, SampleEvent(endpointId, Id("pg-p"), "s0"));

        var drained = await DrainEventsByFilter(store, new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly }, pageSize: 4);

        var ids = drained.Select(e => e.EventId).ToList();
        Assert.AreEqual(ids.Count, ids.Distinct().Count(), "No row appears on two pages.");
        CollectionAssert.AreEquivalent(expected, ids, "Every matching row is returned once across pages.");
    }

    [TestMethod]
    public async Task CountEventsByFilter_counts_only_the_endpoints_failed_events()
    {
        var store = CreateStore();
        var (endpointId, stored) = await SeedCountScenario(store, "cn");
        var cutoff = CutoffInside(stored.Values);

        var count = await store.CountEventsByFilter(new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly }, cutoff);

        Assert.AreEqual(25, count.Total, "Only the endpoint's Failed events count: other statuses and the prefix-sibling endpoint are excluded.");
        Assert.AreEqual(stored.Values.Count(v => v < cutoff), count.UpdatedBefore);
        Assert.IsTrue(count.UpdatedBefore > 0 && count.UpdatedBefore < 25, "The cutoff splits the seed.");
    }

    [TestMethod]
    public async Task CountEventsByFilter_honours_the_other_filter_fields()
    {
        var store = CreateStore();
        var (endpointId, stored) = await SeedCountScenario(store, "cf");
        var sorted = stored.Values.OrderBy(v => v).ToList();
        var from = sorted[3];
        var to = sorted[21];
        var cutoff = sorted[12];
        var filter = new EventFilter
        {
            EndPointId = endpointId,
            ResolutionStatus = FailedOnly,
            SessionId = "SESS-A",
            EventTypeId = new List<string> { "TypeX" },
            UpdatedAtFrom = from,
            UpdatedAtTo = to,
        };

        var count = await store.CountEventsByFilter(filter, cutoff);

        var matching = stored
            .Where(kv => CountSeedSession(kv.Key).StartsWith("sess-a", StringComparison.OrdinalIgnoreCase)
                && CountSeedType(kv.Key) == "TypeX"
                && kv.Value >= from && kv.Value <= to)
            .Select(kv => kv.Value)
            .ToList();
        Assert.IsTrue(matching.Count > 0, "The filter keeps some of the seed.");
        Assert.AreEqual(matching.Count, count.Total);
        Assert.AreEqual(matching.Count(v => v < cutoff), count.UpdatedBefore);
    }

    [TestMethod]
    public async Task CountEventsByFilter_equals_a_full_drain_of_GetEventsByFilter()
    {
        var store = CreateStore();
        var (endpointId, stored) = await SeedCountScenario(store, "cd");
        var cutoff = CutoffInside(stored.Values);
        var filter = new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly };

        var drained = await DrainEventsByFilter(store, filter, pageSize: 7);
        var count = await store.CountEventsByFilter(filter, cutoff);

        Assert.AreEqual(drained.Count, count.Total, "Total equals the rows a full drain returns.");
        Assert.AreEqual(drained.Count(e => e.UpdatedAt < cutoff), count.UpdatedBefore, "UpdatedBefore equals the drained rows older than the cutoff.");
    }

    [TestMethod]
    public async Task CountEventsByFilter_UpdatedBefore_is_strict_and_exact_within_one_second()
    {
        var store = CreateStore();
        var endpointId = Id("cx-a");
        var cutoff = WholeSecond(DateTime.UtcNow.AddMinutes(-1)).AddMilliseconds(100);
        var second = WholeSecond(cutoff);

        // Around the cutoff, in its second and on both neighbouring seconds. On Cosmos DB,
        // which keeps these values, "…:00Z" sorts after "…:00.1Z", which sorts after "…:00.15Z".
        var seeds = new[]
        {
            cutoff.AddTicks(-1), cutoff, cutoff.AddTicks(1),
            second, second.AddMilliseconds(150), second.AddMilliseconds(999),
            second.AddMilliseconds(-1), second.AddSeconds(-1), second.AddSeconds(1), second.AddSeconds(1).AddMilliseconds(100),
        };
        var stored = new List<DateTime>();
        for (var i = 0; i < seeds.Length; i++)
        {
            var eventId = Id($"cx{i}");
            var ev = FailureEvent(endpointId, eventId, $"s{i}");
            ev.UpdatedAt = seeds[i];
            await store.UploadFailedMessage(eventId, $"s{i}", endpointId, ev);
            stored.Add((await store.GetFailedEvent(endpointId, eventId, $"s{i}"))!.UpdatedAt);
        }

        var filter = new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly };
        var cutoffs = new List<DateTime> { cutoff, cutoff.AddTicks(-1), cutoff.AddTicks(1), second, second.AddSeconds(1) };
        foreach (var value in stored)
        {
            cutoffs.Add(value);
            cutoffs.Add(value.AddTicks(-1));
            cutoffs.Add(value.AddTicks(1));
        }

        foreach (var c in cutoffs.Distinct())
        {
            var count = await store.CountEventsByFilter(filter, c);
            Assert.AreEqual(seeds.Length, count.Total);
            Assert.AreEqual(stored.Count(v => v < c), count.UpdatedBefore, $"Rows strictly before {c:O}.");
        }
    }

    [TestMethod]
    public async Task CountEventsByFilter_with_date_bounds_inside_one_second_is_exact()
    {
        var store = CreateStore();
        var endpointId = Id("cb-a");
        var second = WholeSecond(DateTime.UtcNow.AddMinutes(-1));
        var offsets = new[] { 0, 100, 150, 900 };
        var stored = new List<DateTime>();
        for (var i = 0; i < offsets.Length; i++)
        {
            var eventId = Id($"cb{i}");
            var ev = FailureEvent(endpointId, eventId, $"s{i}");
            ev.UpdatedAt = second.AddMilliseconds(offsets[i]);
            await store.UploadFailedMessage(eventId, $"s{i}", endpointId, ev);
            stored.Add((await store.GetFailedEvent(endpointId, eventId, $"s{i}"))!.UpdatedAt);
            await Task.Delay(20);
        }

        foreach (var from in stored)
        {
            foreach (var to in stored.Where(t => t >= from))
            {
                var filter = new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly, UpdatedAtFrom = from, UpdatedAtTo = to };
                var cutoff = stored[1];
                var count = await store.CountEventsByFilter(filter, cutoff);
                var inside = stored.Where(v => v >= from && v <= to).ToList();
                Assert.AreEqual(inside.Count, count.Total, $"Rows in [{from:O}, {to:O}].");
                Assert.AreEqual(inside.Count(v => v < cutoff), count.UpdatedBefore, $"Rows in [{from:O}, {to:O}] before {cutoff:O}.");
            }
        }
    }

    [TestMethod]
    public async Task CountEventsByFilter_with_no_matching_events_returns_zeros()
    {
        var store = CreateStore();
        var endpointId = Id("ce-a");
        await store.UploadPendingMessage(Id("ce1"), "s1", endpointId, SampleEvent(endpointId, Id("ce1"), "s1"));

        var noFailed = await store.CountEventsByFilter(new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly }, DateTime.UtcNow);
        var noEvents = await store.CountEventsByFilter(new EventFilter { EndPointId = Id("ce-empty"), ResolutionStatus = FailedOnly }, DateTime.UtcNow);

        Assert.AreEqual(0, noFailed.Total);
        Assert.AreEqual(0, noFailed.UpdatedBefore);
        Assert.AreEqual(0, noEvents.Total);
        Assert.AreEqual(0, noEvents.UpdatedBefore);
    }

    [TestMethod]
    public async Task CountEventsByFilter_accepts_the_earliest_and_latest_cutoffs()
    {
        // The Operations skip preview passes the operator's "before" date as the cutoff, and no
        // cutoff when there is none (DateTime.MaxValue). A date in the first second of year 1 is
        // valid input: nothing was updated before it.
        var store = CreateStore();
        var endpointId = Id("cx-a");
        await store.UploadFailedMessage(Id("cx1"), "s1", endpointId, FailureEvent(endpointId, Id("cx1"), "s1"));
        await store.UploadFailedMessage(Id("cx2"), "s2", endpointId, FailureEvent(endpointId, Id("cx2"), "s2"));
        var filter = new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly };

        var earliest = await store.CountEventsByFilter(filter, DateTime.MinValue);
        var inFirstSecond = await store.CountEventsByFilter(filter, new DateTime(1, 1, 1, 0, 0, 0, 500, DateTimeKind.Utc));
        var latest = await store.CountEventsByFilter(filter, DateTime.MaxValue);

        Assert.AreEqual(2, earliest.Total);
        Assert.AreEqual(0, earliest.UpdatedBefore);
        Assert.AreEqual(2, inFirstSecond.Total);
        Assert.AreEqual(0, inFirstSecond.UpdatedBefore);
        Assert.AreEqual(2, latest.Total);
        Assert.AreEqual(2, latest.UpdatedBefore);
    }

    [TestMethod]
    public async Task GetEventsByFilter_and_CountEventsByFilter_exclude_archived_failed_events()
    {
        var store = CreateStore();
        var endpointId = Id("arch-f");
        var activeIds = new List<string>();
        var archivedIds = new List<string>();

        for (var i = 0; i < 5; i++)
        {
            var eventId = Id($"af{i}");
            var sessionId = $"s{i}";
            await store.UploadFailedMessage(eventId, sessionId, endpointId, FailureEvent(endpointId, eventId, sessionId));
            if (i < 2)
                archivedIds.Add(eventId);
            else
                activeIds.Add(eventId);
        }

        for (var i = 0; i < archivedIds.Count; i++)
            await store.ArchiveFailedEvent(archivedIds[i], $"s{i}", endpointId);

        var filter = new EventFilter { EndPointId = endpointId, ResolutionStatus = FailedOnly };
        var drained = await DrainEventsByFilter(store, filter, pageSize: 10);
        var count = await store.CountEventsByFilter(filter, DateTime.UtcNow.AddMinutes(1));

        CollectionAssert.AreEquivalent(activeIds, drained.Select(e => e.EventId).ToList(),
            "Archived Failed rows must be excluded from GetEventsByFilter.");
        Assert.AreEqual(activeIds.Count, count.Total,
            "Archived Failed rows must be excluded from CountEventsByFilter.Total.");
        Assert.AreEqual(activeIds.Count, count.UpdatedBefore,
            "Archived Failed rows must be excluded from CountEventsByFilter.UpdatedBefore.");
    }

    [TestMethod]
    public async Task GetEventsByFilter_and_CountEventsByFilter_include_completed_and_skipped_events()
    {
        var store = CreateStore();
        var endpointId = Id("term-s");
        var completedId = Id("comp-1");
        var skippedId = Id("skip-1");

        await store.UploadCompletedMessage(completedId, "s-comp", endpointId, SampleEvent(endpointId, completedId, "s-comp"));
        await store.UploadSkippedMessage(skippedId, "s-skip", endpointId, SampleEvent(endpointId, skippedId, "s-skip"));

        var terminalFilter = new EventFilter
        {
            EndPointId = endpointId,
            ResolutionStatus = new List<string> { nameof(ResolutionStatus.Completed), nameof(ResolutionStatus.Skipped) },
        };
        var drained = await DrainEventsByFilter(store, terminalFilter, pageSize: 10);
        var count = await store.CountEventsByFilter(terminalFilter, DateTime.UtcNow.AddMinutes(1));

        CollectionAssert.AreEquivalent(
            new[] { completedId, skippedId },
            drained.Select(e => e.EventId).ToList(),
            "Completed and Skipped rows must remain searchable in GetEventsByFilter.");
        Assert.AreEqual(2, count.Total, "Completed and Skipped rows must remain countable in CountEventsByFilter.");
        Assert.AreEqual(2, count.UpdatedBefore);
    }

    // 25 Failed events on one endpoint (sessions "sess-a…"/"sess-b…", types TypeX/TypeY), other
    // statuses on that endpoint, and Failed events on a prefix-sibling endpoint. Returns the
    // stored UpdatedAt of each of the 25 Failed events, keyed by seed index.
    private async Task<(string EndpointId, Dictionary<int, DateTime> Stored)> SeedCountScenario(IMessageTrackingStore store, string tag)
    {
        var endpointId = Id($"{tag}-billing");
        var sibling = endpointId + "V2";
        var stored = new Dictionary<int, DateTime>();
        var start = DateTime.UtcNow.AddMinutes(-30);
        for (var i = 0; i < 25; i++)
        {
            var eventId = Id($"{tag}{i}");
            var session = CountSeedSession(i);
            var ev = FailureEvent(endpointId, eventId, session, eventTypeId: CountSeedType(i));
            ev.UpdatedAt = start.AddSeconds(i);
            await store.UploadFailedMessage(eventId, session, endpointId, ev);
            stored[i] = (await store.GetFailedEvent(endpointId, eventId, session))!.UpdatedAt;
        }

        await store.UploadPendingMessage(Id($"{tag}-p"), "sess-a0", endpointId, SampleEvent(endpointId, Id($"{tag}-p"), "sess-a0"));
        await store.UploadDeferredMessage(Id($"{tag}-d"), "sess-a0", endpointId, SampleEvent(endpointId, Id($"{tag}-d"), "sess-a0"));
        await store.UploadDeadletteredMessage(Id($"{tag}-dl"), "sess-a0", endpointId, SampleEvent(endpointId, Id($"{tag}-dl"), "sess-a0"));
        for (var i = 0; i < 3; i++)
        {
            var eventId = Id($"{tag}-sib{i}");
            await store.UploadFailedMessage(eventId, "sess-a0", sibling, FailureEvent(sibling, eventId, "sess-a0"));
        }

        return (endpointId, stored);
    }

    private static string CountSeedSession(int i) => i % 3 == 0 ? $"sess-b{i}" : $"sess-a{i}";

    private static string CountSeedType(int i) => i % 2 == 0 ? "TypeX" : "TypeY";

    // A cutoff strictly between two stored values, so rows on both sides exist.
    private static DateTime CutoffInside(IEnumerable<DateTime> stored)
    {
        var sorted = stored.OrderBy(v => v).ToList();
        return sorted[10].AddTicks(1);
    }

    private static async Task<List<UnresolvedEvent>> DrainEventsByFilter(IMessageTrackingStore store, EventFilter filter, int pageSize)
    {
        var rows = new List<UnresolvedEvent>();
        string? token = string.Empty;
        var pages = 0;
        do
        {
            var page = await store.GetEventsByFilter(filter, token!, pageSize);
            var events = page.Events.ToList();
            Assert.IsTrue(events.Count <= pageSize, "A page never exceeds the requested size.");
            rows.AddRange(events);
            token = page.ContinuationToken;
            pages++;
            Assert.IsTrue(pages <= 50, "Paging must terminate.");
        }
        while (!string.IsNullOrEmpty(token));

        return rows;
    }
}
