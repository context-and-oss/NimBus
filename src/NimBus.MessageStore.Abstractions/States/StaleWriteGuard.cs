using System;
using System.Collections.Generic;
using System.Linq;
using NimBus.Core.Messages;

namespace NimBus.MessageStore;

/// <summary>
/// Store-side rule that stops a late copy of a message (auto-forward lag, a
/// <c>ScheduleRedelivery</c> copy, a dead-letter replay, a double deferred drain) from
/// reopening or downgrading an audit row that already holds a later outcome.
///
/// <para>Applied by every provider <em>inside</em> its guarded status writes, atomically
/// against the row it is about to replace, and pinned for all providers by
/// <c>MessageTrackingStoreConformanceTests</c>.</para>
///
/// <para>Terminal responses are guarded by identity: each row remembers the
/// <c>MessageId</c>s of the terminal responses applied to it (the latest
/// <see cref="MaxRecordedTerminalResponses"/>), and a copy of one of them is refused. A late copy
/// of an older attempt's <c>ErrorResponse</c> therefore cannot overwrite the outcome of a newer
/// attempt. The rule, its limits and the alternatives rejected are described in
/// <c>docs/storage-providers.md</c> and ADR-019 (<c>docs/adr/019-terminal-response-stale-write-guard.md</c>).</para>
///
/// <para><strong>Maintenance:</strong> any future <see cref="MessageType"/> that the Resolver
/// projects as <see cref="ResolutionStatus.Pending"/> or <see cref="ResolutionStatus.Deferred"/>
/// must be classified here — as a request-stage write, a control request, or a handoff park —
/// otherwise it silently falls through as unguarded and can overwrite a settled row.</para>
/// </summary>
public static class StaleWriteGuard
{
    /// <summary>True for statuses that settle a row: a later non-terminal write is suspect.</summary>
    public static bool IsTerminal(ResolutionStatus s) =>
        s is ResolutionStatus.Completed or ResolutionStatus.Skipped or ResolutionStatus.Failed
          or ResolutionStatus.DeadLettered or ResolutionStatus.Unsupported;

    /// <summary>
    /// True for the message types that represent the request stage of an event's life.
    /// <see cref="MessageType.Unknown"/> is included deliberately (lenient): CLI and test seeds
    /// write rows without a message type and must stay refreshable.
    /// </summary>
    public static bool IsRequestStage(MessageType t) =>
        t is MessageType.EventRequest or MessageType.DeferralResponse or MessageType.Unknown;

    /// <summary>
    /// True for operator or manager intent — the message types that may reopen a settled row,
    /// except <see cref="MessageType.HandoffFailedRequest"/>, which only applies to an unsettled one.
    /// </summary>
    public static bool IsControlRequest(MessageType t) =>
        t is MessageType.ResubmissionRequest or MessageType.SkipRequest or MessageType.RetryRequest
          or MessageType.ContinuationRequest or MessageType.HandoffCompletedRequest
          or MessageType.HandoffFailedRequest;

    /// <summary>
    /// True when a non-terminal write is subject to the status rules below. Terminal writes and
    /// unguarded message types are exempt from them. Terminal writes are guarded only by
    /// identity (<see cref="IsTerminalResponse"/>), for a duplicate skip by its reason
    /// (<see cref="IsDuplicateSkip"/>), and for an automatic retry resolution over a
    /// non-duplicate <see cref="ResolutionStatus.Skipped"/> row.
    /// </summary>
    public static bool IsGuarded(ResolutionStatus incomingStatus, MessageType incomingType) =>
        !IsTerminal(incomingStatus)
        && (incomingType is MessageType.EventRequest or MessageType.DeferralResponse
                or MessageType.PendingHandoffResponse
            || IsControlRequest(incomingType));

    /// <summary>
    /// How many applied terminal-response ids a row remembers, most recent last. An older id is
    /// forgotten, so a copy of it would be applied again.
    /// </summary>
    public const int MaxRecordedTerminalResponses = 32;

