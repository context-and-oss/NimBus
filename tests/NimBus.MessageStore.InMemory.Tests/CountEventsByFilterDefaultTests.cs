#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;

namespace NimBus.MessageStore.InMemory.Tests;

/// <summary>
/// The default <see cref="IMessageTrackingStore.CountEventsByFilter"/> exists for external
/// providers that only implement <see cref="IMessageTrackingStore.GetEventsByFilter"/>: it drains
/// every page and counts.
/// </summary>
[TestClass]
public sealed class CountEventsByFilterDefaultTests
{
    [TestMethod]
    public async Task Default_CountEventsByFilter_drains_every_page_and_counts()
    {
        var cutoff = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        // 3 pages: 20 + 20 + 5 = 45 rows, 17 of them older than the cutoff (7 + 6 + 4).
        var store = new PagedOnlyStore(new Dictionary<string, SearchResponse>
        {
            [string.Empty] = Page(cutoff, total: 20, older: 7, token: "p2"),
            ["p2"] = Page(cutoff, total: 20, older: 6, token: "p3"),
            ["p3"] = Page(cutoff, total: 5, older: 4, token: null),
        });
        IMessageTrackingStore sut = store;
        var filter = new EventFilter { EndPointId = "ep", ResolutionStatus = new List<string> { "Failed" } };

        var count = await sut.CountEventsByFilter(filter, cutoff);

        Assert.AreEqual(45, count.Total);
        Assert.AreEqual(17, count.UpdatedBefore);
        CollectionAssert.AreEqual(new[] { string.Empty, "p2", "p3" }, store.GetEventsByFilterCalls);
    }

    [TestMethod]
    public async Task Default_CountEventsByFilter_stops_on_an_empty_token()
    {
        var cutoff = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        var store = new PagedOnlyStore(new Dictionary<string, SearchResponse>
        {
            [string.Empty] = Page(cutoff, total: 3, older: 1, token: string.Empty),
        });
        IMessageTrackingStore sut = store;

        var count = await sut.CountEventsByFilter(new EventFilter { EndPointId = "ep" }, cutoff);

        Assert.AreEqual(3, count.Total);
        Assert.AreEqual(1, count.UpdatedBefore);
        Assert.AreEqual(1, store.GetEventsByFilterCalls.Count);
    }

    [TestMethod]
    [DataRow(1200, 1100, DisplayName = "Stops at the maximum, partway through a page")]
    [DataRow(1000, 1100, DisplayName = "Stops when there are no more rows")]
    [DataRow(1100, 1100, DisplayName = "Exactly the maximum")]
    public async Task Default_GetFailedEventErrors_drains_the_paged_failure_search(int rows, int maxCount)
    {
        IMessageTrackingStore sut = new PagedOnlyStore(new Dictionary<string, SearchResponse>());
        for (var i = 0; i < rows; i++)
            await sut.UploadFailedMessage($"e{i}", "s", "ep", new UnresolvedEvent { EventId = $"e{i}", SessionId = "s", EndpointId = "ep" });

        var result = await sut.GetFailedEventErrors(new EventFilter(), ["ep"], maxCount);

        var errors = result.Events;
        Assert.AreEqual(rows > maxCount, result.Truncated);
        Assert.IsFalse((await sut.GetFailedEventErrors(new EventFilter(), ["ep"], -1)).Truncated, "Nothing was asked for.");
        Assert.HasCount(Math.Min(rows, maxCount), errors);
        Assert.AreEqual(errors.Count, errors.Select(e => e.EventId).Distinct().Count());
        CollectionAssert.AreEqual(errors.OrderByDescending(e => e.UpdatedAt).Select(e => e.UpdatedAt).ToList(), errors.Select(e => e.UpdatedAt).ToList());
    }

    private static SearchResponse Page(DateTime cutoff, int total, int older, string? token) => new()
    {
        // The row exactly on the cutoff is not "before" it.
        Events = Enumerable.Range(0, total)
            .Select(i => new UnresolvedEvent
            {
                EventId = Guid.NewGuid().ToString("N"),
                UpdatedAt = i < older ? cutoff.AddTicks(-1 - i) : cutoff.AddTicks(i - older),
            })
            .ToList(),
        ContinuationToken = token,
    };

    /// <summary>
    /// Implements only the members without a default implementation: a scripted multi-page
    /// <see cref="IMessageTrackingStore.GetEventsByFilter"/>, everything else forwarded to an
    /// in-memory store. <see cref="IMessageTrackingStore.CountEventsByFilter"/> is deliberately
    /// not implemented, so the interface default answers it.
    /// </summary>
    private sealed class PagedOnlyStore : IMessageTrackingStore
    {
        private readonly IReadOnlyDictionary<string, SearchResponse> _pages;
        private readonly IMessageTrackingStore _passthrough = new InMemoryMessageStore();

