#pragma warning disable CA1707, CA2007
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;
using NimBus.Core.Extensions;
using NimBus.Core.Inbox;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.Resolver.Services;
using NimBus.ServiceBus;
using NimBus.ServiceBus.Provisioning;
using NimBus.Testing;
using NimBus.Testing.Conformance;

namespace NimBus.Resolver.Tests;

/// <summary>
/// End-to-end verification of inbox-enabled automatic retry recovery after a crash between
/// recording the inbox receipt and unblocking the session, wired through the real
/// <see cref="StrictMessageHandler"/>, <see cref="InboxMiddleware"/>,
/// <see cref="InboxDuplicateDetector"/>, <see cref="ResponseService"/>, <see cref="MessageHelper"/>,
/// <see cref="TopologyDescriptor"/> routing, <see cref="MessageContext"/> with serialized session
/// snapshots, <see cref="ResolverService"/>, and <see cref="InMemoryMessageStore"/>.
/// </summary>
[TestClass]
public sealed class RetrySuccessAfterCrashEndToEndTests
{
    private const string Endpoint = "BillingEndpoint";
    private const string PublisherEndpoint = "OrderEndpoint";
    private const string EventId = "evt-retry-crash-1";
    private const string SessionId = "sess-retry-crash-1";

    [TestMethod]
    public async Task Retry_succeeding_and_crashing_before_unblock_recovers_Completed_on_redelivery()
    {
        var attempt = 0;
        var harness = CreateHarness(_ =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("transient downstream outage");
            return Task.CompletedTask;
        });

        // 1. Initial EventRequest fails: session blocked by (EventId, "req-1"), ErrorResponse -> Failed,
        //    RetryRequest scheduled carrying InboxMessageId = "req-1".
        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        Assert.AreEqual(EventId, harness.ReadSessionState().BlockedByEventId);
        Assert.AreEqual("req-1", harness.ReadSessionState().BlockedByMessageId);

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        Assert.AreEqual("req-1", scheduledRetry.InboxMessageId);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // 2. A sibling event arrives while the session is blocked and is parked in Deferred.
        var siblingEvent = CreateEventRequest("req-sibling-1", eventId: "evt-sibling-1");
        await harness.DeliverToSubscriber(siblingEvent, "req-sibling-1");
        _ = harness.Sender.DequeueSingle(MessageType.DeferralResponse);
        _ = harness.Sender.DequeueSingle(MessageType.EventRequest);
        Assert.IsTrue(harness.ReadSessionState().HasUnreplayedMessages());

        // 3. First delivery of the scheduled retry ("retry-1"): handler succeeds and InboxMiddleware
        //    records both "req-1" and "retry-1", then the worker crashes / loses lock before UnblockSession.
        harness.Session.SetStateException = new ServiceBusException("lock lost", ServiceBusFailureReason.SessionLockLost);
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        harness.Session.SetStateException = null;

        Assert.AreEqual(2, harness.HandlerCalls, "Initial failure + first retry delivery should have run.");
        Assert.IsTrue(await harness.InboxStore.HasProcessedAsync(Endpoint, "req-1"));
        Assert.IsTrue(await harness.InboxStore.HasProcessedAsync(Endpoint, "retry-1"));
        Assert.AreEqual(EventId, harness.ReadSessionState().BlockedByEventId, "Crash happened before UnblockSession.");
        Assert.AreEqual("req-1", harness.ReadSessionState().BlockedByMessageId);
        Assert.AreEqual(0, harness.Sender.PendingCount, "No Resolver response was sent before the crash.");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // 4. Service Bus redelivers the SAME retry ("retry-1"): handler must NOT run again,
        //    session must unblock, deferred siblings must be drained, duplicate telemetry must fire,
        //    and the Resolver row must recover from Failed to Completed.
        var redelivery = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");

        Assert.AreEqual(2, harness.HandlerCalls, "Redelivery of the recorded retry must not re-run the handler.");
        Assert.IsTrue(redelivery.WasCompleted, "Recovered retry delivery must be completed.");
        Assert.AreEqual(HandlerOutcome.DuplicateDetected, redelivery.HandlerOutcome, "Duplicate handler outcome must be preserved.");
        Assert.AreEqual(ConsumerOutcome.Duplicate, redelivery.SettledOutcome, "Duplicate consumer outcome must be preserved.");
        Assert.AreEqual(1, harness.Observer.Duplicates.Count, "Duplicate lifecycle signal must still fire.");
        Assert.IsNull(harness.ReadSessionState().BlockedByEventId, "Session must be unblocked.");
        Assert.IsNull(harness.ReadSessionState().BlockedByMessageId);