    /// <summary>
    /// True for a terminal response the rule tracks by identity: a write that leaves the row
    /// terminal, made by an <see cref="MessageType.ErrorResponse"/>,
    /// <see cref="MessageType.ResolutionResponse"/>, <see cref="MessageType.SkipResponse"/> or
    /// <see cref="MessageType.UnsupportedResponse"/> with a non-empty
    /// <see cref="UnresolvedEvent.LastMessageId"/>.
    /// </summary>
    public static bool IsTerminalResponse(ResolutionStatus incomingStatus, UnresolvedEvent incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        return IsTerminal(incomingStatus)
            && incoming.MessageType is MessageType.ErrorResponse or MessageType.ResolutionResponse
                or MessageType.SkipResponse or MessageType.UnsupportedResponse
            && !string.IsNullOrEmpty(incoming.LastMessageId);
    }

    /// <summary>
    /// The applied terminal-response ids a row keeps after <paramref name="incoming"/> is applied:
    /// <paramref name="applied"/> with the incoming id appended when it is a terminal response,
    /// trimmed to the latest <see cref="MaxRecordedTerminalResponses"/>. Any other write keeps the
    /// list unchanged.
    /// </summary>
    /// <param name="incomingStatus">The status the write leaves on the row.</param>
    /// <param name="incoming">The projection being applied.</param>
    /// <param name="applied">The ids the row holds today; <c>null</c> when none.</param>
    public static IReadOnlyList<string>? RecordTerminalResponse(
        ResolutionStatus incomingStatus, UnresolvedEvent incoming, IReadOnlyList<string>? applied)
    {
        if (!IsTerminalResponse(incomingStatus, incoming))
        {
            return applied;
        }

        var list = (applied ?? Array.Empty<string>()).Append(incoming.LastMessageId!).ToList();
        return list.Count > MaxRecordedTerminalResponses
            ? list.GetRange(list.Count - MaxRecordedTerminalResponses, MaxRecordedTerminalResponses)
            : list;
    }

    /// <summary>
    /// True for the SkipResponse an endpoint's inbox sends for a delivery it already processed
    /// (reason <see cref="NimBus.Core.Inbox.InboxMiddleware.DuplicateReason"/>). Unlike an
    /// operator's skip it records no decision of its own, so it must not rewrite a settled row:
    /// a deferred replay redelivered after its handler and inbox record committed would otherwise
    /// turn the replay's Completed outcome into Skipped, and a late duplicate
    /// would replace an operator's skip, or a Failed row whose successful retry is still being
    /// recorded. It still lands on a row that isn't settled unless its message id has already
    /// been applied (an already-applied terminal response id is refused even on a non-settled
    /// row such as Pending). Providers read the current row when evaluating it.
    /// </summary>
    public static bool IsDuplicateSkip(UnresolvedEvent incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        return incoming.MessageType == MessageType.SkipResponse
            && string.Equals(incoming.Reason, NimBus.Core.Inbox.InboxMiddleware.DuplicateReason, StringComparison.Ordinal);
    }

    /// <summary>
    /// True for a <see cref="MessageType.ResolutionResponse"/> produced by an automatic retry:
    /// positive <see cref="UnresolvedEvent.RetryCount"/> and
    /// <see cref="UnresolvedEvent.OriginatingFrom"/> equal to <see cref="Constants.RetryId"/>
    /// (stamped by the endpoint's <c>retry</c> subscription rule and echoed by
    /// <c>ResponseService</c>). When either signal is absent or differs, the response is not
    /// classified as an automatic retry and keeps its existing behavior.
    /// </summary>
    private static bool IsAutomaticRetryResolution(ResolutionStatus incomingStatus, UnresolvedEvent incoming) =>
        incomingStatus == ResolutionStatus.Completed
        && incoming.MessageType == MessageType.ResolutionResponse
        && incoming.RetryCount > 0
        && string.Equals(incoming.OriginatingFrom, Constants.RetryId, StringComparison.Ordinal);

    /// <summary>
    /// True when the incoming write may replace <paramref name="current"/>.
    /// </summary>
    /// <param name="incomingStatus">The status the write would leave on the row.</param>
    /// <param name="incoming">The projection the caller wants to store.</param>
    /// <param name="current">The row as it exists today; <c>null</c> when absent.</param>
    public static bool Allows(ResolutionStatus incomingStatus, UnresolvedEvent incoming, UnresolvedEvent? current) =>
        Allows(incomingStatus, incoming, current, appliedTerminalMessageIds: null);

