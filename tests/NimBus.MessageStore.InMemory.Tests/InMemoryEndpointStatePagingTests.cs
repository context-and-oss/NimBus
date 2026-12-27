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
/// In-memory <see cref="InMemoryMessageStore.DownloadEndpointStatePaging"/> pages completely
/// in <see cref="UnresolvedEvent.UpdatedAt"/> descending order with deterministic tie-breaking,
/// advancing by continuation token and ending with <see cref="string.Empty"/> like the SQL store.
/// </summary>
[TestClass]
public sealed class InMemoryEndpointStatePagingTests
{
    private const string EndpointId = "ep-state-paging";
    private static readonly DateTime Anchor = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task Pages_two_pending_events_one_at_a_time_in_order_and_ends_with_empty_token()
    {
        var store = new InMemoryMessageStore();
        var older = new UnresolvedEvent { EventId = "ev-older", SessionId = "s-1", EndpointId = EndpointId };
        var newer = new UnresolvedEvent { EventId = "ev-newer", SessionId = "s-2", EndpointId = EndpointId };
        await store.UploadPendingMessage(older.EventId, older.SessionId, EndpointId, older);
        await store.UploadPendingMessage(newer.EventId, newer.SessionId, EndpointId, newer);
        older.UpdatedAt = Anchor.AddMinutes(-5);
        newer.UpdatedAt = Anchor;

        var page1 = await store.DownloadEndpointStatePaging(EndpointId, pageSize: 1, continuationToken: string.Empty);
        Assert.IsNotNull(page1);
        CollectionAssert.AreEqual(new[] { "ev-newer" }, page1.EnrichedUnresolvedEvents.Select(e => e.EventId).ToList());
        Assert.IsFalse(string.IsNullOrEmpty(page1.ContinuationToken));

        var page2 = await store.DownloadEndpointStatePaging(EndpointId, pageSize: 1, continuationToken: page1.ContinuationToken);
        Assert.IsNotNull(page2);
        CollectionAssert.AreEqual(new[] { "ev-older" }, page2.EnrichedUnresolvedEvents.Select(e => e.EventId).ToList());
        Assert.AreEqual(string.Empty, page2.ContinuationToken);
    }

    [TestMethod]
    public async Task A_single_event_at_page_size_one_ends_immediately_with_empty_token()
    {
        var store = new InMemoryMessageStore();
        var only = new UnresolvedEvent { EventId = "ev-only", SessionId = "s-1", EndpointId = EndpointId };
        await store.UploadPendingMessage(only.EventId, only.SessionId, EndpointId, only);

        var page = await store.DownloadEndpointStatePaging(EndpointId, pageSize: 1, continuationToken: string.Empty);

        Assert.IsNotNull(page);
        CollectionAssert.AreEqual(new[] { "ev-only" }, page.EnrichedUnresolvedEvents.Select(e => e.EventId).ToList());
        Assert.AreEqual(string.Empty, page.ContinuationToken);
    }

    [TestMethod]
    public async Task Drains_multiple_pages_with_shared_timestamps_deterministically()
    {
        var store = new InMemoryMessageStore();
        var expected = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var id = $"ev-{i:D2}";
            var ev = new UnresolvedEvent { EventId = id, SessionId = $"s-{i % 2}", EndpointId = EndpointId };
            await store.UploadPendingMessage(id, ev.SessionId, EndpointId, ev);
            ev.UpdatedAt = Anchor.AddSeconds(-(i / 2));
            expected.Add(id);
        }

        var pages = new List<EndpointState>();
        var token = string.Empty;
        do
        {
            var page = await store.DownloadEndpointStatePaging(EndpointId, pageSize: 2, continuationToken: token);
            Assert.IsNotNull(page);
            pages.Add(page);
            token = page.ContinuationToken;
            Assert.IsTrue(pages.Count <= 10, "Paging must terminate.");
        }
        while (!string.IsNullOrEmpty(token));

        CollectionAssert.AreEqual(new[] { 2, 2, 1 }, pages.Select(p => p.EnrichedUnresolvedEvents.Count()).ToList());
        Assert.AreEqual(string.Empty, pages[^1].ContinuationToken);
        var seen = pages.SelectMany(p => p.EnrichedUnresolvedEvents).ToList();
        CollectionAssert.AreEquivalent(expected, seen.Select(e => e.EventId).ToList());

        var ordered = seen
            .OrderByDescending(e => e.UpdatedAt)
            .ThenByDescending(e => $"{e.EventId}_{e.SessionId}", StringComparer.Ordinal)
            .Select(e => e.EventId)
            .ToList();
        CollectionAssert.AreEqual(ordered, seen.Select(e => e.EventId).ToList());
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
        for (var i = 0; i < 3; i++)
        {
            var ev = new UnresolvedEvent { EventId = $"ev-{i}", SessionId = "s-1", EndpointId = EndpointId };
            await store.UploadPendingMessage(ev.EventId, ev.SessionId, EndpointId, ev);
            ev.UpdatedAt = Anchor.AddSeconds(-i);
        }

        var first = await store.DownloadEndpointStatePaging(EndpointId, pageSize: 2, continuationToken: string.Empty);
        var actual = await store.DownloadEndpointStatePaging(EndpointId, pageSize: 2, continuationToken: token!);

        Assert.IsNotNull(first);
        Assert.IsNotNull(actual);
        CollectionAssert.AreEqual(
            first.EnrichedUnresolvedEvents.Select(e => e.EventId).ToList(),
            actual.EnrichedUnresolvedEvents.Select(e => e.EventId).ToList());
    }
}
