#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;

namespace NimBus.Testing.Conformance;

// GetFailedEventErrors must return what draining GetFailedEventsAcrossEndpoints returns, row for
// row and in the same order, so every expectation is read back through the paged search.
public abstract partial class MessageTrackingStoreConformanceTests
{
    [TestMethod]
    public async Task GetFailedEventErrors_returns_the_rows_and_order_of_the_paged_search()
    {
        var store = CreateStore();
        var (a, b) = await SeedFailedErrors(store, "ge");

        var rows = await AssertSameAsPagedSearch(store, new EventFilter(), [a, b]);

        CollectionAssert.AreEquivalent(
            new[] { Id("ge1"), Id("ge2"), Id("ge3"), Id("ge4") },
            rows.Select(e => e.EventId).ToList(),
            "Only unresolved failures on the given endpoints.");
    }

    [TestMethod]
    public async Task GetFailedEventErrors_keeps_the_whole_error_text_and_the_dead_letter_fields()
    {
        var store = CreateStore();
        var (a, b) = await SeedFailedErrors(store, "gt");

        var rows = (await store.GetFailedEventErrors(new EventFilter(), [a, b], 50)).Events.ToDictionary(e => e.EventId);

        Assert.AreEqual(LongErrorText, rows[Id("gt1")].MessageContent.ErrorContent?.ErrorText);
        Assert.AreEqual(ResolutionStatus.Failed, rows[Id("gt1")].ResolutionStatus);
        var deadLettered = rows[Id("gt2")];
        Assert.IsNull(deadLettered.MessageContent.ErrorContent?.ErrorText);
        Assert.AreEqual("MaxDeliveryCountExceeded", deadLettered.DeadLetterReason);
        Assert.AreEqual("Message could not be consumed", deadLettered.DeadLetterErrorDescription);
        Assert.AreEqual(ResolutionStatus.DeadLettered, deadLettered.ResolutionStatus);
        Assert.AreEqual("No handler", rows[Id("gt3")].Reason);
        Assert.AreEqual(ResolutionStatus.Unsupported, rows[Id("gt3")].ResolutionStatus);
    }

    [TestMethod]
    public async Task GetFailedEventErrors_honours_the_search_filters()
    {
        var store = CreateStore();
        var (a, b) = await SeedFailedErrors(store, "gf");

        async Task Matches(string because, EventFilter filter, params string[] eventIds)
        {
            var rows = await AssertSameAsPagedSearch(store, filter, [a, b]);
            CollectionAssert.AreEquivalent(eventIds.Select(Id).ToList(), rows.Select(e => e.EventId).ToList(), because);
        }

        await Matches("Error text past its 4,000th character.", new EventFilter { ErrorText = "END OF text" }, "gf1");
        await Matches("Status.", new EventFilter { ResolutionStatus = new List<string> { "DeadLettered", "Completed" } }, "gf2");
        await Matches("No failure status.", new EventFilter { ResolutionStatus = new List<string> { "Completed" } });
        await Matches("Event type.", new EventFilter { EventTypeId = new List<string> { "InvoicePaid" } }, "gf4");
        await Matches("Endpoint.", new EventFilter { EndPointId = b }, "gf3", "gf4");
        await Matches("Last message id prefix.", new EventFilter { LastMessageId = "msg-gf1" }, "gf1");

        var newest = (await store.GetFailedEventErrors(new EventFilter(), [a, b], 1)).Events.Single();
        await Matches("Updated from.", new EventFilter { UpdatedAtFrom = newest.UpdatedAt.AddDays(1) });
        await Matches("Updated to.", new EventFilter { UpdatedAtTo = newest.UpdatedAt.AddDays(-1) });
    }