    /// <summary>
    /// True when the incoming write may replace <paramref name="current"/>, given the terminal
    /// responses already applied to it. A terminal response (<see cref="IsTerminalResponse"/>)
    /// whose id is in <paramref name="appliedTerminalMessageIds"/> is refused: the row has already
    /// recorded this outcome, and a later attempt may have replaced it since.
    /// </summary>
    /// <param name="incomingStatus">The status the write would leave on the row.</param>
    /// <param name="incoming">The projection the caller wants to store.</param>
    /// <param name="current">The row as it exists today; <c>null</c> when absent.</param>
    /// <param name="appliedTerminalMessageIds">The terminal-response ids the row has applied
    /// (<see cref="RecordTerminalResponse"/>); <c>null</c> when none.</param>
    public static bool Allows(ResolutionStatus incomingStatus, UnresolvedEvent incoming, UnresolvedEvent? current,
        IReadOnlyCollection<string>? appliedTerminalMessageIds)
    {
        ArgumentNullException.ThrowIfNull(incoming);

        if (current is not null
            && appliedTerminalMessageIds is { Count: > 0 }
            && IsTerminalResponse(incomingStatus, incoming)
            && appliedTerminalMessageIds.Contains(incoming.LastMessageId!, StringComparer.Ordinal))
        {
            return false;
        }

        if (current is not null && IsDuplicateSkip(incoming))
        {
            return !IsTerminal(current.ResolutionStatus);
        }

        // A scheduled RetryRequest arriving after an operator skipped (or discarded) the event
        // still emits a ResolutionResponse from the session-not-blocked catch path. That
        // automatic retry resolution must not turn a non-duplicate Skipped row into Completed.
        // DuplicateDetected skips remain replaceable, as do all other statuses (including
        // DeadLettered, where a redelivered retry can genuinely succeed after a failed broker
        // dead-letter settlement) and operator resubmissions (RetryCount = 0, OriginatingFrom = Manager).
        if (current is not null
            && IsAutomaticRetryResolution(incomingStatus, incoming)
            && current.ResolutionStatus == ResolutionStatus.Skipped
            && !IsDuplicateSkip(current))
        {
            return false;
        }

        if (current is null || !IsGuarded(incomingStatus, incoming.MessageType))
        {
            return true;
        }

        // Ancestor check: responses stamp ParentMessageId with the message they answer, so a row
        // naming this message as its parent already holds this message's outcome. Original
        // requests arrive with ParentMessageId = "self", so first writes are unaffected.
        if (!string.IsNullOrEmpty(current.ParentMessageId)
            && !string.IsNullOrEmpty(incoming.LastMessageId)
            && string.Equals(current.ParentMessageId, incoming.LastMessageId, StringComparison.Ordinal))
        {
            return false;
        }

        return incoming.MessageType switch
        {
            // A request copy may refresh its own projection or a deferral of itself; it may never
            // replace a row written by a control request, a handoff park or a terminal response.
            MessageType.EventRequest or MessageType.DeferralResponse =>
                !IsTerminal(current.ResolutionStatus) && IsRequestStage(current.MessageType),

            // Failed / DeadLettered / Unsupported must stay open: a policy retry parks a handoff
            // straight from a Failed row, and a resubmission's park can overtake the
            // resubmission's own throttled Pending write.
            MessageType.PendingHandoffResponse =>
                current.ResolutionStatus is not (ResolutionStatus.Completed or ResolutionStatus.Skipped),

            // The endpoint answers a failed handoff only while that event blocks its session. A late
            // one gets no answer, so a settled row it reopened would stay Pending. A valid failure
            // still lands: its ErrorResponse is a terminal write.
            MessageType.HandoffFailedRequest =>
                incomingStatus != ResolutionStatus.Pending || !IsTerminal(current.ResolutionStatus),

            // Other control requests: operator intent stays unconditional past the ancestor check.
            _ => true,
        };
    }
}
