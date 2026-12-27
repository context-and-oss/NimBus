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

/// <content>Deciding a pending request: one conditional update from Pending.</content>
public sealed partial class ApprovalRequestService
{
    /// <summary>
    /// Approves a pending request with the values a person entered, and carries it out. The caller
    /// has checked that the person may resubmit with changes on the request's endpoint.
    /// </summary>
    /// <param name="requestId">The request.</param>
    /// <param name="values">The entered values by path. An empty value is a field left alone.</param>
    /// <param name="note">The reviewer's note.</param>
    /// <param name="decidedBy">The person, as audited.</param>
    public async Task<ApprovalDecisionResult> ApproveAsync(string requestId, IReadOnlyList<ApprovalFieldValue>? values, string? note, string decidedBy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decidedBy);
        var request = await Store.GetApprovalRequest(requestId).ConfigureAwait(false);
        if (request is null)
            return new ApprovalDecisionResult(ApprovalDecisionOutcome.NotFound, null);
        if (await NotDecidableAsync(request).ConfigureAwait(false) is { } refused)
            return refused;

        var entered = new List<ApprovalFieldValue>();
        foreach (var value in values ?? [])
        {
            var text = value?.Value?.Trim() ?? string.Empty;
            if (text.Length == 0)
                continue; // a field whose input is left empty is not changed

            var field = request.Fields.FirstOrDefault(f => string.Equals(f.Path, value!.Path?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (field is null)
                return Invalid(request, $"'{value!.Path}' is not a field of this request.");
            if (entered.Exists(e => string.Equals(e.Path, field.Path, StringComparison.Ordinal)))
                return Invalid(request, $"'{field.Path}' has more than one value.");
            if (text.Length > ApprovalText.MaxValueLength)
                return Invalid(request, $"The value for '{field.Path}' is longer than {ApprovalText.MaxValueLength} characters.");
            entered.Add(new ApprovalFieldValue { Path = field.Path, Value = text });
        }

        if (entered.Count == 0)
            return Invalid(request, "Enter a corrected value for at least one field, or reject the request.");

        var lookup = await _commands.FindCurrentAsync(request.EndpointId, request.EventId).ConfigureAwait(false);
        if (lookup.Target is not { } target || !IsCurrent(target, request.MessageId))
        {
            var stale = await LeavePendingAsync(request, ApprovalRequestState.Stale,
                "The message changed since the request was filed; nothing was sent.", decidedBy: null).ConfigureAwait(false);
            return new ApprovalDecisionResult(
                stale.State == ApprovalRequestState.Stale ? ApprovalDecisionOutcome.Stale : ApprovalDecisionOutcome.AlreadyDecided, stale);
        }

        // Checked before the decision is stored, so a value the field cannot take is the person's to fix.
        var edit = await BuildEditAsync(request, target, entered, guardIncompleteHistory: true).ConfigureAwait(false);
        if (edit.IsStale)
        {
            var stale = await LeavePendingAsync(request, ApprovalRequestState.Stale,
                "The message changed since the request was filed; nothing was sent.", decidedBy: null).ConfigureAwait(false);
            return new ApprovalDecisionResult(
                stale.State == ApprovalRequestState.Stale ? ApprovalDecisionOutcome.Stale : ApprovalDecisionOutcome.AlreadyDecided, stale);
        }
        if (edit.Problem is not null)
            return Invalid(request, edit.Problem);

        var now = UtcNow;
        var approved = request.Clone();
        approved.State = ApprovalRequestState.Approved;
        approved.DecidedBy = decidedBy;
        approved.DecidedAtUtc = now;
        approved.Note = ApprovalText.Note(note);
        approved.Values = entered;
        // The same update records that the resubmit is owed, and that this request is making it.
        approved.LeaseUntilUtc = now + ExecutionLease;
        approved.UpdatedAtUtc = now;
        KeepUntil(approved, now + Retention, now);
        if (!await Store.TryUpdateApprovalRequest(approved, request.Version).ConfigureAwait(false))
        {
            var current = await Store.GetApprovalRequest(requestId).ConfigureAwait(false);
            return new ApprovalDecisionResult(
                current is null ? ApprovalDecisionOutcome.NotFound : ApprovalDecisionOutcome.AlreadyDecided, current);
        }

        await AuditDecisionAsync(approved, "Approved", decidedBy, edit.ChangedPaths).ConfigureAwait(false);

        try
        {
            approved = await ExecuteAsync(approved).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The decision stands and the resubmit is owed: the background task makes it.
            LogExecutionFailed(_logger, ex, approved.RequestId);
            approved = await Store.GetApprovalRequest(requestId).ConfigureAwait(false) ?? approved;
        }

        return new ApprovalDecisionResult(ApprovalDecisionOutcome.Decided, approved);
    }

    /// <summary>Rejects a pending request. Nothing is sent.</summary>
    /// <param name="requestId">The request.</param>
    /// <param name="note">The reviewer's note, returned to the caller.</param>
    /// <param name="decidedBy">The person, as audited.</param>
    public async Task<ApprovalDecisionResult> RejectAsync(string requestId, string? note, string decidedBy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decidedBy);
        var request = await Store.GetApprovalRequest(requestId).ConfigureAwait(false);
        if (request is null)
            return new ApprovalDecisionResult(ApprovalDecisionOutcome.NotFound, null);
        if (await NotDecidableAsync(request).ConfigureAwait(false) is { } refused)
            return refused;

        var now = UtcNow;
        var rejected = request.Clone();
        rejected.State = ApprovalRequestState.Rejected;
        rejected.DecidedBy = decidedBy;
        rejected.DecidedAtUtc = now;
        rejected.Note = ApprovalText.Note(note);
        rejected.UpdatedAtUtc = now;
        KeepUntil(rejected, now + Retention, now);
        if (!await Store.TryUpdateApprovalRequest(rejected, request.Version).ConfigureAwait(false))
        {
            var current = await Store.GetApprovalRequest(requestId).ConfigureAwait(false);
            return new ApprovalDecisionResult(
                current is null ? ApprovalDecisionOutcome.NotFound : ApprovalDecisionOutcome.AlreadyDecided, current);
        }

        await AuditDecisionAsync(rejected, "Rejected", decidedBy, changedPaths: null).ConfigureAwait(false);
        return new ApprovalDecisionResult(ApprovalDecisionOutcome.Decided, rejected);
    }

    private async Task<ApprovalDecisionResult?> NotDecidableAsync(ApprovalRequest request)
    {
        if (request.State != ApprovalRequestState.Pending)
        {
            // Nobody decided an expired or a stale request: say what it is, not that it is decided.
            return new ApprovalDecisionResult(request.State switch
            {
                ApprovalRequestState.Expired => ApprovalDecisionOutcome.Expired,
                ApprovalRequestState.Stale => ApprovalDecisionOutcome.Stale,
                _ => ApprovalDecisionOutcome.AlreadyDecided,
            }, request);
        }

        if (request.ExpiresAtUtc > UtcNow)
            return null;

        var expired = await ExpireAsync(request).ConfigureAwait(false);
        return new ApprovalDecisionResult(
            expired.State == ApprovalRequestState.Expired ? ApprovalDecisionOutcome.Expired : ApprovalDecisionOutcome.AlreadyDecided, expired);
    }

    private static ApprovalDecisionResult Invalid(ApprovalRequest request, string detail)
        => new(ApprovalDecisionOutcome.Invalid, request, detail);
}
