using NimBus.Core.Diagnostics;
using NimBus.Core.Events;
using NimBus.Core.Extensions;
using NimBus.Core.Inbox;
using NimBus.Core.Messages.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.Core.Messages;

public partial class StrictMessageHandler : MessageHandler
{
    // Once a delivery's outcome is decided, its settlement runs to the end on this token
    // instead of the caller's: every response, session-state change, park, completion and
    // retry schedule, and the reads between them. The caller's token is the processor's, and
    // the receiver cancels it by stopping the processor, for example when the endpoint circuit
    // opens because of failures in other sessions. A sequence abandoned half-way leaves state
    // that nothing repairs: an ErrorResponse sent and the session blocked, but the message
    // neither completed nor its retry scheduled. Only the reads that choose a path (the inbox
    // pre-check and the session guards) and the handler itself observe the caller's token, so
    // a stop that arrives before the outcome is decided still leaves the delivery unsettled
    // for redelivery. Each settlement call stays bounded by the transport's own timeout.
    private static CancellationToken SettlementToken => CancellationToken.None;

    // How long a drain requested for events parked behind replays may take before the next such
    // event requests another (see ParkBehindReplays). Well beyond a drain's normal round trip; a
    // request that expires early only costs one drain that finds nothing to replay.
    private static readonly TimeSpan DrainRequestTimeout = TimeSpan.FromMinutes(2);

    private readonly IEventContextHandler _eventContextHandler;
    private readonly IResponseService _responseService;
    private readonly IRetryPolicyProvider? _retryPolicyProvider;
    private readonly IFailureDispositionClassifier _failureDispositionClassifier;
    private readonly InboxDuplicateDetector? _inboxDuplicateDetector;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrictMessageHandler"/> class.
    /// Only the event context handler and response service are required; every other
    /// dependency is optional and defaults to "not configured".
    /// </summary>
    /// <param name="eventContextHandler">The event context handler.</param>
    /// <param name="responseService">The response service.</param>
    /// <param name="logger">The logger; a no-op logger when omitted.</param>
    /// <param name="retryPolicyProvider">The retry policy provider; no retries when omitted.</param>
    /// <param name="pipeline">The message pipeline.</param>
    /// <param name="lifecycleNotifier">The message lifecycle notifier.</param>
    /// <param name="failureDispositionClassifier">
    /// The failure disposition classifier; every handler failure is retried when omitted.
    /// </param>
    /// <param name="inboxDuplicateDetector">
    /// The optional inbox duplicate detector, consulted before the session-state guards so a
    /// redelivered duplicate is surfaced as a duplicate even when session state moved on.
    /// </param>
    public StrictMessageHandler(
        IEventContextHandler eventContextHandler,
        IResponseService responseService,
        ILogger? logger = null,
        IRetryPolicyProvider? retryPolicyProvider = null,
        MessagePipeline? pipeline = null,
        MessageLifecycleNotifier? lifecycleNotifier = null,
        IFailureDispositionClassifier? failureDispositionClassifier = null,
        InboxDuplicateDetector? inboxDuplicateDetector = null)
        : base(logger ?? NullLogger.Instance, pipeline!, lifecycleNotifier!, responseService)
    {
        _eventContextHandler = eventContextHandler;
        _responseService = responseService;
        _retryPolicyProvider = retryPolicyProvider;
        _failureDispositionClassifier = failureDispositionClassifier ?? new DefaultFailureDispositionClassifier();
        _inboxDuplicateDetector = inboxDuplicateDetector;
        _logger = logger ?? NullLogger.Instance;
    }

    public override async Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                LogHandlingEventRequest(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }

            // Answered before the inbox pre-check and the session guard: a heartbeat is a
            // liveness probe, not business traffic. It must reach the reply even when the
            // session is blocked by a failed event (otherwise a stuck endpoint would look
            // dead), and it must never be recorded for inbox deduplication — every probe
            // carries a fresh id and consuming inbox rows for them is pure waste.
            if (IsHeartbeat(messageContext))
            {
                await _responseService.SendHeartbeatResolutionResponse(messageContext, SettlementToken);
                await CompleteMessage(messageContext);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    LogProcessedHeartbeat(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
                }
                return;
            }

            // A replay carries its DeferralSequence. A drain from an earlier version strips it,
            // but keeps the InboxMessageId that every parked copy carries (and no new event
            // does), so such a replay still goes through the replay guard below. Only a replay
            // with its sequence advances the replay position.
            var replaySequence = messageContext.DeferralSequence;
            var isReplay = replaySequence is not null || messageContext.GetInboxMessageIdOrDefault() is not null;
            if (replaySequence is { } sequence)
                await RecordReplay(messageContext, sequence);

            // Inbox pre-check ahead of the session guard: a recorded EventRequest that
            // redelivers while its session is blocked by another event must surface as a
            // duplicate skip, not defer behind the blocker.
            if (await IsInboxDuplicate(messageContext, cancellationToken))
            {
                await SendDuplicateResponseAndComplete(messageContext, "DuplicateDetected");
                return;
            }

            // Session guard: an event defers behind the event that blocks its session, except
            // a delivery of the blocking event itself.
            var blockedBy = await messageContext.GetBlockedByEventId(cancellationToken);
            if (IsThisEvent(messageContext, blockedBy))
            {
                await CompleteRedeliveryOfBlockingEvent(messageContext);
                return;
            }

