#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;

namespace NimBus.MessageStore.CosmosDb.Tests;

/// <summary>
/// Runs the approval request conformance suite against <see cref="CosmosDbApprovalRequestStore"/>
/// over a container held in memory, so the pending-slot logic is exercised without an emulator.
/// The container enforces what the store relies on: a create conflicts on an existing id, and a
/// replace or delete with an etag fails when the document changed. It ignores query text and
/// returns every document, which the store bounds itself.
/// </summary>
[TestClass]
public sealed class CosmosApprovalRequestStoreInMemoryContainerTests : ApprovalRequestStoreConformanceTests
{
    protected override IApprovalRequestStore CreateStore()
    {
        var container = new JsonDocumentContainer();
        return new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container));
    }
}

/// <summary>What the pending slot does when the two writes of a create are torn apart.</summary>
[TestClass]
public sealed class CosmosApprovalRequestSlotTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    private static ApprovalRequest New(string id, string eventId = "event-1") => new()
    {
        RequestId = id.PadRight(32, '0'),
        EndpointId = "CrmEndpoint",
        EventId = eventId,
        EventTypeId = "CustomerCreated",
        MessageId = "attempt-1",
        TenantId = "tenant",
        Caller = "caller",
        ClientId = "client-" + id,
        IdempotencyKey = Guid.NewGuid().ToString(),
        ContentHash = "hash",
        Summary = "summary",
        Fields = [new ApprovalSuspectField { Path = "$.CountryCode", Reason = "reason" }],
        State = ApprovalRequestState.Pending,
        CreatedAtUtc = T0,
        UpdatedAtUtc = T0,
        ExpiresAtUtc = T0.AddDays(3),
        PurgeAtUtc = T0.AddDays(33),
        TimeToLiveSeconds = 33 * 24 * 3600,
    };

    [TestMethod]
    public async Task A_slot_whose_request_is_not_written_yet_refuses_another_request_and_names_the_first()
    {
        var time = new ManualTime(T0);
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container), time);
        // The first request stops between its two writes: the slot exists, the request does not.
        container.FailNextCreateOf = id => !id.StartsWith("pending-", StringComparison.Ordinal);
        await Assert.ThrowsExactlyAsync<CosmosException>(() => store.TryCreateApprovalRequest(New("a")));
        container.Put(SlotOf("a"));

        var second = await store.TryCreateApprovalRequest(New("b"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.PendingExists, second.Outcome);
        Assert.AreEqual(New("a").RequestId, second.Request.RequestId);
        Assert.AreEqual("client-a", second.Request.ClientId);
        Assert.AreEqual("tenant", second.Request.TenantId);
        Assert.AreEqual("caller", second.Request.Caller);
        Assert.IsNull(await store.GetApprovalRequest(New("b").RequestId));
    }

    [TestMethod]
    public async Task A_slot_left_behind_by_a_request_that_was_never_written_is_taken_over_after_the_grace()
    {
        var time = new ManualTime(T0);
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container), time);
        container.Put(SlotOf("a"));

        time.Advance(CosmosDbApprovalRequestStore.SlotGrace + TimeSpan.FromSeconds(1));
        var second = await store.TryCreateApprovalRequest(New("b"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, second.Outcome);
        Assert.AreEqual(New("b").RequestId, (string?)container.Get(CosmosDbApprovalRequestStore.SlotIdOf("CrmEndpoint", "event-1"))!["SlotFor"]);
    }

    [TestMethod]
    public async Task A_failed_request_write_frees_the_slot_it_took()
    {
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container));
        container.FailNextCreateOf = id => !id.StartsWith("pending-", StringComparison.Ordinal);

        await Assert.ThrowsExactlyAsync<CosmosException>(() => store.TryCreateApprovalRequest(New("a")));

        Assert.IsNull(container.Get(CosmosDbApprovalRequestStore.SlotIdOf("CrmEndpoint", "event-1")));
        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, (await store.TryCreateApprovalRequest(New("b"))).Outcome);
    }

    [TestMethod]
    public async Task A_slot_that_outlived_its_decided_request_is_taken_over()
    {
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container));
        var first = (await store.TryCreateApprovalRequest(New("a"))).Request;
        // The decision's delete of the slot is lost.
        container.FailDeletes = true;
        first.State = ApprovalRequestState.Rejected;
        Assert.IsTrue(await store.TryUpdateApprovalRequest(first, first.Version));
        container.FailDeletes = false;
        Assert.IsNotNull(container.Get(CosmosDbApprovalRequestStore.SlotIdOf("CrmEndpoint", "event-1")));

        var second = await store.TryCreateApprovalRequest(New("b"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, second.Outcome);
    }

    [TestMethod]
    public async Task A_request_whose_own_earlier_attempt_left_the_slot_is_stored()
    {
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container));
        container.Put(SlotOf("a"));

        var retried = await store.TryCreateApprovalRequest(New("a"));

        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, retried.Outcome);
    }

    [TestMethod]
    public async Task Listing_and_purging_never_return_a_slot()
    {
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container));
        await store.TryCreateApprovalRequest(New("a"));

        var listed = await store.ListApprovalRequests(new ApprovalRequestQuery());
        var purged = await store.PurgeExpiredApprovalRequests(T0.AddDays(100), 10);

        Assert.AreEqual(1, listed.Count);
        Assert.AreEqual(1, purged);
        Assert.AreEqual(0, container.Count);
    }

    [TestMethod]
    public async Task A_slot_id_is_not_readable_as_a_request()
    {
        var container = new JsonDocumentContainer();
        var store = new CosmosDbApprovalRequestStore(() => Task.FromResult<ICosmosContainerAdapter>(container));
        await store.TryCreateApprovalRequest(New("a"));

        Assert.IsNull(await store.GetApprovalRequest(CosmosDbApprovalRequestStore.SlotIdOf("CrmEndpoint", "event-1")));
    }

    [TestMethod]
    public void A_slot_id_holds_only_characters_a_document_id_may()
    {
        var id = CosmosDbApprovalRequestStore.SlotIdOf("Crm/Endpoint", "event?#\\/1");

        Assert.IsTrue(id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'), id);
        Assert.AreEqual(id, CosmosDbApprovalRequestStore.SlotIdOf("crm/endpoint", "event?#\\/1"));
        Assert.AreNotEqual(id, CosmosDbApprovalRequestStore.SlotIdOf("Crm/Endpoint", "EVENT?#\\/1"));
    }

    private static JObject SlotOf(string id)
    {
        var request = New(id);
        return new JObject
        {
            ["id"] = CosmosDbApprovalRequestStore.SlotIdOf(request.EndpointId, request.EventId),
            ["SlotFor"] = request.RequestId,
            ["EndpointId"] = request.EndpointId,
            ["EventId"] = request.EventId,
            ["TenantId"] = request.TenantId,
            ["Caller"] = request.Caller,
            ["ClientId"] = request.ClientId,
            ["CreatedAtUtc"] = T0,
        };
    }

    private sealed class ManualTime(DateTime utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(utcNow);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan amount) => _utcNow += amount;
    }
}

