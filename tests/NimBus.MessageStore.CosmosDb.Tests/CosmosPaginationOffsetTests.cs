#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore.CosmosDb.Tests;

[TestClass]
public sealed class CosmosPaginationOffsetTests
{
    private const string EndpointId = "billing";
    private static readonly DateTime T0 = new(2026, 9, 25, 10, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task GetFailedEventsAcrossEndpoints_does_not_repeat_rows_when_resumed_feed_splits_earlier()
    {
        var rows = new[] { Failure("A", 4), Failure("B", 3), Failure("C", 2), Failure("D", 1) };
        var (store, observedTokens) = CreateStore(
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (rows, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (new[] { rows[0], rows[1] }, "p2"),
                (new[] { rows[2], rows[3] }, null)));

        var page1 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], null, 3);
        Assert.IsFalse(string.IsNullOrEmpty(page1.ContinuationToken));

        var page2 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], page1.ContinuationToken, 3);

        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, page1.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "D" }, page2.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(string.IsNullOrEmpty(page2.ContinuationToken));
        CollectionAssert.AreEqual(new string?[] { null, null }, observedTokens);
    }

    [TestMethod]
    public async Task GetFailedEventsAcrossEndpoints_does_not_repeat_rows_when_resumed_feed_starts_with_empty_page()
    {
        var rows = new[] { Failure("A", 4), Failure("B", 3), Failure("C", 2), Failure("D", 1) };
        var (store, _) = CreateStore(
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (rows, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (Array.Empty<CosmosDbMessageTrackingStore.EventDbo>(), "p2"),
                (rows, null)));

        var page1 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], null, 3);
        var page2 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], page1.ContinuationToken, 3);

        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, page1.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "D" }, page2.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(string.IsNullOrEmpty(page2.ContinuationToken));
    }

    [TestMethod]
    public async Task GetFailedEventsAcrossEndpoints_resumes_again_correctly_after_carrying_skip_across_short_pages()
    {
        var rows = new[] { Failure("A", 5), Failure("B", 4), Failure("C", 3), Failure("D", 2), Failure("E", 1) };
        var (store, observedTokens) = CreateStore(
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (rows, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (new[] { rows[0] }, "p2"),
                (new[] { rows[1], rows[2], rows[3], rows[4] }, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (new[] { rows[1], rows[2], rows[3], rows[4] }, null)));

        var page1 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], null, 2);
        var page2 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], page1.ContinuationToken, 2);
        var page3 = await store.GetFailedEventsAcrossEndpoints(new EventFilter(), [EndpointId], page2.ContinuationToken, 2);

        CollectionAssert.AreEqual(new[] { "A", "B" }, page1.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "C", "D" }, page2.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "E" }, page3.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(string.IsNullOrEmpty(page3.ContinuationToken));
        CollectionAssert.AreEqual(new string?[] { null, null, "p2" }, observedTokens);
    }

    [TestMethod]
    public async Task GetEventsByFilter_does_not_repeat_rows_when_resumed_feed_splits_earlier()
    {
        var rows = new[] { Failure("A", 4), Failure("B", 3), Failure("C", 2), Failure("D", 1) };
        var (store, observedTokens) = CreateStore(
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (rows, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (new[] { rows[0], rows[1] }, "p2"),
                (new[] { rows[2], rows[3] }, null)));

        var filter = new EventFilter { EndPointId = EndpointId };
        var page1 = await store.GetEventsByFilter(filter, string.Empty, 3);
        Assert.IsFalse(string.IsNullOrEmpty(page1.ContinuationToken));

        var page2 = await store.GetEventsByFilter(filter, page1.ContinuationToken, 3);

        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, page1.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "D" }, page2.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(string.IsNullOrEmpty(page2.ContinuationToken));
        CollectionAssert.AreEqual(new string?[] { null, null }, observedTokens);
    }

    [TestMethod]
    public async Task GetEventsByFilter_does_not_repeat_rows_when_resumed_feed_starts_with_empty_page()
    {
        var rows = new[] { Failure("A", 4), Failure("B", 3), Failure("C", 2), Failure("D", 1) };
        var (store, _) = CreateStore(
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (rows, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (Array.Empty<CosmosDbMessageTrackingStore.EventDbo>(), "p2"),
                (rows, null)));

        var filter = new EventFilter { EndPointId = EndpointId };
        var page1 = await store.GetEventsByFilter(filter, string.Empty, 3);
        Assert.IsFalse(string.IsNullOrEmpty(page1.ContinuationToken));
        var page2 = await store.GetEventsByFilter(filter, page1.ContinuationToken!, 3);

        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, page1.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "D" }, page2.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(string.IsNullOrEmpty(page2.ContinuationToken));
    }

    [TestMethod]
    public async Task GetEventsByFilter_resumes_again_correctly_after_carrying_skip_across_short_pages()
    {
        var rows = new[] { Failure("A", 5), Failure("B", 4), Failure("C", 3), Failure("D", 2), Failure("E", 1) };
        var (store, observedTokens) = CreateStore(
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (rows, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (new[] { rows[0] }, "p2"),
                (new[] { rows[1], rows[2], rows[3], rows[4] }, null)),
            new ScriptedFeedIterator<CosmosDbMessageTrackingStore.EventDbo>(
                (new[] { rows[1], rows[2], rows[3], rows[4] }, null)));

        var filter = new EventFilter { EndPointId = EndpointId };
        var page1 = await store.GetEventsByFilter(filter, string.Empty, 2);
        Assert.IsFalse(string.IsNullOrEmpty(page1.ContinuationToken));
        var page2 = await store.GetEventsByFilter(filter, page1.ContinuationToken!, 2);
        Assert.IsFalse(string.IsNullOrEmpty(page2.ContinuationToken));
        var page3 = await store.GetEventsByFilter(filter, page2.ContinuationToken!, 2);

        CollectionAssert.AreEqual(new[] { "A", "B" }, page1.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "C", "D" }, page2.Events.Select(e => e.EventId).ToList());
        CollectionAssert.AreEqual(new[] { "E" }, page3.Events.Select(e => e.EventId).ToList());
        Assert.IsTrue(string.IsNullOrEmpty(page3.ContinuationToken));
        CollectionAssert.AreEqual(new string?[] { null, null, "p2" }, observedTokens);
    }

    private static (CosmosDbMessageTrackingStore Store, List<string?> ObservedTokens) CreateStore(
        params FeedIterator<CosmosDbMessageTrackingStore.EventDbo>[] iterators)
    {
        var observedTokens = new List<string?>();
        var container = new LinqTokenRecordingContainer(observedTokens);
        var queue = new Queue<FeedIterator<CosmosDbMessageTrackingStore.EventDbo>>(iterators);
        var store = new CosmosDbMessageTrackingStore(
            _ => Task.FromResult<ICosmosContainerAdapter>(container),
            () => throw new NotSupportedException(),
            () => throw new NotSupportedException(),
            () => throw new NotSupportedException(),
            logger: null,
            unresolvedTtlSeconds: -1,
            toFeedIterator: _ => queue.Dequeue());
        return (store, observedTokens);
    }

    private static CosmosDbMessageTrackingStore.EventDbo Failure(string id, int secondsOffset) => new()
    {
        Id = $"{id}_s1",
        Status = nameof(ResolutionStatus.Failed),
        SessionId = "s1",
        Event = new UnresolvedEvent
        {
            EventId = id,
            SessionId = "s1",
            EndpointId = EndpointId,
            ResolutionStatus = ResolutionStatus.Failed,
            UpdatedAt = T0.AddSeconds(secondsOffset),
            EnqueuedTimeUtc = T0.AddSeconds(secondsOffset),
        },
    };

    private sealed class LinqTokenRecordingContainer : ICosmosContainerAdapter
    {
        private readonly List<string?> _observedTokens;

        public LinqTokenRecordingContainer(List<string?> observedTokens)
        {
            _observedTokens = observedTokens;
        }

        public IOrderedQueryable<T> GetItemLinqQueryable<T>(
            bool allowSynchronousQueryExecution = false,
            string? continuationToken = null,
            QueryRequestOptions? requestOptions = null)
        {
            _observedTokens.Add(continuationToken);
            return Array.Empty<T>().AsQueryable().OrderBy(_ => 0);
        }

        public FeedIterator<T> GetItemQueryIterator<T>(QueryDefinition queryDefinition) => throw new NotSupportedException();
        public FeedIterator<T> GetItemQueryIterator<T>(QueryDefinition queryDefinition, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();
        public FeedIterator<T> GetItemQueryIterator<T>(string queryText) => throw new NotSupportedException();
        public FeedIterator<T> GetItemQueryIterator<T>(string queryText, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();
        public Task<ItemResponse<T>> CreateItemAsync<T>(T item, PartitionKey partitionKey = default) => throw new NotSupportedException();
        public Task<ItemResponse<T>> UpsertItemAsync<T>(T item, PartitionKey partitionKey = default, ItemRequestOptions? requestOptions = null) => throw new NotSupportedException();
        public Task<ItemResponse<T>> DeleteItemAsync<T>(string id, PartitionKey partitionKey) => throw new NotSupportedException();
        public Task<ItemResponse<T>> ReadItemAsync<T>(string id, PartitionKey partitionKey) => throw new NotSupportedException();
        public Task<ItemResponse<T>> ReadItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions) => throw new NotSupportedException();
        public Task<ContainerResponse> DeleteContainerAsync() => throw new NotSupportedException();
        public Task<FeedResponse<T>> ReadManyItemsAsync<T>(IReadOnlyList<(string id, PartitionKey partitionKey)> items) => throw new NotSupportedException();
        public Task<ItemResponse<T>> PatchItemAsync<T>(string id, PartitionKey partitionKey, IReadOnlyList<PatchOperation> patchOperations) => throw new NotSupportedException();
    }

    private sealed class ScriptedFeedIterator<T> : FeedIterator<T>
    {
        private readonly Queue<(IReadOnlyList<T> Items, string? ContinuationToken)> _pages;

        public ScriptedFeedIterator(params (IReadOnlyList<T> Items, string? ContinuationToken)[] pages)
        {
            _pages = new Queue<(IReadOnlyList<T> Items, string? ContinuationToken)>(pages);
        }

        public override bool HasMoreResults => _pages.Count > 0;

        public override Task<FeedResponse<T>> ReadNextAsync(CancellationToken cancellationToken = default)
        {
            var (items, token) = _pages.Dequeue();
            return Task.FromResult<FeedResponse<T>>(new ScriptedFeedResponse<T>(items, token));
        }
    }

    private sealed class ScriptedFeedResponse<T> : FeedResponse<T>
    {
        private readonly IReadOnlyList<T> _items;
        private readonly string? _continuationToken;

        public ScriptedFeedResponse(IReadOnlyList<T> items, string? continuationToken)
        {
            _items = items;
            _continuationToken = continuationToken;
        }

        public override string ContinuationToken => _continuationToken!;
        public override int Count => _items.Count;
        public override string IndexMetrics => string.Empty;
        public override Headers Headers => new();
        public override IEnumerable<T> Resource => _items;
        public override HttpStatusCode StatusCode => HttpStatusCode.OK;
        public override CosmosDiagnostics Diagnostics => null!;
        public override IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
    }
}