            if (!string.IsNullOrEmpty(blockedBy))
                throw new SessionBlockedException($"Session {messageContext.SessionId} is blocked by {blockedBy}", blockedBy);

            // Replay guard: after an unblock, the parked messages are republished to the back
            // of the topic, so a new event can arrive before their replays. It parks behind
            // them instead of overtaking them. Replays themselves go through, in order.
            if (!isReplay && await messageContext.HasUnreplayedDeferredMessages(cancellationToken))
            {
                await ParkBehindReplays(messageContext);
                return;
            }

            var discardedFailure = await HandleEventContent(messageContext, cancellationToken);
            if (discardedFailure is not null)
            {
                await DiscardMessage(messageContext, discardedFailure);
                return;
            }

            if (messageContext.HandlerOutcome == HandlerOutcome.DuplicateDetected)
            {
                await SendDuplicateResponseAndComplete(messageContext, "DuplicateDetected");
                return;
            }

            // PendingHandoff branch — handler handed off to an external system.
            // Block the session first so siblings defer and a fast external settlement
            // can land, send PendingHandoffResponse, and skip the usual ResolutionResponse.
            // If HandleEventContent threw, execution never reaches here — the catch
            // branches below own it.
            if (messageContext.HandlerOutcome == HandlerOutcome.PendingHandoff)
            {
                await ParkPendingHandoff(messageContext, requestName: null);
                return;
            }

