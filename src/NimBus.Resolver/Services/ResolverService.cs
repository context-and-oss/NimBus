using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using NimBus.Alerts;
using NimBus.Core.Diagnostics;
using NimBus.Core.Messages;
using NimBus.Core.Messages.Exceptions;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Resolver.Alerts;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreHeartbeat = NimBus.Core.Events.Heartbeat;

namespace NimBus.Resolver.Services;

public partial class ResolverService : IMessageHandler
{
    private readonly IMessageTrackingStore _store;
    private readonly IMessageStateChangeNotifier _notifier;
    private readonly ILogger _logger;
    private readonly IEndpointMetadataStore? _metadataStore;
    private readonly IServiceHealthStore? _serviceHealthStore;
    private readonly IEndpointAlertNotifier _alertNotifier;

    private const int BaseDelaySeconds = 5;
    private const int MaxDelaySeconds = 300; // 5 minutes

    /// <summary>
    /// Dead-letter reason for a message whose stamped source
    /// (<see cref="UserPropertyName.NimBusSource"/>, set by the endpoint topic's fan-out rule)
    /// differs from the endpoint it claims: <c>To</c> for a request, <c>From</c> otherwise.
    /// </summary>
    public const string SourceMismatchDeadLetterReason = "SourceMismatch";

    // Backoff for a message the store could not persist: 5 s doubling to 5 min, the
    // same schedule NimBus.Core.RetryPolicy offers to handlers. Attempt 0 = 5 s.
    private static readonly RetryPolicy StoreBackoff = new()
    {
        Strategy = BackoffStrategy.Exponential,
        BaseDelay = TimeSpan.FromSeconds(BaseDelaySeconds),
        MaxDelay = TimeSpan.FromSeconds(MaxDelaySeconds),
    };

    private static readonly Dictionary<MessageType, ResolutionStatus> MessageTypeToStatusMap = new()
    {
        [MessageType.EventRequest] = ResolutionStatus.Pending,
        [MessageType.ResubmissionRequest] = ResolutionStatus.Pending,
        [MessageType.RetryRequest] = ResolutionStatus.Pending,
        [MessageType.SkipRequest] = ResolutionStatus.Pending,
        [MessageType.ContinuationRequest] = ResolutionStatus.Pending,
        // PendingHandoff control flow. The response from the subscriber records
        // the audit row as Pending+Handoff; the two settlement requests are
        // projected as plain Pending rows (sub-status cleared) that flip when
        // their resulting ResolutionResponse / ErrorResponse arrive. The agent
        // zone's non-claiming receive and the WebApp's settle guard rely on that
        // projection to stop handing out a just-settled event (ADR-012, 2026-09-15 note).
        [MessageType.PendingHandoffResponse] = ResolutionStatus.Pending,
        [MessageType.HandoffCompletedRequest] = ResolutionStatus.Pending,
        [MessageType.HandoffFailedRequest] = ResolutionStatus.Pending,
        [MessageType.ErrorResponse] = ResolutionStatus.Failed,
        [MessageType.ResolutionResponse] = ResolutionStatus.Completed,
        [MessageType.DeferralResponse] = ResolutionStatus.Deferred,
        [MessageType.SkipResponse] = ResolutionStatus.Skipped,
        [MessageType.UnsupportedResponse] = ResolutionStatus.Unsupported,
    };

    /// <summary>
    /// Creates the Resolver message handler.
    /// </summary>
    /// <param name="store">Tracking store the audit trail and endpoint state are written to.</param>
    /// <param name="notifier">Write-path state-change notifier; a no-op notifier is used when omitted.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="metadataStore">
    /// Optional heartbeat store. When absent the platform heartbeat degrades gracefully:
    /// heartbeat traffic is still diverted away from the audit trail and completed, just
    /// not recorded.
    /// </param>
    /// <param name="serviceHealthStore">
    /// Optional service-liveness store backing the Resolver's own probe. Same graceful
    /// degradation as <paramref name="metadataStore"/> when absent.
    /// </param>
    /// <param name="alertNotifier">
    /// Optional endpoint alert notifier (the Alerts tab). Told about every applied
    /// <see cref="ResolutionStatus.Failed"/> or <see cref="ResolutionStatus.DeadLettered"/>
    /// outcome after the message is settled; nothing is sent when omitted.
    /// </param>
    public ResolverService(
        IMessageTrackingStore store,
        IMessageStateChangeNotifier? notifier = null,
        ILogger<ResolverService>? logger = null,
        IEndpointMetadataStore? metadataStore = null,
        IServiceHealthStore? serviceHealthStore = null,
        IEndpointAlertNotifier? alertNotifier = null)
    {
        _store = store;
        _notifier = notifier ?? new NoopMessageStateChangeNotifier();
        _logger = logger ?? NullLogger<ResolverService>.Instance;
        _metadataStore = metadataStore;
        _serviceHealthStore = serviceHealthStore;
        _alertNotifier = alertNotifier ?? new NoopEndpointAlertNotifier();
    }

