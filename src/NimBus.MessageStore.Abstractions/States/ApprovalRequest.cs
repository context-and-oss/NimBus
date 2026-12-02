using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace NimBus.MessageStore.States;

/// <summary>
/// One approval request (Spec 051 §3): a caller names the fields of a failed message it believes
/// are wrong, a person enters the corrected values and decides, and NimBus resubmits once. The
/// request id is derived from the caller, its client and its idempotency key, so a repeat of the
/// key finds the same request and no other client's key can.
/// </summary>
public sealed class ApprovalRequest
{
    /// <summary>The request id, 32 lowercase hex characters.</summary>
    [JsonProperty("id")]
    public string RequestId { get; set; } = string.Empty;

    /// <summary>The endpoint the failed message belongs to.</summary>
    public string EndpointId { get; set; } = string.Empty;

    /// <summary>The failed message's event id.</summary>
    public string EventId { get; set; } = string.Empty;

    /// <summary>The event's session, when it has one.</summary>
    public string? SessionId { get; set; }

    /// <summary>The event type whose correction settings the request was checked against.</summary>
    public string EventTypeId { get; set; } = string.Empty;

    /// <summary>The failed attempt the caller read: its message id. A later attempt makes the request stale.</summary>
    public string MessageId { get; set; } = string.Empty;

    /// <summary>The caller's tenant (<c>tid</c>), or empty in local development.</summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>The caller (<c>oid</c>, else <c>sub</c>, else the name).</summary>
    public string Caller { get; set; } = string.Empty;

    /// <summary>The client application the caller filed the request through, when known.</summary>
    public string? ClientId { get; set; }

    /// <summary>Whether the caller was an app-only (workload) token.</summary>
    public bool IsWorkload { get; set; }

    /// <summary>The caller's display name, as audited.</summary>
    public string? RequestedBy { get; set; }

    /// <summary>The caller's idempotency key. It belongs to the caller and client above.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>SHA-256 over the request's content; a repeat of the key must match it.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>The caller's summary: scrubbed, plain, untrusted text.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>The fields the caller believes are wrong, with their evidence.</summary>
    public List<ApprovalSuspectField> Fields { get; set; } = new();

    /// <summary>Where the request stands.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public ApprovalRequestState State { get; set; }

    /// <summary>When the request was filed.</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the request last changed.</summary>
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>Until when a person may decide. An undecided request becomes <see cref="ApprovalRequestState.Expired"/>.</summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>Who decided, as audited.</summary>
    public string? DecidedBy { get; set; }

    /// <summary>When the request was decided, or left Pending for another reason.</summary>
    public DateTime? DecidedAtUtc { get; set; }

    /// <summary>The reviewer's note.</summary>
    public string? Note { get; set; }

    /// <summary>The corrected values the approver entered. A field without one is not changed.</summary>
    public List<ApprovalFieldValue>? Values { get; set; }

    /// <summary>The journaled resubmit, once it was started. Null while an approved request's resubmit is still owed.</summary>
    public string? OperationId { get; set; }

    /// <summary>Until when the instance running an approved request's resubmit holds it.</summary>
    public DateTime? LeaseUntilUtc { get; set; }

    /// <summary>Why the request is Stale or Failed, or what happened to its resubmit.</summary>
    public string? Detail { get; set; }

    /// <summary>When the request may be purged.</summary>
    public DateTime PurgeAtUtc { get; set; }

    /// <summary>Item time-to-live in seconds for stores that expire items themselves (Cosmos).</summary>
    [JsonProperty("ttl", NullValueHandling = NullValueHandling.Ignore)]
    public int? TimeToLiveSeconds { get; set; }

    /// <summary>
    /// Opaque concurrency token set by the store on every write. Cosmos fills it from the
    /// document's <c>_etag</c>; it is never written into a document.
    /// </summary>
    [JsonProperty("_etag")]
    public string Version { get; set; } = string.Empty;

    /// <summary>Keeps <see cref="Version"/> out of serialized documents (Newtonsoft conditional serialization).</summary>
    public bool ShouldSerializeVersion() => false;

    /// <summary>A deep copy, so a caller's changes never reach a stored instance by reference.</summary>
    public ApprovalRequest Clone()
    {
        var copy = (ApprovalRequest)MemberwiseClone();
        copy.Fields = Fields.Select(f => f.Clone()).ToList();
        copy.Values = Values?.Select(v => new ApprovalFieldValue { Path = v.Path, Value = v.Value }).ToList();
        return copy;
    }
}

/// <summary>A field a caller believes is wrong (Spec 051 §3.2).</summary>
public sealed class ApprovalSuspectField
{
    /// <summary>The correctable path, in the payload's spelling, for example <c>$.CountryCode</c>.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Why the caller believes it is wrong: scrubbed, plain, untrusted text.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The adapter entity of the evidence source the Owner bound to the path, when evidence was attached.</summary>
    public string? EvidenceEntity { get; set; }