/// <summary>
/// A Cosmos container of JSON documents held in memory, keyed by id: create conflicts on an
/// existing id, and replace and delete honour the <c>IfMatchEtag</c> of their request options.
/// Queries return every document.
/// </summary>
internal sealed class JsonDocumentContainer : ICosmosContainerAdapter
{
    private readonly ConcurrentDictionary<string, (JObject Document, string ETag)> _documents = new(StringComparer.Ordinal);

    /// <summary>When set and true for an id, the next create of that id fails once with a 503.</summary>
    public Func<string, bool>? FailNextCreateOf { get; set; }

    /// <summary>When true, every delete fails with a 503.</summary>
    public bool FailDeletes { get; set; }

    public int Count => _documents.Count;

    public JObject? Get(string id) => _documents.TryGetValue(id, out var entry) ? entry.Document : null;

    public void Put(JObject document) => _documents[(string)document["id"]!] = (document, NewETag());

    public FeedIterator<T> GetItemQueryIterator<T>(QueryDefinition queryDefinition)
        => GetItemQueryIterator<T>(queryDefinition, null, null);

    public FeedIterator<T> GetItemQueryIterator<T>(QueryDefinition queryDefinition, string? continuationToken = null, QueryRequestOptions? requestOptions = null)
        => new ConformanceFeedIterator<T>(_documents.Values.Select(entry => entry.Document.DeepClone().ToObject<T>()!).ToList());

    public FeedIterator<T> GetItemQueryIterator<T>(string queryText) => throw new NotSupportedException();