    [TestMethod]
    public async Task GetFailedEventErrors_returns_the_newest_rows_up_to_the_maximum()
    {
        var store = CreateStore();
        var (a, b) = await SeedFailedErrors(store, "gm");
        var all = await store.GetFailedEventErrors(new EventFilter(), [a, b], 4);
        Assert.HasCount(4, all.Events);
        Assert.IsFalse(all.Truncated, "Exactly the maximum.");

        var newest = await store.GetFailedEventErrors(new EventFilter(), [a, b], 3);

        CollectionAssert.AreEqual(all.Events.Take(3).Select(e => e.EventId).ToList(), newest.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(newest.Truncated);
        Assert.HasCount(4, (await store.GetFailedEventErrors(new EventFilter(), [a, b], int.MaxValue)).Events);
        foreach (var (endpointIds, maxCount) in new[] { (new[] { a, b }, 0), (new[] { a, b }, -1), (Array.Empty<string>(), 50) })
        {
            var none = await store.GetFailedEventErrors(new EventFilter(), endpointIds, maxCount);
            Assert.IsEmpty(none.Events);
            Assert.IsFalse(none.Truncated);
        }
    }

    [TestMethod]
    public async Task GetFailedEventErrors_leaves_out_archived_failures()
    {
        var store = CreateStore();
        var (a, b) = await SeedFailedErrors(store, "ga");
        await store.ArchiveFailedEvent(Id("ga1"), "s1", a);

        var rows = await AssertSameAsPagedSearch(store, new EventFilter(), [a, b]);

        CollectionAssert.DoesNotContain(rows.Select(e => e.EventId).ToList(), Id("ga1"));
    }

    [TestMethod]
    public async Task GetFailedEventErrors_is_not_limited_to_a_page()
    {
        var store = CreateStore();
        var a = Id("gp-a");
        var b = Id("gp-b");
        const int count = PaginationLimits.MaxPageSize + 5;
        foreach (var batch in Enumerable.Range(0, count).Chunk(50))
        {
            await Task.WhenAll(batch.Select(i =>
            {
                var endpointId = i % 10 == 0 ? b : a;
                return store.UploadFailedMessage(Id($"gp{i}"), $"s{i}", endpointId, FailureEvent(endpointId, Id($"gp{i}"), $"s{i}", $"error {i}"));
            }));
        }

        var all = await store.GetFailedEventErrors(new EventFilter(), [a, b], count);
        var newest = await store.GetFailedEventErrors(new EventFilter(), [a, b], count - 1);

        Assert.HasCount(count, all.Events);
        Assert.AreEqual(count, all.Events.Select(e => e.EventId).Distinct().Count(), "Every row once.");
        Assert.IsFalse(all.Truncated);
        Assert.HasCount(count - 1, newest.Events);
        Assert.IsTrue(newest.Truncated);
    }

    private static readonly string LongErrorText = "TimeoutException: \"slow\" \u00e6\u00f8\u00e5\n" + new string('x', 5000) + " end of text";

    // Four unresolved failures on two endpoints, plus rows that must never be returned.
    private async Task<(string A, string B)> SeedFailedErrors(IMessageTrackingStore store, string prefix)
    {
        var a = Id(prefix + "-a");
        var b = Id(prefix + "-b");
        var other = Id(prefix + "-c");

        UnresolvedEvent Failure(string endpointId, int i, string? errorText, string eventTypeId = "OrderPlaced")
        {
            var failure = FailureEvent(endpointId, Id($"{prefix}{i}"), $"s{i}", errorText, eventTypeId, $"msg-{prefix}{i}");
            failure.UpdatedAt = DateTime.UtcNow;
            return failure;
        }

        var failed = Failure(a, 1, LongErrorText);
        failed.MessageContent.ErrorContent!.ExceptionStackTrace = "at Handler.Handle()";
        await store.UploadFailedMessage(failed.EventId, "s1", a, failed);
        await Task.Delay(5);

        var deadLettered = Failure(a, 2, errorText: null);
        deadLettered.DeadLetterReason = "MaxDeliveryCountExceeded";
        deadLettered.DeadLetterErrorDescription = "Message could not be consumed";
        await store.UploadDeadletteredMessage(deadLettered.EventId, "s2", a, deadLettered);
        await Task.Delay(5);

        var unsupported = Failure(b, 3, errorText: null);
        unsupported.Reason = "No handler";
        await store.UploadUnsupportedMessage(unsupported.EventId, "s3", b, unsupported);
        await Task.Delay(5);

        await store.UploadFailedMessage(Id($"{prefix}4"), "s4", b, Failure(b, 4, "SqlException: deadlock victim", "InvoicePaid"));
        await store.UploadCompletedMessage(Id($"{prefix}5"), "s5", a, Failure(a, 5, errorText: null));
        await store.UploadPendingMessage(Id($"{prefix}6"), "s6", a, Failure(a, 6, errorText: null));
        await store.UploadFailedMessage(Id($"{prefix}7"), "s7", other, Failure(other, 7, "not asked for"));
        return (a, b);
    }

    private static async Task<IReadOnlyList<UnresolvedEvent>> AssertSameAsPagedSearch(IMessageTrackingStore store, EventFilter filter, string[] endpointIds)
    {
        var expected = new List<UnresolvedEvent>();
        string? token = null;
        do
        {
            var page = await store.GetFailedEventsAcrossEndpoints(filter, endpointIds, token, 2);
            expected.AddRange(page.Events);
            token = page.ContinuationToken;
        }
        while (!string.IsNullOrEmpty(token));

        var actual = (await store.GetFailedEventErrors(filter, endpointIds, 50)).Events;

        static string Describe(UnresolvedEvent e) => string.Join('|', e.EventId, e.SessionId, e.EndpointId, e.EventTypeId, e.LastMessageId,
            e.ResolutionStatus, e.UpdatedAt.Ticks, e.Reason, e.DeadLetterReason, e.DeadLetterErrorDescription, e.MessageContent?.ErrorContent?.ErrorText);
        CollectionAssert.AreEqual(expected.Select(Describe).ToList(), actual.Select(Describe).ToList());
        return actual;
    }
}