    /// <summary>The field of that record.</summary>
    public string? EvidenceField { get; set; }

    /// <summary>The payload path that holds that record's key.</summary>
    public string? EvidenceRecordPath { get; set; }

    /// <summary>The value the caller says it read from the evidence source. Unverified: never applied by NimBus.</summary>
    public string? EvidenceValue { get; set; }

    /// <summary>When the caller says it read the value.</summary>
    public DateTime? EvidenceReadAtUtc { get; set; }

    /// <summary>A copy.</summary>
    public ApprovalSuspectField Clone() => (ApprovalSuspectField)MemberwiseClone();
}

/// <summary>A corrected value an approver entered for one path.</summary>
public sealed class ApprovalFieldValue
{
    /// <summary>The path, one of the request's suspect fields.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The value as the approver typed it.</summary>
    public string Value { get; set; } = string.Empty;
}

/// <summary>Where an approval request stands (Spec 051 §3.6).</summary>
public enum ApprovalRequestState
{
    /// <summary>Waiting for a person.</summary>
    Pending,

    /// <summary>Approved; the resubmit is owed or was started (see <see cref="ApprovalRequest.OperationId"/>).</summary>
    Approved,

    /// <summary>A person rejected it; nothing was sent.</summary>
    Rejected,

    /// <summary>Nobody decided before the expiry; nothing was sent.</summary>
    Expired,

    /// <summary>The message changed since the request; nothing was sent.</summary>
    Stale,

    /// <summary>Approved, but the resubmit could not be made.</summary>
    Failed,
}

/// <summary>What <see cref="Abstractions.IApprovalRequestStore.TryCreateApprovalRequest"/> did.</summary>
public enum ApprovalRequestCreateOutcome
{
    /// <summary>The request was stored.</summary>
    Created,

    /// <summary>A request with the same id exists; it is returned and nothing was stored.</summary>
    Exists,

    /// <summary>The message already has a pending request; it is returned and nothing was stored.</summary>
    PendingExists,
}

/// <summary>Result of <c>TryCreateApprovalRequest</c>.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Request">The stored request, the existing one, or the message's pending one.</param>
public sealed record ApprovalRequestCreateResult(ApprovalRequestCreateOutcome Outcome, ApprovalRequest Request);

/// <summary>Filter for listing approval requests. Null or empty members do not filter.</summary>
public sealed class ApprovalRequestQuery
{
    /// <summary>Only requests in these states; empty for every state.</summary>
    public IReadOnlyCollection<ApprovalRequestState> States { get; init; } = [];

    /// <summary>Only requests on these endpoints; null for every endpoint. An empty list matches nothing.</summary>
    public IReadOnlyCollection<string>? EndpointIds { get; init; }

    /// <summary>Only requests for this event.</summary>
    public string? EventId { get; init; }

    /// <summary>
    /// Only requests with (true) or without (false) an <see cref="ApprovalRequest.OperationId"/>:
    /// false finds the approved requests whose resubmit is still owed.
    /// </summary>
    public bool? HasOperation { get; init; }

    /// <summary>Only requests decided at or after this time.</summary>
    public DateTime? DecidedFromUtc { get; init; }

    /// <summary>
    /// Only requests after this one in the listing's order: created later, or at the same time
    /// with a request id that compares greater ordinally. Pass the last request of a page, with
    /// <see cref="AfterRequestId"/>, to read the next page.
    /// </summary>
    public DateTime? AfterCreatedAtUtc { get; init; }

    /// <summary>The request id that goes with <see cref="AfterCreatedAtUtc"/>.</summary>
    public string? AfterRequestId { get; init; }

    /// <summary>The most requests to return.</summary>
    public int Limit { get; init; } = 100;

    /// <summary>Whether <paramref name="request"/> matches every member of this query.</summary>
    /// <param name="request">The request to test.</param>
    public bool Matches(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (States.Count == 0 || States.Contains(request.State))
            && (EndpointIds is null || EndpointIds.Contains(request.EndpointId, StringComparer.OrdinalIgnoreCase))
            && (EventId is null || string.Equals(request.EventId, EventId, StringComparison.Ordinal))
            && (HasOperation is null || (request.OperationId is not null) == HasOperation)
            && (DecidedFromUtc is null || (request.DecidedAtUtc is { } decided && decided.Ticks >= DecidedFromUtc.Value.Ticks))
            && (AfterCreatedAtUtc is null
                || request.CreatedAtUtc.Ticks > AfterCreatedAtUtc.Value.Ticks
                || (request.CreatedAtUtc.Ticks == AfterCreatedAtUtc.Value.Ticks
                    && string.CompareOrdinal(request.RequestId, AfterRequestId ?? string.Empty) > 0));
    }
}