            await SendResolutionResponse(messageContext);
            await CompleteMessage(messageContext);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                LogProcessedEventRequest(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
        catch (EventHandlerNotFoundException exception)
        {
            messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
            LogFailedToHandleEvent(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            await SendUnsupportedResponse(messageContext);
            await CompleteMessage(messageContext);
        }
        catch (SessionBlockedException exception)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogSessionBlockedDeferring(_logger, exception.BlockedByEventId, exception.Message, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
            await SendDeferralResponse(messageContext, exception);
            await DeferMessageToSubscription(messageContext);
            throw;
        }
        catch (EventContextHandlerException exception)
        {
            LogFailedToHandleEvent(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            // Block the session before publishing ErrorResponse so the broker session lock
            // fences out stale/lock-lost workers and any immediate operator recovery sees
            // the session already blocked. If SendErrorResponse fails, roll back the block
            // best-effort so a transient abandon retries cleanly (instead of hitting
            // CompleteRedeliveryOfBlockingEvent with no ErrorResponse and no retry) and a
            // non-transient dead-letter does not leave the session permanently blocked.
            await BlockSession(messageContext);
            try
            {
                await SendErrorResponse(messageContext, exception);
            }
            catch
            {
                await TryUnblockSession(messageContext);
                throw;
            }
            // The retry is scheduled before the delivery is completed: a completion that fails
            // (a lost lock) redelivers the event, and that redelivery finds the session blocked
            // by it and completes without scheduling a second retry. Completed first, a failed
            // completion would lose the retry, and a failed schedule would reach the
            // dead-letter path with the delivery already settled.
            await CheckForRetry(messageContext, exception);
            await CompleteMessage(messageContext);
            throw;
        }
    }

    public override async Task HandleRetryRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogHandlingRetryRequest(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }

            // Inbox pre-check ahead of the blocked-by-this guard: a successfully handled
            // RetryRequest leaves its session unblocked, so its redelivery would otherwise
            // fail the guard and complete with a normal response, hiding the duplicate. When
            // the crash happened between recording and unblocking, the session is still
            // blocked by this event — release it and drain deferred siblings before
            // completing the duplicate, or the session would stay blocked forever. Because
            // RetryRequest never creates a Pending row in the Resolver, the tracking row is
            // still Failed and refuses a DuplicateDetected skip; when the block still belongs
            // to this retry's original source delivery (BlockedByMessageId matches
            // InboxMessageId and the retry has its own distinct MessageId), finish with
            // ResolutionResponse while preserving the duplicate telemetry and settlement
            // outcome. Losing the lock before UnblockSession permits recovery on redelivery;
            // crashing after UnblockSession and before SendResolutionResponse can still leave
            // the row Failed, losing the lock after UnblockSession does not prevent sending
            // ResolutionResponse, and a second ResolutionResponse with a fresh id can replace
            // timings and payload on the Completed row. When the crash happened between
            // unblocking and the deferred drain, the session is not blocked at all — the
            // duplicate path is then the only remaining drain trigger, so run it here. A
            // session blocked by an unrelated later event is left alone; that blocker owns
            // the drain.
            if (await IsInboxDuplicate(messageContext, cancellationToken))
            {
                var recoverResolution = false;
                if (await messageContext.IsSessionBlockedByThis(cancellationToken))
                {
                    var blockedByMessageId = await messageContext.GetBlockedByMessageId(cancellationToken);
                    recoverResolution = MatchesRetrySourceBlock(messageContext, blockedByMessageId);

                    await UnblockSession(messageContext);
                    await ContinueWithAnyDeferredMessages(messageContext);
                }
                else
                {
                    await ResumeDrainIfSessionUnblocked(
                        messageContext, await messageContext.GetBlockedByEventId(cancellationToken));
                }

                if (recoverResolution)
                {
                    await CompleteRecoveredRetryDuplicate(messageContext);
                    return;
                }

                await SendDuplicateResponseAndComplete(messageContext, "RetryRequest DuplicateDetected");
                return;
            }

            await VerifySessionIsBlockedByThis(messageContext, cancellationToken);
            var discardedFailure = await HandleEventContent(messageContext, cancellationToken);

            // Park BEFORE unblocking: falling through would drain deferred siblings
            // and send a ResolutionResponse, falsely completing the handoff.
            if (discardedFailure is null && messageContext.HandlerOutcome == HandlerOutcome.PendingHandoff)
            {
                await ParkPendingHandoff(messageContext, "RetryRequest");
                return;
            }

            await UnblockSession(messageContext);
            await ContinueWithAnyDeferredMessages(messageContext);
            if (discardedFailure is not null)
            {
                await DiscardMessage(messageContext, discardedFailure);
                return;
            }
            if (messageContext.HandlerOutcome == HandlerOutcome.DuplicateDetected)
            {
                await SendDuplicateResponseAndComplete(messageContext, "RetryRequest DuplicateDetected");
                return;
            }
            await SendResolutionResponse(messageContext);
            await CompleteMessage(messageContext);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogProcessedRetryRequest(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
        catch (SessionBlockedException exception)
        {
            // The event no longer blocks its session: it was resubmitted or skipped meanwhile, or
            // this is a redelivery of a retry whose earlier delivery already handled it and
            // unblocked the session. The retry is answered as resolved without running the
            // handler. In the redelivery case that earlier delivery may have stopped before
            // requesting the drain, and without an inbox nothing else would request it, so repair
            // the gap here as HandleSkipRequest does.
            messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogRetryRequestSessionNotBlockedByEvent(_logger, exception.BlockedByEventId, exception.Message, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
            await ResumeDrainIfSessionUnblocked(messageContext, exception.BlockedByEventId);
            await SendResolutionResponse(messageContext);
            await CompleteMessage(messageContext);
        }
        catch (EventContextHandlerException exception)
        {
            LogFailedToHandleRetryRequest(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            await SendErrorResponse(messageContext, exception);
            // Scheduled before completing, as in HandleEventRequest. A completion that fails
            // redelivers this RetryRequest while the session is still blocked by its event, so
            // it runs again and can schedule a second retry with the same retry count. Whichever
            // of the two arrives later either finds the session unblocked and is answered as
            // resolved without running the handler, or runs as one more attempt; the retry count
            // still bounds the attempts by the policy's MaxRetries.
            await CheckForRetry(messageContext, exception);
            await CompleteMessage(messageContext);
            // Settled here rather than rethrown: report the failure through the context so
            // pipeline behaviors (the circuit breaker recorder) do not see a success.
            messageContext.HandledFailure = exception;
            RecordSettlement(messageContext, ConsumerOutcome.Failed, exception);
        }
    }

    public override async Task HandleResubmissionRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogHandlingResubmission(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
            AuthorizeManagerRequest(messageContext);

            // Inbox pre-check: the decorator at the handler seam is record-only in hosted
            // compositions (one check, one record per delivery), so every entry point that
            // dispatches the handler must run the check itself. The session handling below
            // mirrors the normal resubmission path.
            if (await IsInboxDuplicate(messageContext, cancellationToken))
            {
                if (await messageContext.IsSessionBlockedByThis(cancellationToken))
                    await UnblockSession(messageContext);
                await ContinueWithAnyDeferredMessages(messageContext);
                await SendDuplicateResponseAndComplete(messageContext, "Resubmission DuplicateDetected");
                return;
            }

            var discardedFailure = await HandleEventContent(messageContext, cancellationToken);

            // Park BEFORE unblocking: falling through would drain deferred siblings
            // and send a ResolutionResponse, falsely completing the handoff.
            if (discardedFailure is null && messageContext.HandlerOutcome == HandlerOutcome.PendingHandoff)
            {
                // Unlike RetryRequest, a resubmission runs without an ownership
                // check, so a stale resubmission for event A can arrive while
                // event B owns the session block. Parking would overwrite
                // BlockedByEventId (B → A), stranding B's settlement and its
                // deferred siblings. Keep the row Pending+Handoff — the external
                // work is genuinely in flight — but leave the block alone; A's
                // eventual settlement resolves through the misaddressed-settlement
                // catches in HandleHandoffCompleted/FailedRequest.
                var blockedBy = await messageContext.GetBlockedByEventId(SettlementToken);
                if (!string.IsNullOrEmpty(blockedBy)
                    && !blockedBy.Equals(messageContext.EventId, StringComparison.OrdinalIgnoreCase))
                {
                    await _responseService.SendPendingHandoffResponse(messageContext, messageContext.HandoffMetadata!, SettlementToken);
                    await CompleteMessage(messageContext);
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        LogProcessedResubmissionPendingHandoffPreservedBlock(_logger, blockedBy, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
                    }
                    return;
                }

                await ParkPendingHandoff(messageContext, "Resubmission");
                return;
            }

            if (await messageContext.IsSessionBlockedByThis(SettlementToken))
                await UnblockSession(messageContext);
            await ContinueWithAnyDeferredMessages(messageContext);
            if (discardedFailure is not null)
            {
                await DiscardMessage(messageContext, discardedFailure);
                return;
            }
            if (messageContext.HandlerOutcome == HandlerOutcome.DuplicateDetected)
            {
                await SendDuplicateResponseAndComplete(messageContext, "Resubmission DuplicateDetected");
                return;
            }
            await SendResolutionResponse(messageContext);
            await CompleteMessage(messageContext);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogProcessedResubmission(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
        catch (EventHandlerNotFoundException exception)
        {
            messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
            LogFailedToHandleResubmission(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            await SendUnsupportedResponse(messageContext);
            await CompleteMessage(messageContext);
        }
        catch (EventContextHandlerException exception)
        {
            LogFailedToHandleResubmission(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            await SendErrorResponse(messageContext, exception);
            await CompleteMessage(messageContext);
            // Settled rather than rethrown, as in HandleRetryRequest.
            messageContext.HandledFailure = exception;
            RecordSettlement(messageContext, ConsumerOutcome.Failed, exception);
        }
    }

    public override async Task HandleSkipRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogHandlingSkip(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
            AuthorizeManagerRequest(messageContext);
            await VerifySessionIsBlockedByThis(messageContext, cancellationToken);
            await UnblockSession(messageContext);
            await ContinueWithAnyDeferredMessages(messageContext);
            await SendSkipResponse(messageContext);
            await CompleteMessage(messageContext);
        }
        catch (SessionBlockedException exception)
        {
            // As in HandleHandoffCompletedRequest: a previous delivery may have cleared the
            // block and then stopped before requesting the drain. Repair that gap on redelivery.
            await ResumeDrainIfSessionUnblocked(messageContext, exception.BlockedByEventId);
            await SendSkipResponse(messageContext);
            await CompleteMessage(messageContext);
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            LogProcessedSkip(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    public override async Task HandleHandoffCompletedRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogHandlingHandoffCompleted(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
            AuthorizeManagerRequest(messageContext);
            await VerifySessionIsBlockedByThis(messageContext, cancellationToken);
            await UnblockSession(messageContext);
            await ContinueWithAnyDeferredMessages(messageContext);
            // Existing ResolutionResponse path flips Pending → Completed on the
            // original audit row. The user handler is intentionally NOT invoked.
            await SendResolutionResponse(messageContext);
            await CompleteMessage(messageContext);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogProcessedHandoffCompleted(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
        catch (SessionBlockedException exception)
        {
            // The settlement's SessionId isn't blocked, or its EventId ≠
            // BlockedByEventId — a misaddressed or duplicate settlement. There is
            // no matching blocked event to unblock; the original is already
            // resolved. Mirror HandleRetryRequest's catch: surface it as resolved
            // in the Flow and Complete, rather than letting the base handler
            // swallow it and silently dead-letter. Do NOT unblock.
            LogHandoffCompletedSessionMismatch(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            // A previous delivery may have cleared the block and then lost its
            // lock before scheduling the drain. Repair that gap on redelivery.
            await ResumeDrainIfSessionUnblocked(messageContext, exception.BlockedByEventId);
            await SendResolutionResponse(messageContext);
            await CompleteMessage(messageContext);
        }
    }

    public override async Task HandleHandoffFailedRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
        try
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogHandlingHandoffFailed(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
            AuthorizeManagerRequest(messageContext);
            await VerifySessionIsBlockedByThis(messageContext, cancellationToken);
            // Synthesise an exception from the inbound ErrorContent so the existing
            // SendErrorResponse path flips the audit row Pending → Failed with the
            // operator-supplied error text preserved verbatim. Session stays
            // blocked — the operator decides Resubmit / Skip from the WebApp.
            var handoffError = BuildHandoffError(messageContext);
            await SendErrorResponse(messageContext, handoffError);
            await CompleteMessage(messageContext);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogProcessedHandoffFailed(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
        catch (SessionBlockedException exception)
        {
            // The settlement's SessionId isn't blocked, or its EventId ≠
            // BlockedByEventId — a misaddressed or duplicate settlement. There is
            // no matching blocked event to flip to Failed, and a SendErrorResponse
            // here could mis-target a different event. Log an Error with full
            // metadata and Complete so the failure is surfaced where an operator
            // looks instead of silently dead-lettering via the base handler.
            LogHandoffFailedSessionMismatch(_logger, exception, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            await CompleteMessage(messageContext);
        }
    }

    /// <summary>
    /// A ContinuationRequest was only ever produced by the legacy Service Bus defer drain,
    /// which NimBus no longer runs. One still in flight from an older version
    /// is logged and completed rather than dead-lettered.
    /// </summary>
    public override async Task HandleContinuationRequest(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
        LogCompletingALegacyContinuationRequestWithoutProcessing(_logger, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        await CompleteMessage(messageContext);
    }

    // HandleProcessDeferredRequest is intentionally NOT overridden here.
    // Deferred message processing is handled by a separate DeferredProcessorFunction
    // in each subscriber app, not by the core message handler.

    private static Task CompleteMessage(IMessageContext messageContext) =>
        messageContext.Complete(SettlementToken);

    // The user property is authoritative; the deserialized body is the fallback for
    // senders that only stamp the event type inside the content.
    private static bool IsHeartbeat(IMessageContext messageContext)
    {
        var eventTypeId = messageContext.EventTypeId
            ?? messageContext.MessageContent?.EventContent?.EventTypeId;

        return eventTypeId?.Equals(Heartbeat.EventTypeId, StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task<bool> IsInboxDuplicate(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        if (_inboxDuplicateDetector is null)
            return false;

        return await _inboxDuplicateDetector.IsDuplicateAsync(messageContext, cancellationToken);
    }

    // Recovery applies only when the session block still names this retry's original source
    // delivery (BlockedByMessageId == InboxMessageId, exact ordinal) and the retry carries its
    // own distinct MessageId (GetStandInMessageId rejects missing, over-length, or reused ids
    // where MessageId == InboxMessageId == BlockedByMessageId cannot prove a separate receipt).
    private static bool MatchesRetrySourceBlock(IMessageContext messageContext, string? blockedByMessageId)
    {
        var messageId = messageContext.GetMessageIdOrDefault();
        if (string.IsNullOrEmpty(messageId) || string.IsNullOrEmpty(blockedByMessageId))
            return false;

        var retrySourceMessageId = InboxDuplicateDetector.GetStandInMessageId(messageContext, messageId);
        return retrySourceMessageId is not null
            && string.Equals(blockedByMessageId, retrySourceMessageId, StringComparison.Ordinal);
    }

    private async Task CompleteRecoveredRetryDuplicate(IMessageContext messageContext)
    {
        await SendResolutionResponse(messageContext);
        await CompleteMessage(messageContext);
        RecordSettlement(messageContext, ConsumerOutcome.Duplicate, failure: null);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var eventId = messageContext.GetEventIdOrDefault();
            var messageId = messageContext.GetMessageIdOrDefault();
            var sessionId = messageContext.GetSessionIdOrDefault();
            LogProcessedDuplicate(_logger, "RetryRequest DuplicateDetected (ResolutionRecovered)", messageContext.EventTypeId, eventId, messageId, sessionId);
        }
    }

    private async Task SendDuplicateResponseAndComplete(IMessageContext messageContext, string logSuffix)
    {
        await _responseService.SendDuplicateResponse(messageContext, SettlementToken);
        await CompleteMessage(messageContext);
        RecordSettlement(messageContext, ConsumerOutcome.Duplicate, failure: null);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            LogProcessedDuplicate(_logger, logSuffix, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    private static bool IsThisEvent(IMessageContext messageContext, string? blockedByEventId) =>
        !string.IsNullOrEmpty(blockedByEventId)
        && blockedByEventId.Equals(messageContext.GetEventIdOrDefault(), StringComparison.OrdinalIgnoreCase);

    // The session is blocked by this very event: an earlier delivery of it blocked the session
    // and sent its ErrorResponse or PendingHandoffResponse, but was never completed
    // (the process stopped or the session lock was lost), or a second copy of the event
    // arrived. The outcome is recorded and the block keeps its own way out (an operator's
    // resubmit or skip, the Manager's handoff settlement), so the delivery is completed without
    // a response: a duplicate response would be recorded as Skipped over the Failed or pending
    // outcome. The handler is not run again, because session state cannot tell a failure's
    // block from a handoff's and rerunning a handoff repeats its external job. Nor is the
    // delivery parked like other blocked events: the drain after the block clears would replay
    // it and run the event a second time, even after an operator skipped it.
    private async Task CompleteRedeliveryOfBlockingEvent(IMessageContext messageContext)
    {
        messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
        LogCompletingADeliveryOfTheEvent(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        await CompleteMessage(messageContext);
    }

    // Shared parking sequence for a handler that signalled MarkPendingHandoff:
    // block the session first so FIFO siblings defer, a lock-lost worker fails before
    // emitting PendingHandoffResponse, and the Manager's later settlement can land;
    // then emit PendingHandoffResponse (projected to Pending+Handoff, shown as
    // "Awaiting External") and complete the inbound message. The block is NOT rolled
    // back if SendPendingHandoffResponse fails: the external job is already in flight
    // (and Retry/Resubmission already owned the block), so keeping the block prevents
    // sibling overtaking and duplicate external execution on redelivery.
    // Used by the EventRequest, RetryRequest and ResubmissionRequest paths —
    // the latter two must NOT fall through to SendResolutionResponse, which
    // would falsely flip the event to Completed.
    private async Task ParkPendingHandoff(IMessageContext messageContext, string? requestName)
    {
        await BlockSession(messageContext);
        await _responseService.SendPendingHandoffResponse(messageContext, messageContext.HandoffMetadata!, SettlementToken);
        await CompleteMessage(messageContext);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            LogProcessedPendingHandoff(_logger, requestName ?? "EventRequest", messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    private async Task DeferMessageToSubscription(IMessageContext messageContext)
    {
        await ParkInDeferredSubscription(messageContext);
        await CompleteMessage(messageContext);
    }

    private async Task<int> ParkInDeferredSubscription(IMessageContext messageContext)
    {
        int deferralSequence = await messageContext.GetNextDeferralSequenceAndIncrement(SettlementToken);
        await _responseService.SendToDeferredSubscription(messageContext, deferralSequence, SettlementToken);
        await messageContext.IncrementDeferredCount(SettlementToken);
        return deferralSequence;
    }

    // Parks a new event behind messages that still await their replay. The drain replaying
    // them may already have finished receiving, so the first event parked behind them requests
    // a drain of its own; later ones rely on that request, which RecordReplay renews when the
    // requesting event's replay arrives. The request is stored only after its trigger is sent,
    // so a redelivery repeats a trigger that was lost rather than leaving the event parked.
    // A request whose replay never arrives (its trigger dead-lettered, a drain that could not
    // lock the session, the parked copy purged, or the replay handled by a version that does
    // not record replays) would otherwise park the session's traffic for good, so after
    // DrainRequestTimeout the next event parked here requests a drain again.
    // Not a block: no handler ran and no session-blocked lifecycle signal is raised.
    private async Task ParkBehindReplays(IMessageContext messageContext)
    {
        messageContext.HandlerOutcome = HandlerOutcome.NotDispatched;
        await SendDeferralResponse(
            messageContext,
            new SessionBlockedException($"Session {messageContext.SessionId} has parked messages awaiting replay"));
        int deferralSequence = await ParkInDeferredSubscription(messageContext);
        var pending = await messageContext.GetDeferredDrainRequest(SettlementToken);
        var now = DateTime.UtcNow;
        if (pending is null || now - pending.RequestedAtUtc > DrainRequestTimeout)
        {
            await _responseService.SendProcessDeferredRequest(messageContext, SettlementToken);
            await messageContext.SetDeferredDrainRequest(new DeferredDrainRequest(deferralSequence, now), SettlementToken);
        }

        await CompleteMessage(messageContext);
        RecordSettlement(messageContext, ConsumerOutcome.Deferred, failure: null);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            LogParkedBehindReplays(_logger, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    // A replay reached the endpoint. Recording it opens the replay guard once the last parked
    // message has been replayed. When this is the replay of the event a drain was requested for
    // (see ParkBehindReplays) and messages parked after it still wait, that drain may have
    // finished before they were parked, so another is requested; a blocked session leaves the
    // drain to its unblock. The request is cleared only after the trigger is sent. Every step
    // is safe to repeat, so this runs before the outcome is decided: a redelivery at worst
    // sends one more trigger, and a drain with nothing to replay does nothing.
    private async Task RecordReplay(IMessageContext messageContext, int deferralSequence)
    {
        await messageContext.MarkDeferredMessageReplayed(deferralSequence, SettlementToken);
        if (await messageContext.GetDeferredDrainRequest(SettlementToken) is not { } pending
            || deferralSequence < pending.DeferralSequence)
            return;

        if (string.IsNullOrEmpty(await messageContext.GetBlockedByEventId(SettlementToken))
            && await messageContext.HasUnreplayedDeferredMessages(SettlementToken))
        {
            await _responseService.SendProcessDeferredRequest(messageContext, SettlementToken);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogSentProcessDeferredRequest(_logger, "messages parked behind replays", messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }

        await messageContext.SetDeferredDrainRequest(null, SettlementToken);
    }

    private Task SendResolutionResponse(IMessageContext messageContext) =>
        _responseService.SendResolutionResponse(messageContext, SettlementToken);

    private Task SendSkipResponse(IMessageContext messageContext) =>
        _responseService.SendSkipResponse(messageContext, SettlementToken);

    private Task SendErrorResponse(IMessageContext messageContext, EventContextHandlerException exception) =>
        _responseService.SendErrorResponse(messageContext, exception, SettlementToken);

    private Task SendDeferralResponse(IMessageContext messageContext, SessionBlockedException exception) =>
        _responseService.SendDeferralResponse(messageContext, exception, SettlementToken);

    /// <summary>
    /// A permanent failure while retrying or resubmitting an event dead-letters it (the base
    /// <see cref="MessageHandler"/> does that when the exception propagates). Only once the
    /// dead-letter has succeeded does the event give up its session: a block it holds is
    /// released and its deferred siblings are drained. Releasing first would let a failed
    /// dead-letter's redelivery find the session unblocked and answer the retry as resolved.
    /// A failed dead-letter abandons the delivery instead and leaves the block in place, so the
    /// redelivery runs the handler again. A session blocked by another event is left alone.
    /// A permanent failure on first delivery never blocks the session, so this matches it.
    /// </summary>
    /// <param name="messageContext">The dead-lettered message.</param>
    /// <param name="cancellationToken">The settlement token passed by the base handler.</param>
    /// <returns>A task that completes when the session is released.</returns>
    protected override async Task OnPermanentFailureDeadLettered(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        if (messageContext.MessageType is not (MessageType.RetryRequest or MessageType.ResubmissionRequest))
            return;

        await ReleaseSessionIfBlockedByThis(messageContext, SettlementToken);
    }

    /// <inheritdoc />
    /// <remarks>Releases a block the event holds and drains its deferred siblings.</remarks>
    private protected override async Task ReleaseSessionBeforeTransientDeadLetter(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        if (!await messageContext.IsSessionBlockedByThis(cancellationToken))
            return;
        await UnblockSession(messageContext);
        try
        {
            await ContinueWithAnyDeferredMessages(messageContext);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception drainException)
        {
            // The session block is already cleared: still let MessageHandler notify the Resolver
            // and dead-letter this final delivery instead of leaving it unsettled.
            if (_logger.IsEnabled(LogLevel.Error))
                LogFailedToRequestDeferredDrainBeforeTransientDeadLetter(_logger, drainException, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    private async Task ReleaseSessionIfBlockedByThis(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        if (await messageContext.IsSessionBlockedByThis(cancellationToken))
        {
            await UnblockSession(messageContext);
            await ContinueWithAnyDeferredMessages(messageContext);
        }
    }

    private static Task BlockSession(IMessageContext messageContext) =>
        messageContext.BlockSession(SettlementToken);

    private static Task UnblockSession(IMessageContext messageContext) =>
        messageContext.UnblockSession(SettlementToken);

    private async Task TryUnblockSession(IMessageContext messageContext)
    {
        try
        {
            await UnblockSession(messageContext);
        }
        catch (Exception rollbackFailure)
        {
            LogFailedToRollbackSessionBlock(_logger, rollbackFailure, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    private Task SendRetryResponse(IMessageContext messageContext, TimeSpan messageDelay) =>
        _responseService.SendRetryResponse(messageContext, messageDelay, SettlementToken);

    private Task SendUnsupportedResponse(IMessageContext messageContext) =>
        _responseService.SendUnsupportedResponse(messageContext, SettlementToken);

    private static void AuthorizeManagerRequest(IMessageContext messageContext)
    {
        if (!messageContext.From!.Equals(Constants.ManagerId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"Only {Constants.ManagerId} is authorized to send {messageContext.MessageType} messages.");
    }

    private static async Task VerifySessionIsBlockedByThis(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        if (!await messageContext.IsSessionBlockedByThis(cancellationToken))
        {
            var blockedBy = await messageContext.GetBlockedByEventId(cancellationToken);
            throw new SessionBlockedException($"Session {messageContext.SessionId} is blocked by {blockedBy}", blockedBy);
        }
    }

    private async Task<DiscardedFailure?> HandleEventContent(IMessageContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await _eventContextHandler.Handle(context, cancellationToken);
            return null;
        }
        catch (TransientException)
        {
            throw;
        }
        catch (EventHandlerNotFoundException)
        {
            throw;
        }
        catch (PermanentFailureException)
        {
            // A permanent failure (e.g. an invalid or unknown-type CloudEvent
            // rejected by the CloudEvents validator) must dead-letter, not go
            // through the retry/error-response path. Let it propagate to
            // MessageHandler.Handle's dedicated dead-letter catch.
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cooperative shutdown must remain cancellation all the way through
            // MessageHandler; wrapping it would trigger error responses, session
            // blocking, retries, and settlement.
            throw;
        }
        catch (Exception exception)
        {
            var disposition = _failureDispositionClassifier.Classify(
                exception,
                context.EventTypeId,
                context.To);

            switch (disposition)
            {
                case FailureDisposition.Retry:
                    throw new EventContextHandlerException(exception)
                    {
                        Source = exception.Source
                    };

                case FailureDisposition.DeadLetter:
                    throw new PermanentFailureException(exception);

                case FailureDisposition.Discard:
                    var classifierName = _failureDispositionClassifier.GetType().FullName
                        ?? _failureDispositionClassifier.GetType().Name;
                    return new DiscardedFailure(exception, classifierName);

                default:
                    // Keep the handler failure as the inner exception so the
                    // dead-letter record still explains why the handler failed.
                    throw new InvalidOperationException(
                        $"Failure disposition classifier returned an unsupported value '{disposition}'.",
                        exception);
            }
        }
    }

    private async Task DiscardMessage(IMessageContext messageContext, DiscardedFailure discardedFailure)
    {
        LogDiscardingFailedMessageWithoutRetry(_logger, discardedFailure.Exception, discardedFailure.ClassifierName, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        await _responseService.SendDiscardResponse(
            messageContext,
            discardedFailure.Exception,
            discardedFailure.ClassifierName,
            SettlementToken);
        await CompleteMessage(messageContext);
        // Settled rather than rethrown, as in HandleRetryRequest. The circuit breaker does not
        // count it: only the retry disposition does.
        messageContext.HandledFailure = discardedFailure.Exception;
        RecordSettlement(messageContext, ConsumerOutcome.Failed, discardedFailure.Exception);
    }

    private async Task ContinueWithAnyDeferredMessages(IMessageContext messageContext)
    {
        if (await messageContext.HasUnreplayedDeferredMessages(SettlementToken))
        {
            await _responseService.SendProcessDeferredRequest(messageContext, SettlementToken);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogSentProcessDeferredRequest(_logger, "unreplayed deferred messages", messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
    }

    // Redelivery repair: an earlier delivery of a settlement may have unblocked the session and
    // then stopped before requesting the drain, and nothing else would request it. Drains only
    // when no event blocks the session (a newer blocker owns the drain) and a parked message
    // still awaits its replay. The deferred count can't decide that: it only ever grows, so it
    // says a session has parked messages at some point, not that any are parked now.
    private async Task ResumeDrainIfSessionUnblocked(IMessageContext messageContext, string? blockedByEventId)
    {
        if (!string.IsNullOrEmpty(blockedByEventId)
            || !await messageContext.HasUnreplayedDeferredMessages(SettlementToken))
            return;

        await _responseService.SendProcessDeferredRequest(messageContext, SettlementToken);
        if (_logger.IsEnabled(LogLevel.Information))
        {
            LogSentProcessDeferredRequest(_logger, "redelivered settlement on an unblocked session", messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    // Scheduling the retry is best effort. By now the ErrorResponse is recorded and the session
    // is blocked by this event, so the failure is visible and an operator can resubmit or skip
    // it. A failure to schedule must not reach the dead-letter path: dead-lettering the event
    // would leave the session blocked by a message that is gone. Nor does abandoning help: the
    // redelivery finds the session blocked by this event and completes without a retry.
    private async Task CheckForRetry(IMessageContext messageContext, EventContextHandlerException exception)
    {
        // No registered IRetryPolicyProvider means no retry — the failure
        // surfaces as an error response. (The legacy RetryDefinitions
        // fallback with hardcoded demo rules was removed; configure retries
        // via ConfigureRetryPolicies / a registered IRetryPolicyProvider.)
        if (_retryPolicyProvider == null)
        {
            return;
        }

        try
        {
            var eventTypeId = messageContext.EventTypeId;
            // RetryCount is an application property the publisher sets and the forward rules pass
            // on. A negative one would stay below MaxRetries for as long as it took to count up
            // to zero; it means no retries yet.
            var retryCount = Math.Max(0, messageContext.RetryCount ?? 0);

            var policy = _retryPolicyProvider.GetRetryPolicy(eventTypeId, exception, messageContext.To);
            if (policy != null && retryCount < policy.MaxRetries)
            {
                var delay = ApplyRetryAfterHint(policy, policy.GetDelay(retryCount), exception);
                await SendRetryResponse(messageContext, delay);
            }
        }
        catch (Exception retryFailure)
        {
            LogFailedToScheduleRetry(_logger, retryFailure, messageContext.EventTypeId, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    // A server-provided Retry-After (IRetryAfterHint anywhere in the exception chain) can only
    // lengthen the policy's delay, and never beyond the policy's MaxDelay.
    private static TimeSpan ApplyRetryAfterHint(RetryPolicy policy, TimeSpan policyDelay, Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is IRetryAfterHint { RetryAfter: { } hint } && hint > TimeSpan.Zero)
            {
                var delay = hint > policyDelay ? hint : policyDelay;
                return policy.MaxDelay is { } maxDelay && delay > maxDelay ? maxDelay : delay;
            }
        }

        return policyDelay;
    }

    // HandoffFailedRequest carries errorText/errorType in
    // MessageContent.ErrorContent. Wrap them in a synthetic
    // EventContextHandlerException so the existing SendErrorResponse path
    // produces a response whose ErrorText preserves the operator-supplied
    // text verbatim. ErrorType is not round-tripped through this exception
    // shape — the response's ErrorType reflects the synthetic wrapper, not
    // the operator-supplied errorType.
    private static EventContextHandlerException BuildHandoffError(IMessageContext messageContext)
    {
        var errorContent = messageContext?.MessageContent?.ErrorContent;
        var errorText = errorContent?.ErrorText ?? "Handoff failed.";
        var inner = new HandoffFailedException(errorText, errorContent?.ErrorType);
        return new EventContextHandlerException(inner);
    }

    private sealed record DiscardedFailure(Exception Exception, string ClassifierName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Completing a legacy ContinuationRequest without processing it; the Service Bus defer drain was removed in v4. EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogCompletingALegacyContinuationRequestWithoutProcessing(ILogger logger, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Completing a delivery of the event that blocks its session without running it again; the event's outcome is already recorded. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogCompletingADeliveryOfTheEvent(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Discarding failed message without retry or dead-letter. Classifier:{ClassifierName}, EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogDiscardingFailedMessageWithoutRetry(ILogger logger, Exception exception, string classifierName, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to schedule the retry of a failed event; it stays failed and blocks its session until it is resubmitted or skipped. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToScheduleRetry(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to roll back session block after ErrorResponse send failure. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToRollbackSessionBlock(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Handling EventRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandlingEventRequest(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Successfully processed Heartbeat. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedHeartbeat(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Successfully processed EventRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedEventRequest(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deferring message because session is blocked by event {BlockedByEventId} ({Reason}). EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogSessionBlockedDeferring(ILogger logger, string? blockedByEventId, string reason, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handling RetryRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandlingRetryRequest(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed RetryRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedRetryRequest(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "RetryRequest resolved without running handler; session is no longer blocked by this event (BlockedByEventId:{BlockedByEventId}, Reason:{Reason}). EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogRetryRequestSessionNotBlockedByEvent(ILogger logger, string? blockedByEventId, string reason, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handling Resubmission. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandlingResubmission(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed Resubmission (PendingHandoff); session owned by event {BlockedByEventId}, block left intact. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedResubmissionPendingHandoffPreservedBlock(ILogger logger, string blockedByEventId, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed Resubmission. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedResubmission(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handling Skip. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandlingSkip(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed Skip. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedSkip(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handling HandoffCompleted. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandlingHandoffCompleted(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed HandoffCompleted. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedHandoffCompleted(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handling HandoffFailed. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandlingHandoffFailed(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed HandoffFailed. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedHandoffFailed(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed duplicate ({Flow}). EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedDuplicate(ILogger logger, string flow, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully processed PendingHandoff ({Flow}). EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogProcessedPendingHandoff(ILogger logger, string flow, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Parked event behind messages awaiting replay. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogParkedBehindReplays(ILogger logger, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent ProcessDeferredRequest ({TriggerReason}). EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogSentProcessDeferredRequest(ILogger logger, string triggerReason, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Transient retries exhausted; session unblocked, but requesting the deferred drain failed. Proceeding to notify Resolver and dead-letter. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToRequestDeferredDrainBeforeTransientDeadLetter(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to handle event. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToHandleEvent(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to handle RetryRequest. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToHandleRetryRequest(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to handle Resubmission. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToHandleResubmission(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "HandoffCompleted settlement does not match a blocked session — surfacing as resolved. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandoffCompletedSessionMismatch(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "HandoffFailed settlement does not match a blocked session — no matching event to fail. EventTypeId:{EventTypeId}, EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogHandoffFailedSessionMismatch(ILogger logger, Exception exception, string eventTypeId, string? eventId, string? messageId, string? sessionId);
}
