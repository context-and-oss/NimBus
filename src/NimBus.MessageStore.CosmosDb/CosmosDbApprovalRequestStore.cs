using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.MessageStore;

/// <summary>
/// Cosmos DB implementation of <see cref="IApprovalRequestStore"/>: one document per request
/// (id = request id, partition key <c>/id</c>) in the <c>approvalrequests</c> container. The
/// document's <c>_etag</c> is the version; item TTL expires requests without a purge.
/// </summary>
/// <remarks>
/// <para>
/// A message holds one pending request. Cosmos has no conditional unique key and the adapter no
/// transactional batch, so the rule is kept with a <em>slot</em>: a second document per message,
/// whose id is derived from the endpoint and event, naming the pending request. Creating a request
/// first creates its message's slot, and a create conflict on the slot is the refusal. The slot is
/// deleted when its request leaves Pending. A slot left behind (a crash between the two writes, or
/// a failed delete) heals itself: a slot whose request is not Pending is taken over, with the
/// slot's etag, by the next request for the message.
/// </para>
/// <para>
/// Cosmos compares DateTime strings lexically, so listings read the matching documents and order
/// and bound them in memory; the number of requests is small.
/// </para>
/// </remarks>
internal sealed class CosmosDbApprovalRequestStore : IApprovalRequestStore
{
    private const string SlotIdPrefix = "pending-";
    private const int CreateAttempts = 5;

    /// <summary>
    /// How long a slot whose request cannot be read yet still counts as pending: the time between
    /// a create's two writes.
    /// </summary>
    internal static readonly TimeSpan SlotGrace = TimeSpan.FromMinutes(1);

    private readonly Func<Task<ICosmosContainerAdapter>> _getContainer;
    private readonly TimeProvider _time;

    public CosmosDbApprovalRequestStore(Func<Task<ICosmosContainerAdapter>> getContainer, TimeProvider? time = null)
    {
        _getContainer = getContainer;
        _time = time ?? TimeProvider.System;
    }

    public async Task<ApprovalRequestCreateResult> TryCreateApprovalRequest(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestId);

        var container = await _getContainer();
        var slotId = SlotIdOf(request.EndpointId, request.EventId);
        for (var attempt = 0; attempt < CreateAttempts; attempt++)
        {
            if (await GetApprovalRequest(request.RequestId) is { } same)
                return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.Exists, same);

            var slot = new Slot
            {
                Id = slotId,
                SlotFor = request.RequestId,
                EndpointId = request.EndpointId,
                EventId = request.EventId,
                TenantId = request.TenantId,
                Caller = request.Caller,
                ClientId = request.ClientId,
                CreatedAtUtc = _time.GetUtcNow().UtcDateTime,
                TimeToLiveSeconds = request.TimeToLiveSeconds,
            };

            try
            {
                await container.CreateItemAsync(slot, new PartitionKey(slotId), CancellationToken.None);
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                var held = await ReadSlot(container, slotId);
                if (held is null)
                    continue; // freed meanwhile

                // A slot this request holds already is from an earlier attempt that stopped
                // before its second write; the request is created below.
                if (!string.Equals(held.SlotFor, request.RequestId, StringComparison.Ordinal))
                {
                    var holder = await GetApprovalRequest(held.SlotFor);
                    if (holder is { State: ApprovalRequestState.Pending })
                        return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.PendingExists, holder);

                    // Its request is being written right now: it is pending, by what the slot says.
                    if (holder is null && _time.GetUtcNow().UtcDateTime - AsUtc(held.CreatedAtUtc) < SlotGrace)
                        return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.PendingExists, held.ToPendingRequest());