    public FeedIterator<T> GetItemQueryIterator<T>(string queryText, string? continuationToken = null, QueryRequestOptions? requestOptions = null)
        => throw new NotSupportedException();

    public IOrderedQueryable<T> GetItemLinqQueryable<T>(bool allowSynchronousQueryExecution = false, string? continuationToken = null, QueryRequestOptions? requestOptions = null)
        => throw new NotSupportedException();

    public Task<ItemResponse<T>> CreateItemAsync<T>(T item, PartitionKey partitionKey = default)
    {
        var document = JObject.FromObject(item!);
        var id = (string)document["id"]!;
        if (FailNextCreateOf is { } fail && fail(id))
        {
            FailNextCreateOf = null;
            throw Error(HttpStatusCode.ServiceUnavailable);
        }

        var etag = NewETag();
        if (!_documents.TryAdd(id, (document, etag)))
            throw Error(HttpStatusCode.Conflict);
        return Task.FromResult<ItemResponse<T>>(new FakeItemResponse<T>(item, etag));
    }

    public Task<ItemResponse<T>> UpsertItemAsync<T>(T item, PartitionKey partitionKey = default, ItemRequestOptions? requestOptions = null)
        => throw new NotSupportedException();

    public Task<ItemResponse<T>> ReplaceItemAsync<T>(T item, string id, PartitionKey partitionKey, ItemRequestOptions requestOptions)
    {
        if (!_documents.TryGetValue(id, out var current))
            throw Error(HttpStatusCode.NotFound);
        if (requestOptions?.IfMatchEtag is { } expected && !string.Equals(expected, current.ETag, StringComparison.Ordinal))
            throw Error(HttpStatusCode.PreconditionFailed);

        var etag = NewETag();
        if (!_documents.TryUpdate(id, (JObject.FromObject(item!), etag), current))
            throw Error(HttpStatusCode.PreconditionFailed);
        return Task.FromResult<ItemResponse<T>>(new FakeItemResponse<T>(item, etag));
    }

    public Task<ItemResponse<T>> DeleteItemAsync<T>(string id, PartitionKey partitionKey)
        => DeleteItemAsync<T>(id, partitionKey, null!, CancellationToken.None);

    public Task<ItemResponse<T>> DeleteItemAsync<T>(string id, PartitionKey partitionKey, CancellationToken cancellationToken)
        => DeleteItemAsync<T>(id, partitionKey, null!, cancellationToken);

    public Task<ItemResponse<T>> DeleteItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions, CancellationToken cancellationToken)
    {
        if (FailDeletes)
            throw Error(HttpStatusCode.ServiceUnavailable);
        if (!_documents.TryGetValue(id, out var current))
            throw Error(HttpStatusCode.NotFound);
        if (requestOptions?.IfMatchEtag is { } expected && !string.Equals(expected, current.ETag, StringComparison.Ordinal))
            throw Error(HttpStatusCode.PreconditionFailed);
        if (!_documents.TryRemove(new KeyValuePair<string, (JObject, string)>(id, current)))
            throw Error(HttpStatusCode.PreconditionFailed);
        return Task.FromResult<ItemResponse<T>>(new FakeItemResponse<T>(default!, current.ETag));
    }

    public Task<ItemResponse<T>> ReadItemAsync<T>(string id, PartitionKey partitionKey)
    {
        if (!_documents.TryGetValue(id, out var current))
            throw Error(HttpStatusCode.NotFound);
        return Task.FromResult<ItemResponse<T>>(new FakeItemResponse<T>(current.Document.DeepClone().ToObject<T>()!, current.ETag));
    }

    public Task<ItemResponse<T>> ReadItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions requestOptions)
        => ReadItemAsync<T>(id, partitionKey);

    public Task<ItemResponse<T>> PatchItemAsync<T>(string id, PartitionKey partitionKey, IReadOnlyList<PatchOperation> patchOperations)
        => throw new NotSupportedException();

    public Task<ContainerResponse> DeleteContainerAsync() => throw new NotSupportedException();

    public Task<FeedResponse<T>> ReadManyItemsAsync<T>(IReadOnlyList<(string id, PartitionKey partitionKey)> items)
        => throw new NotSupportedException();

    private static string NewETag() => Guid.NewGuid().ToString("N");

    private static CosmosException Error(HttpStatusCode statusCode)
        => new("Simulated Cosmos response.", statusCode, 0, "test-activity", 0);
}
