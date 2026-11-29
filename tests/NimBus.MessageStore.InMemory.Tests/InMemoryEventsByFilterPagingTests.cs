#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;

namespace NimBus.MessageStore.InMemory.Tests;

/// <summary>
/// In-memory <see cref="InMemoryMessageStore.GetEventsByFilter"/> pages completely: an offset
/// continuation token, a deterministic order with tie-breakers, and no trailing empty page.
/// The cross-provider drain guarantee lives in the conformance suite.
/// </summary>
[TestClass]
public sealed class InMemoryEventsByFilterPagingTests
{
    private const string EndpointId = "ep-paging";
    private static readonly DateTime Anchor = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task Pages_45_matching_events_as_20_20_5_with_tokens_on_all_but_the_last()
    {
        var store = new InMemoryMessageStore();
        var expected = await SeedFailed(store, 45, sharedTimestamps: true);
        await SeedNoise(store);

        var pages = await Drain(store, pageSize: 20);

        CollectionAssert.AreEqual(new[] { 20, 20, 5 }, pages.Select(p => p.Events.Count()).ToList());
        Assert.IsNotNull(pages[0].ContinuationToken);
        Assert.IsNotNull(pages[1].ContinuationToken);
        Assert.IsNull(pages[2].ContinuationToken, "The last page carries no token.");
        var seen = pages.SelectMany(p => p.Events).Select(e => e.EventId).ToList();
        Assert.AreEqual(seen.Count, seen.Distinct().Count(), "No row appears on two pages.");
        CollectionAssert.AreEquivalent(expected, seen, "Every matching row appears once, even with equal UpdatedAt values.");
    }

    [TestMethod]
    public async Task An_exactly_full_last_page_has_no_token()
    {
        var store = new InMemoryMessageStore();
        var expected = await SeedFailed(store, 40, sharedTimestamps: false);

        var pages = await Drain(store, pageSize: 20);

        Assert.AreEqual(2, pages.Count, "No trailing empty page.");
        Assert.IsNotNull(pages[0].ContinuationToken);
        Assert.IsNull(pages[1].ContinuationToken);
        CollectionAssert.AreEquivalent(expected, pages.SelectMany(p => p.Events).Select(e => e.EventId).ToList());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("not-a-number")]
    [DataRow("-5")]
    [DataRow("0")]
    public async Task A_missing_or_invalid_token_returns_the_first_page(string? token)
    {
        var store = new InMemoryMessageStore();
        await SeedFailed(store, 25, sharedTimestamps: true);
        var first = await store.GetEventsByFilter(Filter(), null!, 20);

        var page = await store.GetEventsByFilter(Filter(), token!, 20);

        CollectionAssert.AreEqual(
            first.Events.Select(e => e.EventId).ToList(),
            page.Events.Select(e => e.EventId).ToList());
        Assert.IsNotNull(page.ContinuationToken);
    }

    [TestMethod]
    public async Task Order_is_UpdatedAt_descending_then_endpoint_then_composite_id_descending()
    {
        var store = new InMemoryMessageStore();
        await SeedFailed(store, 12, sharedTimestamps: true);

        var rows = (await Drain(store, pageSize: 5)).SelectMany(p => p.Events).ToList();
        var again = (await Drain(store, pageSize: 5)).SelectMany(p => p.Events).ToList();

        var ordered = rows
            .OrderByDescending(e => e.UpdatedAt)
            .ThenByDescending(e => e.EndpointId, StringComparer.Ordinal)
            .ThenByDescending(e => $"{e.EventId}_{e.SessionId}", StringComparer.Ordinal)
            .Select(e => e.EventId)
            .ToList();
        CollectionAssert.AreEqual(ordered, rows.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(ordered, again.Select(e => e.EventId).ToList(), "The order is deterministic.");
    }

    [TestMethod]
    public async Task A_single_page_result_keeps_the_same_rows_and_no_token()
    {
        var store = new InMemoryMessageStore();
        var expected = await SeedFailed(store, 7, sharedTimestamps: false);

        var page = await store.GetEventsByFilter(Filter(), null!, 20);

        CollectionAssert.AreEquivalent(expected, page.Events.Select(e => e.EventId).ToList());
        Assert.IsNull(page.ContinuationToken);
    }

    private static EventFilter Filter() => new()
    {
        EndPointId = EndpointId,
        ResolutionStatus = new List<string> { nameof(ResolutionStatus.Failed) },
    };

    private static async Task<List<SearchResponse>> Drain(InMemoryMessageStore store, int pageSize)
    {
        var pages = new List<SearchResponse>();
        string? token = null;
        do
        {
            var page = await store.GetEventsByFilter(Filter(), token!, pageSize);
            pages.Add(page);
            token = page.ContinuationToken;
            Assert.IsTrue(pages.Count <= 100, "Paging must terminate.");
        }
        while (token != null);

        return pages;
    }

    // The in-memory store stamps UpdatedAt on upload and keeps the caller's instance, so the
    // timestamp is set after the upload. With shared timestamps, groups of five rows tie.
    private static async Task<List<string>> SeedFailed(InMemoryMessageStore store, int count, bool sharedTimestamps)
    {
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var eventId = $"ev-{i:D3}";
            var ev = new UnresolvedEvent { EventId = eventId, SessionId = $"s-{i % 3}", EndpointId = EndpointId };
            await store.UploadFailedMessage(eventId, ev.SessionId, EndpointId, ev);
            ev.UpdatedAt = Anchor.AddSeconds(-(sharedTimestamps ? i / 5 : i));
            ids.Add(eventId);
        }

        return ids;
    }

    private static async Task SeedNoise(InMemoryMessageStore store)
    {
        await store.UploadPendingMessage("noise-pending", "s", EndpointId, new UnresolvedEvent { EventId = "noise-pending", SessionId = "s", EndpointId = EndpointId });
        await store.UploadFailedMessage("noise-sibling", "s", EndpointId + "V2", new UnresolvedEvent { EventId = "noise-sibling", SessionId = "s", EndpointId = EndpointId + "V2" });
    }
}
