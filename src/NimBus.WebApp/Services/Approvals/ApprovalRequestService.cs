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
using NimBus.Shared;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>
/// Approval requests: a caller names the fields of a failed message it believes are
/// wrong, a person enters the corrected values and decides, and NimBus resubmits once.
/// <list type="bullet">
/// <item>Filing checks the message, the endpoint Owner's correction settings and the caller's free
/// text, and leaves "one pending request per message" and "the same key again" to the store.</item>
/// <item>The decision is one conditional update from Pending that also records the entered values
/// and that the resubmit is owed.</item>
/// <item>The resubmit is one journaled resubmit-with-changes whose operation id is derived from the
/// request id, so it is made once. It runs in the approver's request, or from
/// <see cref="ApprovalRequestWorker"/> when that request stopped.</item>
/// </list>
/// Callers check access first: the MCP tool for filing, the REST API for deciding.
/// </summary>
public sealed partial class ApprovalRequestService
{
    /// <summary>How long a request is kept after its expiry or decision: the operation journal's retention.</summary>
    public static readonly TimeSpan Retention = OperatorOperationJournal.Retention;

    /// <summary>How long the instance running an approved request's resubmit holds it.</summary>
    public static readonly TimeSpan ExecutionLease = OperatorOperationJournal.RequestLease;

    /// <summary>
    /// How long after its decision an approved request's operation is still looked at for a
    /// "never sent" repair: past the journal's lease and publish grace.
    /// </summary>
    public static readonly TimeSpan RetryWindow = OperatorOperationJournal.PublishGrace + TimeSpan.FromHours(1);

    /// <summary>Most suspect fields one request may name.</summary>
    public const int MaxFields = 20;

    /// <summary>The auditor recorded for what the background task does.</summary>
    public const string WorkerAuditor = "NimBus approvals";

    private readonly IApprovalRequestStore? _requests;
    private readonly IMessageTrackingStore _messages;
    private readonly IEndpointMetadataStore _metadata;
    private readonly IOperatorCommands _commands;
    private readonly OperatorOperationJournal _journal;
    private readonly IPlatform _platform;
    private readonly IEventJsonMasker _masker;
    private readonly IAuditLogService _audit;
    private readonly IHttpContextAccessor _http;
    private readonly IApprovalNotifier _notifier;
    private readonly TimeProvider _time;
    private readonly ILogger<ApprovalRequestService> _logger;

