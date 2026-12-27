using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services.Operations;

/// <summary>
/// Default <see cref="IOperatorCommands"/>. A command runs in this order:
/// <list type="number">
/// <item>the row's current state must allow it;</item>
/// <item>the caller must hold Contributor on the endpoint, checked against fresh access-control
/// lists (a denial is audited);</item>
/// <item>the row is claimed with the store's guarded archive at the version the caller saw, so a
/// concurrent command on the same version loses and sends nothing;</item>
/// <item>the audit row is written, and a failure releases the claim and refuses the command;</item>
/// <item>the command is published, and a failure releases the claim, is audited as
/// <see cref="MessageAuditType.CommandNotSent"/>, and is rethrown.</item>
/// </list>
/// A crash between the claim and the publish leaves the row archived with no command sent. For a
/// journaled command (<see cref="OperatorCommandContext.Journal"/>) the journal
/// records each step before it is taken, so the operation reconciler can tell "never sent" from
/// "maybe sent" and repair the row; the command is published under the operation id so its
/// response can be found in the Resolver's history.
/// </summary>
public sealed partial class OperatorCommandCoordinator : IOperatorCommands
{
    // Payload-carrying request message types: the ones that carry the original event JSON to be
    // re-delivered on resubmit. Mirrored by the frontend's PAYLOAD_REQUEST_TYPES.
    private static readonly MessageType[] PayloadCarryingRequestTypes =
    {
        MessageType.EventRequest,
        MessageType.ResubmissionRequest,
        MessageType.RetryRequest,
        MessageType.ContinuationRequest,
        MessageType.ProcessDeferredRequest,
    };

    // What the Web UI offers resubmit and skip on (events-panel ACTIONABLE_STATUSES, plus the
    // Pending+Handoff manual override). The MCP server is narrower: handoff and deferred
    // recovery are the recovery commands (OperatorRecoveryCommands).
    private static readonly FrozenSet<ResolutionStatus> WebAppActionable = FrozenSet.ToFrozenSet(new[]
    {
        ResolutionStatus.Failed, ResolutionStatus.DeadLettered, ResolutionStatus.Unsupported, ResolutionStatus.Deferred,
    });

    private static readonly FrozenSet<ResolutionStatus> McpActionable = FrozenSet.ToFrozenSet(new[]
    {
        ResolutionStatus.Failed, ResolutionStatus.DeadLettered, ResolutionStatus.Unsupported,
    });

    private const string HandoffSubStatus = "Handoff";

    private readonly IMessageTrackingStore _store;
    private readonly IManagerClient _managerClient;
    private readonly IEndpointAuthorizationService _authorization;
    private readonly IAuditLogService _audit;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IPlatform _platform;
    private readonly ILogger<OperatorCommandCoordinator> _logger;

    /// <summary>Creates the coordinator.</summary>
    public OperatorCommandCoordinator(
        IMessageTrackingStore store,
        IManagerClient managerClient,
        IEndpointAuthorizationService authorization,
        IAuditLogService audit,
        IHttpContextAccessor httpContextAccessor,
        IPlatform platform,
        ILogger<OperatorCommandCoordinator> logger)
    {
        _store = store;
        _managerClient = managerClient;
        _authorization = authorization;
        _audit = audit;
        _httpContextAccessor = httpContextAccessor;
        _platform = platform;
        _logger = logger;
    }

