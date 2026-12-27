#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;
using NimBus.Core;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Approvals;
using NimBus.WebApp.Services.Operations;
using NimBus.WebApp.Tests.Mcp;
using CoreConstants = NimBus.Core.Messages.Constants;
using IEndpointApiController = NimBus.WebApp.ManagementApi.IEndpointApiController;
using IEventApiController = NimBus.WebApp.ManagementApi.IEventApiController;
using SessionStatus = NimBus.WebApp.ManagementApi.SessionStatus;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Coverage of the narrow payload-selection rule across plain resubmit, StoredPayloadAsync,
/// WebApp event details preview, MCP get_message (includePayload: true), bulk resubmit,
/// MCP resubmit execution, and approval upgrade safety.
/// </summary>
[TestClass]
public sealed class ResubmitPayloadSelectionTests
{
    private const string Endpoint = "ErpEndpoint";
    private const string EventId = "evt-resubmit-payload";
    private const string SessionId = "sess-1";
    private const string EventTypeId = "OrderPlaced";
    private const string CorrectedEventTypeId = "OrderPlacedV2";
    private const string PayloadA = "{\"orderId\":\"o-1\",\"amount\":100,\"source\":\"A\"}";
    private const string PayloadBParent = "{\"orderId\":\"o-1\",\"amount\":250,\"source\":\"parent-B\"}";
    private const string PayloadBAnswer = "{\"orderId\":\"o-1\",\"amount\":250,\"source\":\"answer-F2\"}";
    private const string PayloadB2 = "{\"orderId\":\"o-1\",\"amount\":300,\"source\":\"B2\"}";
    private const string PayloadC = "{\"orderId\":\"o-1\",\"amount\":999,\"source\":\"C\"}";

