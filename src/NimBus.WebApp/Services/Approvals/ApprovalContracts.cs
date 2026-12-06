using System;
using System.Collections.Generic;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>A request as a caller sent it over MCP, with who the caller is.</summary>
/// <param name="EndpointId">The endpoint, in the catalog's spelling.</param>
/// <param name="EventId">The message's event id.</param>
/// <param name="MessageId">The failed attempt the caller read.</param>
/// <param name="Fields">The suspect fields.</param>
/// <param name="Summary">The caller's summary.</param>
/// <param name="IdempotencyKey">The caller's key, a GUID in its canonical form.</param>
/// <param name="TenantId">The caller's tenant.</param>
/// <param name="Caller">The caller.</param>
/// <param name="ClientId">The client application.</param>
/// <param name="IsWorkload">Whether the caller is an unattended workload.</param>
/// <param name="RequestedBy">The caller's display name, as audited.</param>
public sealed record ApprovalFiling(
    string EndpointId,
    string EventId,
    string MessageId,
    IReadOnlyList<ApprovalFilingField> Fields,
    string Summary,
    string IdempotencyKey,
    string? TenantId,
    string Caller,
    string? ClientId,
    bool IsWorkload,
    string? RequestedBy);

/// <summary>One suspect field of an <see cref="ApprovalFiling"/>.</summary>
/// <param name="Path">The payload path.</param>
/// <param name="Reason">Why the caller believes it is wrong.</param>
/// <param name="EvidenceValue">The value the caller read from the bound evidence source, if any.</param>
/// <param name="EvidenceReadAtUtc">When the caller read it.</param>
public sealed record ApprovalFilingField(string Path, string Reason, string? EvidenceValue, DateTime? EvidenceReadAtUtc);

/// <summary>What <see cref="ApprovalRequestService.FileAsync"/> did.</summary>
public enum ApprovalFilingOutcome
{
    /// <summary>The request was stored.</summary>
    Filed,

    /// <summary>The caller's key had already filed this same request; it is returned.</summary>
    Replayed,

    /// <summary>Malformed, or the key was used with other content.</summary>
    Invalid,

    /// <summary>No such message on the endpoint.</summary>
    MessageNotFound,

    /// <summary>The message is no longer failed, or has a later attempt.</summary>
    Stale,

    /// <summary>A path is not on the Owner's list, is sensitive or is not one value.</summary>
    PathNotCorrectable,

    /// <summary>Evidence for a path with no evidence source bound to it.</summary>
    EvidenceNotBound,

    /// <summary>The message already has a pending request; it is returned.</summary>
    RequestPending,
}

/// <summary>The result of filing.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Request">The stored request, or the pending one for <see cref="ApprovalFilingOutcome.RequestPending"/>.</param>
/// <param name="Detail">Why, for a refusal.</param>
/// <param name="Path">The path a refusal is about, when it is about one.</param>
public sealed record ApprovalFilingResult(ApprovalFilingOutcome Outcome, ApprovalRequest? Request, string? Detail, string? Path = null)
{
    /// <summary>A refusal that stored nothing.</summary>
    public static ApprovalFilingResult Refused(ApprovalFilingOutcome outcome, string detail, string? path = null)
        => new(outcome, null, detail, path);
}

/// <summary>What a decision did.</summary>
public enum ApprovalDecisionOutcome
{
    /// <summary>The decision was stored (and, for an approval, the resubmit started or owed).</summary>
    Decided,

    /// <summary>No such request.</summary>
    NotFound,

    /// <summary>The request is no longer pending; nothing changed.</summary>
    AlreadyDecided,

    /// <summary>The request's expiry passed; it is now Expired and nothing was sent.</summary>
    Expired,

    /// <summary>The message changed since the request; it is now Stale and nothing was sent.</summary>
    Stale,

    /// <summary>The entered values were refused; the request is still pending.</summary>
    Invalid,
}

/// <summary>The result of a decision.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Request">The request as stored now.</param>
/// <param name="Detail">Why, for <see cref="ApprovalDecisionOutcome.Invalid"/>.</param>
public sealed record ApprovalDecisionResult(ApprovalDecisionOutcome Outcome, ApprovalRequest? Request, string? Detail = null);

/// <summary>A request with what a person deciding it is shown.</summary>
/// <param name="Request">The request.</param>
/// <param name="MessageAvailable">Whether the message is still the failed attempt the request names.</param>
/// <param name="Fields">The suspect fields with the message's values.</param>
public sealed record ApprovalView(ApprovalRequest Request, bool MessageAvailable, IReadOnlyList<ApprovalFieldView> Fields);

/// <summary>One suspect field as shown.</summary>
/// <param name="Field">The field as filed.</param>
/// <param name="CurrentValue">The value in the message now, as text; null when there is none to show.</param>
/// <param name="Kind">The kind of value the field takes.</param>
/// <param name="EnteredValue">The value the approver entered, once approved.</param>
public sealed record ApprovalFieldView(ApprovalSuspectField Field, string? CurrentValue, ApprovalValueKind Kind, string? EnteredValue);