    /// <summary>
    /// Whether <paramref name="row"/>'s current state allows resubmit or skip from
    /// <paramref name="channel"/>.
    /// </summary>
    public static bool IsActionable(UnresolvedEvent row, OperatorChannel channel)
    {
        ArgumentNullException.ThrowIfNull(row);
        return channel != OperatorChannel.WebApp
            ? McpActionable.Contains(row.ResolutionStatus)
            : WebAppActionable.Contains(row.ResolutionStatus)
              || (row.ResolutionStatus == ResolutionStatus.Pending
                  && string.Equals(row.PendingSubStatus, HandoffSubStatus, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The endpoint a command for <paramref name="message"/> goes to: the receiving endpoint of a
    /// self-originating (dead-letter forwarded) message, otherwise the endpoint that failed.
    /// </summary>
    public static string? TargetEndpoint(MessageEntity message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return BlockedEventRules.IsSelfOriginating(message.OriginatingMessageId) ? message.To : message.From;
    }

    /// <summary>
    /// Whether <paramref name="message"/> belongs to <paramref name="endpointId"/>'s event: it was
    /// recorded under that endpoint, or under none.
    /// </summary>
    /// <remarks>
    /// Messages are stored and read by event id, and an endpoint chooses the event id of what it
    /// sends to its own topic. The Resolver records every message under the endpoint whose topic
    /// it arrived on (<see cref="MessageEntity.EndpointId"/>), which the sender cannot choose, so
    /// a message recorded under another endpoint is not part of this endpoint's event, whatever
    /// its event id, <c>From</c> or <c>To</c> say. Rows without an endpoint id predate the field
    /// and are kept.
    /// </remarks>
    internal static bool IsRecordedUnder(MessageEntity message, string endpointId)
    {
        ArgumentNullException.ThrowIfNull(message);
        return string.IsNullOrEmpty(message.EndpointId)
            || string.Equals(message.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Selects the message whose event payload belongs to <paramref name="target"/> under
    /// <paramref name="endpointId"/>. Uses the parent-aware path only for an ordinary
    /// (non-dead-lettered, non-CloudEvents, non-handoff) failure/unsupported/deferral response
    /// with a real parent id, usable JSON, and an unambiguous event type; everything else keeps
    /// the request → parked hand-off → target rule unchanged.
    /// </summary>
    internal static MessageEntity ResolvePayloadSource(
        MessageEntity target, IEnumerable<MessageEntity> history, string endpointId, UnresolvedEvent? row = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(history);

        var all = history as IReadOnlyList<MessageEntity> ?? history.ToList();
        var scoped = all.Where(m => IsRecordedUnder(m, endpointId)).ToList();

        if (TryResolveParentAwareSource(target, row, all, scoped, endpointId) is { } parentAware)
            return parentAware;

        return LatestRequestMessageWithPayload(scoped, endpointId)
            ?? scoped.Where(m => m.MessageType == MessageType.PendingHandoffResponse
                    && !string.IsNullOrEmpty(m.MessageContent?.EventContent?.EventJson))
                .OrderByDescending(m => m.EnqueuedTimeUtc)
                .FirstOrDefault()
            ?? target;
    }

    private static MessageEntity? TryResolveParentAwareSource(
        MessageEntity target, UnresolvedEvent? row, IReadOnlyList<MessageEntity> all,
        IReadOnlyList<MessageEntity> scoped, string endpointId)
    {
        if (target.MessageType is not (MessageType.ErrorResponse or MessageType.UnsupportedResponse or MessageType.DeferralResponse)
            || string.IsNullOrWhiteSpace(target.ParentMessageId)
            || string.Equals(target.ParentMessageId, NimBus.Core.Messages.Constants.Self, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(target.EventId) || string.IsNullOrEmpty(target.SessionId)
            || string.IsNullOrEmpty(target.EndpointId)
            || !string.Equals(target.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)
            || HasDeadLetterOrCloudEvents(target, row)
            || !IsUsableEventJson(target.MessageContent?.EventContent?.EventJson)
            || !TryGetUnambiguousEventType(target, requireHeader: true, out var targetType)
            || scoped.Any(m => m.MessageType is MessageType.PendingHandoffResponse
                or MessageType.HandoffCompletedRequest or MessageType.HandoffFailedRequest))
            return null;

        var byParentId = all.Where(m => string.Equals(m.MessageId, target.ParentMessageId, StringComparison.Ordinal)).ToList();
        if (byParentId.Count == 0)
            return target;

        return byParentId.FirstOrDefault(m =>
            string.Equals(m.EventId, target.EventId, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(m.EndpointId)
            && string.Equals(m.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.SessionId, target.SessionId, StringComparison.Ordinal)
            && PayloadCarryingRequestTypes.Contains(m.MessageType)
            && IsUsableEventJson(m.MessageContent?.EventContent?.EventJson)
            && TryGetUnambiguousEventType(m, requireHeader: false, out var parentType)
            && string.Equals(parentType, targetType, StringComparison.Ordinal));
    }

    private static bool HasDeadLetterOrCloudEvents(MessageEntity m, UnresolvedEvent? row) =>
        m.DeadLetterReason is not null || m.DeadLetterErrorDescription is not null
        || m.CloudEventId is not null || m.CloudEventSource is not null
        || m.CloudEventType is not null || m.CloudEventSubject is not null
        || (row is not null && (row.DeadLetterReason is not null || row.DeadLetterErrorDescription is not null
            || row.CloudEventId is not null || row.CloudEventSource is not null
            || row.CloudEventType is not null || row.CloudEventSubject is not null));

    internal static bool TryGetUnambiguousEventType(MessageEntity message, bool requireHeader, out string eventTypeId)
    {
        var header = string.IsNullOrWhiteSpace(message.EventTypeId) ? null : message.EventTypeId;
        var body = string.IsNullOrWhiteSpace(message.MessageContent?.EventContent?.EventTypeId)
            ? null : message.MessageContent.EventContent.EventTypeId;
        if ((requireHeader && header is null)
            || (header is not null && body is not null && !string.Equals(header, body, StringComparison.Ordinal)))
        {
            eventTypeId = string.Empty;
            return false;
        }
        eventTypeId = header ?? body ?? string.Empty;
        return eventTypeId.Length > 0;
    }

    private static bool IsUsableEventJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)
            || json.Contains(EventJsonMasker.UnknownTypeMarker, StringComparison.Ordinal)
            || json.Contains(EventJsonMasker.InvalidJsonMarker, StringComparison.Ordinal)
            || json.Contains(ErrorTextScrubber.UnverifiedMarker, StringComparison.Ordinal)
            || json.Contains(ErasureRules.AuditTruncationSuffix, StringComparison.Ordinal)
            || json.Contains("...[TRUNCATED]...", StringComparison.Ordinal))
            return false;
        try { return JObject.Parse(json).Property(EventJsonMasker.PiiMaskedMarker, StringComparison.Ordinal) is null; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The latest request message recorded under <paramref name="endpointId"/> that still carries
    /// the event payload: the original EventRequest, or a later
    /// Resubmission/Retry/Continuation/ProcessDeferredRequest.
    /// </summary>
    internal static MessageEntity? LatestRequestMessageWithPayload(IEnumerable<MessageEntity> history, string endpointId) =>
        history
            .Where(m => IsRecordedUnder(m, endpointId)
                     && PayloadCarryingRequestTypes.Contains(m.MessageType)
                     && !string.IsNullOrEmpty(m.MessageContent?.EventContent?.EventJson))
            .OrderByDescending(m => m.EnqueuedTimeUtc)
            .FirstOrDefault();

    /// <summary>
    /// The payload <paramref name="target"/> was last sent with, resolved by
    /// <see cref="ResolvePayloadSource"/>.
    /// </summary>
    internal static async Task<string?> StoredPayloadAsync(IMessageTrackingStore store, OperatorCommandTarget target)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(target);
        var history = await store.GetEventHistory(target.EventId).ConfigureAwait(false);
        return ResolvePayloadSource(target.Message, history, target.EndpointId, target.Row).MessageContent?.EventContent?.EventJson;
    }

    /// <inheritdoc/>
    public async Task<OperatorTargetLookup> FindByMessageAsync(string eventId, string messageId)
    {
        var message = await GetMessageWithFallback(eventId, messageId);
        if (message == null)
            return new(OperatorCommandStatus.NotFound);

        var endpointId = TargetEndpoint(message);
        if (string.IsNullOrEmpty(endpointId))
            return new(OperatorCommandStatus.NotFound);

        // From and To are the sender's words. A message that names this endpoint but was recorded
        // under another one is not a message of this endpoint's event.
        if (!IsRecordedUnder(message, endpointId))
            return new(OperatorCommandStatus.NotFound);

        UnresolvedEvent? row;
        try
        {
            row = await _store.GetEvent(endpointId, eventId);
        }
        catch (EndpointNotFoundException)
        {
            return new(OperatorCommandStatus.NotFound);
        }

        // The UI acts on the row's latest message. A row that is gone (already resubmitted,
        // skipped or purged) or has moved on to a newer attempt is no longer what the
        // operator looked at.
        if (row == null
            || !string.Equals(row.SessionId, message.SessionId, StringComparison.Ordinal)
            || (row.LastMessageId != null && !string.Equals(row.LastMessageId, messageId, StringComparison.Ordinal)))
        {
            return new(OperatorCommandStatus.Stale);
        }

        return new(OperatorCommandStatus.Accepted,
            new OperatorCommandTarget(endpointId, row, message, OperatorMessageVersion.From(row)));
    }

    /// <inheritdoc/>
    public async Task<OperatorTargetLookup> FindCurrentAsync(string endpointId, string eventId)
    {
        if (string.IsNullOrEmpty(endpointId) || string.IsNullOrEmpty(eventId))
            return new(OperatorCommandStatus.NotFound);

        UnresolvedEvent? row;
        try
        {
            row = await _store.GetEvent(endpointId, eventId);
        }
        catch (EndpointNotFoundException)
        {
            return new(OperatorCommandStatus.NotFound);
        }

        if (row == null)
            return new(OperatorCommandStatus.NotFound);

        // A stored message recorded under another endpoint is not this row's message; the row
        // itself, which only this endpoint's messages write, stands in as it does for one that
        // has expired.
        var message = await GetMessageOnEndpointAsync(eventId, row.LastMessageId, endpointId)
            ?? MessageEntityFromUnresolvedEvent(row);

        // Commands go to the endpoint the latest message names. A row whose message points
        // elsewhere is not one this endpoint's caller may act on.
        if (!string.Equals(TargetEndpoint(message), endpointId, StringComparison.OrdinalIgnoreCase))
            return new(OperatorCommandStatus.NotAllowed);

        return new(OperatorCommandStatus.Accepted,
            new OperatorCommandTarget(endpointId, row, message, OperatorMessageVersion.From(row)));
    }

    /// <inheritdoc/>
    public async Task<string> ResolveEventTypeIdAsync(OperatorCommandTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var message = target.Message;
        if (!string.IsNullOrEmpty(message.EventTypeId))
            return message.EventTypeId;

        // For a failed hand-off the terminal ErrorResponse carries no event type, so resolve it
        // from the request history rather than the originating message. Falls back to the
        // originating-message lookup, and finally to the terminal message itself.
        var history = await _store.GetEventHistory(target.EventId);
        var requestMessage = LatestRequestMessageWithPayload(history, target.EndpointId)
            ?? await OriginatingMessageOrRowAsync(target);
        return !string.IsNullOrWhiteSpace(requestMessage.EventTypeId)
            ? requestMessage.EventTypeId
            : requestMessage.MessageContent?.EventContent?.EventTypeId!;
    }

    /// <inheritdoc/>
    public async Task<OperatorCommandResult> ResubmitAsync(OperatorCommandTarget target, OperatorCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);
        var message = target.Message;

        var history = (await _store.GetEventHistory(target.EventId)).ToList();
        var payloadSource = ResolvePayloadSource(message, history, target.EndpointId, target.Row);

        var eventTypeId = message.EventTypeId;
        if (string.IsNullOrEmpty(eventTypeId))
        {
            var typeSource = ReferenceEquals(payloadSource, message)
                ? await OriginatingMessageOrRowAsync(target)
                : payloadSource;
            eventTypeId = !string.IsNullOrWhiteSpace(typeSource.EventTypeId)
                ? typeSource.EventTypeId
                : typeSource.MessageContent?.EventContent?.EventTypeId!;
        }

        var eventJson = payloadSource.MessageContent?.EventContent?.EventJson!;
        return await RunAsync(target, context, MessageAuditType.Resubmit, eventTypeId, Describe(target, context),
            () => context.Journal is { } journal && _managerClient is IManagerCommandClient commands
                ? commands.Resubmit(message, target.EndpointId, eventTypeId, eventJson, journal.CommandMessageId)
                : _managerClient.Resubmit(message, target.EndpointId, eventTypeId, eventJson));
    }

    /// <inheritdoc/>
    public Task<OperatorCommandResult> ResubmitWithChangesAsync(OperatorCommandTarget target, string eventTypeId,
        string eventJson, string auditData, OperatorCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);
        // A journaled command is published under its operation id, like a plain resubmit, so the
        // reconciler can find the response parented to it.
        return RunAsync(target, context, MessageAuditType.ResubmitWithChanges, eventTypeId, auditData,
            () => context.Journal is { } journal && _managerClient is IManagerCommandClient commands
                ? commands.Resubmit(target.Message, target.EndpointId, eventTypeId, eventJson, journal.CommandMessageId)
                : _managerClient.Resubmit(target.Message, target.EndpointId, eventTypeId, eventJson));
    }

    /// <inheritdoc/>
    public async Task<OperatorCommandResult> SkipAsync(OperatorCommandTarget target, OperatorCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);
        var message = target.Message;

        // The originating request can be gone; skip routes on the endpoint and does not need the
        // event type, so proceed without it rather than failing.
        var eventTypeId = message.EventTypeId;
        if (string.IsNullOrEmpty(eventTypeId))
            eventTypeId = (await OriginatingMessageOrRowAsync(target)).EventTypeId;

        return await RunAsync(target, context, MessageAuditType.Skip, eventTypeId, Describe(target, context),
            () => context.Journal is { } journal && _managerClient is IManagerCommandClient commands
                ? commands.Skip(message, target.EndpointId, eventTypeId, journal.CommandMessageId)
                : _managerClient.Skip(message, target.EndpointId, eventTypeId));
    }

    /// <inheritdoc/>
    public Task<OperatorCommandResult> SetReportedAsync(string endpointId, string eventId, bool reported,
        string? ticketId, OperatorCommandContext context)
        => SetReportedCoreAsync(endpointId, eventId, reported, ticketId, onlyIfUnmarked: false, context);

    /// <inheritdoc/>
    public Task<OperatorCommandResult> SetReportedIfUnmarkedAsync(string endpointId, string eventId, string? ticketId,
        OperatorCommandContext context)
        => SetReportedCoreAsync(endpointId, eventId, reported: true, ticketId, onlyIfUnmarked: true, context);

    private async Task<OperatorCommandResult> SetReportedCoreAsync(string endpointId, string eventId, bool reported,
        string? ticketId, bool onlyIfUnmarked, OperatorCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrEmpty(endpointId) || string.IsNullOrEmpty(eventId))
            return new(OperatorCommandStatus.Invalid, "endpointId and eventId are required.");

        var canonical = _platform.Endpoints.FirstOrDefault(e => e.Id.Equals(endpointId, StringComparison.OrdinalIgnoreCase))?.Id;

        if (!await _authorization.HasRoleFreshAsync(AccessRole.Contributor, canonical ?? endpointId))
        {
            await _audit.LogAuditAsync(MessageAuditType.ReportEvent, _httpContextAccessor.HttpContext!,
                accessDenied: true, eventId: eventId, endpointId: endpointId);
            return new(OperatorCommandStatus.Forbidden);
        }

        // Store under the platform's canonical endpoint casing: authorization and existence
        // checks are case-insensitive, but Cosmos partitions (and the enrichment lookups) match
        // the endpoint id exactly, so a lowercase request must not create a marker searches
        // never find.
        if (canonical == null)
            return new(OperatorCommandStatus.NotFound, "Endpoint not found");

        string? normalizedTicket = null;
        if (reported && !string.IsNullOrWhiteSpace(ticketId))
        {
            normalizedTicket = ticketId.Trim();
            if (!TicketIdPattern().IsMatch(normalizedTicket))
                return new(OperatorCommandStatus.Invalid, "Ticket id may use letters, digits, '.', '_' and '-' (max 64 chars).");
        }

        // A conditional mark records the condition, as its audit row is written before the store
        // decides whether anything changes.
        var data = onlyIfUnmarked
            ? OperatorAuditData.Serialize(new
            {
                reported,
                ticketId = normalizedTicket,
                onlyIfUnmarked,
                channel = context.Channel.ToString(),
                reason = context.Reason,
                idempotencyKey = context.IdempotencyKey,
                clientId = context.ClientId,
            }, context.AgentKeyId)
            : OperatorAuditData.Serialize(new
            {
                reported,
                ticketId = normalizedTicket,
                channel = context.Channel.ToString(),
                reason = context.Reason,
                idempotencyKey = context.IdempotencyKey,
                clientId = context.ClientId,
            }, context.AgentKeyId);
        try
        {
            await _audit.LogRequiredAuditAsync(MessageAuditType.ReportEvent, _httpContextAccessor.HttpContext!,
                data: data, eventId: eventId, endpointId: canonical);
        }
        catch (AuditUnavailableException)
        {
            return new(OperatorCommandStatus.AuditUnavailable, AuditUnavailableDetail);
        }

        var reportedBy = _authorization.GetCurrentUserName() ?? "anonymous";
        if (!onlyIfUnmarked)
        {
            await _store.SetEventReport(canonical, eventId, reported, reportedBy, normalizedTicket);
            return OperatorCommandResult.Accepted;
        }

        var mark = await _store.MarkEventReportedIfUnmarked(canonical, eventId, reportedBy, normalizedTicket);
        return mark.Outcome switch
        {
            EventReportMarkOutcome.Marked => OperatorCommandResult.Accepted with { TicketId = mark.TicketId },
            EventReportMarkOutcome.AlreadyMarked => new(OperatorCommandStatus.Accepted, "Already reported under this ticket; nothing changed.") { TicketId = mark.TicketId },
            _ => new(OperatorCommandStatus.Conflict, mark.TicketId is null
                ? "The message is already reported without a ticket; its marker was left as it is."
                : $"The message is already reported under ticket '{mark.TicketId}'; its marker was left as it is.") { TicketId = mark.TicketId },
        };
    }

    private const string AuditUnavailableDetail = "The audit log is unavailable, so the command was not run. Try again later.";

    private async Task<OperatorCommandResult> RunAsync(
        OperatorCommandTarget target,
        OperatorCommandContext context,
        MessageAuditType auditType,
        string? eventTypeId,
        string auditData,
        Func<Task> publish)
    {
        var journal = context.Journal;
        // A command decided earlier may run without a request, from the
        // background task; its audit rows then carry no principal, only the decider's name.
        var decidedBy = string.IsNullOrWhiteSpace(context.DecidedBy) ? null : context.DecidedBy;
        var httpContext = _httpContextAccessor.HttpContext ?? (decidedBy is not null ? new DefaultHttpContext() : null!);
        if (!IsActionable(target.Row, context.Channel))
            return await NotRunAsync(journal, new(OperatorCommandStatus.NotAllowed, $"A {target.Row.ResolutionStatus} message cannot be {Verb(auditType)}."));

        if (decidedBy is null && !await _authorization.HasRoleFreshAsync(AccessRole.Contributor, target.EndpointId))
        {
            await _audit.LogAuditAsync(auditType, httpContext, accessDenied: true, data: auditData,
                eventId: target.EventId, endpointId: target.EndpointId, eventTypeId: eventTypeId);
            return await NotRunAsync(journal, new(OperatorCommandStatus.Forbidden));
        }

        var version = target.Version;
        if (!await _store.TryArchiveUnresolvedEvent(target.EventId, version.SessionId!, target.EndpointId,
                version.Status, version.LastMessageId, version.UpdatedAt))
        {
            return await NotRunAsync(journal, new(OperatorCommandStatus.Stale));
        }

        try
        {
            if (journal is not null)
                await journal.ClaimedAsync();
            if (decidedBy is null)
            {
                await _audit.LogRequiredAuditAsync(auditType, httpContext, data: auditData,
                    eventId: target.EventId, endpointId: target.EndpointId, eventTypeId: eventTypeId);
            }
            else
            {
                await _audit.LogRequiredAuditForAsync(decidedBy, auditType, httpContext, data: auditData,
                    eventId: target.EventId, endpointId: target.EndpointId, eventTypeId: eventTypeId);
            }
        }
        catch (AuditUnavailableException)
        {
            await ReleaseClaimAsync(target);
            return await NotRunAsync(journal, new(OperatorCommandStatus.AuditUnavailable, AuditUnavailableDetail));
        }
        catch (Exception ex) when (journal is not null)
        {
            // The journal could not record the claim: release it and send nothing.
            LogJournalStepFailed(_logger, ex, target.EventId, target.EndpointId);
            await ReleaseClaimAsync(target);
            throw;
        }

        if (journal is not null)
        {
            try
            {
                await journal.PublishingAsync();
            }
            catch (Exception ex)
            {
                LogJournalStepFailed(_logger, ex, target.EventId, target.EndpointId);
                await ReleaseClaimAsync(target);
                throw;
            }
        }

        try
        {
            await publish();
        }
        catch (Exception ex)
        {
            LogPublishingForEventOnFailed(_logger, ex, auditType, target.EventId, target.EndpointId);
            await ReleaseClaimAsync(target);
            await _audit.LogAuditAsync(MessageAuditType.CommandNotSent, httpContext,
                data: JsonConvert.SerializeObject(new { command = auditType.ToString(), error = ex.GetType().Name, operationId = journal?.OperationId }),
                eventId: target.EventId, endpointId: target.EndpointId, eventTypeId: eventTypeId,
                auditorNameOverride: decidedBy);
            if (journal is not null)
            {
                try
                {
                    await journal.PublishFailedAsync(ex);
                }
                catch (Exception journalError)
                {
                    // The reconciler finds the operation in Publishing and resolves it.
                    LogJournalStepFailed(_logger, journalError, target.EventId, target.EndpointId);
                }
            }

            throw;
        }

        if (journal is not null)
        {
            try
            {
                await journal.DispatchedAsync();
            }
            catch (Exception ex)
            {
                // Sent: the reconciler finds the operation in Publishing and confirms it from the history.
                LogJournalStepFailed(_logger, ex, target.EventId, target.EndpointId);
            }
        }

        return OperatorCommandResult.Accepted;
    }

    private static async Task<OperatorCommandResult> NotRunAsync(IOperatorCommandJournal? journal, OperatorCommandResult result)
    {
        if (journal is not null)
            await journal.NotRunAsync(result.Status, result.Detail);
        return result;
    }

    private async Task ReleaseClaimAsync(OperatorCommandTarget target)
    {
        var version = target.Version;
        try
        {
            if (!await _store.TryRestoreArchivedEvent(target.EventId, version.SessionId!, target.EndpointId,
                    version.Status, version.LastMessageId, version.UpdatedAt))
            {
                LogEventOnCouldNotBeRestored(_logger, target.EventId, target.EndpointId);
            }
        }
        catch (Exception ex)
        {
            LogRestoringEventOnAfterAnUnsent(_logger, ex, target.EventId, target.EndpointId);
        }
    }

    private static string Describe(OperatorCommandTarget target, OperatorCommandContext context) =>
        OperatorAuditData.Serialize(new
        {
            channel = context.Channel.ToString(),
            reason = context.Reason,
            idempotencyKey = context.IdempotencyKey,
            clientId = context.ClientId,
            operationId = context.Journal?.OperationId,
            priorStatus = target.Row.ResolutionStatus.ToString(),
            messageId = target.Version.LastMessageId,
            messageVersion = target.Version.Encode(),
        }, context.AgentKeyId);

    private static string Verb(MessageAuditType type) => type == MessageAuditType.Skip ? "skipped" : "resubmitted";

    // The stored message with these ids, when it was recorded under the endpoint.
    private async Task<MessageEntity?> GetMessageOnEndpointAsync(string eventId, string? messageId, string endpointId)
    {
        if (string.IsNullOrEmpty(messageId))
            return null;

        var message = await _store.GetMessage(eventId, messageId);
        return message != null && IsRecordedUnder(message, endpointId) ? message : null;
    }

    // Where the event type comes from when the target's latest message names none: the message
    // it answers, when that is stored under the target endpoint, otherwise the target's own row.
    // Other endpoints' rows for the same event id are not consulted.
    private async Task<MessageEntity> OriginatingMessageOrRowAsync(OperatorCommandTarget target) =>
        await GetMessageOnEndpointAsync(target.EventId, target.Message.OriginatingMessageId, target.EndpointId)
        ?? MessageEntityFromUnresolvedEvent(target.Row);

    private async Task<MessageEntity?> GetMessageWithFallback(string eventId, string? messageId)
    {
        if (!string.IsNullOrEmpty(messageId))
        {
            var message = await _store.GetMessage(eventId, messageId);
            if (message != null)
                return message;
        }

        // Fallback: the message wasn't in the shared messages container, so probe the
        // per-endpoint containers. An event lives in exactly one of them, so probe concurrently.
        var probes = _platform.Endpoints.Select(async ep =>
        {
            try
            {
                return (ep.Id, Event: await _store.GetEvent(ep.Id, eventId));
            }
            catch (Exception ex)
            {
                LogFallbackLookupFailedForEndpoint(_logger, ex, ep.Id);
                return (ep.Id, Event: (UnresolvedEvent?)null);
            }
        });

        var hit = Array.Find(await Task.WhenAll(probes), r => r.Event != null);
        if (hit.Event == null)
            return null;

        LogMessageNotFoundInMessagesContainer(_logger, messageId, hit.Id);
        return MessageEntityFromUnresolvedEvent(hit.Event);
    }

    internal static MessageEntity MessageEntityFromUnresolvedEvent(UnresolvedEvent e) => new()
    {
        EventId = e.EventId,
        MessageId = e.LastMessageId!,
        EventTypeId = e.EventTypeId!,
        OriginatingMessageId = e.OriginatingMessageId!,
        ParentMessageId = e.ParentMessageId!,
        From = e.From!,
        To = e.To!,
        OriginatingFrom = e.OriginatingFrom!,
        SessionId = e.SessionId!,
        CorrelationId = e.CorrelationId!,
        EnqueuedTimeUtc = e.EnqueuedTimeUtc,
        MessageContent = e.MessageContent,
        MessageType = e.MessageType,
        EndpointRole = e.EndpointRole,
        EndpointId = e.EndpointId,
        RetryCount = e.RetryCount,
        RetryLimit = e.RetryLimit,
        DeadLetterReason = e.DeadLetterReason!,
        DeadLetterErrorDescription = e.DeadLetterErrorDescription!,
        QueueTimeMs = e.QueueTimeMs,
        ProcessingTimeMs = e.ProcessingTimeMs,
        CloudEventId = e.CloudEventId,
        CloudEventSource = e.CloudEventSource,
        CloudEventType = e.CloudEventType,
        CloudEventSubject = e.CloudEventSubject,
    };

    // Generic external-ticket reference: a sane cross-tool subset (Jira keys, ServiceNow INC
    // numbers, plain ids). Mirrored by the frontend's normalizeTicketId and the EventReports
    // TicketId column width (64).
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex TicketIdPattern();

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing {AuditType} for event {EventId} on {EndpointId} failed; releasing the claim")]
    private static partial void LogPublishingForEventOnFailed(ILogger logger, Exception exception, MessageAuditType auditType, string eventId, string endpointId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The operation journal could not record a step for event {EventId} on {EndpointId}")]
    private static partial void LogJournalStepFailed(ILogger logger, Exception exception, string eventId, string endpointId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event {EventId} on {EndpointId} could not be restored after an unsent command; a newer write already replaced it")]
    private static partial void LogEventOnCouldNotBeRestored(ILogger logger, string eventId, string endpointId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Restoring event {EventId} on {EndpointId} after an unsent command failed; it stays archived")]
    private static partial void LogRestoringEventOnAfterAnUnsent(ILogger logger, Exception exception, string eventId, string endpointId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Fallback lookup failed for endpoint {EndpointId}")]
    private static partial void LogFallbackLookupFailedForEndpoint(ILogger logger, Exception exception, string endpointId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Message {MessageId} not found in messages container, using fallback from endpoint {EndpointId}")]
    private static partial void LogMessageNotFoundInMessagesContainer(ILogger logger, string? messageId, string endpointId);
}