                    // Left behind by a decided, deleted or never-written request: take it over.
                    try
                    {
                        await container.ReplaceItemAsync(slot, slotId, new PartitionKey(slotId),
                            new ItemRequestOptions { IfMatchEtag = held.ETag });
                    }
                    catch (CosmosException replace) when (replace.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
                    {
                        continue; // another request took it, or it was freed
                    }
                }
            }

            try
            {
                var response = await container.CreateItemAsync(request, new PartitionKey(request.RequestId), CancellationToken.None);
                request.Version = response.ETag;
                return new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.Created, request.Clone());
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                // The same id raced in and holds the slot under the same request id; the next
                // pass returns it.
            }
            catch
            {
                await ReleaseSlot(container, slotId, request.RequestId);
                throw;
            }
        }

        throw new InvalidOperationException($"Approval request '{request.RequestId}' could not be stored: its message's pending request kept changing.");
    }

    public async Task<ApprovalRequest?> GetApprovalRequest(string requestId)
    {
        if (string.IsNullOrEmpty(requestId) || requestId.StartsWith(SlotIdPrefix, StringComparison.Ordinal))
            return null;

        var container = await _getContainer();
        try
        {
            var response = await container.ReadItemAsync<ApprovalRequest>(requestId, new PartitionKey(requestId));
            var request = Normalize(response.Resource);
            request.Version = response.ETag;
            return request;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<bool> TryUpdateApprovalRequest(ApprovalRequest request, string expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(expectedVersion))
            return false;

        var container = await _getContainer();
        try
        {
            var response = await container.ReplaceItemAsync(
                request,
                request.RequestId,
                new PartitionKey(request.RequestId),
                new ItemRequestOptions { IfMatchEtag = expectedVersion });
            request.Version = response.ETag;
        }
        catch (CosmosException e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }

        if (request.State != ApprovalRequestState.Pending)
            await ReleaseSlot(container, SlotIdOf(request.EndpointId, request.EventId), request.RequestId);
        return true;
    }

    public async Task<IReadOnlyList<ApprovalRequest>> ListApprovalRequests(ApprovalRequestQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit <= 0 || query.EndpointIds is { Count: 0 })
            return [];

        // The state and the event narrow the read; the shared predicate decides exactly: it
        // matches endpoint ids without regard to case as the other providers do, and compares
        // times by tick, which a lexical comparison of their text would not.
        var text = "SELECT * FROM c WHERE NOT IS_DEFINED(c.SlotFor)";
        var definition = new QueryDefinition(text);
        if (query.States.Count > 0 || query.EventId is not null)
        {
            if (query.States.Count > 0)
                text += " AND ARRAY_CONTAINS(@states, c.State)";
            if (query.EventId is not null)
                text += " AND c.EventId = @eventId";
            definition = new QueryDefinition(text);
            if (query.States.Count > 0)
                definition = definition.WithParameter("@states", query.States.Select(s => s.ToString()).ToArray());
            if (query.EventId is not null)
                definition = definition.WithParameter("@eventId", query.EventId);
        }

        return (await ReadAllAsync(definition))
            .Where(query.Matches)
            .OrderBy(r => r.CreatedAtUtc)
            .ThenBy(r => r.RequestId, StringComparer.Ordinal)
            .Take(query.Limit)
            .ToList();
    }

    public async Task<bool> DeleteApprovalRequest(string requestId)
    {
        var existing = await GetApprovalRequest(requestId);
        if (existing is null)
            return false;

        var container = await _getContainer();
        try
        {
            await container.DeleteItemAsync<ApprovalRequest>(requestId, new PartitionKey(requestId), CancellationToken.None);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await ReleaseSlot(container, SlotIdOf(existing.EndpointId, existing.EventId), requestId);
        return true;
    }

    public async Task<int> PurgeExpiredApprovalRequests(DateTime nowUtc, int limit)
    {
        if (limit <= 0)
            return 0;

        var query = new QueryDefinition("SELECT * FROM c WHERE NOT IS_DEFINED(c.SlotFor) AND c.PurgeAtUtc < @now")
            .WithParameter("@now", CosmosDateBounds.WidenTo(nowUtc));
        var expired = (await ReadAllAsync(query))
            .Where(r => r.PurgeAtUtc.Ticks < nowUtc.Ticks)
            .OrderBy(r => r.PurgeAtUtc)
            .Take(limit)
            .ToList();

        var deleted = 0;
        foreach (var request in expired)
        {
            if (await DeleteApprovalRequest(request.RequestId))
                deleted++;
        }

        return deleted;
    }

    /// <summary>The id of the slot document of a message: a hash, since an event id may hold characters a Cosmos id may not.</summary>
    internal static string SlotIdOf(string endpointId, string eventId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{endpointId?.ToUpperInvariant()}\n{eventId}"));
        return SlotIdPrefix + Convert.ToHexStringLower(bytes)[..40];
    }

    private static async Task<Slot?> ReadSlot(ICosmosContainerAdapter container, string slotId)
    {
        try
        {
            var response = await container.ReadItemAsync<Slot>(slotId, new PartitionKey(slotId));
            var slot = response.Resource;
            slot.ETag = response.ETag;
            return slot;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // Frees a message's slot when it still names this request. Best-effort: a slot that stays
    // is taken over by the next request, since its request is no longer pending.
    private static async Task ReleaseSlot(ICosmosContainerAdapter container, string slotId, string requestId)
    {
        try
        {
            var slot = await ReadSlot(container, slotId);
            if (slot is null || !string.Equals(slot.SlotFor, requestId, StringComparison.Ordinal))
                return;

            await container.DeleteItemAsync<Slot>(slotId, new PartitionKey(slotId),
                new ItemRequestOptions { IfMatchEtag = slot.ETag }, CancellationToken.None);
        }
        catch (CosmosException)
        {
            // Left for the next request to take over.
        }
    }

    private async Task<List<ApprovalRequest>> ReadAllAsync(QueryDefinition query)
    {
        var container = await _getContainer();
        var results = new List<ApprovalRequest>();
        using var iterator = container.GetItemQueryIterator<JObject>(query);
        while (iterator.HasMoreResults)
        {
            foreach (var document in await iterator.ReadNextAsync())
            {
                // Slots share the container; the query leaves them out, and so does this.
                if (document[nameof(Slot.SlotFor)] is not null)
                    continue;

                var request = document.ToObject<ApprovalRequest>(Serializer);
                if (request is not null)
                    results.Add(Normalize(request));
            }
        }

        return results;
    }

    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
    });

    private static ApprovalRequest Normalize(ApprovalRequest request)
    {
        request.CreatedAtUtc = AsUtc(request.CreatedAtUtc);
        request.UpdatedAtUtc = AsUtc(request.UpdatedAtUtc);
        request.ExpiresAtUtc = AsUtc(request.ExpiresAtUtc);
        request.PurgeAtUtc = AsUtc(request.PurgeAtUtc);
        request.DecidedAtUtc = AsUtc(request.DecidedAtUtc);
        request.LeaseUntilUtc = AsUtc(request.LeaseUntilUtc);
        request.Fields ??= [];
        foreach (var field in request.Fields)
            field.EvidenceReadAtUtc = AsUtc(field.EvidenceReadAtUtc);
        return request;
    }

    private static DateTime? AsUtc(DateTime? value) => value is null ? null : AsUtc(value.Value);

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    /// <summary>The slot document of a message: it names the message's pending request.</summary>
    private sealed class Slot
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        /// <summary>The pending request's id. Its presence tells a slot from a request.</summary>
        public string SlotFor { get; set; } = string.Empty;

        public string EndpointId { get; set; } = string.Empty;

        public string EventId { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string Caller { get; set; } = string.Empty;

        public string? ClientId { get; set; }

        public DateTime CreatedAtUtc { get; set; }

        [JsonProperty("ttl", NullValueHandling = NullValueHandling.Ignore)]
        public int? TimeToLiveSeconds { get; set; }

        [JsonProperty("_etag")]
        public string ETag { get; set; } = string.Empty;

        public bool ShouldSerializeETag() => false;

        // What is known of a pending request whose own document cannot be read yet.
        public ApprovalRequest ToPendingRequest() => new()
        {
            RequestId = SlotFor,
            EndpointId = EndpointId,
            EventId = EventId,
            TenantId = TenantId,
            Caller = Caller,
            ClientId = ClientId,
            State = ApprovalRequestState.Pending,
            CreatedAtUtc = AsUtc(CreatedAtUtc),
            UpdatedAtUtc = AsUtc(CreatedAtUtc),
        };
    }
}