        public PagedOnlyStore(IReadOnlyDictionary<string, SearchResponse> pages) => _pages = pages;

        public List<string> GetEventsByFilterCalls { get; } = new();

        public Task<bool> UploadPendingMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadPendingMessage(eventId, sessionId, endpointId, content);
        public Task<bool> UploadDeferredMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadDeferredMessage(eventId, sessionId, endpointId, content);
        public Task<bool> UploadFailedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadFailedMessage(eventId, sessionId, endpointId, content);
        public Task<bool> UploadDeadletteredMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadDeadletteredMessage(eventId, sessionId, endpointId, content);
        public Task<bool> UploadUnsupportedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadUnsupportedMessage(eventId, sessionId, endpointId, content);
        public Task<bool> UploadSkippedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadSkippedMessage(eventId, sessionId, endpointId, content);
        public Task<bool> UploadCompletedMessage(string eventId, string sessionId, string endpointId, UnresolvedEvent content) => _passthrough.UploadCompletedMessage(eventId, sessionId, endpointId, content);
        public Task<UnresolvedEvent?> GetPendingEvent(string endpointId, string eventId, string sessionId) => _passthrough.GetPendingEvent(endpointId, eventId, sessionId);
        public Task<UnresolvedEvent?> GetPendingHandoffByExternalJobId(string endpointId, string externalJobId, System.Threading.CancellationToken cancellationToken = default) => _passthrough.GetPendingHandoffByExternalJobId(endpointId, externalJobId, cancellationToken);
        public Task<UnresolvedEvent?> GetNextPendingHandoffEvent(string endpointId, IReadOnlyCollection<string>? eventTypeIds) => _passthrough.GetNextPendingHandoffEvent(endpointId, eventTypeIds);
        public Task<UnresolvedEvent?> GetFailedEvent(string endpointId, string eventId, string sessionId) => _passthrough.GetFailedEvent(endpointId, eventId, sessionId);
        public Task<UnresolvedEvent?> GetDeferredEvent(string endpointId, string eventId, string sessionId) => _passthrough.GetDeferredEvent(endpointId, eventId, sessionId);
        public Task<UnresolvedEvent?> GetDeadletteredEvent(string endpointId, string eventId, string sessionId) => _passthrough.GetDeadletteredEvent(endpointId, eventId, sessionId);
        public Task<UnresolvedEvent?> GetUnsupportedEvent(string endpointId, string eventId, string sessionId) => _passthrough.GetUnsupportedEvent(endpointId, eventId, sessionId);
        public Task<UnresolvedEvent?> GetEvent(string endpointId, string eventId) => _passthrough.GetEvent(endpointId, eventId);
        public Task<UnresolvedEvent?> GetEventById(string endpointId, string id) => _passthrough.GetEventById(endpointId, id);
        public Task<List<UnresolvedEvent>> GetEventsByIds(string endpointId, IEnumerable<string> eventIds) => _passthrough.GetEventsByIds(endpointId, eventIds);
        public Task<IEnumerable<UnresolvedEvent>> GetCompletedEventsOnEndpoint(string endpointId) => _passthrough.GetCompletedEventsOnEndpoint(endpointId);
        public Task<SearchResponse> GetEventsByFilter(NimBus.MessageStore.EventFilter filter, string continuationToken, int maxSearchItemsCount)
        {
            GetEventsByFilterCalls.Add(continuationToken);
            return Task.FromResult(_pages[continuationToken ?? string.Empty]);
        }
        public Task<SearchResponse> GetFailedEventsAcrossEndpoints(NimBus.MessageStore.EventFilter filter, IReadOnlyCollection<string> endpointIds, string? continuationToken, int maxItemCount) => _passthrough.GetFailedEventsAcrossEndpoints(filter, endpointIds, continuationToken, maxItemCount);
        public Task<FailedEventHistogram> GetFailedEventHistogram(NimBus.MessageStore.EventFilter filter, IReadOnlyCollection<string> endpointIds, DateTime fromUtc, DateTime toUtc, TimeSpan bucketSize) => _passthrough.GetFailedEventHistogram(filter, endpointIds, fromUtc, toUtc, bucketSize);
        public Task<EndpointStateCount> DownloadEndpointStateCount(string endpointId) => _passthrough.DownloadEndpointStateCount(endpointId);
        public Task<SessionStateCount> DownloadEndpointSessionStateCount(string endpointId, string sessionId) => _passthrough.DownloadEndpointSessionStateCount(endpointId, sessionId);
        public Task<IEnumerable<SessionStateCount>> DownloadEndpointSessionStateCountBatch(string endpointId, IEnumerable<string> sessionIds) => _passthrough.DownloadEndpointSessionStateCountBatch(endpointId, sessionIds);
        public Task<EndpointState?> DownloadEndpointStatePaging(string endpointId, int pageSize, string continuationToken) => _passthrough.DownloadEndpointStatePaging(endpointId, pageSize, continuationToken);
        public Task<BlockedMessageEventPage> GetBlockedEventsOnSession(string endpointId, string sessionId, int skip, int take) => _passthrough.GetBlockedEventsOnSession(endpointId, sessionId, skip, take);
        public Task<IEnumerable<UnresolvedEvent>?> GetPendingEventsOnSession(string endpointId) => _passthrough.GetPendingEventsOnSession(endpointId);
        public Task<IEnumerable<BlockedMessageEvent>> GetInvalidEventsOnSession(string endpointId) => _passthrough.GetInvalidEventsOnSession(endpointId);
        public Task<bool> RemoveMessage(string eventId, string sessionId, string endpointId) => _passthrough.RemoveMessage(eventId, sessionId, endpointId);
        public Task<bool> PurgeMessages(string endpointId, string sessionId) => _passthrough.PurgeMessages(endpointId, sessionId);
        public Task<bool> PurgeMessages(string endpointId) => _passthrough.PurgeMessages(endpointId);
        public Task ArchiveFailedEvent(string eventId, string sessionId, string endpointId) => _passthrough.ArchiveFailedEvent(eventId, sessionId, endpointId);
        public Task<EventErasureResult> EraseEventCopyAsync(EventErasureRequest request, System.Threading.CancellationToken cancellationToken = default) => _passthrough.EraseEventCopyAsync(request, cancellationToken);
        public Task StoreMessage(NimBus.MessageStore.MessageEntity message) => _passthrough.StoreMessage(message);
        public Task<NimBus.MessageStore.MessageEntity?> GetMessage(string eventId, string messageId) => _passthrough.GetMessage(eventId, messageId);
        public Task<IEnumerable<NimBus.MessageStore.MessageEntity>> GetEventHistory(string eventId) => _passthrough.GetEventHistory(eventId);
        public Task<NimBus.MessageStore.MessageEntity?> GetLatestEventRequestMessage(string eventId) => _passthrough.GetLatestEventRequestMessage(eventId);
        public Task<NimBus.MessageStore.MessageEntity?> GetFailedMessage(string eventId, string endpointId) => _passthrough.GetFailedMessage(eventId, endpointId);
        public Task<NimBus.MessageStore.MessageEntity?> GetDeadletteredMessage(string eventId, string endpointId) => _passthrough.GetDeadletteredMessage(eventId, endpointId);
        public Task RemoveStoredMessage(string eventId, string messageId) => _passthrough.RemoveStoredMessage(eventId, messageId);
        public Task<int> PurgeStoredMessages(string endpointId) => _passthrough.PurgeStoredMessages(endpointId);
        public Task<NimBus.MessageStore.MessageSearchResult> SearchMessages(NimBus.MessageStore.MessageFilter filter, string? continuationToken, int maxItemCount) => _passthrough.SearchMessages(filter, continuationToken, maxItemCount);
        public Task StoreMessageAudit(string eventId, NimBus.MessageStore.MessageAuditEntity auditEntity, string? endpointId = null, string? eventTypeId = null) => _passthrough.StoreMessageAudit(eventId, auditEntity, endpointId, eventTypeId);
        public Task<IEnumerable<NimBus.MessageStore.MessageAuditEntity>> GetMessageAudits(string eventId) => _passthrough.GetMessageAudits(eventId);
        public Task<NimBus.MessageStore.AuditSearchResult> SearchAudits(NimBus.MessageStore.AuditFilter filter, string? continuationToken, int maxItemCount) => _passthrough.SearchAudits(filter, continuationToken, maxItemCount);
        public Task<IReadOnlyDictionary<string, int>> GetResubmitCounts(string endpointId, IReadOnlyCollection<string> eventIds) => _passthrough.GetResubmitCounts(endpointId, eventIds);
        public Task SetEventReport(string endpointId, string eventId, bool isReported, string? reportedBy, string? ticketId) => _passthrough.SetEventReport(endpointId, eventId, isReported, reportedBy, ticketId);
        public Task<IReadOnlyDictionary<string, NimBus.MessageStore.States.EventReport>> GetEventReports(string endpointId, IReadOnlyCollection<string> eventIds) => _passthrough.GetEventReports(endpointId, eventIds);
        public Task<string> GetEndpointErrorList(string endpointId) => _passthrough.GetEndpointErrorList(endpointId);
    }
}