    [TestMethod]
    [DataRow(true, DisplayName = "history complete (chooses parent B over F2)")]
    [DataRow(false, DisplayName = "B's resubmission request missing (chooses F2)")]
    public async Task Plain_resubmit_sends_the_corrected_payload_with_its_type_session_and_command_parent(bool includeResubmissionRequest)
    {
        var expected = includeResubmissionRequest ? PayloadBParent : PayloadBAnswer;
        var store = await SeedEditedFailureAsync(includeResubmissionRequest, payloadBType: CorrectedEventTypeId);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "err-2");

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(expected, manager.EventJson);
        Assert.AreEqual(CorrectedEventTypeId, manager.EventTypeId);
        Assert.AreEqual(Endpoint, manager.Endpoint);
        Assert.AreEqual(SessionId, manager.ErrorResponse?.SessionId);
        Assert.AreEqual("err-2", manager.ErrorResponse?.MessageId);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "history complete")]
    [DataRow(false, DisplayName = "B's resubmission request missing")]
    public async Task StoredPayloadAsync_returns_the_corrected_payload_that_actually_failed(bool includeResubmissionRequest)
    {
        var expected = includeResubmissionRequest ? PayloadBParent : PayloadBAnswer;
        var store = await SeedEditedFailureAsync(includeResubmissionRequest);
        var coordinator = CreateCoordinator(store, new CapturingManagerClient());
        var lookup = await coordinator.FindCurrentAsync(Endpoint, EventId);

        Assert.IsNotNull(lookup.Target);
        var payload = await OperatorCommandCoordinator.StoredPayloadAsync(store, lookup.Target);

        Assert.AreEqual(expected, payload);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "history complete")]
    [DataRow(false, DisplayName = "B's resubmission request missing")]
    public async Task WebApp_preview_shows_the_corrected_payload_that_actually_failed(bool includeResubmissionRequest)
    {
        var expected = includeResubmissionRequest ? PayloadBParent : PayloadBAnswer;
        var store = await SeedEditedFailureAsync(includeResubmissionRequest);
        var sut = CreateEventImplementation(store, new CapturingManagerClient());

        var response = await sut.GetEventIdAsync(EventId, Endpoint);

        Assert.IsNotNull(response.Value);
        Assert.AreEqual(expected, response.Value.MessageContent?.EventContent?.EventJson);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "history complete")]
    [DataRow(false, DisplayName = "B's resubmission request missing")]
    public async Task Mcp_preview_shows_the_corrected_payload_that_actually_failed(bool includeResubmissionRequest)
    {
        var expected = includeResubmissionRequest ? PayloadBParent : PayloadBAnswer;
        var store = await SeedEditedFailureAsync(includeResubmissionRequest);
        await using var host = await StartMcpHostAsync(store, piiReader: true);

        await using var client = await host.CreateClientAsync();
        var result = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["includePayload"] = true,
        });

        Assert.IsFalse(result.IsError == true, "nimbus_get_message must succeed.");
        var body = JsonSerializer.SerializeToElement(result.StructuredContent);
        Assert.AreEqual(expected, body.GetProperty("payload").GetProperty("json").GetString());
    }

    [TestMethod]
    public async Task Second_plain_resubmit_after_B2_failed_sends_B2()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        var err3 = Message("err-3", MessageType.ErrorResponse, "2026-06-01T10:15:05Z", PayloadB2,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-2-missing", originatingMessageId: "req-1", errorText: "third failure");
        await store.StoreMessage(err3);
        await SeedRowAsync(store, err3, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB2, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-3");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadB2, manager.EventJson);
    }

    [TestMethod]
    [DataRow(MessageType.UnsupportedResponse, ResolutionStatus.Unsupported)]
    [DataRow(MessageType.DeferralResponse, ResolutionStatus.Deferred)]
    public async Task Narrow_rule_also_applies_to_unsupported_and_deferral_responses_when_parent_is_missing(
        MessageType responseType, ResolutionStatus status)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var responseMsg = Message("resp-2", responseType, "2026-06-01T10:05:05Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1");
        await store.StoreMessage(responseMsg);
        await SeedRowAsync(store, responseMsg, status);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadBAnswer, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadBAnswer, manager.EventJson);
    }

    [TestMethod]
    public async Task Matching_parent_B_beats_a_later_request_C_and_uses_parent_B_not_F2()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: true);
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-2", originatingMessageId: "req-1"));

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadBParent, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadBParent, manager.EventJson);
    }

    [TestMethod]
    public async Task Matching_parent_B_wins_when_requests_have_equal_timestamps()
    {
        var store = new InMemoryMessageStore();
        const string sameTime = "2026-06-01T10:05:00Z";
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, sameTime, PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, sameTime, PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, sameTime, PayloadBParent,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));

        var failureOnB = Message("err-2", MessageType.ErrorResponse, sameTime, PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(failureOnB);
        await SeedRowAsync(store, failureOnB, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadBParent, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadBParent, manager.EventJson);
    }

    [TestMethod]
    public async Task Empty_answer_naming_parent_B_with_newer_request_C_stays_on_6_0_0_rule_and_sends_C()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", PayloadBParent,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-2", originatingMessageId: "req-1"));

        var emptyErr = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(emptyErr);
        await SeedRowAsync(store, emptyErr, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadC, EventTypeId);
    }

    [TestMethod]
    [DataRow("", null, DisplayName = "empty non-null DeadLetterErrorDescription")]
    [DataRow(null, "", DisplayName = "empty non-null DeadLetterReason")]
    [DataRow("Unauthorized", "Unauthorized", DisplayName = "populated dead-letter fields")]
    public async Task Dead_letter_field_even_empty_non_null_stays_on_6_0_0_rule(string? dlqDesc, string? dlqReason)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", PayloadBParent,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));

        var dlq = Message("dlq-1", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1",
            errorText: "dlq", deadLetterReason: dlqReason, deadLetterDescription: dlqDesc);
        await store.StoreMessage(dlq);
        await SeedRowAsync(store, dlq, ResolutionStatus.DeadLettered);

        await AssertPreviewEqualsSendAsync(store, "dlq-1", PayloadC, EventTypeId);
    }

    [TestMethod]
    [DataRow("ce-1", null, null, null, DisplayName = "CloudEventId")]
    [DataRow(null, "https://src.example", null, null, DisplayName = "CloudEventSource")]
    [DataRow(null, null, "com.example.order", null, DisplayName = "CloudEventType")]
    [DataRow(null, null, null, "orders/1", DisplayName = "CloudEventSubject")]
    public async Task CloudEvents_identity_on_row_stays_on_6_0_0_rule_even_when_message_is_converted_from_row(
        string? ceId, string? ceSource, string? ceType, string? ceSubject)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));

        // Do not store err-2 in the messages container so FindCurrentAsync and GetEventIdAsync
        // both convert from the tracked UnresolvedEvent row (which carries the CloudEvents fields).
        var rowOnlyFailure = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-missing", originatingMessageId: "req-1",
            errorText: "boom", cloudEventId: ceId, cloudEventSource: ceSource, cloudEventType: ceType, cloudEventSubject: ceSubject);
        await SeedRowAsync(store, rowOnlyFailure, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadC, EventTypeId);
    }

    [TestMethod]
    [DataRow("{\"amount\":250", DisplayName = "incomplete JSON")]
    [DataRow("{\"$piiMasked\":true,\"amount\":250}", DisplayName = "masked JSON")]
    [DataRow("{\"note\":\"cut… [truncated]\"}", DisplayName = "audit truncation marker")]
    [DataRow("{\"note\":\"cut\\n...[TRUNCATED]...\"}", DisplayName = "service bus truncation marker")]
    [DataRow("[REDACTED:unknown-type]", DisplayName = "unknown-type redaction marker")]
    public async Task Damaged_or_marked_target_json_stays_on_6_0_0_rule_and_sends_intact_request(string damagedJson)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", damagedJson,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-missing", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadA, EventTypeId);
    }

    [TestMethod]
    [DataRow(null, null, DisplayName = "no type on header or body")]
    [DataRow(null, CorrectedEventTypeId, DisplayName = "missing header type, body type only")]
    [DataRow(EventTypeId, CorrectedEventTypeId, DisplayName = "disagreeing header and body types")]
    public async Task Target_without_unambiguous_header_type_stays_on_6_0_0_rule_for_payload_and_type(
        string? targetHeaderType, string? targetBodyType)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self, eventTypeId: EventTypeId));
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", PayloadBParent,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1", eventTypeId: EventTypeId));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1", eventTypeId: CorrectedEventTypeId));

        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1",
            eventTypeId: targetHeaderType!, bodyEventTypeId: targetBodyType, errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        // 6.0.0: payload is latest request C; type is target's header if non-empty, else latest request C's type.
        var expectedType = string.IsNullOrEmpty(targetHeaderType) ? CorrectedEventTypeId : targetHeaderType;
        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadC, expectedType);
    }

    [TestMethod]
    public async Task Approval_filed_on_6_0_0_for_typeless_row_keeps_6_0_0_payload_and_type()
    {
        var store = new InMemoryMessageStore();
        const string payloadB = "{\"CustomerName\":\"Bob\",\"Note\":\"from-B\"}";
        const string payloadC = "{\"CustomerName\":\"Carol\",\"Note\":\"from-C\"}";

        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", payloadB,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1",
            eventTypeId: nameof(PlainOrderEvent)));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", payloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1",
            eventTypeId: nameof(SensitiveOrderEvent)));

        // Type-less failure row (EventTypeId == null) referencing resub-1: on 6.0.0, both
        // ResolveEventTypeIdAsync and StoredPayloadAsync resolved against newer request C.
        var typelessErr = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", payloadB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1",
            eventTypeId: null!, bodyEventTypeId: null, errorText: "boom");
        await store.StoreMessage(typelessErr);
        await SeedRowAsync(store, typelessErr, ResolutionStatus.Failed);

        var platform = new SensitivePlatform();
        var coordinator = CreateCoordinator(store, new CapturingManagerClient(), platform);
        var lookup = await coordinator.FindCurrentAsync(Endpoint, EventId);
        Assert.IsNotNull(lookup.Target);

        Assert.AreEqual(nameof(SensitiveOrderEvent), await coordinator.ResolveEventTypeIdAsync(lookup.Target));
        Assert.AreEqual(payloadC, await OperatorCommandCoordinator.StoredPayloadAsync(store, lookup.Target));

        var approvalService = new ApprovalRequestService(
            [store], store, store, coordinator,
            new OperatorOperationJournal([store], store, new CapturingManagerClient(), NullLogger<OperatorOperationJournal>.Instance),
            platform, new EventJsonMasker(platform), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new NoOpApprovalNotifier(), NullLogger<ApprovalRequestService>.Instance);

        var view = await approvalService.DescribeAsync(new ApprovalRequest
        {
            RequestId = "req-6-0-0",
            EndpointId = Endpoint,
            EventId = EventId,
            MessageId = "err-2",
            EventTypeId = nameof(SensitiveOrderEvent),
            State = ApprovalRequestState.Pending,
            Fields = [new ApprovalSuspectField { Path = "$.Note", Reason = "typo" }],
        });

        Assert.IsTrue(view.MessageAvailable);
        Assert.AreEqual("from-C", view.Fields.Single().CurrentValue,
            "An approval filed on 6.0.0 against C must still read C's values, never B's.");
    }

    [TestMethod]
    [DataRow("casing", DisplayName = "parent EventId has different casing")]
    [DataRow("no-endpoint", DisplayName = "parent has no recorded EndpointId")]
    [DataRow("other-endpoint", DisplayName = "parent recorded under another endpoint")]
    [DataRow("other-session", DisplayName = "parent in another session")]
    [DataRow("other-type", DisplayName = "parent has different EventTypeId")]
    [DataRow("masked-parent", DisplayName = "parent carries masked JSON")]
    [DataRow("no-target-session", DisplayName = "target has missing SessionId")]
    public async Task Parent_ownership_and_validity_failures_fall_back_to_6_0_0_rule(string scenario)
    {
        // For the casing scenario, intercept GetEventHistory to also return the other-casing
        // row as SQL Server's case-insensitive lookup can.
        var store = new InterceptingHistoryStore();
        var targetSession = scenario == "no-target-session" ? string.Empty : SessionId;
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self, sessionId: targetSession));
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1", sessionId: targetSession));

        var parentMsg = Message(
            messageId: "resub-1",
            type: MessageType.ResubmissionRequest,
            enqueuedUtc: "2026-06-01T10:05:00Z",
            eventJson: scenario == "masked-parent" ? "{\"$piiMasked\":true,\"amount\":250}" : PayloadBParent,
            from: CoreConstants.ManagerId,
            to: scenario == "other-endpoint" ? "OtherEndpoint" : Endpoint,
            parentMessageId: "err-1",
            originatingMessageId: "req-1",
            eventTypeId: scenario == "other-type" ? CorrectedEventTypeId : EventTypeId,
            endpointId: scenario switch { "no-endpoint" => null!, "other-endpoint" => "OtherEndpoint", _ => Endpoint },
            sessionId: scenario == "other-session" ? "sess-other" : targetSession);
        if (scenario == "casing")
        {
            parentMsg.EventId = EventId.ToUpperInvariant();
            store.ExtraHistory.Add(parentMsg);
        }
        else
        {
            await store.StoreMessage(parentMsg);
        }

        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1",
            sessionId: targetSession, errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadC, EventTypeId);
    }

    [TestMethod]
    public async Task Unrelated_requests_on_another_endpoint_or_session_do_not_block_missing_parent_fallback()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        await store.StoreMessage(Message("other-ep-req", MessageType.ResubmissionRequest, "2026-06-01T10:09:00Z",
            "{\"foreign\":\"endpoint\"}", CoreConstants.ManagerId, "OtherEndpoint",
            parentMessageId: "err-1", originatingMessageId: "req-1", endpointId: "OtherEndpoint", sessionId: SessionId));
        await store.StoreMessage(Message("other-sess-req", MessageType.ResubmissionRequest, "2026-06-01T10:09:00Z",
            "{\"foreign\":\"session\"}", CoreConstants.ManagerId, Endpoint,
            parentMessageId: "err-1", originatingMessageId: "req-1", endpointId: Endpoint, sessionId: "sess-other"));

        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadBAnswer, EventTypeId);
    }

    [TestMethod]
    public async Task Failed_handoff_stays_unchanged_and_preview_matches_send()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("pending-1", MessageType.PendingHandoffResponse, "2026-06-01T10:00:01Z", PayloadA,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "req-1", originatingMessageId: "req-1"));
        await store.StoreMessage(Message("hf-1", MessageType.HandoffFailedRequest, "2026-06-01T10:01:00Z", eventJson: null,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "pending-1", originatingMessageId: "req-1"));
        var errHf = Message("err-hf", MessageType.ErrorResponse, "2026-06-01T10:01:01Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "hf-1", originatingMessageId: "req-1", errorText: "external failed");
        await store.StoreMessage(errHf);
        await SeedRowAsync(store, errHf, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-hf", PayloadA, EventTypeId);
    }

    [TestMethod]
    public async Task Newer_RetryRequest_wins_on_both_send_and_WebApp_preview()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("retry-1", MessageType.RetryRequest, "2026-06-01T10:05:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));
        // Empty error response -> falls back to latest request; RetryRequest must win on preview AND send.
        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "retry-1", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-2", PayloadC, EventTypeId);
    }

    [TestMethod]
    public async Task Parked_handoff_beats_dead_lettered_settlement_details_in_both_preview_and_send()
    {
        const string parkedP = "{\"orderId\":\"o-1\",\"parked\":true}";
        const string settlementD = "{\"settlement\":\"external-result\"}";

        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", eventJson: null,
            "external", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("pending-1", MessageType.PendingHandoffResponse, "2026-06-01T10:00:01Z", parkedP,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "req-1", originatingMessageId: "req-1"));
        var dlq = Message("dlq-1", MessageType.ErrorResponse, "2026-06-01T10:01:01Z", settlementD,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "hc-1", originatingMessageId: "req-1",
            errorText: "dlq", deadLetterReason: "Dead", deadLetterDescription: "Dead");
        await store.StoreMessage(dlq);
        await SeedRowAsync(store, dlq, ResolutionStatus.DeadLettered);

        await AssertPreviewEqualsSendAsync(store, "dlq-1", parkedP, EventTypeId);
    }

    [TestMethod]
    public async Task Non_actionable_completed_row_stays_on_master_fast_latest_request_lookup()
    {
        var store = new InterceptingHistoryStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var completed = Message("res-1", MessageType.ResolutionResponse, "2026-06-01T10:00:05Z", "{\"result\":\"ok\"}",
            Endpoint, CoreConstants.ResolverId, parentMessageId: "req-1", originatingMessageId: "req-1");
        await store.StoreMessage(completed);
        await SeedRowAsync(store, completed, ResolutionStatus.Completed);

        var sut = CreateEventImplementation(store, new CapturingManagerClient());

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadA, preview.Value!.MessageContent?.EventContent?.EventJson);
        Assert.AreEqual(0, store.HistoryReads, "Completed rows must stay on the fast GetLatestEventRequestMessage path.");
    }

    [TestMethod]
    public async Task History_failure_clears_payload_in_details_and_makes_MCP_report_unavailable()
    {
        var failingStore = new InterceptingHistoryStore { ThrowOnHistoryRead = true };
        await SeedEditedFailureIntoAsync(failingStore, includeResubmissionRequest: false);

        var sut = CreateEventImplementation(failingStore, new CapturingManagerClient());
        var preview = await sut.GetEventIdAsync(EventId, Endpoint);

        Assert.IsNotNull(preview.Value);
        Assert.IsNull(preview.Value.MessageContent?.EventContent?.EventJson,
            "Details must show no payload rather than the terminal message's content when selection throws.");

        await using var host = await StartMcpHostAsync(failingStore, piiReader: true);
        await using var client = await host.CreateClientAsync();
        var result = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["includePayload"] = true,
        });

        Assert.IsTrue(result.IsError == true);
        var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        StringAssert.Contains(text, "[SourceUnavailable]", StringComparison.Ordinal);
        Assert.IsFalse(text.Contains(PayloadA, StringComparison.Ordinal), "Must never return originating payload.");
        Assert.IsFalse(text.Contains(PayloadBAnswer, StringComparison.Ordinal), "Must never return terminal payload.");
    }

    [TestMethod]
    public async Task Refused_event_read_stays_a_refusal_in_MCP_and_never_substitutes_originating_payload()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        await using var host = await McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            McpTestHost.UseStore(services, store);
            services.AddSingleton(new McpTestHost.StubAccess { PiiReader = true });
            services.AddSingleton<IEventJsonMasker>(NullEventJsonMasker.Instance);
            services.AddScoped<IEventApiController>(sp => ForbiddingEventProxy.Wrap(
                new EventImplementation(
                    applicationInsightsService: null!,
                    platform: sp.GetRequiredService<IPlatform>(),
                    managerClient: new CapturingManagerClient(),
                    handoffClientFactory: null!,
                    logger: NullLogger<EventImplementation>.Instance,
                    messageStore: store,
                    authorizationService: sp.GetRequiredService<IEndpointAuthorizationService>(),
                    adminService: null!,
                    serviceBusClient: null!,
                    auditLogService: sp.GetRequiredService<IAuditLogService>(),
                    handoffSettlement: null!,
                    httpContextAccessor: sp.GetRequiredService<IHttpContextAccessor>(),
                    payloadRedaction: sp.GetRequiredService<PayloadRedaction>(),
                    masker: sp.GetRequiredService<IEventJsonMasker>())));
        });

        await using var client = await host.CreateClientAsync();
        var result = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["includePayload"] = true,
        });

        Assert.IsTrue(result.IsError == true);
        var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        StringAssert.Contains(text, "[MessageNotFound]", StringComparison.Ordinal);
        Assert.IsFalse(text.Contains(PayloadA, StringComparison.Ordinal));
        Assert.IsFalse(text.Contains(PayloadBAnswer, StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(nameof(SensitiveOrderEvent), nameof(PlainOrderEvent), DisplayName = "sensitive payload type, plain row type")]
    [DataRow(nameof(PlainOrderEvent), nameof(SensitiveOrderEvent), DisplayName = "plain payload type, sensitive row type")]
    public async Task Disagreeing_payload_and_row_types_fail_closed_for_masked_reader_and_stay_visible_for_pii_reader(
        string payloadType, string rowType)
    {
        const string sensitiveJson = "{\"CustomerName\":\"Bob\",\"Note\":\"second\"}";
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", sensitiveJson,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self, eventTypeId: payloadType));
        // Empty error response with a different row type -> falls back to req-1 whose type disagrees with row.
        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "req-1", originatingMessageId: "req-1",
            eventTypeId: rowType, errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        var platform = new SensitivePlatform();
        var masker = new EventJsonMasker(platform);

        var maskedSut = CreateEventImplementation(store, new CapturingManagerClient(), piiReader: false, platform: platform, masker: masker);
        var maskedPreview = await maskedSut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(EventJsonMasker.UnknownTypeMarker, maskedPreview.Value!.MessageContent?.EventContent?.EventJson,
            "Disagreeing types must fail closed to UnknownTypeMarker for non-PiiReader.");

        var piiSut = CreateEventImplementation(store, new CapturingManagerClient(), piiReader: true, platform: platform, masker: masker);
        var piiPreview = await piiSut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(sensitiveJson, piiPreview.Value!.MessageContent?.EventContent?.EventJson);
        Assert.AreEqual(payloadType, piiPreview.Value.MessageContent?.EventContent?.EventTypeId);
    }

    [TestMethod]
    public async Task Masked_reader_sees_corrected_payload_B_masked_by_Bs_own_type_while_resubmit_sends_unmasked_B()
    {
        const string sensitiveA = "{\"CustomerName\":\"Alice\",\"Note\":\"first\"}";
        const string sensitiveB = "{\"CustomerName\":\"Bob\",\"Note\":\"second\"}";

        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", sensitiveA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self, eventTypeId: nameof(SensitiveOrderEvent)));
        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", sensitiveB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1",
            eventTypeId: nameof(SensitiveOrderEvent), errorText: "Validation failed");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        var platform = new SensitivePlatform();
        var masker = new EventJsonMasker(platform);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager, piiReader: false, platform: platform, masker: masker);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        var shownJson = preview.Value!.MessageContent?.EventContent?.EventJson;
        Assert.IsNotNull(shownJson);
        StringAssert.Contains(shownJson, "\"Note\":\"second\"", StringComparison.Ordinal);
        StringAssert.Contains(shownJson, "\"CustomerName\":\"***\"", StringComparison.Ordinal);
        StringAssert.Contains(shownJson, "\"$piiMasked\":true", StringComparison.Ordinal);
        Assert.IsFalse(shownJson.Contains("Bob", StringComparison.Ordinal), "Sensitive value must be masked before leaving the server.");

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(sensitiveB, manager.EventJson);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "null parent")]
    [DataRow("self", DisplayName = "self parent")]
    public async Task Old_row_without_a_real_parent_stays_on_6_0_0_fallback(string? parentMessageId)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var legacyErr = Message("err-1", MessageType.ErrorResponse, "2026-06-01T10:00:05Z", PayloadBAnswer,
            Endpoint, CoreConstants.ResolverId, parentMessageId: parentMessageId!, originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(legacyErr);
        await SeedRowAsync(store, legacyErr, ResolutionStatus.Failed);

        await AssertPreviewEqualsSendAsync(store, "err-1", PayloadA, EventTypeId);
    }

    [TestMethod]
    public async Task Bulk_resubmit_sends_corrected_payload_when_Bs_request_is_missing()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        var row = await store.GetEvent(Endpoint, EventId);
        row!.UpdatedAt = DateTime.UtcNow.AddMinutes(-25);
        var manager = new CapturingManagerClient();
        var coordinator = CreateCoordinator(store, manager);
        var admin = new AdminService(
            platform: new TestPlatform(),
            messageStore: store,
            capabilities: null!,
            sbAdmin: null!,
            sbClient: null!,
            managerClient: manager,
            subscriptionAdmin: null!,
            logger: NullLogger<AdminService>.Instance,
            rawCosmosClient: null,
            operatorCommands: coordinator);

        var result = await admin.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(1, result.Succeeded, string.Join("; ", result.Errors ?? []));
        Assert.AreEqual(PayloadBAnswer, manager.EventJson);
        Assert.AreEqual(EventTypeId, manager.EventTypeId);
    }

    [TestMethod]
    public async Task Mcp_resubmit_execution_sends_corrected_payload_when_Bs_request_is_missing()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        var manager = new CapturingManagerClient();
        await using var host = await StartMcpHostAsync(store, piiReader: true, managerClient: manager, contributor: true);

        await using var client = await host.CreateClientAsync();
        var msg = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
        });
        Assert.IsFalse(msg.IsError == true, string.Join(" ", msg.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        var messageVersion = JsonSerializer.SerializeToElement(msg.StructuredContent).GetProperty("messageVersion").GetString()!;

        var prepared = await client.CallToolAsync("nimbus_prepare_action", new Dictionary<string, object?>
        {
            ["action"] = "resubmit",
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["messageVersion"] = messageVersion,
        });
        Assert.IsFalse(prepared.IsError == true, string.Join(" ", prepared.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        var token = JsonSerializer.SerializeToElement(prepared.StructuredContent).GetProperty("actionToken").GetString()!;

        var executed = await client.CallToolAsync("nimbus_resubmit_message", new Dictionary<string, object?>
        {
            ["actionToken"] = token,
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["reason"] = "Retry corrected payload",
        });
        Assert.IsFalse(executed.IsError == true, string.Join(" ", executed.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        Assert.AreEqual(PayloadBAnswer, manager.EventJson);
        Assert.AreEqual(EventTypeId, manager.EventTypeId);
    }

    [TestMethod]
    public async Task Mcp_preview_keeps_the_65536_char_limit_while_plain_resubmit_sends_the_full_corrected_payload()
    {
        var largeB = "{\"orderId\":\"o-1\",\"blob\":\"" + new string('b', 70_000) + "\"}";
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", largeB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        await using var host = await StartMcpHostAsync(store, piiReader: true);
        await using var client = await host.CreateClientAsync();
        var result = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["includePayload"] = true,
        });

        Assert.IsFalse(result.IsError == true);
        var payload = JsonSerializer.SerializeToElement(result.StructuredContent).GetProperty("payload");
        Assert.IsTrue(payload.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(65_536, payload.GetProperty("json").GetString()!.Length);
        Assert.AreEqual(largeB[..65_536], payload.GetProperty("json").GetString());

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);
        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(largeB, manager.EventJson);
    }

    [TestMethod]
    public async Task Mcp_preview_still_refuses_includePayload_without_pii_reader()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        await using var host = await StartMcpHostAsync(store, piiReader: false);

        await using var client = await host.CreateClientAsync();
        var result = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["includePayload"] = true,
        });

        Assert.IsTrue(result.IsError == true);
    }

    private static async Task AssertPreviewEqualsSendAsync(
        IMessageTrackingStore store, string messageId, string expectedJson, string expectedType)
    {
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.IsNotNull(preview.Value);
        Assert.AreEqual(expectedJson, preview.Value.MessageContent?.EventContent?.EventJson, "Preview must equal send.");

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, messageId);
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(expectedJson, manager.EventJson);
        Assert.AreEqual(expectedType, manager.EventTypeId);
    }

    private static async Task<InMemoryMessageStore> SeedEditedFailureAsync(
        bool includeResubmissionRequest,
        string payloadBType = EventTypeId)
    {
        var store = new InMemoryMessageStore();
        await SeedEditedFailureIntoAsync(store, includeResubmissionRequest, payloadBType);
        return store;
    }

    private static async Task SeedEditedFailureIntoAsync(
        InMemoryMessageStore store,
        bool includeResubmissionRequest,
        string payloadBType = EventTypeId)
    {

        await store.StoreMessage(Message(
            messageId: "req-1",
            type: MessageType.EventRequest,
            enqueuedUtc: "2026-06-01T10:00:00Z",
            eventJson: PayloadA,
            from: "CrmEndpoint",
            to: Endpoint,
            parentMessageId: CoreConstants.Self,
            originatingMessageId: CoreConstants.Self,
            eventTypeId: EventTypeId));

        await store.StoreMessage(Message(
            messageId: "err-1",
            type: MessageType.ErrorResponse,
            enqueuedUtc: "2026-06-01T10:00:05Z",
            eventJson: PayloadA,
            from: Endpoint,
            to: CoreConstants.ResolverId,
            parentMessageId: "req-1",
            originatingMessageId: "req-1",
            eventTypeId: EventTypeId,
            errorText: "First failure on A"));

        if (includeResubmissionRequest)
        {
            await store.StoreMessage(Message(
                messageId: "resub-1",
                type: MessageType.ResubmissionRequest,
                enqueuedUtc: "2026-06-01T10:05:00Z",
                eventJson: PayloadBParent,
                from: CoreConstants.ManagerId,
                to: Endpoint,
                parentMessageId: "err-1",
                originatingMessageId: "req-1",
                eventTypeId: payloadBType));
        }

        var failureOnB = Message(
            messageId: "err-2",
            type: MessageType.ErrorResponse,
            enqueuedUtc: "2026-06-01T10:05:05Z",
            eventJson: PayloadBAnswer,
            from: Endpoint,
            to: CoreConstants.ResolverId,
            parentMessageId: "resub-1",
            originatingMessageId: "req-1",
            eventTypeId: payloadBType,
            errorText: "Second failure on B");

        await store.StoreMessage(failureOnB);
        await SeedRowAsync(store, failureOnB, ResolutionStatus.Failed);
    }

    private static async Task SeedRowAsync(InMemoryMessageStore store, MessageEntity terminal, ResolutionStatus status)
    {
        var row = new UnresolvedEvent
        {
            EventId = terminal.EventId,
            SessionId = terminal.SessionId,
            EndpointId = terminal.EndpointId,
            LastMessageId = terminal.MessageId,
            ParentMessageId = terminal.ParentMessageId,
            OriginatingMessageId = terminal.OriginatingMessageId,
            EventTypeId = terminal.EventTypeId,
            From = terminal.From,
            To = terminal.To,
            MessageType = terminal.MessageType,
            ResolutionStatus = status,
            EnqueuedTimeUtc = terminal.EnqueuedTimeUtc,
            UpdatedAt = terminal.EnqueuedTimeUtc,
            DeadLetterReason = terminal.DeadLetterReason,
            DeadLetterErrorDescription = terminal.DeadLetterErrorDescription,
            CloudEventId = terminal.CloudEventId,
            CloudEventSource = terminal.CloudEventSource,
            CloudEventType = terminal.CloudEventType,
            CloudEventSubject = terminal.CloudEventSubject,
            MessageContent = terminal.MessageContent,
        };

        var written = status switch
        {
            ResolutionStatus.Failed => await store.UploadFailedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.DeadLettered => await store.UploadDeadletteredMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Unsupported => await store.UploadUnsupportedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Deferred => await store.UploadDeferredMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Completed => await store.UploadCompletedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };
        Assert.IsTrue(written);
    }

    private static MessageEntity Message(
        string messageId,
        MessageType type,
        string enqueuedUtc,
        string? eventJson,
        string from,
        string to,
        string parentMessageId,
        string originatingMessageId,
        string eventTypeId = EventTypeId,
        string? bodyEventTypeId = "__same__",
        string? errorText = null,
        string endpointId = Endpoint,
        string sessionId = SessionId,
        string? deadLetterReason = null,
        string? deadLetterDescription = null,
        string? cloudEventId = null,
        string? cloudEventSource = null,
        string? cloudEventType = null,
        string? cloudEventSubject = null)
    {
        var effectiveBodyType = bodyEventTypeId == "__same__" ? eventTypeId : bodyEventTypeId;
        return new()
        {
            EventId = EventId,
            MessageId = messageId,
            EndpointId = endpointId,
            SessionId = sessionId,
            MessageType = type,
            EnqueuedTimeUtc = DateTime.Parse(enqueuedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
            EventTypeId = eventTypeId,
            From = from,
            To = to,
            ParentMessageId = parentMessageId,
            OriginatingMessageId = originatingMessageId,
            DeadLetterReason = deadLetterReason!,
            DeadLetterErrorDescription = deadLetterDescription!,
            CloudEventId = cloudEventId,
            CloudEventSource = cloudEventSource,
            CloudEventType = cloudEventType,
            CloudEventSubject = cloudEventSubject,
            MessageContent = new MessageContent
            {
                EventContent = eventJson is null ? null : new EventContent { EventTypeId = effectiveBodyType!, EventJson = eventJson },
                ErrorContent = errorText is null ? null : new ErrorContent { ErrorType = "TestException", ErrorText = errorText },
            },
        };
    }

    private static Task<McpTestHost> StartMcpHostAsync(
        IMessageTrackingStore store, bool piiReader, CapturingManagerClient? managerClient = null, bool contributor = false) =>
        McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            if (store is InMemoryMessageStore mem)
                McpTestHost.UseStore(services, mem);
            else
            {
                services.AddSingleton<IMessageTrackingStore>(store);
                if (store is IEndpointMetadataStore meta) services.AddSingleton(meta);
                if (store is IOperatorOperationStore ops) services.AddSingleton(ops);
            }

            if (managerClient is not null)
            {
                services.AddSingleton<IManagerClient>(managerClient);
                var endpoints = InterfaceFake<IEndpointApiController>.Create();
                endpoints.On(nameof(IEndpointApiController.GetEndpointSessionIdAsync), _ => Task.FromResult<ActionResult<SessionStatus>>(
                    new OkObjectResult(new SessionStatus { SessionId = SessionId, PendingEvents = [], DeferredEvents = [] })));
                services.AddSingleton(endpoints.Instance);
            }

            services.AddSingleton(new McpTestHost.StubAccess { PiiReader = piiReader, Contributor = contributor });
            services.AddSingleton<IEventJsonMasker>(NullEventJsonMasker.Instance);
            services.AddScoped<IEventApiController>(sp => new EventImplementation(
                applicationInsightsService: null!,
                platform: sp.GetRequiredService<IPlatform>(),
                managerClient: managerClient ?? new CapturingManagerClient(),
                handoffClientFactory: null!,
                logger: NullLogger<EventImplementation>.Instance,
                messageStore: store,
                authorizationService: sp.GetRequiredService<IEndpointAuthorizationService>(),
                adminService: null!,
                serviceBusClient: null!,
                auditLogService: sp.GetRequiredService<IAuditLogService>(),
                handoffSettlement: null!,
                httpContextAccessor: sp.GetRequiredService<IHttpContextAccessor>(),
                payloadRedaction: sp.GetRequiredService<PayloadRedaction>(),
                masker: sp.GetRequiredService<IEventJsonMasker>()));
        });

    private static OperatorCommandCoordinator CreateCoordinator(
        IMessageTrackingStore store, IManagerClient managerClient, IPlatform? platform = null) =>
        new(
            store,
            managerClient,
            new ConfigurableAuthorizationService(piiReader: true),
            new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            platform ?? new TestPlatform(),
            NullLogger<OperatorCommandCoordinator>.Instance);

    private static EventImplementation CreateEventImplementation(
        IMessageTrackingStore store,
        IManagerClient managerClient,
        bool piiReader = true,
        IPlatform? platform = null,
        IEventJsonMasker? masker = null)
    {
        var effectivePlatform = platform ?? new TestPlatform();
        var effectiveMasker = masker ?? NullEventJsonMasker.Instance;
        return new(
            applicationInsightsService: null!,
            platform: effectivePlatform,
            managerClient: managerClient,
            handoffClientFactory: null!,
            logger: NullLogger<EventImplementation>.Instance,
            messageStore: store,
            authorizationService: new ConfigurableAuthorizationService(piiReader),
            adminService: null!,
            serviceBusClient: null!,
            auditLogService: new NoOpAuditLogService(),
            handoffSettlement: null!,
            httpContextAccessor: new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            payloadRedaction: new PayloadRedaction(effectiveMasker, effectivePlatform),
            masker: effectiveMasker);
    }

    private sealed class TestPlatform : Platform
    {
        public TestPlatform()
        {
            AddEndpoint(new ErpEndpoint());
        }
    }

    private sealed class SensitivePlatform : Platform
    {
        public SensitivePlatform()
        {
            AddEndpoint(new ErpEndpoint());
        }
    }

    private sealed class ErpEndpoint : NimBus.Core.Endpoints.Endpoint
    {
        public ErpEndpoint()
        {
            Produces<SensitiveOrderEvent>();
            Produces<PlainOrderEvent>();
        }
    }

    private sealed class SensitiveOrderEvent : Event
    {
        [Sensitive]
        public string? CustomerName { get; set; }

        public string? Note { get; set; }
    }

    private sealed class PlainOrderEvent : Event
    {
        public string? CustomerName { get; set; }
        public string? Note { get; set; }
    }

    private sealed class CapturingManagerClient : IManagerClient, IManagerCommandClient
    {
        public MessageEntity? ErrorResponse { get; private set; }
        public string? Endpoint { get; private set; }
        public string? EventTypeId { get; private set; }
        public string? EventJson { get; private set; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson) =>
            Resubmit(errorResponse, endpoint, eventTypeId, eventJson, messageId: null);

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson, string? messageId)
        {
            ErrorResponse = errorResponse;
            Endpoint = endpoint;
            EventTypeId = eventTypeId;
            EventJson = eventJson;
            return Task.CompletedTask;
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) => throw new NotSupportedException();
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId, string? messageId) => throw new NotSupportedException();
    }

    private sealed class NoOpAuditLogService : IAuditLogService
    {
        public Task LogAuditAsync(
            MessageAuditType type,
            HttpContext context,
            bool accessDenied = false,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpApprovalNotifier : IApprovalNotifier
    {
        public Task NotifyAsync(ApprovalRequest request, HttpRequest? httpRequest, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ConfigurableAuthorizationService(bool piiReader) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(piiReader);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Owner, IsPiiReader = piiReader });
        public string? GetCurrentUserName() => "test-user";
    }

    private sealed class InterceptingHistoryStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int HistoryReads { get; private set; }
        public bool ThrowOnHistoryRead { get; set; }
        public List<MessageEntity> ExtraHistory { get; } = [];

        async Task<IEnumerable<MessageEntity>> IMessageTrackingStore.GetEventHistory(string eventId)
        {
            HistoryReads++;
            if (ThrowOnHistoryRead)
                throw new InvalidOperationException("History store unavailable.");
            var baseHistory = await base.GetEventHistory(eventId);
            return ExtraHistory.Count == 0 ? baseHistory : baseHistory.Concat(ExtraHistory);
        }
    }

    public class ForbiddingEventProxy : DispatchProxy
    {
        private IEventApiController _inner = null!;

        public static IEventApiController Wrap(IEventApiController inner)
        {
            var proxy = DispatchProxy.Create<IEventApiController, ForbiddingEventProxy>();
            ((ForbiddingEventProxy)(object)proxy!)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IEventApiController.GetEventIdAsync))
                return Task.FromResult<ActionResult<NimBus.WebApp.ManagementApi.Event>>(new ForbidResult());
            return targetMethod!.Invoke(_inner, args);
        }
    }
}