        var drainRequest = harness.Sender.DequeueSingle(MessageType.ProcessDeferredRequest);
        Assert.AreEqual(SessionId, drainRequest.SessionId, "Deferred siblings must be drained.");

        var resolverResponse = harness.Sender.DequeueSingleToResolver();
        await harness.DeliverFromEndpointToResolver(resolverResponse, "retry-recovered-rsp-1");

        var finalRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(
            ResolutionStatus.Completed,
            finalRow.ResolutionStatus,
            "Redelivery of a retry whose receipt is in the inbox while its block still holds must resolve Failed to Completed.");
    }

    [TestMethod]
    public async Task Retry_crashing_again_after_sending_recovered_resolution_leaves_event_Completed()
    {
        var attempt = 0;
        var harness = CreateHarness(_ =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("transient downstream outage");
            return Task.CompletedTask;
        });

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // Delivery 1: succeeds and records inbox receipt, then crashes before UnblockSession.
        harness.Session.SetStateException = new ServiceBusException("lock lost", ServiceBusFailureReason.SessionLockLost);
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        harness.Session.SetStateException = null;

        // Delivery 2: recovers and unblocks + sends ResolutionResponse, then crashes during CompleteAsync
        // (after sending the resolution, before settling the broker delivery).
        harness.Session.CompleteException = new ServiceBusException("lock lost on complete", ServiceBusFailureReason.SessionLockLost);
        var secondDelivery = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        harness.Session.CompleteException = null;

        Assert.AreEqual(1, harness.Session.CompleteAttempts, "Second delivery must have attempted broker completion.");
        Assert.IsFalse(secondDelivery.WasCompleted, "Second delivery must not have completed after SessionLockLost.");
        Assert.IsTrue(secondDelivery.WasAbandoned, "Second delivery must be abandoned after SessionLockLost on CompleteAsync.");

        var recoveredResolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
        await harness.DeliverFromEndpointToResolver(recoveredResolution, "retry-recovered-rsp-1");
        Assert.AreEqual(ResolutionStatus.Completed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // Redelivering the SAME ResolutionResponse id (Resolver duplicate) leaves Completed untouched.
        await harness.DeliverFromEndpointToResolver(recoveredResolution, "retry-recovered-rsp-1");
        Assert.AreEqual(ResolutionStatus.Completed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // Delivering a second ResolutionResponse with a fresh id also leaves the event Completed.
        await harness.DeliverFromEndpointToResolver(recoveredResolution, "retry-recovered-rsp-2");
        Assert.AreEqual(ResolutionStatus.Completed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // Delivery 3: broker redelivers retry-1 after Delivery 2 crashed on CompleteAsync; session is now
        // unblocked, duplicate path sends SkipResponse(DuplicateDetected), and the Resolver row stays Completed.
        var thirdDelivery = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        var thirdResponse = harness.Sender.DequeueSingleToResolver();
        Assert.AreEqual(MessageType.SkipResponse, thirdResponse.MessageType, "Unblocked third delivery must send a duplicate skip.");
        Assert.AreEqual(InboxMiddleware.DuplicateReason, thirdResponse.MessageContent.ErrorContent?.ErrorText);
        await harness.DeliverFromEndpointToResolver(thirdResponse, "retry-dup-rsp-3");

        Assert.AreEqual(2, harness.HandlerCalls, "Handler must still have run only once after the initial failure.");
        Assert.IsTrue(thirdDelivery.WasCompleted);
        Assert.AreEqual(ResolutionStatus.Completed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);
    }

    [TestMethod]
    public async Task Recovered_retry_resolution_arriving_after_operator_skip_keeps_event_Skipped()
    {
        var attempt = 0;
        var harness = CreateHarness(_ =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("transient downstream outage");
            return Task.CompletedTask;
        });

        // 1. Initial failure blocks the session and schedules RetryRequest.
        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // 2. First delivery of retry-1 succeeds, records its inbox receipt, and crashes before UnblockSession.
        harness.Session.SetStateException = new ServiceBusException("lock lost", ServiceBusFailureReason.SessionLockLost);
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        harness.Session.SetStateException = null;

        // 3. Redelivery of retry-1 recovers and emits ResolutionResponse, which is delayed in flight.
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        var delayedRecoveredResolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
        Assert.AreEqual(1, delayedRecoveredResolution.RetryCount);
        Assert.AreEqual(Constants.RetryId, delayedRecoveredResolution.OriginatingFrom);

        // 4. Before that recovered resolution lands at the Resolver, an operator skips the event.
        var skipRequest = new Message
        {
            MessageId = "skip-req-1",
            CorrelationId = "err-rsp-1",
            EventId = EventId,
            SessionId = SessionId,
            To = Endpoint,
            From = Constants.ManagerId,
            OriginatingFrom = Constants.ManagerId,
            OriginatingMessageId = "req-1",
            ParentMessageId = "err-rsp-1",
            EventTypeId = "OrderPlaced",
            MessageType = MessageType.SkipRequest,
            MessageContent = new MessageContent(),
        };
        await harness.DeliverToResolver(skipRequest, Constants.ManagerId, "skip-req-1");
        await harness.DeliverToSubscriber(skipRequest, "skip-req-1");

        var skipResponse = harness.Sender.DequeueSingle(MessageType.SkipResponse);
        // Real operator SkipResponse carries an empty MessageContent (no Reason); add a synthetic
        // reason here only so the test can also assert that an existing Skip row's Reason is
        // preserved alongside its LastMessageId.
        var skipWithReason = new Message
        {
            To = skipResponse.To,
            CorrelationId = skipResponse.CorrelationId,
            SessionId = skipResponse.SessionId,
            EventId = skipResponse.EventId,
            OriginatingMessageId = skipResponse.OriginatingMessageId,
            ParentMessageId = skipResponse.ParentMessageId,
            OriginatingFrom = skipResponse.OriginatingFrom,
            EventTypeId = skipResponse.EventTypeId,
            MessageType = MessageType.SkipResponse,
            MessageContent = new MessageContent
            {
                ErrorContent = new ErrorContent { ErrorText = "Skipped by operator" },
            },
        };
        await harness.DeliverFromEndpointToResolver(skipWithReason, "skip-rsp-1");
        Assert.AreEqual(ResolutionStatus.Skipped, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // 5. The delayed recovered ResolutionResponse now arrives at the Resolver: the row must
        //    stay Skipped with the skip's own message id and reason preserved.
        await harness.DeliverFromEndpointToResolver(delayedRecoveredResolution, "retry-recovered-late-rsp-1");

        Assert.AreEqual(2, harness.HandlerCalls, "Handler must not have re-run on the recovered delivery.");
        var finalRow = (await harness.Store.GetEvent(Endpoint, EventId))!;
        Assert.AreEqual(
            ResolutionStatus.Skipped,
            finalRow.ResolutionStatus,
            "A recovered retry resolution arriving after an operator skip must leave the event Skipped.");
        Assert.AreEqual("skip-rsp-1", finalRow.LastMessageId, "The skip response's own message id must be kept.");
        Assert.AreEqual("Skipped by operator", finalRow.Reason, "The skip response's own reason must be kept.");
    }

    [TestMethod]
    public async Task Retry_crashing_after_unblock_before_sending_resolution_sends_duplicate_skip_and_leaves_Failed()
    {
        var attempt = 0;
        var harness = CreateHarness(_ =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("transient downstream outage");
            return Task.CompletedTask;
        });

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // Delivery 1: handler succeeds, inbox records req-1 & retry-1, UnblockSession succeeds,
        // then SendResolutionResponse fails transiently (crash after unblock, before sending).
        harness.Sender.SendResolutionException = new Core.Messages.Exceptions.TransientException("broker send failed");
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        harness.Sender.SendResolutionException = null;

        Assert.AreEqual(2, harness.HandlerCalls);
        Assert.IsNull(harness.ReadSessionState().BlockedByEventId, "Session was already unblocked before the send failure.");
        Assert.AreEqual(0, harness.Sender.PendingCount, "ResolutionResponse was never sent.");
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);

        // Delivery 2: hosted pre-check runs ahead of the session guard, sees the session is already
        // unblocked, emits duplicate telemetry, and sends DuplicateDetected skip (leaving Failed).
        var redelivery = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");
        var sent = harness.Sender.DequeueSingleToResolver();
        await harness.DeliverFromEndpointToResolver(sent, "retry-dup-after-unblock-1");

        Assert.AreEqual(2, harness.HandlerCalls, "Handler must not re-run.");
        Assert.IsTrue(redelivery.WasCompleted);
        Assert.AreEqual(HandlerOutcome.DuplicateDetected, redelivery.HandlerOutcome);
        Assert.AreEqual(ConsumerOutcome.Duplicate, redelivery.SettledOutcome);
        Assert.AreEqual(1, harness.Observer.Duplicates.Count);
        Assert.AreEqual(MessageType.SkipResponse, sent.MessageType);
        Assert.AreEqual(InboxMiddleware.DuplicateReason, sent.MessageContent.ErrorContent?.ErrorText);
        Assert.AreEqual(ResolutionStatus.Failed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);
    }

    [TestMethod]
    public async Task Retry_reusing_source_message_id_when_only_source_receipt_exists_does_not_recover_resolution()
    {
        var harness = CreateHarness(_ => throw new InvalidOperationException("initial failure"));

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // Record ONLY the original source id ("req-1"), then deliver a RetryRequest that reuses
        // "req-1" as its own MessageId (so MessageId == InboxMessageId == BlockedByMessageId).
        // The lookup cannot prove a distinct retry receipt, so recovery must be rejected.
        await harness.InboxStore.RecordProcessedAsync(Endpoint, "req-1");

        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "req-1");

        var sent = harness.Sender.DequeueSingleToResolver();
        Assert.AreEqual(
            MessageType.SkipResponse,
            sent.MessageType,
            "When MessageId, InboxMessageId, and BlockedByMessageId are all equal, recovery must be rejected and answer as DuplicateDetected.");
        Assert.AreEqual(InboxMiddleware.DuplicateReason, sent.MessageContent.ErrorContent?.ErrorText);
    }

    [TestMethod]
    public async Task Original_receipt_without_retry_receipt_does_not_skip_handler()
    {
        var attempt = 0;
        var harness = CreateHarness(_ =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("initial failure");
            return Task.CompletedTask;
        });

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // Simulate a crash between the two inbox writes: only the original source MessageId
        // ("req-1") is recorded; the retry's own MessageId ("retry-1") is NOT recorded.
        await harness.InboxStore.RecordProcessedAsync(Endpoint, "req-1");

        var delivery = await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");

        Assert.AreEqual(2, harness.HandlerCalls, "The original message receipt alone must not skip the retry handler.");
        Assert.AreEqual(0, harness.Observer.Duplicates.Count);
        Assert.IsTrue(delivery.WasCompleted);
        Assert.IsNull(harness.ReadSessionState().BlockedByEventId);

        var resolution = harness.Sender.DequeueSingle(MessageType.ResolutionResponse);
        await harness.DeliverFromEndpointToResolver(resolution, "retry-rsp-1");
        Assert.AreEqual(ResolutionStatus.Completed, (await harness.Store.GetEvent(Endpoint, EventId))!.ResolutionStatus);
    }

    [TestMethod]
    public async Task Retry_duplicate_when_session_block_belongs_to_newer_resubmission_handoff_answers_as_today()
    {
        var harness = CreateHarness(ctx =>
        {
            if (ctx.MessageType == MessageType.EventRequest)
                throw new InvalidOperationException("initial failure");

            if (ctx.MessageType == MessageType.ResubmissionRequest)
            {
                ctx.HandlerOutcome = HandlerOutcome.PendingHandoff;
                ctx.HandoffMetadata = new HandoffMetadata("Awaiting external review", "JOB-42", TimeSpan.FromHours(1));
            }

            return Task.CompletedTask;
        });

        // 1. Initial EventRequest fails and schedules RetryRequest carrying InboxMessageId = "req-1".
        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        // 2. Retry's own receipt exists in the inbox, AND a newer resubmission ("resub-1") now owns
        //    the session block as Pending+Handoff (BlockedByMessageId = "resub-1" != "req-1").
        await harness.InboxStore.RecordProcessedAsync(Endpoint, "retry-1");

        var resubmission = new Message
        {
            MessageId = "resub-1",
            CorrelationId = "corr-1",
            EventId = EventId,
            SessionId = SessionId,
            To = Endpoint,
            From = Constants.ManagerId,
            OriginatingFrom = Constants.ManagerId,
            OriginatingMessageId = "req-1",
            ParentMessageId = "err-rsp-1",
            EventTypeId = "OrderPlaced",
            MessageType = MessageType.ResubmissionRequest,
            MessageContent = eventRequest.MessageContent,
        };
        await harness.DeliverToResolver(resubmission, Constants.ManagerId, "resub-1");
        await harness.DeliverToSubscriber(resubmission, "resub-1");

        var handoffResponse = harness.Sender.DequeueSingle(MessageType.PendingHandoffResponse);
        await harness.DeliverFromEndpointToResolver(handoffResponse, "handoff-rsp-1");
        Assert.AreEqual("resub-1", harness.ReadSessionState().BlockedByMessageId);

        // 3. Stale duplicate retry ("retry-1") arrives: its InboxMessageId ("req-1") does not match
        //    the current block owner ("resub-1"), so it must NOT emit ResolutionResponse.
        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");

        var sent = harness.Sender.DequeueSingleToResolver();
        Assert.AreEqual(
            MessageType.SkipResponse,
            sent.MessageType,
            "When the block belongs to a newer attempt/handoff, the retry duplicate must answer as today (DuplicateDetected), not ResolutionResponse.");
        Assert.AreEqual(InboxMiddleware.DuplicateReason, sent.MessageContent.ErrorContent?.ErrorText);
    }

    [TestMethod]
    public async Task Customer_handler_setting_DuplicateDetected_without_inbox_receipt_answers_as_today()
    {
        var attempt = 0;
        var harness = CreateHarness(ctx =>
        {
            attempt++;
            if (attempt == 1)
                throw new InvalidOperationException("initial failure");

            // Customer's own handler sets DuplicateDetected without any inbox receipt.
            ctx.HandlerOutcome = HandlerOutcome.DuplicateDetected;
            return Task.CompletedTask;
        });

        var eventRequest = CreateEventRequest("req-1");
        await harness.DeliverToResolver(eventRequest, PublisherEndpoint, "req-1");
        await harness.DeliverToSubscriber(eventRequest, "req-1");

        var errorResponse = harness.Sender.DequeueSingle(MessageType.ErrorResponse);
        var scheduledRetry = harness.Sender.DequeueSingle(MessageType.RetryRequest);
        await harness.DeliverFromEndpointToResolver(errorResponse, "err-rsp-1");

        await harness.DeliverScheduledRetryToSubscriber(scheduledRetry, "retry-1");

        var sent = harness.Sender.DequeueSingleToResolver();
        Assert.AreEqual(
            MessageType.SkipResponse,
            sent.MessageType,
            "A customer-set DuplicateDetected outcome is not an inbox receipt and must answer as today.");
        Assert.AreEqual(InboxMiddleware.DuplicateReason, sent.MessageContent.ErrorContent?.ErrorText);
    }

    private static Harness CreateHarness(Func<IMessageContext, Task> onHandle)
    {
        var endpointSub = TopologyDescriptor.EndpointSubscription(Endpoint);
        var retryRule = endpointSub.Rules.Single(r => r.Name == "retry");
        Assert.AreEqual($"user.To = '{Constants.RetryId}'", retryRule.Filter);
        Assert.AreEqual($"SET user.To = '{Endpoint}'; SET user.From = '{Constants.RetryId}'", retryRule.Action);

        var sender = new RecordingSender();
        var responseService = new ResponseService(sender);
        var retries = new DefaultRetryPolicyProvider()
            .SetDefaultPolicy(new RetryPolicy { MaxRetries = 3, BaseDelay = TimeSpan.FromMinutes(5) });

        var calls = 0;
        var observer = new DuplicateRecordingObserver();
        var notifier = new MessageLifecycleNotifier([observer]);
        var inboxStore = new InMemoryInboxStore();
        var duplicateDetector = new InboxDuplicateDetector(inboxStore, notifier, endpointScope: Endpoint);

        IEventContextHandler handler = new InboxMiddleware(
            new DelegateEventContextHandler(ctx =>
            {
                calls++;
                return onHandle(ctx);
            }),
            inboxStore,
            notifier,
            checkHandledUpstream: true,
            endpointScope: Endpoint);

        var subscriber = new StrictMessageHandler(
            handler,
            responseService,
            NullLogger.Instance,
            retries,
            pipeline: null,
            lifecycleNotifier: notifier,
            failureDispositionClassifier: null,
            inboxDuplicateDetector: duplicateDetector);

        var store = new InMemoryMessageStore();
        var resolver = new ResolverService(store);
        return new Harness(subscriber, resolver, store, inboxStore, observer, sender, new SnapshotServiceBusSession(), () => calls);
    }

    private static Message CreateEventRequest(string messageId, string eventId = EventId) => new()
    {
        MessageId = messageId,
        CorrelationId = "corr-1",
        EventId = eventId,
        SessionId = SessionId,
        To = Endpoint,
        From = PublisherEndpoint,
        OriginatingFrom = PublisherEndpoint,
        OriginatingMessageId = Constants.Self,
        ParentMessageId = Constants.Self,
        RetryCount = 0,
        EventTypeId = "OrderPlaced",
        MessageType = MessageType.EventRequest,
        MessageContent = new MessageContent
        {
            EventContent = new EventContent { EventTypeId = "OrderPlaced", EventJson = "{\"orderId\":\"ORD-1\"}" },
        },
    };

    private sealed class Harness(
        StrictMessageHandler subscriber,
        ResolverService resolver,
        InMemoryMessageStore store,
        InMemoryInboxStore inboxStore,
        DuplicateRecordingObserver observer,
        RecordingSender sender,
        SnapshotServiceBusSession session,
        Func<int> getHandlerCalls)
    {
        public InMemoryMessageStore Store { get; } = store;
        public InMemoryInboxStore InboxStore { get; } = inboxStore;
        public DuplicateRecordingObserver Observer { get; } = observer;
        public RecordingSender Sender { get; } = sender;
        public SnapshotServiceBusSession Session { get; } = session;
        public int HandlerCalls => getHandlerCalls();

        public SessionState ReadSessionState() => Session.ReadSnapshot();

        public async Task<DeliveryOutcome> DeliverToSubscriber(IMessage message, string brokerMessageId)
        {
            var received = ToReceivedMessage(message, brokerMessageId);
            Session.ResetDeliveryFlags();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), Session);
            await subscriber.Handle(context);
            return new DeliveryOutcome(Session.WasCompleted, Session.WasAbandoned, context.HandlerOutcome, context.SettledOutcome);
        }

        public async Task<DeliveryOutcome> DeliverScheduledRetryToSubscriber(IMessage scheduledRetry, string brokerMessageId)
        {
            var received = ToReceivedMessage(
                scheduledRetry,
                brokerMessageId,
                toOverride: Endpoint,
                fromOverride: Constants.RetryId);
            Session.ResetDeliveryFlags();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), Session);
            await subscriber.Handle(context);
            return new DeliveryOutcome(Session.WasCompleted, Session.WasAbandoned, context.HandlerOutcome, context.SettledOutcome);
        }

        public async Task DeliverFromEndpointToResolver(IMessage response, string brokerMessageId)
        {
            var received = ToReceivedMessage(
                response,
                brokerMessageId,
                fromOverride: Endpoint,
                nimBusSource: Endpoint);
            var resolverSession = new SnapshotServiceBusSession();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), resolverSession);
            await resolver.Handle(context);
            Assert.IsTrue(resolverSession.WasCompleted);
        }

        public async Task DeliverToResolver(IMessage request, string fromOverride, string brokerMessageId)
        {
            var received = ToReceivedMessage(
                request,
                brokerMessageId,
                fromOverride: fromOverride,
                nimBusSource: Endpoint);
            var resolverSession = new SnapshotServiceBusSession();
            var context = new MessageContext(new NimBus.ServiceBus.ServiceBusMessage(received), resolverSession);
            await resolver.Handle(context);
            Assert.IsTrue(resolverSession.WasCompleted);
        }

        private static ServiceBusReceivedMessage ToReceivedMessage(
            IMessage message,
            string brokerMessageId,
            string? toOverride = null,
            string? fromOverride = null,
            string? nimBusSource = null)
        {
            var sbOutgoing = MessageHelper.ToServiceBusMessage(message);
            var props = sbOutgoing.ApplicationProperties.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            if (toOverride is not null)
                props[nameof(UserPropertyName.To)] = toOverride;
            if (fromOverride is not null)
                props[nameof(UserPropertyName.From)] = fromOverride;
            if (nimBusSource is not null)
                props[nameof(UserPropertyName.NimBusSource)] = nimBusSource;

            return ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: sbOutgoing.Body,
                messageId: brokerMessageId,
                sessionId: sbOutgoing.SessionId,
                correlationId: sbOutgoing.CorrelationId,
                replyTo: sbOutgoing.ReplyTo,
                replyToSessionId: sbOutgoing.ReplyToSessionId,
                properties: props,
                enqueuedTime: DateTimeOffset.UtcNow);
        }
    }

    private sealed record DeliveryOutcome(
        bool WasCompleted,
        bool WasAbandoned,
        HandlerOutcome HandlerOutcome,
        string? SettledOutcome);

    private sealed class SnapshotServiceBusSession : IServiceBusSession
    {
        private BinaryData? _persistedState;

        public Exception? SetStateException { get; set; }
        public Exception? CompleteException { get; set; }
        public int CompleteAttempts { get; private set; }
        public bool WasCompleted { get; private set; }
        public bool WasAbandoned { get; private set; }

        public void ResetDeliveryFlags()
        {
            CompleteAttempts = 0;
            WasCompleted = false;
            WasAbandoned = false;
        }

        public SessionState ReadSnapshot() => SessionState.FromBinaryData(_persistedState);

        public Task CompleteAsync(IServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            CompleteAttempts++;
            if (CompleteException is not null)
                throw CompleteException;

            WasCompleted = true;
            return Task.CompletedTask;
        }

        public Task DeadLetterAsync(IServiceBusMessage message, string reason, string? v, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task AbandonAsync(IServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            WasAbandoned = true;
            return Task.CompletedTask;
        }

        public Task SetStateAsync(SessionState sessionState, CancellationToken cancellationToken = default)
        {
            if (SetStateException is not null)
                throw SetStateException;

            _persistedState = sessionState.ToBinaryData();
            return Task.CompletedTask;
        }

        public Task<SessionState> GetStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SessionState.FromBinaryData(_persistedState));

        public Task SendScheduledMessageAsync(Azure.Messaging.ServiceBus.ServiceBusMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class DelegateEventContextHandler(Func<IMessageContext, Task> handle) : IEventContextHandler
    {
        public Task Handle(IMessageContext context, CancellationToken cancellationToken = default) => handle(context);
    }

    private sealed class DuplicateRecordingObserver : IMessageLifecycleObserver
    {
        public List<MessageLifecycleContext> Duplicates { get; } = [];

        public Task OnDuplicateDetected(MessageLifecycleContext context, CancellationToken cancellationToken = default)
        {
            Duplicates.Add(context);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSender : ISender
    {
        private readonly List<IMessage> _pending = [];

        public Exception? SendResolutionException { get; set; }
        public int PendingCount => _pending.Count;

        public Task Send(IMessage message, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            if (SendResolutionException is not null && message.MessageType == MessageType.ResolutionResponse)
                throw SendResolutionException;

            _pending.Add(message);
            return Task.CompletedTask;
        }

        public Task Send(IEnumerable<IMessage> messages, int messageEnqueueDelay = 0, CancellationToken cancellationToken = default)
        {
            _pending.AddRange(messages);
            return Task.CompletedTask;
        }

        public Task<long> ScheduleMessage(IMessage message, DateTimeOffset scheduledEnqueueTime, CancellationToken cancellationToken = default)
        {
            _pending.Add(message);
            return Task.FromResult(1L);
        }

        public Task CancelScheduledMessage(long sequenceNumber, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public IMessage DequeueSingle(MessageType type)
        {
            var match = _pending.Single(m => m.MessageType == type);
            _pending.Remove(match);
            return match;
        }

        public IMessage DequeueSingleToResolver()
        {
            var match = _pending.Single(m => string.Equals(m.To, Constants.ResolverId, StringComparison.OrdinalIgnoreCase));
            _pending.Remove(match);
            return match;
        }
    }
}
