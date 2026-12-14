using NimBus.Core.Diagnostics;
using NimBus.Core.Extensions;
using NimBus.Core.Messages.Exceptions;
using NimBus.Core.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NimBus.Core.Messages;

public partial class MessageHandler : IMessageHandler
{
    private readonly ILogger _logger;
    private readonly MessagePipeline? _pipeline;
    private readonly MessageLifecycleNotifier? _lifecycleNotifier;
    private readonly IResponseService? _responseService;

    public MessageHandler(ILogger logger)
        : this(logger, null, null, null)
    {
    }

    public MessageHandler(ILogger logger, MessagePipeline? pipeline, MessageLifecycleNotifier? lifecycleNotifier)
        : this(logger, pipeline, lifecycleNotifier, null)
    {
    }

    public MessageHandler(ILogger logger, MessagePipeline? pipeline, MessageLifecycleNotifier? lifecycleNotifier, IResponseService? responseService)
    {
        _logger = logger ?? NullLogger.Instance;
        _pipeline = pipeline;
        _lifecycleNotifier = lifecycleNotifier;
        _responseService = responseService;
    }

    public async Task Handle(IMessageContext messageContext, CancellationToken cancellationToken = default)
    {
        using var logScope = _logger.BeginMessageScope(messageContext);

        if (_lifecycleNotifier?.HasObservers == true)
        {
            await _lifecycleNotifier.NotifyReceived(messageContext, cancellationToken);
        }

        try
        {
            if (_pipeline?.HasBehaviors == true)
            {
                await _pipeline.Execute(
                    messageContext,
                    (ctx, ct) => HandleByMessageType(ctx, ct),
                    cancellationToken);
            }
            else
            {
                await HandleByMessageType(messageContext, cancellationToken);
            }

            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyCompleted(messageContext, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller-driven shutdown is not a message-processing failure. Let the
            // transport observe cancellation so it can stop without settling,
            // retrying, or dead-lettering the in-flight message.
            throw;
        }
        catch (TransientException transientException)
        {
            LogTransientError(_logger, transientException.InnerException, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());

            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyFailed(messageContext, transientException, cancellationToken);
            }

            if (IsLastDelivery(messageContext))
            {
                await DeadLetterExhaustedTransientRetries(messageContext, transientException, cancellationToken);
                return;
            }

            try
            {
                await messageContext.Abandon(transientException);
                RecordSettlement(messageContext, ConsumerOutcome.Abandoned, transientException);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordSettlement(messageContext, ConsumerOutcome.Failed, transientException);
                LogFailedToAbandonMessage(_logger, ex, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
        catch (SessionBlockedException sessionBlocked)
        {
            // Parked behind the blocking event: a deferral, not a failure of this message.
            RecordSettlement(messageContext, ConsumerOutcome.Deferred, failure: null);

            // The session is blocked by an earlier failed event; this message has been
            // deferred (StrictMessageHandler) and is swallowed here so it is not retried.
            // Surface the block as a lifecycle signal so observers (e.g. notifications)
            // can alert that the session is now blocked, referencing the blocking event.
            if (_lifecycleNotifier?.HasObservers == true && messageContext != null)
            {
                await _lifecycleNotifier.NotifySessionBlocked(messageContext, sessionBlocked.BlockedByEventId, cancellationToken);
            }
        }
        catch (EventContextHandlerException handlerFailure)
        {
            RecordSettlement(messageContext, ConsumerOutcome.Failed, handlerFailure);

            // Strict handling has already recorded the error and settled the delivery.
            // Observers still need the original failure, without settling it again.
            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyFailed(messageContext, handlerFailure.InnerException ?? handlerFailure, cancellationToken);
            }
        }
        catch (PermanentFailureException permanentFailure)
        {
            var cause = permanentFailure.InnerException ?? permanentFailure;
            LogPermanentFailure(_logger, cause, messageContext.GetEventIdOrDefault(), cause.GetType().Name);

            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyFailed(messageContext!, cause, cancellationToken);
            }

            // Include the inner exception message so a specific, inspectable
            // reason (e.g. "CloudEvents message missing required attribute
            // 'source'") lands in the DLQ reason field, not just the type name.
            var inner = permanentFailure.InnerException;
            var reason = inner is null
                ? "Permanent failure"
                : $"Permanent failure: {inner.GetType().Name}: {inner.Message}";

            // Caller cancellation before the dead-letter leaves the delivery unsettled, as before.
            await NotifyResolverOfDeadLetter(messageContext, reason, inner, cancellationToken);

            try
            {
                // Settlement runs to the end once begun: a shutdown must not cut it off.
                await messageContext!.DeadLetter(reason, inner, CancellationToken.None);
                RecordSettlement(messageContext, ConsumerOutcome.DeadLettered, permanentFailure);
            }
            catch (Exception deadLetterFailure)
            {
                // Swallowing the failure would leave the delivery unsettled until its lock
                // expires. Abandon it so the redelivery comes promptly; any session block the
                // event holds is still in place, so the redelivery is handled as the original.
                LogFailedToDeadLetterPermanentFailure(_logger, deadLetterFailure, messageContext.GetEventIdOrDefault());
                await TryAbandon(
                    messageContext!,
                    new TransientException("Dead-lettering a permanent failure failed; abandoned for redelivery.", deadLetterFailure),
                    permanentFailure);
                return;
            }

            try
            {
                await OnPermanentFailureDeadLettered(messageContext, CancellationToken.None);
            }
            catch (Exception releaseFailure)
            {
                // The message is settled: it must not be abandoned or dead-lettered again.
                LogFailedAfterPermanentFailureDeadLettered(_logger, releaseFailure, messageContext.GetEventIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }

            if (_lifecycleNotifier?.HasObservers == true)
            {
                try
                {
                    await _lifecycleNotifier.NotifyDeadLettered(messageContext, reason, inner, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception notifyFailure)
                {
                    LogFailedToNotifyPermanentFailureDeadLettered(_logger, notifyFailure, messageContext.GetEventIdOrDefault());
                }
            }
        }
        catch (MessageAlreadyDeadLetteredException alreadyDeadLettered)
        {
            // Message was already dead-lettered by middleware (e.g., ValidationMiddleware).
            // Fire lifecycle notifications without attempting to dead-letter again.
            LogMessageAlreadyDeadLetteredByMiddleware(_logger, messageContext.GetEventIdOrDefault(), alreadyDeadLettered.Message);

            RecordSettlement(messageContext, ConsumerOutcome.DeadLettered, alreadyDeadLettered);
            await NotifyResolverOfDeadLetter(messageContext, alreadyDeadLettered.Message, alreadyDeadLettered, cancellationToken);

            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyFailed(messageContext!, alreadyDeadLettered, cancellationToken);
                await _lifecycleNotifier.NotifyDeadLettered(messageContext!, alreadyDeadLettered.Message, alreadyDeadLettered, cancellationToken);
            }
        }
        catch (Exception unexpectedException)
        {
            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyFailed(messageContext, unexpectedException, cancellationToken);
            }

            try
            {
                LogUnexpectedError(_logger, unexpectedException, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
                await NotifyResolverOfDeadLetter(messageContext, "Failed to handle message.", unexpectedException, cancellationToken);
                await messageContext.DeadLetter("Failed to handle message.", unexpectedException, cancellationToken);
                RecordSettlement(messageContext, ConsumerOutcome.DeadLettered, unexpectedException);

                if (_lifecycleNotifier?.HasObservers == true)
                {
                    await _lifecycleNotifier.NotifyDeadLettered(messageContext, "Failed to handle message.", unexpectedException, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RecordSettlement(messageContext, ConsumerOutcome.Failed, unexpectedException);
                LogFailedToDeadletterMessage(_logger, ex, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
            }
        }
    }

    /// <summary>
    /// Runs after a message that failed permanently has been dead-lettered successfully, and
    /// never when the dead-letter fails (the delivery is abandoned instead). Derived handlers
    /// release state the event held, such as a session block, here: releasing it before the
    /// dead-letter is durable would let a redelivery find the state already released.
    /// An exception is logged and does not settle the message again.
    /// </summary>
    /// <param name="messageContext">The dead-lettered message.</param>
    /// <param name="cancellationToken">The settlement token; not the caller's token.</param>
    /// <returns>A task that completes when the release is done.</returns>
    protected virtual Task OnPermanentFailureDeadLettered(IMessageContext messageContext, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    private async Task TryAbandon(IMessageContext messageContext, TransientException exception, Exception failure)
    {
        try
        {
            await messageContext.Abandon(exception);
            RecordSettlement(messageContext, ConsumerOutcome.Abandoned, failure);
        }
        catch (Exception ex)
        {
            RecordSettlement(messageContext, ConsumerOutcome.Failed, failure);
            LogFailedToAbandonMessage(_logger, ex, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    /// <summary>
    /// The dead-letter reason NimBus uses when a message has failed with
    /// <see cref="TransientException"/> on every delivery the subscription allows.
    /// </summary>
    public const string TransientRetriesExhaustedReason = "TransientRetriesExhausted";

    /// <summary>
    /// Whether this is the last delivery the subscription allows
    /// (<see cref="Constants.ServiceBusMaxDeliveryCount"/>). A context that exposes no delivery
    /// count is never treated as the last delivery.
    /// </summary>
    private static bool IsLastDelivery(IMessageContext messageContext) =>
        messageContext is IMessageDeliveryContext { DeliveryCount: var deliveryCount }
        && deliveryCount >= Constants.ServiceBusMaxDeliveryCount;

    /// <summary>
    /// Settles the last delivery of a message that failed transiently on every delivery: releases
    /// a session block the event holds, notifies the Resolver, and dead-letters the message
    /// itself, instead of abandoning it into a broker <c>MaxDeliveryCountExceeded</c> dead-letter
    /// that the Resolver never hears of.
    /// </summary>
    private async Task DeadLetterExhaustedTransientRetries(IMessageContext messageContext, TransientException transientException, CancellationToken cancellationToken)
    {
        try
        {
            await ReleaseSessionBeforeTransientDeadLetter(messageContext, cancellationToken);

            if (_responseService != null)
            {
                try
                {
                    await _responseService.SendDeadLetterResponse(messageContext, TransientRetriesExhaustedReason, transientException, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception sendException)
                {
                    // The message is still dead-lettered: the DLQ stays the source of truth.
                    LogFailedToNotifyTransientRetriesExhausted(_logger, sendException, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
                }
            }

            await messageContext.DeadLetter(TransientRetriesExhaustedReason, transientException, cancellationToken);
            RecordSettlement(messageContext, ConsumerOutcome.DeadLettered, transientException);

            if (_lifecycleNotifier?.HasObservers == true)
            {
                await _lifecycleNotifier.NotifyDeadLettered(messageContext, TransientRetriesExhaustedReason, transientException, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordSettlement(messageContext, ConsumerOutcome.Failed, transientException);
            LogFailedToDeadletterMessage(_logger, ex, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault(), messageContext.GetSessionIdOrDefault());
        }
    }

    /// <summary>
    /// Called on the last delivery of a message that failed transiently, before it is
    /// dead-lettered. A handler that blocks sessions releases a block the event holds here, so
    /// the session does not stay blocked behind a dead-lettered event. Does nothing by default.
    /// </summary>
    private protected virtual Task ReleaseSessionBeforeTransientDeadLetter(IMessageContext messageContext, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    /// Records how the delivery was settled for the consumer instrumentation
    /// (<see cref="IMessageContext.SettledOutcome"/> and <see cref="IMessageContext.SettledFailure"/>).
    /// Called after the settlement call succeeded.
    /// </summary>
    private protected static void RecordSettlement(IMessageContext? messageContext, string outcome, Exception? failure)
    {
        if (messageContext is null) return;
        messageContext.SettledOutcome = outcome;
        messageContext.SettledFailure = failure;
    }

    private async Task NotifyResolverOfDeadLetter(IMessageContext? messageContext, string reason, Exception? exception, CancellationToken cancellationToken)
    {
        if (_responseService == null || messageContext == null) return;
        try
        {
            await _responseService.SendDeadLetterResponse(messageContext, reason, exception, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception sendException)
        {
            // Best-effort: a failure to publish the dead-letter notification must not
            // prevent the message from being dead-lettered. The DLQ is the source of
            // truth — the operator can still resubmit from the Manager.
            LogFailedToPublishDeadLetterNotification(_logger, sendException, messageContext.GetEventIdOrDefault(), messageContext.GetMessageIdOrDefault());
        }
    }

    private Task HandleByMessageType(IMessageContext messageContext, CancellationToken cancellationToken)
    {
        switch (messageContext.MessageType)
        {
            case MessageType.EventRequest:
            case MessageType.UnsupportedResponse:
                return HandleEventRequest(messageContext, cancellationToken);

            case MessageType.ContinuationRequest:
                return HandleContinuationRequest(messageContext, cancellationToken);

            case MessageType.SkipRequest:
                return HandleSkipRequest(messageContext, cancellationToken);

            case MessageType.ResubmissionRequest:
                return HandleResubmissionRequest(messageContext, cancellationToken);

            case MessageType.HandoffCompletedRequest:
                return HandleHandoffCompletedRequest(messageContext, cancellationToken);

            case MessageType.HandoffFailedRequest:
                return HandleHandoffFailedRequest(messageContext, cancellationToken);

            case MessageType.RetryRequest:
                return HandleRetryRequest(messageContext, cancellationToken);

            case MessageType.ProcessDeferredRequest:
                return HandleProcessDeferredRequest(messageContext, cancellationToken);

            case MessageType.ErrorResponse:
                return HandleErrorResponse(messageContext, cancellationToken);

            case MessageType.ResolutionResponse:
                return HandleResolutionResponse(messageContext, cancellationToken);

            case MessageType.DeferralResponse:
                return HandleDeferralResponse(messageContext, cancellationToken);

            default:
                return HandleDefault(messageContext, cancellationToken);
        }
    }

    public virtual Task HandleDefault(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        throw new UnsupportedMessageTypeException(messageContext.MessageType);

    public virtual Task HandleDeferralResponse(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleResolutionResponse(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleErrorResponse(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleResubmissionRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleRetryRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleSkipRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleContinuationRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleEventRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleProcessDeferredRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleHandoffCompletedRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    public virtual Task HandleHandoffFailedRequest(IMessageContext messageContext, CancellationToken cancellationToken = default) =>
        HandleDefault(messageContext, cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transient Error. Failed to handle message. EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogTransientError(ILogger logger, Exception? exception, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to abandon message. EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToAbandonMessage(ILogger logger, Exception exception, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Permanent failure — dead-lettering without retry. EventId:{EventId}, Exception:{ExceptionType}")]
    private static partial void LogPermanentFailure(ILogger logger, Exception? exception, string? eventId, string? exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to dead-letter permanent failure message. EventId:{EventId}")]
    private static partial void LogFailedToDeadLetterPermanentFailure(ILogger logger, Exception exception, string? eventId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Dead-lettered permanent failure, but releasing what the event held failed. EventId:{EventId}, SessionId:{SessionId}")]
    private static partial void LogFailedAfterPermanentFailureDeadLettered(ILogger logger, Exception exception, string? eventId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dead-lettered permanent failure, but a lifecycle observer failed. EventId:{EventId}")]
    private static partial void LogFailedToNotifyPermanentFailureDeadLettered(ILogger logger, Exception exception, string? eventId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message already dead-lettered by middleware. EventId:{EventId}, Reason:{Reason}")]
    private static partial void LogMessageAlreadyDeadLetteredByMiddleware(ILogger logger, string? eventId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected Error. Failed to handle message. EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogUnexpectedError(ILogger logger, Exception exception, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to deadletter message. EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToDeadletterMessage(ILogger logger, Exception exception, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Transient retries exhausted; failed to publish dead-letter notification to Resolver. The message is dead-lettered anyway. EventId:{EventId}, MessageId:{MessageId}, SessionId:{SessionId}")]
    private static partial void LogFailedToNotifyTransientRetriesExhausted(ILogger logger, Exception exception, string? eventId, string? messageId, string? sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to publish dead-letter notification to Resolver. EventId:{EventId}, MessageId:{MessageId}")]
    private static partial void LogFailedToPublishDeadLetterNotification(ILogger logger, Exception exception, string? eventId, string? messageId);
}