    /// <summary>Creates the service; <paramref name="requests"/> is the optional store (ADR-018).</summary>
    public ApprovalRequestService(
        IEnumerable<IApprovalRequestStore> requests,
        IMessageTrackingStore messages,
        IEndpointMetadataStore metadata,
        IOperatorCommands commands,
        OperatorOperationJournal journal,
        IPlatform platform,
        IEventJsonMasker masker,
        IAuditLogService audit,
        IHttpContextAccessor http,
        IApprovalNotifier notifier,
        ILogger<ApprovalRequestService> logger,
        TimeProvider? time = null)
    {
        // Last, like GetService: a later registration replaces an earlier one.
        _requests = requests.LastOrDefault();
        _messages = messages;
        _metadata = metadata;
        _commands = commands;
        _journal = journal;
        _platform = platform;
        _masker = masker;
        _audit = audit;
        _http = http;
        _notifier = notifier;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Whether this deployment takes approval requests: it has an approval store, and the
    /// operation journal that carries an approved request out.
    /// </summary>
    public bool IsAvailable => _requests is not null && _journal.IsAvailable;

    /// <summary>Whether an approval store is registered, so stored requests can be read and tidied.</summary>
    public bool HasStore => _requests is not null;

    private IApprovalRequestStore Store => _requests
        ?? throw new InvalidOperationException("No approval request store is registered.");

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The request id for a caller's idempotency key: 32 hex characters of SHA-256. The key belongs
    /// to the tenant, caller and client that used it, so no other client's key gives this id.
    /// </summary>
    /// <param name="tenantId">The caller's tenant.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="clientId">The client application.</param>
    /// <param name="idempotencyKey">The caller's key.</param>
    public static string RequestIdFor(string? tenantId, string caller, string? clientId, string idempotencyKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"approval\n{tenantId}\n{caller}\n{clientId}\n{idempotencyKey}"));
        return Convert.ToHexStringLower(bytes)[..32];
    }

    /// <summary>
    /// The id of the operation that carries out an approved request. One attempt makes one
    /// operation; a later attempt exists only after the journal recorded that the earlier one was
    /// never sent, so at most one of a request's operations is ever published.
    /// </summary>
    /// <param name="requestId">The request id.</param>
    /// <param name="attempt">The attempt, from 0.</param>
    public static string OperationIdFor(string requestId, int attempt = 0)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(
            attempt == 0 ? $"approval-operation\n{requestId}" : $"approval-operation\n{requestId}\n{attempt}"));
        return Convert.ToHexStringLower(bytes)[..32];
    }

    /// <summary>How many times the resubmit of one approved request is attempted when an attempt was never sent.</summary>
    public const int MaxAttempts = 3;

    // ───────── Filing ─────────

    /// <summary>
    /// Files a request, or says why not. Nothing is stored on a refusal. A repeat of the caller's
    /// key with the same content returns the stored request, whatever its state.
    /// </summary>
    /// <param name="filing">The request as the caller sent it, with who the caller is.</param>
    /// <param name="cancellationToken">Cancels the notification, not the filing.</param>
    public async Task<ApprovalFilingResult> FileAsync(ApprovalFiling filing, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filing);
        if (Malformed(filing) is { } malformed)
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Invalid, malformed);

        var requestId = RequestIdFor(filing.TenantId, filing.Caller, filing.ClientId, filing.IdempotencyKey);
        var contentHash = ContentHash(filing);

        // An exact repeat is recognised before the message is looked at: the message may have
        // moved on since, and the caller still gets its request back.
        if (await Store.GetApprovalRequest(requestId).ConfigureAwait(false) is { } earlier)
            return Repeat(earlier, contentHash);

        var lookup = await _commands.FindCurrentAsync(filing.EndpointId, filing.EventId).ConfigureAwait(false);
        if (lookup.Target is not { } target)
        {
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.MessageNotFound,
                $"No message '{filing.EventId}' on endpoint '{filing.EndpointId}'.");
        }

        if (!IsCurrent(target, filing.MessageId))
        {
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Stale,
                OperatorCommandCoordinator.IsActionable(target.Row, OperatorChannel.Approval)
                    ? $"Message '{filing.EventId}' has a later attempt than '{filing.MessageId}'."
                    : $"Message '{filing.EventId}' is {target.Row.ResolutionStatus}, no longer failed.");
        }

        var eventTypeId = await _commands.ResolveEventTypeIdAsync(target).ConfigureAwait(false);
        var eventClass = EventClass(eventTypeId);
        var metadata = await _metadata.GetEndpointMetadata(filing.EndpointId).ConfigureAwait(false);
        var settings = (metadata?.CorrectionSettings ?? [])
            .Where(s => string.Equals(s.EventTypeId, eventTypeId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var bindings = (metadata?.RecordBindings ?? [])
            .Where(b => string.Equals(b.EventTypeId, eventTypeId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var fields = new List<ApprovalSuspectField>(filing.Fields.Count);
        foreach (var field in filing.Fields)
        {
            var path = field.Path.Trim();
            // On the Owner's list, and still one value that is not sensitive in the event's class:
            // a path NimBus cannot check is refused, so a sensitive value is never named.
            var setting = settings.FirstOrDefault(s => string.Equals(s.PayloadPath, path, StringComparison.OrdinalIgnoreCase));
            if (setting is null || eventClass is null
                || EventPathInspector.Inspect(eventClass, setting.PayloadPath, out var canonical) != EventPathKind.Value)
            {
                return ApprovalFilingResult.Refused(ApprovalFilingOutcome.PathNotCorrectable,
                    $"'{path}' is not a field of {(string.IsNullOrEmpty(eventTypeId) ? "this message" : eventTypeId)} that the endpoint's Owner lists as correctable.", path);
            }

            if (fields.Exists(f => string.Equals(f.Path, canonical, StringComparison.Ordinal)))
                return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Invalid, $"fields names '{path}' more than once.");

            var suspect = new ApprovalSuspectField { Path = canonical!, Reason = field.Reason.Trim() };
            if (field.EvidenceValue is not null)
            {
                // The caller names no source: NimBus attaches the one the Owner bound to the field.
                var binding = setting.EvidenceRecordPath is null
                    ? null
                    : bindings.FirstOrDefault(b => string.Equals(b.PayloadPath, setting.EvidenceRecordPath, StringComparison.OrdinalIgnoreCase));
                if (binding is null || string.IsNullOrEmpty(setting.EvidenceField))
                {
                    return ApprovalFilingResult.Refused(ApprovalFilingOutcome.EvidenceNotBound,
                        $"'{path}' has no evidence source bound to it, so no evidence may be attached.", path);
                }

                suspect.EvidenceEntity = binding.Entity;
                suspect.EvidenceField = setting.EvidenceField;
                suspect.EvidenceRecordPath = binding.PayloadPath;
                suspect.EvidenceValue = field.EvidenceValue.Trim();
                suspect.EvidenceReadAtUtc = field.EvidenceReadAtUtc;
            }

            fields.Add(suspect);
        }

        // Scrubbed against this message's own sensitive values; a text that cannot be checked is refused.
        var (payload, payloadRefusal, payloadStale) = await OperatorCommandCoordinator.StoredPayloadForReplayAsync(_messages, target).ConfigureAwait(false);
        if (payloadStale)
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Stale, $"Message '{filing.EventId}' changed since it was read.");
        if (payloadRefusal is not null)
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Invalid, payloadRefusal);
        if (ApprovalPayload.Parse(payload) is null)
        {
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Invalid,
                $"Message '{filing.EventId}' has no stored payload, so there is nothing to correct.");
        }

        if (!_masker.TryCollectSensitiveValues(eventTypeId, payload!, out var sensitive))
        {
            return ApprovalFilingResult.Refused(ApprovalFilingOutcome.Invalid,
                "The summary, reasons and evidence could not be checked for sensitive values, so the request was not filed.");
        }

        var dates = WrittenDateScrubber.Collect(payload, sensitive);
        foreach (var field in fields)
        {
            field.Reason = WrittenDateScrubber.Scrub(ApprovalText.Scrub(field.Reason, sensitive, ApprovalText.MaxReasonLength), dates)!;
            if (field.EvidenceValue is not null)
                field.EvidenceValue = WrittenDateScrubber.Scrub(ApprovalText.Scrub(field.EvidenceValue, sensitive, ApprovalText.MaxEvidenceLength), dates)!;
        }

        var now = UtcNow;
        var hours = metadata?.ApprovalExpiryHours is int set and >= 1 and <= EndpointMetadata.MaximumApprovalExpiryHours
            ? set
            : EndpointMetadata.DefaultApprovalExpiryHours;
        var request = new ApprovalRequest
        {
            RequestId = requestId,
            EndpointId = filing.EndpointId,
            EventId = filing.EventId,
            SessionId = target.Row.SessionId,
            EventTypeId = eventTypeId ?? string.Empty,
            MessageId = filing.MessageId,
            TenantId = filing.TenantId ?? string.Empty,
            Caller = filing.Caller,
            ClientId = filing.ClientId,
            IsWorkload = filing.IsWorkload,
            RequestedBy = filing.RequestedBy,
            IdempotencyKey = filing.IdempotencyKey,
            ContentHash = contentHash,
            Summary = WrittenDateScrubber.Scrub(ApprovalText.Scrub(filing.Summary.Trim(), sensitive, ApprovalText.MaxSummaryLength), dates)!,
            Fields = fields,
            State = ApprovalRequestState.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ExpiresAtUtc = now.AddHours(hours),
        };
        KeepUntil(request, request.ExpiresAtUtc + Retention, now);

        var created = await Store.TryCreateApprovalRequest(request).ConfigureAwait(false);
        switch (created.Outcome)
        {
            case ApprovalRequestCreateOutcome.Exists:
                // The same key raced in from a concurrent call.
                return Repeat(created.Request, contentHash);

            case ApprovalRequestCreateOutcome.PendingExists:
                return new ApprovalFilingResult(ApprovalFilingOutcome.RequestPending, created.Request,
                    $"Message '{filing.EventId}' already has a pending approval request.");
        }

        request = created.Request;
        await AuditAsync(MessageAuditType.ApprovalRequested, request, auditor: null, new
        {
            requestId = request.RequestId,
            clientId = request.ClientId,
            messageId = request.MessageId,
            paths = request.Fields.Select(f => f.Path).ToList(),
            evidencePaths = request.Fields.Where(f => f.EvidenceValue is not null).Select(f => f.Path).ToList(),
            expiresAtUtc = request.ExpiresAtUtc,
        }).ConfigureAwait(false);

        try
        {
            await _notifier.NotifyAsync(request, _http.HttpContext?.Request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A person who is not told still finds the request in the inbox.
            LogNotificationFailed(_logger, ex, request.RequestId);
        }

        return new ApprovalFilingResult(ApprovalFilingOutcome.Filed, request, null);
    }

    private static ApprovalFilingResult Repeat(ApprovalRequest stored, string contentHash)
        => string.Equals(stored.ContentHash, contentHash, StringComparison.Ordinal)
            ? new ApprovalFilingResult(ApprovalFilingOutcome.Replayed, stored, null)
            : ApprovalFilingResult.Refused(ApprovalFilingOutcome.Invalid,
                "idempotencyKey was already used for a request with other content. Look that request up with nimbus_get_approval, or use a new key for a new request.");

    private static string? Malformed(ApprovalFiling filing)
    {
        if (string.IsNullOrWhiteSpace(filing.EventId))
            return "eventId is required.";
        if (string.IsNullOrWhiteSpace(filing.MessageId))
            return "messageId is required: pass the one nimbus_get_failure_evidence returned.";
        if (ApprovalText.Check("summary", filing.Summary?.Trim(), ApprovalText.MaxSummaryLength) is { } summary)
            return summary;
        if (filing.Fields is not { Count: > 0 })
            return "fields is required: name at least one field you believe is wrong.";
        if (filing.Fields.Count > MaxFields)
            return $"fields holds at most {MaxFields} fields.";

        for (var index = 0; index < filing.Fields.Count; index++)
        {
            var field = filing.Fields[index];
            var name = $"fields[{index}]";
            if (field is null || string.IsNullOrWhiteSpace(field.Path))
                return $"{name}.path is required.";
            if (field.Path.Trim().Length > EndpointCorrectionSettings.MaximumLength)
                return $"{name}.path is too long.";
            if (ApprovalText.Check($"{name}.reason", field.Reason?.Trim(), ApprovalText.MaxReasonLength) is { } reason)
                return reason;
            if (field.EvidenceValue is not null
                && ApprovalText.Check($"{name}.evidence.value", field.EvidenceValue.Trim(), ApprovalText.MaxEvidenceLength) is { } evidence)
            {
                return evidence;
            }

            if (field.EvidenceValue is not null && field.EvidenceReadAtUtc is null)
                return $"{name}.evidence.readAtUtc is required: when you read the value, as an ISO 8601 time.";
            if (field.EvidenceValue is null && field.EvidenceReadAtUtc is not null)
                return $"{name}.evidence.value is required with readAtUtc.";
        }

        return null;
    }

    // Over what the caller sent, before scrubbing: a repeat is the same call, not the same result.
    private static string ContentHash(ApprovalFiling filing)
    {
        var text = new StringBuilder()
            .Append(filing.EndpointId).Append('\n')
            .Append(filing.EventId.Trim()).Append('\n')
            .Append(filing.MessageId.Trim()).Append('\n')
            .Append(filing.Summary.Trim()).Append('\n');
        foreach (var field in filing.Fields)
        {
            text.Append(field.Path.Trim()).Append('\u001f')
                .Append(field.Reason.Trim()).Append('\u001f')
                .Append(field.EvidenceValue?.Trim()).Append('\u001f')
                .Append(field.EvidenceReadAtUtc?.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    // ───────── Reading ─────────

    /// <summary>
    /// The request as it stands now, or null. A pending request past its expiry is expired first,
    /// and an approved one whose resubmit was refused becomes Failed.
    /// </summary>
    /// <param name="requestId">The request id.</param>
    public async Task<ApprovalRequest?> GetAsync(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId))
            return null;

        var request = await Store.GetApprovalRequest(requestId.Trim()).ConfigureAwait(false);
        return request is null ? null : await SettleAsync(request).ConfigureAwait(false);
    }

    /// <summary>Requests in <paramref name="states"/> on <paramref name="endpointIds"/>, oldest first.</summary>
    /// <param name="states">The states to list; empty for all.</param>
    /// <param name="endpointIds">The endpoints to list; null for all.</param>
    /// <param name="limit">The most to return.</param>
    public Task<IReadOnlyList<ApprovalRequest>> ListAsync(
        IReadOnlyCollection<ApprovalRequestState> states, IReadOnlyCollection<string>? endpointIds, int limit = 200)
        => Store.ListApprovalRequests(new ApprovalRequestQuery { States = states, EndpointIds = endpointIds, Limit = limit });

    /// <summary>
    /// The requests that left Pending on <paramref name="endpointIds"/>, most recently decided
    /// first. Every decided request is read, a page at a time, so the newest are returned however
    /// many there are; a request is kept for <see cref="Retention"/>, which bounds the read.
    /// </summary>
    /// <param name="endpointIds">The endpoints to list; null for all.</param>
    /// <param name="limit">The most to return.</param>
    public async Task<IReadOnlyList<ApprovalRequest>> ListDecidedAsync(IReadOnlyCollection<string>? endpointIds, int limit = 200)
    {
        var decided = new List<ApprovalRequest>();
        var filter = new ApprovalRequestQuery
        {
            States = [ApprovalRequestState.Approved, ApprovalRequestState.Rejected, ApprovalRequestState.Expired, ApprovalRequestState.Stale, ApprovalRequestState.Failed],
            EndpointIds = endpointIds,
        };
        await foreach (var request in EveryAsync(filter).ConfigureAwait(false))
            decided.Add(request);
        return decided.OrderByDescending(r => r.DecidedAtUtc ?? r.CreatedAtUtc).Take(limit).ToList();
    }

    // Every request matching the filter, read a page at a time from the last request of the page before.
    private async IAsyncEnumerable<ApprovalRequest> EveryAsync(ApprovalRequestQuery filter)
    {
        if (filter.EndpointIds is { Count: 0 })
            yield break;

        const int pageSize = 200;
        ApprovalRequest? last = null;
        while (true)
        {
            var page = await Store.ListApprovalRequests(new ApprovalRequestQuery
            {
                States = filter.States,
                EndpointIds = filter.EndpointIds,
                EventId = filter.EventId,
                HasOperation = filter.HasOperation,
                DecidedFromUtc = filter.DecidedFromUtc,
                AfterCreatedAtUtc = last?.CreatedAtUtc,
                AfterRequestId = last?.RequestId,
                Limit = pageSize,
            }).ConfigureAwait(false);
            foreach (var request in page)
                yield return request;
            if (page.Count < pageSize)
                yield break;
            last = page[^1];
        }
    }

    /// <summary>
    /// What a person deciding <paramref name="request"/> is shown for each suspect field: the
    /// value in the message now and the kind of value the field takes.
    /// </summary>
    /// <param name="request">The request.</param>
    public async Task<ApprovalView> DescribeAsync(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lookup = await _commands.FindCurrentAsync(request.EndpointId, request.EventId).ConfigureAwait(false);
        var available = lookup.Target is { } target && IsCurrent(target, request.MessageId);
        var payload = available
            ? ApprovalPayload.Parse(await OperatorCommandCoordinator.StoredPayloadAsync(_messages, lookup.Target!).ConfigureAwait(false))
            : null;
        var eventClass = EventClass(request.EventTypeId);

        var fields = request.Fields.Select(field =>
        {
            // A value is only shown while the path still names one that is not sensitive.
            Type? valueType = null;
            var correctable = eventClass is not null
                && EventPathInspector.Inspect(eventClass, field.Path, out _, out valueType) == EventPathKind.Value;
            return new ApprovalFieldView(
                field,
                correctable ? ApprovalPayload.ReadValue(payload, field.Path) : null,
                ApprovalPayload.KindOf(valueType),
                request.Values?.FirstOrDefault(v => string.Equals(v.Path, field.Path, StringComparison.Ordinal))?.Value);
        }).ToList();
        return new ApprovalView(request, available, fields);
    }

    // Brings a request up to date with the clock and with its operation, without running anything.
    private async Task<ApprovalRequest> SettleAsync(ApprovalRequest request)
    {
        if (request.State == ApprovalRequestState.Pending && request.ExpiresAtUtc <= UtcNow)
            return await ExpireAsync(request).ConfigureAwait(false);

        if (request.State == ApprovalRequestState.Approved && request.OperationId is { } operationId && _journal.IsAvailable
            && await _journal.GetAsync(operationId).ConfigureAwait(false) is
                { Status: OperatorOperationStatus.Refused } operation)
        {
            return await ChangeAsync(request, r =>
            {
                if (r.State != ApprovalRequestState.Approved)
                    return false;
                r.State = ApprovalRequestState.Failed;
                r.Detail = Bound($"The resubmit was not made: {operation.Detail ?? operation.Status.ToString()}");
                return true;
            }).ConfigureAwait(false);
        }

        return request;
    }

    // ───────── The message ─────────

    // The failed attempt the request names is still the message's latest, and still failed.
    private static bool IsCurrent(OperatorCommandTarget target, string messageId)
        => OperatorCommandCoordinator.IsActionable(target.Row, OperatorChannel.Approval)
           && string.Equals(target.Row.LastMessageId, messageId, StringComparison.Ordinal);

    private async Task<bool> MessageIsCurrentAsync(ApprovalRequest request)
    {
        var lookup = await _commands.FindCurrentAsync(request.EndpointId, request.EventId).ConfigureAwait(false);
        return lookup.Target is { } target && IsCurrent(target, request.MessageId);
    }

    private async Task<bool> MessageExistsAsync(ApprovalRequest request)
    {
        try
        {
            if (await _messages.GetEvent(request.EndpointId, request.EventId).ConfigureAwait(false) is not null)
                return true;
        }
        catch (EndpointNotFoundException)
        {
            // No such endpoint any more: only the history can still hold the message.
        }

        return await _messages.GetMessage(request.EventId, request.MessageId).ConfigureAwait(false) is not null;
    }

    private Type? EventClass(string? eventTypeId)
        => string.IsNullOrEmpty(eventTypeId)
            ? null
            : _platform.EventTypes
                .FirstOrDefault(t => string.Equals(t.Id, eventTypeId, StringComparison.OrdinalIgnoreCase))
                ?.GetEventClassType();

    /// <summary>
    /// The stored payload with <paramref name="values"/> written into it, or why it cannot be
    /// built. Only a path that still names one value that is not sensitive is written.
    /// </summary>
    private async Task<ApprovalEdit> BuildEditAsync(ApprovalRequest request, OperatorCommandTarget target, List<ApprovalFieldValue> values, bool guardIncompleteHistory = false)
    {
        var eventTypeId = await _commands.ResolveEventTypeIdAsync(target).ConfigureAwait(false);
        var eventClass = EventClass(eventTypeId);
        if (string.IsNullOrEmpty(eventTypeId) || eventClass is null)
            return ApprovalEdit.Refused("The message's event type is not known to this NimBus, so its fields cannot be corrected here.");

        string? original;
        if (guardIncompleteHistory)
        {
            var (guarded, payloadRefusal, payloadStale) = await OperatorCommandCoordinator.StoredPayloadForReplayAsync(_messages, target).ConfigureAwait(false);
            if (payloadStale)
                return ApprovalEdit.Stale();
            if (payloadRefusal is not null)
                return ApprovalEdit.Refused(payloadRefusal);
            original = guarded;
        }
        else
        {
            original = await OperatorCommandCoordinator.StoredPayloadAsync(_messages, target).ConfigureAwait(false);
        }

        if (ApprovalPayload.Parse(original) is not { } payload)
            return ApprovalEdit.Refused("The message has no stored payload to correct.");

        var tokens = new List<(string Path, JValue Value)>(values.Count);
        foreach (var value in values)
        {
            if (!request.Fields.Exists(f => string.Equals(f.Path, value.Path, StringComparison.Ordinal))
                || EventPathInspector.Inspect(eventClass, value.Path, out var canonical, out var valueType) != EventPathKind.Value)
            {
                return ApprovalEdit.Refused($"'{value.Path}' can no longer be corrected through this request.");
            }

            if (!ApprovalPayload.TryConvert(value.Value, valueType, out var token, out var problem))
                return ApprovalEdit.Refused($"The value for '{value.Path}' {problem}.");
            tokens.Add((canonical!, token));
        }

        if (!ApprovalPayload.TryApply(payload, tokens, out var patched, out var missing))
            return ApprovalEdit.Refused($"'{missing}' cannot be set: the object it belongs to is missing from the message's payload.");
        if (JToken.DeepEquals(payload, patched))
            return ApprovalEdit.Refused("The values entered are the values the message already holds. Reject the request, or resubmit the message unchanged from its page.");

        var json = ApprovalPayload.Serialize(patched);
        return new ApprovalEdit(eventTypeId, json, OperatorPayloadEdit.Hash(json), OperatorPayloadEdit.ChangedPaths(original, patched), null);
    }

    // ───────── Audit ─────────

    private Task AuditDecisionAsync(ApprovalRequest request, string outcome, string auditor, IReadOnlyList<string>? changedPaths, string? detail = null)
        => AuditAsync(MessageAuditType.ApprovalDecided, request, auditor, new
        {
            requestId = request.RequestId,
            outcome,
            requestedBy = request.RequestedBy,
            requestedByClientId = request.ClientId,
            messageId = request.MessageId,
            changedPaths,
            detail,
        });

    // Best-effort, like the other audits of things that change no message. The resubmit itself is
    // audited by the command, which refuses to run without its row.
    private async Task AuditAsync(MessageAuditType type, ApprovalRequest request, string? auditor, object data)
    {
        try
        {
            var context = _http.HttpContext;
            await _audit.LogAuditAsync(type, context ?? new DefaultHttpContext(),
                data: JsonConvert.SerializeObject(data, AuditJson),
                eventId: request.EventId, endpointId: request.EndpointId, eventTypeId: request.EventTypeId,
                // The request's principal is the auditor while there is one: the caller that filed,
                // or the person who decided. The background task has none.
                auditorNameOverride: context is null ? auditor ?? WorkerAuditor : null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogAuditFailed(_logger, ex, request.RequestId);
        }
    }

    private static readonly JsonSerializerSettings AuditJson = new() { NullValueHandling = NullValueHandling.Ignore };

    private static void KeepUntil(ApprovalRequest request, DateTime purgeAtUtc, DateTime now)
    {
        request.PurgeAtUtc = purgeAtUtc;
        request.TimeToLiveSeconds = (int)Math.Max(60, (purgeAtUtc - now).TotalSeconds);
    }

    private static string? Bound(string? text) => text is { Length: > 1000 } ? text[..1000] : text;

    private sealed record ApprovalEdit(string? EventTypeId, string? Json, string? ContentHash, IReadOnlyList<string>? ChangedPaths, string? Problem, bool IsStale = false)
    {
        public static ApprovalEdit Refused(string problem) => new(null, null, null, null, problem);
        public static ApprovalEdit Stale() => new(null, null, null, null, null, IsStale: true);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telling people about approval request {RequestId} failed; it is in the inbox")]
    private static partial void LogNotificationFailed(ILogger logger, Exception exception, string requestId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Carrying out approval request {RequestId} failed; the background task tries again")]
    private static partial void LogExecutionFailed(ILogger logger, Exception exception, string requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Visiting approval request {RequestId} failed")]
    private static partial void LogRequestFailed(ILogger logger, Exception exception, string requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not audit approval request {RequestId}")]
    private static partial void LogAuditFailed(ILogger logger, Exception exception, string requestId);
}
