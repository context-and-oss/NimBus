using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.Core;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Services.Approvals;

/// <content>Carrying out an approved request, once, and what the background task does.</content>
public sealed partial class ApprovalRequestService
{
    /// <summary>
    /// What the background task does in one pass: expires pending requests, marks a pending request
    /// Stale when its message moved on (with <paramref name="checkMessages"/>), and carries out
    /// approved requests whose resubmit is still owed and whose lease ran out.
    /// </summary>
    /// <param name="checkMessages">Whether to look at each pending request's message.</param>
    /// <returns>The number of requests changed.</returns>
    public async Task<int> RunDueAsync(bool checkMessages)
    {
        var now = UtcNow;
        var changed = 0;
        await foreach (var request in EveryAsync(new ApprovalRequestQuery { States = [ApprovalRequestState.Pending] }).ConfigureAwait(false))
        {
            try
            {
                if (request.ExpiresAtUtc <= now)
                {
                    await ExpireAsync(request).ConfigureAwait(false);
                    changed++;
                }
                else if (checkMessages && !await MessageIsCurrentAsync(request).ConfigureAwait(false))
                {
                    await LeavePendingAsync(request, ApprovalRequestState.Stale,
                        "The message changed since the request was filed; nothing was sent.", decidedBy: null).ConfigureAwait(false);
                    changed++;
                }
            }
            catch (Exception ex)
            {
                LogRequestFailed(_logger, ex, request.RequestId);
            }
        }

        if (!_journal.IsAvailable)
            return changed;

        // An operation is repaired to "never sent" only within the journal's lease and grace, so
        // only requests decided lately are looked at. Its command provably never left and the
        // message was restored: the resubmit is owed again, and the next attempt gets its own
        // operation.
        var started = new ApprovalRequestQuery { States = [ApprovalRequestState.Approved], HasOperation = true, DecidedFromUtc = now - RetryWindow };
        await foreach (var request in EveryAsync(started).ConfigureAwait(false))
        {
            try
            {
                var operationId = request.OperationId!;
                if (await _journal.GetAsync(operationId).ConfigureAwait(false) is not { Status: OperatorOperationStatus.NotSent })
                    continue;

                await ChangeAsync(request, r =>
                {
                    if (r.State != ApprovalRequestState.Approved || !string.Equals(r.OperationId, operationId, StringComparison.Ordinal))
                        return false;
                    r.OperationId = null;
                    r.LeaseUntilUtc = null;
                    r.Detail = null;
                    return true;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogRequestFailed(_logger, ex, request.RequestId);
            }
        }

        // Approved, with the resubmit still owed.
        var owed = new ApprovalRequestQuery { States = [ApprovalRequestState.Approved], HasOperation = false };
        await foreach (var request in EveryAsync(owed).ConfigureAwait(false))
        {
            try
            {
                if (request.LeaseUntilUtc is { } lease && lease > now)
                    continue;

                // Taking the lease is conditional: of two instances, one runs it.
                var mine = request.Clone();
                mine.LeaseUntilUtc = now + ExecutionLease;
                mine.UpdatedAtUtc = now;
                if (!await Store.TryUpdateApprovalRequest(mine, request.Version).ConfigureAwait(false))
                    continue;

                await ExecuteAsync(mine).ConfigureAwait(false);
                changed++;
            }
            catch (Exception ex)
            {
                LogExecutionFailed(_logger, ex, request.RequestId);
            }
        }

        return changed;
    }

    /// <summary>
    /// Deletes requests whose message is gone: neither the tracked row nor the
    /// failed attempt's history exists any more, after a purge, an erasure or retention. Also purges
    /// requests past their own retention.
    /// </summary>
    /// <returns>The number of requests deleted.</returns>
    public async Task<int> RemoveOrphansAsync()
    {
        var deleted = await Store.PurgeExpiredApprovalRequests(UtcNow, 500).ConfigureAwait(false);
        await foreach (var request in EveryAsync(new ApprovalRequestQuery()).ConfigureAwait(false))
        {
            try
            {
                if (await MessageExistsAsync(request).ConfigureAwait(false))
                    continue;
                if (await Store.DeleteApprovalRequest(request.RequestId).ConfigureAwait(false))
                    deleted++;
            }
            catch (Exception ex)
            {
                LogRequestFailed(_logger, ex, request.RequestId);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Makes the resubmit an approved request owes, once. The caller holds the request's lease.
    /// Returns the request as stored afterwards.
    /// </summary>
    private async Task<ApprovalRequest> ExecuteAsync(ApprovalRequest request)
    {
        if (request.State != ApprovalRequestState.Approved || request.OperationId is not null)
            return request;
        if (!_journal.IsAvailable)
            return await FinishAsync(request, ApprovalRequestState.Failed, "The operation journal is not available, so the resubmit could not be made.").ConfigureAwait(false);

        var lookup = await _commands.FindCurrentAsync(request.EndpointId, request.EventId).ConfigureAwait(false);
        if (lookup.Target is not { } target || !IsCurrent(target, request.MessageId))
            return await HandleStaleExecutionAsync(request).ConfigureAwait(false);

        var edit = await BuildEditAsync(request, target, request.Values ?? []).ConfigureAwait(false);
        if (edit.IsStale)
            return await HandleStaleExecutionAsync(request).ConfigureAwait(false);
        if (edit.Problem is not null)
            return await FinishAsync(request, ApprovalRequestState.Failed, edit.Problem).ConfigureAwait(false);

        var decidedBy = string.IsNullOrWhiteSpace(request.DecidedBy) ? WorkerAuditor : request.DecidedBy;
        var reason = Bound($"Approval request {request.RequestId}, approved by {decidedBy}.")!;
        var version = target.Version.Encode();

        // One attempt, one operation. An operation the journal says was never sent is left behind
        // and the next attempt gets its own; one that claimed nothing yet is taken over; anything
        // else ran, or is running, and is only recorded.
        OperatorOperation? operation = null;
        for (var attempt = 0; attempt < MaxAttempts && operation is null; attempt++)
        {
            var operationId = OperationIdFor(request.RequestId, attempt);
            var existing = await _journal.GetAsync(operationId).ConfigureAwait(false);
            if (existing is null)
            {
                var created = await _journal.CreateAsync(new OperatorOperation
                {
                    OperationId = operationId,
                    // The tenant and client that asked, so that caller can read the operation's outcome.
                    TenantId = request.TenantId,
                    Caller = request.Caller,
                    ClientId = request.ClientId,
                    // A person decided it: it is no unattended resubmit, and counts against no agent budget.
                    IsWorkload = false,
                    ActorName = decidedBy,
                    IdempotencyKey = request.RequestId,
                    ArgumentsHash = edit.ContentHash!,
                    Action = OperatorOperationAction.ResubmitWithChanges,
                    EndpointId = request.EndpointId,
                    EventId = request.EventId,
                    SessionId = target.Row.SessionId ?? string.Empty,
                    SourceMessageId = request.MessageId,
                    MessageVersion = version,
                    Reason = reason,
                }).ConfigureAwait(false);
                if (created.Created)
                {
                    operation = created.Operation;
                    break;
                }

                existing = created.Operation;
            }

            if (existing.Status == OperatorOperationStatus.Accepted)
            {
                operation = await _journal.ResumeAsync(existing, version).ConfigureAwait(false);
                if (operation is not null)
                    break;
                existing = await _journal.GetAsync(operationId).ConfigureAwait(false) ?? existing;
            }

            if (existing.Status != OperatorOperationStatus.NotSent)
                return await AttachAsync(request, existing).ConfigureAwait(false);
        }

        if (operation is null)
        {
            return await FinishAsync(request, ApprovalRequestState.Failed,
                $"The resubmit was not sent in {MaxAttempts} attempts; the message was restored each time.").ConfigureAwait(false);
        }

        var context = new OperatorCommandContext(OperatorChannel.Approval, reason, request.RequestId, request.ClientId, _journal.Track(operation))
        {
            DecidedBy = decidedBy,
        };
        var auditData = JsonConvert.SerializeObject(new
        {
            channel = context.Channel.ToString(),
            approvalRequestId = request.RequestId,
            approvedBy = decidedBy,
            requestedBy = request.RequestedBy,
            requestedByClientId = request.ClientId,
            requestedByWorkload = request.IsWorkload,
            operationId = operation.OperationId,
            priorStatus = target.Row.ResolutionStatus.ToString(),
            messageId = target.Version.LastMessageId,
            messageVersion = version,
            eventTypeId = edit.EventTypeId,
            contentHash = edit.ContentHash,
            changedPaths = edit.ChangedPaths,
        });

        OperatorCommandResult result;
        try
        {
            result = await _commands.ResubmitWithChangesAsync(target, edit.EventTypeId!, edit.Json!, auditData, context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogExecutionFailed(_logger, ex, request.RequestId);
            var after = await _journal.GetAsync(operation.OperationId).ConfigureAwait(false);
            // Still Accepted: nothing was claimed or sent, and the next pass takes it over.
            return after is null or { Status: OperatorOperationStatus.Accepted }
                ? request
                : await AttachAsync(request, after).ConfigureAwait(false);
        }

        return result.Status switch
        {
            OperatorCommandStatus.Accepted => await AttachAsync(request, OperatorOperationJournal.CurrentOf(context.Journal!)).ConfigureAwait(false),
            OperatorCommandStatus.Stale or OperatorCommandStatus.NotAllowed or OperatorCommandStatus.NotFound =>
                await FinishAsync(request, ApprovalRequestState.Stale, "The message changed after the approval; nothing was sent.").ConfigureAwait(false),
            _ => await FinishAsync(request, ApprovalRequestState.Failed,
                $"The resubmit was not made: {result.Detail ?? result.Status.ToString()}").ConfigureAwait(false),
        };
    }

    // An earlier run may have claimed the row already: then the message did not "change",
    // and its operation says what became of the resubmit.
    private async Task<ApprovalRequest> HandleStaleExecutionAsync(ApprovalRequest request)
    {
        if (await LatestOperationAsync(request.RequestId).ConfigureAwait(false) is { Status: not OperatorOperationStatus.NotSent } ran)
        {
            if (ran.Status != OperatorOperationStatus.Accepted)
                return await AttachAsync(request, ran).ConfigureAwait(false);
            await _journal.RefuseAsync(ran, "The message changed after the approval; nothing was sent.").ConfigureAwait(false);
        }

        return await FinishAsync(request, ApprovalRequestState.Stale, "The message changed after the approval; nothing was sent.").ConfigureAwait(false);
    }

    // The operation of a request's latest attempt, or null when no attempt was made.
    private async Task<OperatorOperation?> LatestOperationAsync(string requestId)
    {
        OperatorOperation? latest = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await _journal.GetAsync(OperationIdFor(requestId, attempt)).ConfigureAwait(false) is not { } operation)
                break;
            latest = operation;
        }

        return latest;
    }

    // Records the operation on the request, or that it never sent anything.
    private Task<ApprovalRequest> AttachAsync(ApprovalRequest request, OperatorOperation operation)
        => operation.Status == OperatorOperationStatus.Refused
            ? FinishAsync(request, ApprovalRequestState.Failed, $"The resubmit was not made: {operation.Detail ?? operation.Status.ToString()}")
            : ChangeAsync(request, r =>
            {
                if (r.State != ApprovalRequestState.Approved || r.OperationId is not null)
                    return false;
                r.OperationId = operation.OperationId;
                r.LeaseUntilUtc = null;
                r.Detail = operation.Status == OperatorOperationStatus.OutcomeUnknown ? Bound(operation.Detail) : null;
                return true;
            });

    private async Task<ApprovalRequest> FinishAsync(ApprovalRequest request, ApprovalRequestState state, string detail)
    {
        var finished = await ChangeAsync(request, r =>
        {
            if (r.State != ApprovalRequestState.Approved || r.OperationId is not null)
                return false;
            r.State = state;
            r.Detail = Bound(detail);
            r.LeaseUntilUtc = null;
            return true;
        }).ConfigureAwait(false);
        if (finished.State == state)
            await AuditDecisionAsync(finished, state.ToString(), WorkerAuditor, changedPaths: null, finished.Detail).ConfigureAwait(false);
        return finished;
    }

    private Task<ApprovalRequest> ExpireAsync(ApprovalRequest request)
        => LeavePendingAsync(request, ApprovalRequestState.Expired, "Nobody decided the request before its expiry; nothing was sent.", decidedBy: null);

    // Pending → Expired or Stale: nobody decided it, so no person is recorded.
    private async Task<ApprovalRequest> LeavePendingAsync(ApprovalRequest request, ApprovalRequestState state, string detail, string? decidedBy)
    {
        var now = UtcNow;
        var left = await ChangeAsync(request, r =>
        {
            if (r.State != ApprovalRequestState.Pending)
                return false;
            r.State = state;
            r.Detail = detail;
            r.DecidedBy = decidedBy;
            r.DecidedAtUtc = now;
            KeepUntil(r, now + Retention, now);
            return true;
        }).ConfigureAwait(false);
        if (left.State == state && string.Equals(left.Detail, detail, StringComparison.Ordinal) && left.DecidedAtUtc == now)
            await AuditDecisionAsync(left, state.ToString(), WorkerAuditor, changedPaths: null, detail).ConfigureAwait(false);
        return left;
    }

    /// <summary>
    /// Applies <paramref name="change"/> with optimistic concurrency, reloading and retrying on a
    /// conflict. <paramref name="change"/> returns false when the reloaded request no longer needs
    /// it; the stored request is then returned unchanged.
    /// </summary>
    private async Task<ApprovalRequest> ChangeAsync(ApprovalRequest request, Func<ApprovalRequest, bool> change)
    {
        var current = request;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var copy = current.Clone();
            if (!change(copy))
                return current;

            copy.UpdatedAtUtc = UtcNow;
            if (await Store.TryUpdateApprovalRequest(copy, current.Version).ConfigureAwait(false))
                return copy;

            current = await Store.GetApprovalRequest(request.RequestId).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Approval request '{request.RequestId}' disappeared while it was being updated.");
        }

        throw new InvalidOperationException($"Approval request '{request.RequestId}' kept changing while it was being updated.");
    }
}
