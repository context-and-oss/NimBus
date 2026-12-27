#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Manager;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Operations;
using NimBus.WebApp.Tests.Mcp;
using CoreConstants = NimBus.Core.Messages.Constants;
using IEventApiController = NimBus.WebApp.ManagementApi.IEventApiController;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Coverage of the narrow payload-selection rule across plain resubmit, StoredPayloadAsync,
/// WebApp event details preview, and MCP get_message (includePayload: true).
/// </summary>
[TestClass]
public sealed class ResubmitPayloadSelectionTests
{
    private const string Endpoint = "ErpEndpoint";
    private const string EventId = "evt-resubmit-payload";
    private const string SessionId = "sess-1";
    private const string EventTypeId = "OrderPlaced";
    private const string CorrectedEventTypeId = "OrderPlacedV2";
    private const string PayloadA = "{\"orderId\":\"o-1\",\"amount\":100}";
    private const string PayloadB = "{\"orderId\":\"o-1\",\"amount\":250}";
    private const string PayloadC = "{\"orderId\":\"o-1\",\"amount\":999}";

    [TestMethod]
    [DataRow(true, DisplayName = "history complete")]
    [DataRow(false, DisplayName = "B's resubmission request missing")]
    public async Task Plain_resubmit_sends_the_corrected_payload_with_its_type_session_and_command_parent(bool includeResubmissionRequest)
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest, payloadBType: CorrectedEventTypeId);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "err-2");

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(PayloadB, manager.EventJson);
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
        var store = await SeedEditedFailureAsync(includeResubmissionRequest);
        var coordinator = CreateCoordinator(store, new CapturingManagerClient());
        var lookup = await coordinator.FindCurrentAsync(Endpoint, EventId);

        Assert.IsNotNull(lookup.Target);
        var payload = await OperatorCommandCoordinator.StoredPayloadAsync(store, lookup.Target);

        Assert.AreEqual(PayloadB, payload);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "history complete")]
    [DataRow(false, DisplayName = "B's resubmission request missing")]
    public async Task WebApp_preview_shows_the_corrected_payload_that_actually_failed(bool includeResubmissionRequest)
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest);
        var sut = CreateEventImplementation(store, new CapturingManagerClient());

        var response = await sut.GetEventIdAsync(EventId, Endpoint);

        Assert.IsNotNull(response.Value);
        Assert.AreEqual(PayloadB, response.Value.MessageContent?.EventContent?.EventJson);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "history complete")]
    [DataRow(false, DisplayName = "B's resubmission request missing")]
    public async Task Mcp_preview_shows_the_corrected_payload_that_actually_failed(bool includeResubmissionRequest)
    {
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
        Assert.AreEqual(PayloadB, body.GetProperty("payload").GetProperty("json").GetString());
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
        var responseMsg = Message("resp-2", responseType, "2026-06-01T10:05:05Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1");
        await store.StoreMessage(responseMsg);
        await SeedRowAsync(store, responseMsg, status);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadB, manager.EventJson);
    }

    [TestMethod]
    public async Task Matching_parent_B_beats_a_later_request_C()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: true);
        // A later request C in the same event's history does not match err-2's ParentMessageId (resub-1).
        await store.StoreMessage(Message("resub-c", MessageType.ResubmissionRequest, "2026-06-01T10:10:00Z", PayloadC,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-2", originatingMessageId: "req-1"));

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadB, manager.EventJson);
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
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, sameTime, PayloadB,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1"));

        var failureOnB = Message("err-2", MessageType.ErrorResponse, sameTime, PayloadB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(failureOnB);
        await SeedRowAsync(store, failureOnB, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadB, manager.EventJson);
    }

    [TestMethod]
    public async Task Foreign_endpoint_or_other_session_request_sharing_parent_id_is_ignored()
    {
        var store = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        // Same EventId and same ParentMessageId ("resub-1"), but recorded under another endpoint.
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z",
            "{\"foreign\":\"endpoint\"}", CoreConstants.ManagerId, "OtherEndpoint",
            parentMessageId: "err-1", originatingMessageId: "req-1", endpointId: "OtherEndpoint", sessionId: SessionId));

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadB, manager.EventJson);

        // Now test same endpoint, same ParentMessageId ("resub-1"), but a different session.
        var storeOtherSession = await SeedEditedFailureAsync(includeResubmissionRequest: false);
        await storeOtherSession.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z",
            "{\"foreign\":\"session\"}", CoreConstants.ManagerId, Endpoint,
            parentMessageId: "err-1", originatingMessageId: "req-1", endpointId: Endpoint, sessionId: "sess-other"));

        var manager2 = new CapturingManagerClient();
        var sut2 = CreateEventImplementation(storeOtherSession, manager2);

        var preview2 = await sut2.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB, preview2.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit2 = await sut2.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit2);
        Assert.AreEqual(PayloadB, manager2.EventJson);
    }

    [TestMethod]
    public async Task Failed_handoff_stays_unchanged_and_never_uses_response_over_request()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("pending-1", MessageType.PendingHandoffResponse, "2026-06-01T10:00:01Z", PayloadA,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "req-1", originatingMessageId: "req-1"));
        await store.StoreMessage(Message("hf-1", MessageType.HandoffFailedRequest, "2026-06-01T10:01:00Z", eventJson: null,
            CoreConstants.ManagerId, Endpoint, parentMessageId: "pending-1", originatingMessageId: "req-1"));
        var errHf = Message("err-hf", MessageType.ErrorResponse, "2026-06-01T10:01:01Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "hf-1", originatingMessageId: "req-1", errorText: "external failed");
        await store.StoreMessage(errHf);
        await SeedRowAsync(store, errHf, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadA, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-hf");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadA, manager.EventJson);
    }

    [TestMethod]
    public async Task CloudEvent_without_native_request_json_uses_parked_payload_in_preview_and_resubmit()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", eventJson: null,
            "external", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await store.StoreMessage(Message("pending-1", MessageType.PendingHandoffResponse, "2026-06-01T10:00:01Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "req-1", originatingMessageId: "req-1"));
        var errHf = Message("err-hf", MessageType.ErrorResponse, "2026-06-01T10:01:01Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "hf-1", originatingMessageId: "req-1", errorText: "handoff failed");
        await store.StoreMessage(errHf);
        await SeedRowAsync(store, errHf, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadB, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-hf");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadB, manager.EventJson);
    }

    [TestMethod]
    public async Task Dead_lettered_message_stays_on_existing_fallback_even_with_missing_parent()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var dlq = Message("dlq-1", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", "{\"handoffResult\":\"not-event\"}",
            Endpoint, CoreConstants.ResolverId, parentMessageId: "hc-missing", originatingMessageId: "req-1",
            errorText: "dlq", deadLetterReason: "Unauthorized", deadLetterDescription: "Unauthorized");
        await store.StoreMessage(dlq);
        await SeedRowAsync(store, dlq, ResolutionStatus.DeadLettered);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadA, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "dlq-1");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadA, manager.EventJson);
    }

    [TestMethod]
    public async Task Answer_without_payload_falls_back_to_latest_request()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var emptyErr = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-missing", originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(emptyErr);
        await SeedRowAsync(store, emptyErr, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadA, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-2");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadA, manager.EventJson);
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
    public async Task Masked_reader_fails_closed_when_chosen_message_has_unknown_type_even_if_row_has_known_type()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z",
            "{\"CustomerName\":\"Alice\"}", "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self,
            eventTypeId: nameof(SensitiveOrderEvent)));
        await store.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z",
            "{\"CustomerName\":\"Bob\"}", CoreConstants.ManagerId, Endpoint, parentMessageId: "err-1", originatingMessageId: "req-1",
            eventTypeId: "UnknownDynamicType"));
        var err2 = Message("err-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z",
            "{\"CustomerName\":\"Bob\"}", Endpoint, CoreConstants.ResolverId, parentMessageId: "resub-1", originatingMessageId: "req-1",
            eventTypeId: nameof(SensitiveOrderEvent), errorText: "boom");
        await store.StoreMessage(err2);
        await SeedRowAsync(store, err2, ResolutionStatus.Failed);

        var platform = new SensitivePlatform();
        var masker = new EventJsonMasker(platform);
        var sut = CreateEventImplementation(store, new CapturingManagerClient(), piiReader: false, platform: platform, masker: masker);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(EventJsonMasker.UnknownTypeMarker, preview.Value!.MessageContent?.EventContent?.EventJson);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "null parent")]
    [DataRow("self", DisplayName = "self parent")]
    public async Task Old_row_without_a_real_parent_stays_on_existing_fallback(string? parentMessageId)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var legacyErr = Message("err-1", MessageType.ErrorResponse, "2026-06-01T10:00:05Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, parentMessageId: parentMessageId!, originatingMessageId: "req-1", errorText: "boom");
        await store.StoreMessage(legacyErr);
        await SeedRowAsync(store, legacyErr, ResolutionStatus.Failed);

        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var preview = await sut.GetEventIdAsync(EventId, Endpoint);
        Assert.AreEqual(PayloadA, preview.Value!.MessageContent?.EventContent?.EventJson);

        var resubmit = await sut.PostResubmitEventIdsAsync(EventId, "err-1");
        Assert.IsInstanceOfType<OkResult>(resubmit);
        Assert.AreEqual(PayloadA, manager.EventJson);
    }

    [TestMethod]
    public async Task Mcp_preview_keeps_the_64kb_limit_while_plain_resubmit_sends_the_full_corrected_payload()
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

    private static async Task<InMemoryMessageStore> SeedEditedFailureAsync(
        bool includeResubmissionRequest,
        string payloadBType = EventTypeId)
    {
        var store = new InMemoryMessageStore();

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
                eventJson: PayloadB,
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
            eventJson: PayloadB,
            from: Endpoint,
            to: CoreConstants.ResolverId,
            parentMessageId: "resub-1",
            originatingMessageId: "req-1",
            eventTypeId: payloadBType,
            errorText: "Second failure on B");

        await store.StoreMessage(failureOnB);
        await SeedRowAsync(store, failureOnB, ResolutionStatus.Failed);
        return store;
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
            MessageContent = terminal.MessageContent,
        };

        var written = status switch
        {
            ResolutionStatus.Failed => await store.UploadFailedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.DeadLettered => await store.UploadDeadletteredMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Unsupported => await store.UploadUnsupportedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Deferred => await store.UploadDeferredMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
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
        string? errorText = null,
        string endpointId = Endpoint,
        string sessionId = SessionId,
        string? deadLetterReason = null,
        string? deadLetterDescription = null) =>
        new()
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
            MessageContent = new MessageContent
            {
                EventContent = eventJson is null ? null : new EventContent { EventTypeId = eventTypeId, EventJson = eventJson },
                ErrorContent = errorText is null ? null : new ErrorContent { ErrorType = "TestException", ErrorText = errorText },
            },
        };

    private static Task<McpTestHost> StartMcpHostAsync(InMemoryMessageStore store, bool piiReader) =>
        McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            McpTestHost.UseStore(services, store);
            services.AddSingleton(new McpTestHost.StubAccess { PiiReader = piiReader });
            services.AddSingleton<IEventJsonMasker>(NullEventJsonMasker.Instance);
            services.AddScoped<IEventApiController>(sp => new EventImplementation(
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
                masker: sp.GetRequiredService<IEventJsonMasker>()));
        });

    private static OperatorCommandCoordinator CreateCoordinator(InMemoryMessageStore store, IManagerClient managerClient) =>
        new(
            store,
            managerClient,
            new ConfigurableAuthorizationService(piiReader: true),
            new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new TestPlatform(),
            NullLogger<OperatorCommandCoordinator>.Instance);

    private static EventImplementation CreateEventImplementation(
        InMemoryMessageStore store,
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
        public ErpEndpoint() { Produces<SensitiveOrderEvent>(); }
    }

    private sealed class SensitiveOrderEvent : Event
    {
        [Sensitive]
        public string? CustomerName { get; set; }

        public string? Note { get; set; }
    }

    private sealed class CapturingManagerClient : IManagerClient
    {
        public MessageEntity? ErrorResponse { get; private set; }
        public string? Endpoint { get; private set; }
        public string? EventTypeId { get; private set; }
        public string? EventJson { get; private set; }

        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson)
        {
            ErrorResponse = errorResponse;
            Endpoint = endpoint;
            EventTypeId = eventTypeId;
            EventJson = eventJson;
            return Task.CompletedTask;
        }

        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) => throw new NotSupportedException();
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

    private sealed class ConfigurableAuthorizationService(bool piiReader) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(piiReader);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Owner, IsPiiReader = piiReader });
        public string? GetCurrentUserName() => "test-user";
    }
}