    public async Task Handle(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        using var logScope = _logger.BeginMessageScope(messageContext);

        // The consumer span is owned by the transport boundary
        // (ServiceBusAdapter → NimBusConsumerInstrumentation). When invoked
        // through ServiceBusAdapter (the Azure Function `Functions.cs` path),
        // Activity.Current is the consumer span and the resolver's downstream
        // RecordOutcome / RecordAudit spans nest under it automatically. When
        // invoked directly (tests / non-adapter hosts) those resolver-side
        // spans become roots — that's expected, the resolver doesn't fabricate
        // a transport span when there isn't one.
        try
        {
            // Identity is read through the non-throwing helpers: a message missing EventId or a
            // readable body is still logged here and dead-lettered below, never left unsettled.
            LogResolverHandleEventId(_logger, GetEventTypeIdOrDefault(messageContext), messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());

            // Platform heartbeat traffic is diverted before anything touches the
            // tracking store: it is infrastructure chatter, not integration events,
            // so it must never appear on the Events / Flow / Monitor pages nor in
            // the latency aggregates.
            if (IsHeartbeat(messageContext))
            {
                await HandleHeartbeatMessage(messageContext, cancellationToken);
                return;
            }

            // Security finding M1: a message that came through an endpoint topic carries that
            // topic's endpoint as its stamped source. One claiming another endpoint is forged
            // and is refused before anything is written.
            if (await RejectSourceMismatch(messageContext, cancellationToken))
            {
                return;
            }

            MessageEntity messageEntity = CreateMessageEntity(messageContext);

            await _store.StoreMessage(messageEntity);

            var (status, applied) = await UpdateState(messageEntity);

            // Written only after the event writes succeed: the audit is a plain insert, so
            // writing it first would repeat it on every copy a store failure reschedules.
            if (messageEntity.MessageType == MessageType.RetryRequest)
            {
                var messageAudit = new MessageAuditEntity() { AuditorName = Constants.ManagerId, AuditTimestamp = DateTime.UtcNow, AuditType = MessageAuditType.Retry };
                await InstrumentAuditWrite(messageContext, messageAudit);
            }

            if (applied)
            {
                LogResolverUpdatedEndpointEndpointId(_logger, messageEntity.EndpointId, status, messageEntity.EventId, messageContext.MessageId, messageEntity.SessionId);

                await NotifyEndpointStateChanged(messageEntity.EndpointId, cancellationToken);
            }
            else
            {
                await HandleStaleOutcome(messageContext, messageEntity, cancellationToken);
            }

            // Completed either way: the history document is already stored, so the Flow tab
            // keeps showing the late copy after the response — the forensic trail that made
            // the stale-copy incident diagnosable.
            await messageContext.Complete(cancellationToken);

            // After settlement, so a slow or failing mail server can neither hold the lock nor
            // turn a recorded failure into a dead-letter. Only outcomes that changed the
            // endpoint's state alert: a stale copy would mail about nothing new.
            if (applied && status is ResolutionStatus.Failed or ResolutionStatus.DeadLettered)
            {
                await NotifyAlertSubscribers(messageEntity, status, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown is not a resolver failure. Leave the message unsettled
            // so the transport can stop cooperatively and redeliver it later.
            throw;
        }
        catch (RequestLimitException ex)
        {
            await HandleCosmosThrottle(messageContext, ex, cancellationToken);
        }
        catch (StorageProviderTransientException ex)
        {
            await HandleThrottling(messageContext, ex, cancellationToken);
        }
        catch (TransientException transientException)
        {
            LogResolverTransientExceptionEventId(_logger, transientException, messageContext.GetEventIdOrDefault());
            await messageContext.Abandon(transientException);
            RecordSettlement(messageContext, ConsumerOutcome.Abandoned, transientException);
        }
        catch (Exception unexpectedException)
        {
            LogResolverFailedToHandleMessage(_logger, unexpectedException, messageContext.GetEventIdOrDefault());
            await messageContext.DeadLetter("Failed to handle message.", unexpectedException, cancellationToken);
            RecordSettlement(messageContext, ConsumerOutcome.DeadLettered, unexpectedException);
        }
    }

    private Task HandleCosmosThrottle(
        IMessageContext messageContext,
        RequestLimitException exception,
        CancellationToken cancellationToken) =>
        HandleStoreFailure(messageContext, exception, exception.RetryAfter, StoreRetryReason.Throttled, cancellationToken);

    private Task HandleThrottling(IMessageContext messageContext, StorageProviderTransientException exception, CancellationToken cancellationToken) =>
        HandleStoreFailure(messageContext, exception, exception.RetryAfter, StoreRetryReason.Transient, cancellationToken);

    // One settlement path for every message the store could not persist, whether Cosmos
    // rate-limited it (throttled) or the provider failed transiently. The Resolver never
    // dead-letters a message because the store is unavailable: it keeps rescheduling for as
    // long as the store call fails. The logical attempt counts scheduled re-sends plus broker
    // deliveries, so both reasons share one attempt count; the delay is the larger of the
    // exponential backoff (capped at 5 minutes) and the store's RetryAfter hint. From
    // Constants.ServiceBusMaxDeliveryCount on, every attempt raises the store-unavailable
    // signal (a Warning and nimbus.resolver.store_unavailable) instead. Each outcome is
    // counted once, after its settlement call succeeded, so a failed settlement is never
    // reported as done.
    private async Task HandleStoreFailure(
        IMessageContext messageContext,
        Exception exception,
        TimeSpan? retryAfter,
        string reason,
        CancellationToken cancellationToken)
    {
        var deliveryCount = messageContext is IMessageDeliveryContext deliveryContext
            ? Math.Max(1, deliveryContext.DeliveryCount)
            : 1;
        var logicalAttempt = messageContext.ThrottleRetryCount + deliveryCount;
        // Every identity read on this path is non-throwing so it always reaches a settlement call.
        var endpointId = DetermineEndpointOrDefault(messageContext);
        var eventId = messageContext.GetEventIdOrDefault();
        var sessionId = messageContext.GetSessionIdOrDefault();

        LogResolverStoreWriteFailed(_logger, exception, reason, eventId, sessionId, logicalAttempt, Constants.ServiceBusMaxDeliveryCount, deliveryCount);

        // Heartbeats retry in place, like their transient failures do: a rescheduled copy lands
        // minutes later and would overwrite a newer heartbeat (or report the backoff as a probe's
        // round trip), and the next heartbeat supersedes this one anyway. Abandon leaves the
        // message unsettled at every attempt, so the session redelivers it and the broker's
        // delivery count bounds it. Heartbeats raise no store-unavailable signal.
        if (IsHeartbeat(messageContext))
        {
            LogResolverHeartbeatStoreWriteFailed(_logger, exception, reason, eventId, sessionId);
            var heartbeatFailure = $"Heartbeat store write failed ({reason}).";
            await messageContext.Abandon(new TransientException(heartbeatFailure, exception));
            RecordStoreRetry(endpointId, reason, RetryAction.Abandoned);
            RecordSettlement(messageContext, ConsumerOutcome.Abandoned, exception);
            return;
        }

        // Honor a provider hint only when it is longer than the calculated backoff.
        // Providers such as SQL Server may not supply one.
        var backoff = StoreBackoff.GetDelay(logicalAttempt - 1);
        var useProviderRetryAfter = retryAfter.HasValue && retryAfter.Value > backoff;
        var delay = useProviderRetryAfter ? retryAfter.GetValueOrDefault() : backoff;

        // Past the attempt budget the message is still rescheduled (at the backoff cap), but
        // the store has now been failing for about 20 minutes: that is the signal to alert on.
        // Raised before the settlement so the abandon fallback signals too.
        if (logicalAttempt >= Constants.ServiceBusMaxDeliveryCount)
        {
            LogResolverStoreUnavailable(_logger, exception, reason, endpointId, eventId, sessionId, logicalAttempt);
            RecordStoreUnavailable(endpointId, reason);
        }

        LogResolverStoreWriteFailedSchedulingRedelivery(_logger, reason, delay.TotalSeconds, useProviderRetryAfter ? DelaySource.Provider : DelaySource.Backoff, eventId, sessionId, logicalAttempt, Constants.ServiceBusMaxDeliveryCount);

        try
        {
            await messageContext.ScheduleRedelivery(delay, logicalAttempt, cancellationToken);
        }
        catch (TransientException ex)
        {
            LogResolverFailedToScheduleRedelivery(_logger, ex, eventId, sessionId);
            await messageContext.Abandon(ex);
            RecordStoreRetry(endpointId, reason, RetryAction.Abandoned);
            RecordSettlement(messageContext, ConsumerOutcome.Abandoned, exception);
            return;
        }

        RecordStoreRetry(endpointId, reason, RetryAction.Rescheduled);
        RecordRetryDelay(endpointId, delay, useProviderRetryAfter);
        // Deferred, but a failure: the store did not persist this copy.
        RecordSettlement(messageContext, ConsumerOutcome.Deferred, exception);
    }

    // The store refused the write because the audit row already holds a later outcome:
    // a copy delayed by auto-forward lag, by ScheduleRedelivery, or replayed
    // from the dead-letter queue. Nothing is retried — the row is already correct — but the
    // copy is attributed, because a silent drop is indistinguishable from a lost message.
    private async Task HandleStaleOutcome(
        IMessageContext messageContext,
        MessageEntity messageEntity,
        CancellationToken cancellationToken)
    {
        var deliveryCount = messageContext is IMessageDeliveryContext deliveryContext
            ? Math.Max(1, deliveryContext.DeliveryCount)
            : 1;

        // ThrottleRetryCount > 0 attributes the copy to ScheduleRedelivery; a zero count with
        // DeliveryCount 1 to fan-out lag or a dead-letter replay; DeliveryCount > 1 to a
        // broker redelivery.
        LogResolverIgnoredStale(_logger, messageEntity.MessageType, messageEntity.EndpointId, messageEntity.EventId, messageEntity.SessionId, messageContext.MessageId, messageEntity.EnqueuedTimeUtc, messageContext.ThrottleRetryCount, deliveryCount);

        // Best effort. The audit shows in the WebApp audit listing with no UI change and
        // gives SQL deployments an attribution the store itself cannot log; failing to write
        // it must not turn a harmless stale copy into a redelivery.
        try
        {
            var audit = new MessageAuditEntity
            {
                AuditorName = Constants.ResolverId,
                AuditTimestamp = DateTime.UtcNow,
                AuditType = MessageAuditType.Comment,
                EventId = messageEntity.EventId,
                EndpointId = messageEntity.EndpointId,
                Data = $"Ignored stale {messageEntity.MessageType} {messageContext.MessageId}: the audit row already holds a later outcome.",
            };
            await InstrumentAuditWrite(messageContext, audit, messageEntity.EndpointId, messageEntity.EventTypeId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception auditException)
        {
            LogResolverFailedToRecordTheStale(_logger, auditException, messageEntity.EventId, messageContext.GetMessageIdOrDefault());
        }
    }

    // Fire the state-change notification (provider-neutral). Webhook is no longer
    // the only way for the WebApp to learn about updates; this works for any
    // storage provider including SQL Server which has no Change Feed.
    /// <summary>
    /// Hands an applied failure to the endpoint alert notifier. The message is already settled,
    /// so every exception, including cancellation on host shutdown, is logged and dropped.
    /// </summary>
    private async Task NotifyAlertSubscribers(MessageEntity message, ResolutionStatus status, CancellationToken cancellationToken)
    {
        var context = new EndpointAlertContext
        {
            EndpointId = message.EndpointId,
            EventId = message.EventId,
            EventTypeId = message.EventTypeId,
            SessionId = message.SessionId,
            Status = status,
            ErrorText = status == ResolutionStatus.DeadLettered
                ? message.DeadLetterErrorDescription ?? message.MessageContent?.ErrorContent?.ErrorText
                : message.MessageContent?.ErrorContent?.ErrorText,
            OccurredAtUtc = DateTimeOffset.UtcNow,
        };

        try
        {
            await _alertNotifier.NotifyAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogResolverEndpointAlertNotificationCancelled(_logger, message.EventId);
        }
        catch (Exception ex)
        {
            LogResolverEndpointAlertNotificationFailed(_logger, ex, message.EndpointId, message.EventId);
        }
    }

    // True when the message was refused: stamped, and the endpoint it claims is missing or
    // differs from the stamp. An unstamped message (sent directly to the Resolver topic, or in
    // flight before `nb topology apply` added the stamp) is handled as before; direct sends to
    // the Resolver topic are closed by RBAC, not here.
    private async Task<bool> RejectSourceMismatch(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        var stamp = messageContext.NimBusSource;
        if (string.IsNullOrEmpty(stamp))
        {
            return false;
        }

        var messageType = messageContext.MessageType;
        var claimed = IsRequest(messageType)
            ? messageContext.GetEndpointIdOrDefault()
            : messageContext.GetFromOrDefault();
        if (!string.IsNullOrEmpty(claimed) && string.Equals(stamp, claimed, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        LogResolverRejectedSourceMismatch(_logger, stamp, claimed ?? string.Empty, messageType, messageContext.GetEventIdOrDefault());
        await messageContext.DeadLetter(SourceMismatchDeadLetterReason, null, cancellationToken);
        RecordSettlement(
            messageContext,
            ConsumerOutcome.DeadLettered,
            new InvalidMessageException($"{SourceMismatchDeadLetterReason}: the message claims endpoint '{claimed}' but came through '{stamp}'."));
        return true;
    }

    private async Task NotifyEndpointStateChanged(string endpointId, CancellationToken cancellationToken)
    {
        try { await _notifier.NotifyEndpointStateChangedAsync(endpointId, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception notifyEx) { LogResolverStateChangeNotificationFailed(_logger, notifyEx); }
    }

    // Records how the delivery was settled for the consumer instrumentation, after the
    // settlement call succeeded.
    private static void RecordSettlement(IMessageContext messageContext, string outcome, Exception failure)
    {
        messageContext.SettledOutcome = outcome;
        messageContext.SettledFailure = failure;
    }

    private static void RecordStoreRetry(string? endpoint, string reason, string action) =>
        NimBusMeters.ResolverStoreRetry.Add(1, BuildRetryTags(endpoint,
            new KeyValuePair<string, object?>(MessagingAttributes.NimBusStoreReason, reason),
            new KeyValuePair<string, object?>(MessagingAttributes.NimBusRetryAction, action)));

    private static void RecordStoreUnavailable(string? endpoint, string reason) =>
        NimBusMeters.ResolverStoreUnavailable.Add(1, BuildRetryTags(endpoint,
            new KeyValuePair<string, object?>(MessagingAttributes.NimBusStoreReason, reason)));

    // The delay that was actually applied (max of the Resolver's backoff and the store's
    // RetryAfter hint), i.e. how far the copy was pushed behind its session.
    private static void RecordRetryDelay(string? endpoint, TimeSpan delay, bool fromProvider) =>
        NimBusMeters.ResolverRetryDelay.Record(delay.TotalSeconds, BuildRetryTags(endpoint,
            new KeyValuePair<string, object?>(MessagingAttributes.NimBusDelaySource, fromProvider ? DelaySource.Provider : DelaySource.Backoff)));

    // Same optional-endpoint shape as BuildOutcomeTags so operators can split the
    // retry series per endpoint like every other Resolver instrument.
    private static KeyValuePair<string, object?>[] BuildRetryTags(string? endpoint, params KeyValuePair<string, object?>[] tags)
    {
        if (string.IsNullOrEmpty(endpoint))
            return tags;

        var withEndpoint = new KeyValuePair<string, object?>[tags.Length + 1];
        tags.CopyTo(withEndpoint, 0);
        withEndpoint[tags.Length] = new KeyValuePair<string, object?>(MessagingAttributes.NimBusEndpoint, endpoint);
        return withEndpoint;
    }

    /// <summary>
    /// Routes one heartbeat message. Endpoint answers update the heartbeat store; the
    /// Resolver's own liveness probe settles itself; the copies of endpoint requests
    /// that the Resolver's subscription also receives are dropped.
    /// </summary>
    /// <remarks>
    /// Generic transient storage failures remain unsettled and may eventually be
    /// broker-dead-lettered as MaxDeliveryCountExceeded. Cosmos DB throttling is also
    /// retried in place (never rescheduled: a late copy could overwrite a newer heartbeat):
    /// the Resolver abandons it at every attempt and never dead-letters it itself, so the
    /// broker's delivery count bounds it.
    /// </remarks>
    private async Task HandleHeartbeatMessage(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        if (messageContext.MessageType == MessageType.EventRequest)
        {
            // A heartbeat EventRequest addressed to the Resolver itself is the
            // WebApp's liveness probe; every other one is the copy of an
            // endpoint request the Resolver subscription also receives.
            if (Constants.ResolverId.Equals(messageContext.To, StringComparison.OrdinalIgnoreCase))
            {
                await HandleSelfProbe(messageContext, cancellationToken);
                return;
            }

            LogResolverDroppedHeartbeatRequestCopy(_logger, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault());
            await messageContext.Complete(cancellationToken);
            return;
        }

        var (endpointId, namedEndpoint) = GetHeartbeatEndpointId(messageContext);
        if (namedEndpoint is not null)
        {
            // Stamped by one endpoint's topic but naming another: recorded for neither.
            LogResolverHeartbeatSourceMismatch(_logger, endpointId!, namedEndpoint, messageContext.GetEventIdOrDefault());
            await messageContext.Complete(cancellationToken);
            return;
        }

        if (string.IsNullOrWhiteSpace(endpointId))
        {
            LogResolverHeartbeatResponseWithoutEndpoint(_logger, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault());
            await messageContext.Complete(cancellationToken);
            return;
        }

        if (_metadataStore is null)
        {
            LogResolverHeartbeatStoreNotConfigured(_logger, endpointId, messageContext.GetEventIdOrDefault());
            await messageContext.Complete(cancellationToken);
            return;
        }

        var heartbeat = CreateHeartbeat(messageContext);

        try
        {
            await _metadataStore.SetHeartbeat(heartbeat, endpointId);
        }
        catch (RequestLimitException)
        {
            throw;
        }
        catch (StorageProviderTransientException ex)
        {
            // Return without settling: the session redelivers the message. Heartbeats
            // deliberately skip the scheduled-redelivery path used for event traffic —
            // the next probe supersedes this one anyway.
            LogResolverStorageTemporarilyUnavailable(_logger, ex, endpointId, messageContext.GetEventIdOrDefault());
            RecordSettlement(messageContext, ConsumerOutcome.Abandoned, ex);
            return;
        }

        LogResolverUpdatedHeartbeatEndpointId(_logger, endpointId, heartbeat.EndpointHeartbeatStatus, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault());

        try { await _notifier.NotifyHeartbeatChangedAsync(endpointId, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception notifyEx) { LogResolverHeartbeatNotificationFailed(_logger, notifyEx); }

        await messageContext.Complete(cancellationToken);
    }

    /// <summary>
    /// Answers the WebApp's Resolver liveness probe. Reaching this point already
    /// proves what the probe asks: the host is up, it is draining its Service Bus
    /// session subscription, and — once the write below succeeds — it can reach
    /// the message store. So the probe settles itself here rather than sending a
    /// response back over the bus.
    /// </summary>
    private async Task HandleSelfProbe(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        if (_serviceHealthStore is null)
        {
            LogResolverServiceHealthStoreNotConfigured(_logger, messageContext.GetMessageIdOrDefault());
            await messageContext.Complete(cancellationToken);
            return;
        }

        var content = DeserializeHeartbeat(messageContext);
        var now = DateTime.UtcNow;
        var sentAt = TimestampOrDefault(content.ForwardSendTime, messageContext.EnqueuedTimeUtc);

        var health = new ServiceHealth
        {
            ServiceId = Constants.ResolverId,
            Status = HeartbeatStatus.On,
            Version = GetResolverVersion(),
            LastSeenUtc = now,
            RoundTripMs = sentAt == default ? null : (long?)Math.Max(0, (now - sentAt).TotalMilliseconds),
        };

        try
        {
            await _serviceHealthStore.SetServiceHealth(health);
        }
        catch (RequestLimitException)
        {
            throw;
        }
        catch (StorageProviderTransientException ex)
        {
            LogResolverStorageTemporarilyUnavailableWillReprocess2(_logger, ex, messageContext.GetEventIdOrDefault());
            RecordSettlement(messageContext, ConsumerOutcome.Abandoned, ex);
            return;
        }

        LogResolverAnsweredLivenessProbe(_logger, health.RoundTripMs, health.Version, messageContext.GetMessageIdOrDefault());

        try { await _notifier.NotifyServiceHealthChangedAsync(Constants.ResolverId, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception notifyEx) { LogResolverServiceHealthNotificationFailed(_logger, notifyEx); }

        await messageContext.Complete(cancellationToken);
    }

    private static string GetResolverVersion()
    {
        var assembly = typeof(ResolverService).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // Strip the '+<sha>' source-revision suffix the .NET SDK appends to the
            // informational version; the release identity is the bare package version.
            return informational.Split('+')[0];
        }

        return assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private static bool IsHeartbeat(IReceivedMessage message)
    {
        var eventTypeId = message.EventTypeId
            ?? message.MessageContent?.EventContent?.EventTypeId;
        return eventTypeId?.Equals(CoreHeartbeat.EventTypeId, StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// Attributes a heartbeat answer to an endpoint. The endpoint the payload names wins
    /// over the message's <c>From</c> — <c>ResponseService.CreateResponse</c> is static
    /// and does not stamp <c>From</c>, so a response from an older or hand-rolled
    /// emitter can arrive with it blank while the payload always carries the endpoint
    /// the SDK answered for.
    /// </summary>
    // The endpoint a heartbeat answer is recorded for. A stamped answer belongs to the stamp;
    // the endpoint its body names is accepted only when it is the same endpoint, and a
    // different one is returned as MismatchedEndpoint so the answer is recorded for neither.
    // An unstamped answer keeps the body endpoint, then From.
    private static (string? EndpointId, string? MismatchedEndpoint) GetHeartbeatEndpointId(IReceivedMessage message)
    {
        var content = DeserializeHeartbeat(message);
        var stamp = message.NimBusSource;
        if (string.IsNullOrEmpty(stamp))
        {
            return (!string.IsNullOrWhiteSpace(content.Endpoint) ? content.Endpoint : message.From, null);
        }

        return string.IsNullOrWhiteSpace(content.Endpoint) || string.Equals(content.Endpoint, stamp, StringComparison.OrdinalIgnoreCase)
            ? (stamp, null)
            : (stamp, content.Endpoint);
    }

    private static Heartbeat CreateHeartbeat(IReceivedMessage message)
    {
        var content = DeserializeHeartbeat(message);
        var now = DateTime.UtcNow;
        // The send time is the sender's claim; the broker's enqueued time bounds it, so a
        // heartbeat dated in the future cannot pin an endpoint's status (the SQL store ranks
        // heartbeats by start time).
        var enqueued = TimestampOrDefault(message.EnqueuedTimeUtc, now);
        var sent = TimestampOrDefault(content.ForwardSendTime, enqueued);
        return new Heartbeat
        {
            MessageId = !string.IsNullOrWhiteSpace(message.CorrelationId)
                ? message.CorrelationId
                : message.MessageId,
            StartTime = sent > enqueued ? enqueued : sent,
            ReceivedTime = TimestampOrDefault(content.ForwardReceivedTime, now),
            EndTime = now,
            SdkVersion = content.SdkVersion ?? string.Empty,
            EndpointHeartbeatStatus = message.MessageType switch
            {
                MessageType.ResolutionResponse => HeartbeatStatus.On,
                MessageType.UnsupportedResponse => HeartbeatStatus.Unsupported,
                MessageType.ErrorResponse => HeartbeatStatus.Off,
                MessageType.DeferralResponse => HeartbeatStatus.Off,
                _ => HeartbeatStatus.Unknown,
            },
        };
    }

    private static CoreHeartbeat DeserializeHeartbeat(IReceivedMessage message)
    {
        var json = message.MessageContent?.EventContent?.EventJson;
        if (string.IsNullOrWhiteSpace(json))
        {
            return new CoreHeartbeat();
        }

        try
        {
            return JsonConvert.DeserializeObject<CoreHeartbeat>(json) ?? new CoreHeartbeat();
        }
        catch (JsonException)
        {
            // A malformed probe payload still proves the endpoint answered; fall back
            // to the empty shape so attribution and timings degrade rather than fail.
            return new CoreHeartbeat();
        }
    }

    private static DateTime TimestampOrDefault(DateTime value, DateTime fallback) =>
        value == default ? fallback : value;

    private static MessageEntity CreateMessageEntity(IReceivedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var (endpointId, endpointRole) = DetermineEndpoint(message);

        return new MessageEntity
        {
            EventId = message.EventId,
            MessageId = message.MessageId,
            OriginatingMessageId = message.OriginatingMessageId,
            ParentMessageId = message.ParentMessageId,
            // A request is attributed by To, so From is only recorded. A request put on an
            // endpoint topic by hand (e.g. resubmitted from a dead-letter queue with a broker
            // tool) bypasses the forward rule that stamps From; record its audit copy under
            // the originating endpoint instead of dead-lettering it (never null: stored rows
            // have always had a From). A response is attributed BY From, so there it stays
            // required.
            From = IsRequest(message.MessageType)
                ? message.GetFromOrDefault() ?? message.OriginatingFrom ?? Constants.Self
                : message.From,
            To = message.To,
            OriginatingFrom = message.OriginatingFrom,
            SessionId = message.SessionId,
            CorrelationId = message.CorrelationId,
            EnqueuedTimeUtc = message.EnqueuedTimeUtc,
            MessageContent = message.MessageContent,
            MessageType = message.MessageType,
            EndpointId = endpointId!,
            EndpointRole = endpointRole,
            DeadLetterErrorDescription = message.DeadLetterErrorDescription,
            DeadLetterReason = message.DeadLetterReason,
            EventTypeId = message.EventTypeId ?? message.MessageContent?.EventContent?.EventTypeId!,
            // Per-message timings carried on the response message by the
            // subscriber. Null on EventRequest / original publishes.
            QueueTimeMs = message.QueueTimeMs,
            ProcessingTimeMs = message.ProcessingTimeMs,
            // SDK retry attempt stamped on the wire (RetryRequest and the responses
            // that echo it); CreateUnresolvedEvent copies it onto the audit row.
            RetryCount = message.RetryCount,
            // PendingHandoff metadata. Sub-status is set only on the
            // PendingHandoffResponse audit row (the original Pending+Handoff
            // entry); the Manager-issued HandoffCompleted/HandoffFailed
            // requests are recorded as plain Pending so the subsequent
            // ResolutionResponse / ErrorResponse can flip the original.
            HandoffReason = message.HandoffReason,
            ExternalJobId = message.ExternalJobId,
            ExpectedBy = message.ExpectedBy,
            PendingSubStatus = message.MessageType == MessageType.PendingHandoffResponse ? "Handoff" : null,
            // CloudEvents identity carried on the response from a CloudEvents-consuming
            // subscriber; null for native messages.
            CloudEventId = message.CloudEventId,
            CloudEventSource = message.CloudEventSource,
            CloudEventType = message.CloudEventType,
            CloudEventSubject = message.CloudEventSubject,
        };
    }

    /// <summary>
    /// Determines the endpoint ID and role based on message properties.
    /// </summary>
    /// <remarks>
    /// A request (see <see cref="IsRequest"/>) is addressed to the subscriber, so its endpoint
    /// is <c>To</c>; anything else is a response from the subscriber, so its endpoint is
    /// <c>From</c>. A stamped message (non-empty <see cref="UserPropertyName.NimBusSource"/>)
    /// is attributed to the stamp instead: the Resolver has already checked that the claimed
    /// endpoint matches it case-insensitively, and the stamp's spelling comes from the topology,
    /// not the sender, so one endpoint's history is never split across spellings. The role is
    /// always <see cref="EndpointRole.Subscriber"/>.
    /// </remarks>
    internal static (string? endpointId, EndpointRole role) DetermineEndpoint(IReceivedMessage message)
    {
        var stamp = message.NimBusSource;
        if (!string.IsNullOrEmpty(stamp))
        {
            return (stamp, EndpointRole.Subscriber);
        }

        return (IsRequest(message.MessageType) ? message.To : message.From, EndpointRole.Subscriber);
    }

    // Failure-path variant of DetermineEndpoint: To, From or the message type may be absent on
    // the wire, and a missing endpoint only drops the metric tag.
    private static string? DetermineEndpointOrDefault(IReceivedMessage message)
    {
        try { return DetermineEndpoint(message).endpointId; }
        catch (InvalidMessageException) { return null; }
    }

    // The entry log's event type: the property, else the body's, else null when neither is readable.
    private static string? GetEventTypeIdOrDefault(IReceivedMessage message)
    {
        try { return message.EventTypeId ?? message.MessageContent?.EventContent?.EventTypeId; }
        catch (InvalidMessageException) { return null; }
    }

    private static bool IsRequest(MessageType messageType) =>
        messageType == MessageType.EventRequest ||
        messageType == MessageType.ContinuationRequest ||
        messageType == MessageType.RetryRequest ||
        messageType == MessageType.ResubmissionRequest ||
        messageType == MessageType.SkipRequest ||
        messageType == MessageType.HandoffCompletedRequest ||
        messageType == MessageType.HandoffFailedRequest;

    private UnresolvedEvent CreateUnresolvedEvent(MessageEntity message, long? processingTimeMsOverride = null)
    {
        return new UnresolvedEvent
        {
            UpdatedAt = DateTime.UtcNow,
            EnqueuedTimeUtc = message.EnqueuedTimeUtc,

            EventId = message.EventId,
            SessionId = message.SessionId,
            CorrelationId = message.CorrelationId,

            ResolutionStatus = GetResultingStatus(message),
            EndpointRole = message.EndpointRole,
            EndpointId = message.EndpointId,
            RetryCount = message.RetryCount,
            RetryLimit = message.RetryLimit,
            MessageType = message.MessageType,
            DeadLetterReason = message.DeadLetterReason,
            DeadLetterErrorDescription = message.DeadLetterErrorDescription,

            LastMessageId = message.MessageId,
            OriginatingMessageId = message.OriginatingMessageId,
            ParentMessageId = message.ParentMessageId,
            Reason = message.MessageType == MessageType.SkipResponse
                ? message.MessageContent?.ErrorContent?.ErrorText
                : message.DeadLetterErrorDescription,
            OriginatingFrom = message.OriginatingFrom,

            EventTypeId = message.EventTypeId,
            To = message.To,
            From = message.From,
            MessageContent = message.MessageContent!,
            QueueTimeMs = message.QueueTimeMs,
            // For terminal settlement of an event that went through async
            // handoff, override the per-hop handler duration with the
            // wall-clock span from the original EventRequest. The raw value
            // remains on the per-message MessageEntity row for auditing.
            ProcessingTimeMs = processingTimeMsOverride ?? message.ProcessingTimeMs,
            // PendingHandoff metadata: copy through from the projected
            // MessageEntity so the UnresolvedEvent (i.e. the audit row
            // surfaced by the WebApp) carries them too.
            PendingSubStatus = message.PendingSubStatus,
            HandoffReason = message.HandoffReason,
            ExternalJobId = message.ExternalJobId,
            ExpectedBy = message.ExpectedBy,
            // Surface CloudEvents identity on the tracking record (null for native).
            CloudEventId = message.CloudEventId,
            CloudEventSource = message.CloudEventSource,
            CloudEventType = message.CloudEventType,
            CloudEventSubject = message.CloudEventSubject,
        };
    }

    // Returns the wall-clock duration since the original EventRequest's
    // EnqueuedTimeUtc when settling a terminal response (Resolution/Error)
    // for an event that previously emitted a PendingHandoffResponse.
    // Returns null otherwise so the regular per-hop ProcessingTimeMs wins.
    // The store answers with a narrow query (handoff exists + earliest EventRequest enqueue
    // time) instead of the full history with its payloads.
    private async Task<long?> ComputeHandoffWallClockMsIfTerminal(MessageEntity message)
    {
        if (message.MessageType != MessageType.ResolutionResponse &&
            message.MessageType != MessageType.ErrorResponse)
        {
            return null;
        }

        var eventRequestEnqueuedUtc = await _store.GetHandoffEventRequestEnqueuedTime(message.EventId);
        if (eventRequestEnqueuedUtc is null)
        {
            return null;
        }

        return (long)Math.Max(0, (DateTime.UtcNow - eventRequestEnqueuedUtc.Value).TotalMilliseconds);
    }

    /// <summary>
    /// Projects the message onto the audit row. <c>Applied</c> is the store's answer:
    /// false means <c>StaleWriteGuard</c> refused the write because the row
    /// already holds a later outcome. A status with no upload handler writes nothing and
    /// counts as applied, exactly as before.
    /// </summary>
    private async Task<(ResolutionStatus Status, bool Applied)> UpdateState(MessageEntity message)
    {
        ResolutionStatus status = GetResultingStatus(message);
        long? wallClockMs = await ComputeHandoffWallClockMsIfTerminal(message);
        UnresolvedEvent unresolvedEvent = CreateUnresolvedEvent(message, wallClockMs);

        var statusHandlers = new Dictionary<ResolutionStatus, Func<Task<bool>>>
        {
            [ResolutionStatus.Completed] = () => _store.UploadCompletedMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
            [ResolutionStatus.Skipped] = () => _store.UploadSkippedMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
            [ResolutionStatus.Failed] = () => _store.UploadFailedMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
            [ResolutionStatus.Deferred] = () => _store.UploadDeferredMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
            [ResolutionStatus.Pending] = () => _store.UploadPendingMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
            [ResolutionStatus.DeadLettered] = () => _store.UploadDeadletteredMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
            [ResolutionStatus.Unsupported] = () => _store.UploadUnsupportedMessage(message.EventId, message.SessionId, message.EndpointId, unresolvedEvent),
        };

        if (statusHandlers.TryGetValue(status, out var handler))
        {
            return (status, await InstrumentOutcomeWrite(message.EndpointId, status, handler));
        }

        return (status, true);
    }

    private async Task InstrumentAuditWrite(
        IReceivedMessage message,
        MessageAuditEntity audit,
        string? endpointId = null,
        string? eventTypeId = null)
    {
        var auditType = audit.AuditType.ToString().ToLowerInvariant();
        // RetryRequest is a request type, so DetermineEndpoint resolves to the stamp or
        // message.To; a caller that already knows the endpoint (the stale-copy audit)
        // passes it explicitly.
        var endpoint = endpointId ?? DetermineEndpointOrDefault(message);
        var startTimestamp = Stopwatch.GetTimestamp();
        using var activity = NimBusActivitySources.Resolver.StartActivity(
            "NimBus.Resolver.RecordAudit", ActivityKind.Internal);
        if (activity is not null)
        {
            if (!string.IsNullOrEmpty(endpoint))
                activity.SetTag(MessagingAttributes.NimBusEndpoint, endpoint);
            activity.SetTag(MessagingAttributes.NimBusAuditType, auditType);
        }

        string? errorType = null;
        try
        {
            await _store.StoreMessageAudit(message.EventId, audit, endpointId, eventTypeId);
            activity?.SetStatus(ActivityStatusCode.Ok);
        }
        catch (Exception ex)
        {
            errorType = ex.GetType().FullName;
            if (activity is not null)
            {
                activity.SetStatus(ActivityStatusCode.Error, ex.Message);
                activity.SetTag(MessagingAttributes.ErrorType, errorType);
            }
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            var tags = BuildAuditTags(endpoint, auditType, errorType);
            NimBusMeters.ResolverWriteDuration.Record(elapsed, tags);
            NimBusMeters.ResolverAuditWritten.Add(1, tags);
        }
    }

    private static async Task<bool> InstrumentOutcomeWrite(string endpointId, ResolutionStatus status, Func<Task<bool>> handler)
    {
        var outcome = status.ToString().ToLowerInvariant();
        var startTimestamp = Stopwatch.GetTimestamp();
        using var activity = NimBusActivitySources.Resolver.StartActivity(
            "NimBus.Resolver.RecordOutcome", ActivityKind.Internal);
        if (activity is not null)
        {
            if (!string.IsNullOrEmpty(endpointId))
                activity.SetTag(MessagingAttributes.NimBusEndpoint, endpointId);
            activity.SetTag(MessagingAttributes.NimBusOutcome, outcome);
        }

        string? errorType = null;
        var applied = false;
        try
        {
            applied = await handler();
            activity?.SetTag(MessagingAttributes.NimBusOutcomeApplied, applied);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return applied;
        }
        catch (Exception ex)
        {
            errorType = ex.GetType().FullName;
            if (activity is not null)
            {
                activity.SetStatus(ActivityStatusCode.Error, ex.Message);
                activity.SetTag(MessagingAttributes.ErrorType, errorType);
            }
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            var tags = BuildOutcomeTags(endpointId, outcome, errorType);
            NimBusMeters.ResolverWriteDuration.Record(elapsed, tags);

            // A refusal is not a write: it is a successful call that deliberately stored
            // nothing, so counting it under outcome_written would report a stale copy as a
            // fresh outcome. A *failed* write keeps counting there, carrying its error_type
            // tag — that pairing is how the write error rate is read, and moving failures to
            // outcome_ignored would hide them behind a counter named for stale copies.
            // Dashboards that used outcome_written as throughput should sum
            // outcome_written + outcome_ignored.
            if (applied || errorType is not null)
            {
                NimBusMeters.ResolverOutcomeWritten.Add(1, tags);
            }
            else
            {
                NimBusMeters.ResolverOutcomeIgnored.Add(1, tags);
            }
        }
    }

    private static KeyValuePair<string, object?>[] BuildOutcomeTags(string? endpoint, string outcome, string? errorType)
    {
        var tags = new List<KeyValuePair<string, object?>>(3)
        {
            new(MessagingAttributes.NimBusOutcome, outcome),
        };
        if (!string.IsNullOrEmpty(endpoint))
            tags.Add(new KeyValuePair<string, object?>(MessagingAttributes.NimBusEndpoint, endpoint));
        if (!string.IsNullOrEmpty(errorType))
            tags.Add(new KeyValuePair<string, object?>(MessagingAttributes.ErrorType, errorType));
        return tags.ToArray();
    }

    private static KeyValuePair<string, object?>[] BuildAuditTags(string? endpoint, string auditType, string? errorType)
    {
        var tags = new List<KeyValuePair<string, object?>>(3)
        {
            new(MessagingAttributes.NimBusAuditType, auditType),
        };
        if (!string.IsNullOrEmpty(endpoint))
            tags.Add(new KeyValuePair<string, object?>(MessagingAttributes.NimBusEndpoint, endpoint));
        if (!string.IsNullOrEmpty(errorType))
            tags.Add(new KeyValuePair<string, object?>(MessagingAttributes.ErrorType, errorType));
        return tags.ToArray();
    }

    private ResolutionStatus GetResultingStatus(MessageEntity message)
    {
        if (message.DeadLetterErrorDescription != null)
        {
            return ResolutionStatus.DeadLettered;
        }

        if (MessageTypeToStatusMap.TryGetValue(message.MessageType, out var status))
        {
            return status;
        }

        throw new ArgumentException($"Unexpected {nameof(MessageType)} {message.MessageType}", nameof(message));
    }


    [LoggerMessage(Level = LogLevel.Trace, Message = "Resolver: Handle {EventTypeId} EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogResolverHandleEventId(ILogger logger, string? eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Updated Endpoint EndpointId:{EndpointId}, Status:{Status}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogResolverUpdatedEndpointEndpointId(ILogger logger, string endpointId, ResolutionStatus status, string eventId, string messageId, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Resolver: Transient exception EventId:{EventId}")]
    private static partial void LogResolverTransientExceptionEventId(ILogger logger, Exception exception, string? eventId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Resolver: Failed to handle message, add to DeadLetter. EventId:{EventId}")]
    private static partial void LogResolverFailedToHandleMessage(ILogger logger, Exception exception, string? eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Store write failed ({Reason}). EventId:{EventId}, SessionId:{SessionId}, LogicalAttempt:{LogicalAttempt}/{MaxAttempts}, DeliveryCount:{DeliveryCount}")]
    private static partial void LogResolverStoreWriteFailed(ILogger logger, Exception? exception, string reason, string? eventId, string? sessionId, int logicalAttempt, int maxAttempts, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Store unavailable ({Reason}); still rescheduling, never dead-lettering. EndpointId:{EndpointId}, EventId:{EventId}, SessionId:{SessionId}, LogicalAttempt:{LogicalAttempt}")]
    private static partial void LogResolverStoreUnavailable(ILogger logger, Exception? exception, string reason, string? endpointId, string? eventId, string? sessionId, int logicalAttempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Heartbeat store write failed ({Reason}); leaving it for the session to redeliver. EventId:{EventId}, SessionId:{SessionId}")]
    private static partial void LogResolverHeartbeatStoreWriteFailed(ILogger logger, Exception? exception, string reason, string? eventId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Store write failed ({Reason}). Scheduling redelivery in {DelaySeconds}s ({DelaySource}). EventId:{EventId}, SessionId:{SessionId}, LogicalAttempt:{LogicalAttempt}/{MaxAttempts}")]
    private static partial void LogResolverStoreWriteFailedSchedulingRedelivery(ILogger logger, string reason, double delaySeconds, string delaySource, string? eventId, string? sessionId, int logicalAttempt, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Failed to schedule redelivery. Abandoning for retry. EventId:{EventId}, SessionId:{SessionId}")]
    private static partial void LogResolverFailedToScheduleRedelivery(ILogger logger, Exception exception, string? eventId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Ignored stale {MessageType}; audit row already reflects a later state. EndpointId:{EndpointId}, EventId:{EventId}, SessionId:{SessionId}, MessageId:{MessageId}, EnqueuedTimeUtc:{EnqueuedTimeUtc}, ThrottleRetryCount:{ThrottleRetryCount}, DeliveryCount:{DeliveryCount}")]
    private static partial void LogResolverIgnoredStale(ILogger logger, MessageType messageType, string endpointId, string eventId, string sessionId, string messageId, DateTime enqueuedTimeUtc, int throttleRetryCount, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Failed to record the stale-copy audit (non-fatal). EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogResolverFailedToRecordTheStale(ILogger logger, Exception exception, string eventId, string? messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Endpoint alert notification cancelled by shutdown. EventId:{EventId}")]
    private static partial void LogResolverEndpointAlertNotificationCancelled(ILogger logger, string eventId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Resolver: Endpoint alert notification failed (non-fatal). EndpointId:{EndpointId}, EventId:{EventId}")]
    private static partial void LogResolverEndpointAlertNotificationFailed(ILogger logger, Exception exception, string endpointId, string eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: state-change notification failed (non-fatal)")]
    private static partial void LogResolverStateChangeNotificationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Resolver: Dropped Heartbeat request copy. EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogResolverDroppedHeartbeatRequestCopy(ILogger logger, string? eventId, string? messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Heartbeat response without endpoint. EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogResolverHeartbeatResponseWithoutEndpoint(ILogger logger, string? eventId, string? messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: heartbeat store not configured; completing without recording. EndpointId:{EndpointId}, EventId:{EventId}")]
    private static partial void LogResolverHeartbeatStoreNotConfigured(ILogger logger, string endpointId, string? eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Storage temporarily unavailable, will reprocess heartbeat. EndpointId:{EndpointId}, EventId:{EventId}")]
    private static partial void LogResolverStorageTemporarilyUnavailable(ILogger logger, Exception exception, string endpointId, string? eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Updated Heartbeat EndpointId:{EndpointId}, Status:{Status}, EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogResolverUpdatedHeartbeatEndpointId(ILogger logger, string endpointId, HeartbeatStatus status, string? eventId, string? messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: heartbeat notification failed (non-fatal)")]
    private static partial void LogResolverHeartbeatNotificationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: service health store not configured; completing liveness probe without recording. MessageId:{MessageId}")]
    private static partial void LogResolverServiceHealthStoreNotConfigured(ILogger logger, string? messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Storage temporarily unavailable, will reprocess liveness probe. EventId:{EventId}")]
    private static partial void LogResolverStorageTemporarilyUnavailableWillReprocess2(ILogger logger, Exception exception, string? eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolver: Answered liveness probe. RoundTripMs:{RoundTripMs}, Version:{Version}, MessageId:{MessageId}")]
    private static partial void LogResolverAnsweredLivenessProbe(ILogger logger, long? roundTripMs, string version, string? messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Rejected message: stamped source '{StampedSource}' differs from claimed endpoint '{ClaimedEndpoint}'. MessageType:{MessageType}, EventId:{EventId}")]
    private static partial void LogResolverRejectedSourceMismatch(ILogger logger, string stampedSource, string claimedEndpoint, MessageType messageType, string? eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: Ignored heartbeat stamped by '{StampedSource}' naming endpoint '{NamedEndpoint}'. EventId:{EventId}")]
    private static partial void LogResolverHeartbeatSourceMismatch(ILogger logger, string stampedSource, string namedEndpoint, string? eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resolver: service health notification failed (non-fatal)")]
    private static partial void LogResolverServiceHealthNotificationFailed(ILogger logger, Exception exception);
}
