#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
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
using ResubmitWithChanges = NimBus.WebApp.ManagementApi.ResubmitWithChanges;
using SessionStatus = NimBus.WebApp.ManagementApi.SessionStatus;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Regression tests for stopping plain resubmit (and approval rebuilds) when a response's parent
/// request is missing from history and its payload differs from what would be replayed, while
/// keeping automatic retries, hand-offs, CloudEvents, dead letters, old rows, and page edits
/// running unchanged.
/// </summary>
[TestClass]
public sealed class ResubmitIncompleteHistoryGuardTests
{
    private const string Endpoint = "ErpEndpoint";
    private const string EventId = "evt-history-guard";
    private const string SessionId = "sess-1";
    private const string EventTypeId = nameof(OrderEvent);
    private const string PayloadA = "{\"orderId\":\"o-1\",\"amount\":100}";
    private const string PayloadAReformatted = "{\n  \"amount\": 100,\n  \"orderId\": \"o-1\"\n}";
    private const string PayloadB = "{\"orderId\":\"o-1\",\"amount\":250}";

    [TestMethod]
    [DataRow(MessageType.ErrorResponse, ResolutionStatus.Failed)]
    [DataRow(MessageType.UnsupportedResponse, ResolutionStatus.Unsupported)]
    [DataRow(MessageType.DeferralResponse, ResolutionStatus.Deferred)]
    public async Task Plain_resubmit_stops_with_conflict_when_parent_is_missing_and_payload_differs(
        MessageType responseType, ResolutionStatus status)
    {
        var store = await SeedAsync(responseType, status, PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");

        var conflict = result as ConflictObjectResult;
        Assert.IsNotNull(conflict, $"Expected 409 Conflict, got {result.GetType().Name}.");
        Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, conflict.Value);
        Assert.IsNull(manager.EventJson, "Nothing must be sent.");
        var row = await store.GetEvent(Endpoint, EventId);
        Assert.IsNotNull(row, "Row must not be archived or claimed.");
        Assert.AreEqual(status, row.ResolutionStatus);
    }

    [TestMethod]
    public async Task Automatic_retry_without_request_in_history_and_same_JSON_values_is_not_stopped()
    {
        // Automatic retries leave no RetryRequest in history; the response carries the same JSON
        // values (even with different property order and whitespace), so plain resubmit proceeds.
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadAReformatted, parentId: "retry-not-stored", includeParent: false);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(PayloadA, manager.EventJson);
    }

    [TestMethod]
    public async Task Complete_history_with_parent_present_is_not_stopped_and_replays_B()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-1", includeParent: true);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(PayloadB, manager.EventJson);
    }

    [TestMethod]
    [DataRow("{\"amount\":1}", "{\"amount\":1.0}", true)]
    [DataRow("{\"amount\":1e30}", "{\n  \"amount\": 1e30\n}", true)]
    [DataRow("{\"a\":1,\"b\":2}", "{\"b\":2,\"a\":1}", true)]
    [DataRow("{\"amount\":1e-30}", "{\"amount\":2e-30}", false)]
    [DataRow("{\"a\":1,\"a\":2}", "{\"a\":2}", false)]
    [DataRow("{\"a\":1,\"a\":2}", "{\"a\":3,\"a\":2}", false)]
    [DataRow("{\"text\":\"\\uD800\"}", "{\"text\":\"OK\"}", false)]
    [DataRow("{\"text\":\"\\uD800\"}", "{\"text\":\"\\uD800\"}", true)]
    [DataRow("{\"amount\":1e9999999999}", "{\"amount\":1}", false)]
    [DataRow("{\"amount\":1e9999999999}", "{\"amount\":1e9999999999}", true)]
    public async Task Json_value_comparison_handles_numbers_exponents_duplicate_keys_and_key_order(
        string requestJson, string responseJson, bool shouldProceed)
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            requestJson, responseJson, parentId: "retry-not-stored", includeParent: false);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");

        if (shouldProceed)
        {
            Assert.IsInstanceOfType<OkResult>(result);
            Assert.AreEqual(requestJson, manager.EventJson);
        }
        else
        {
            var conflict = result as ConflictObjectResult;
            Assert.IsNotNull(conflict, $"Expected 409 Conflict, got {result.GetType().Name}.");
            Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, conflict.Value);
            Assert.IsNull(manager.EventJson);
        }
    }

    [TestMethod]
    public async Task Raw_unpaired_UTF16_surrogate_falls_back_to_ordinal_text_comparison()
    {
        var rawSurrogate = "{\"text\":\"" + '\uD800' + "\"}";

        var diffStore = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            rawSurrogate, "{\"text\":\"OK\"}", parentId: "retry-not-stored", includeParent: false);
        var diffManager = new CapturingManagerClient();
        var diffResult = await CreateEventImplementation(diffStore, diffManager).PostResubmitEventIdsAsync(EventId, "resp-2");
        var conflict = diffResult as ConflictObjectResult;
        Assert.IsNotNull(conflict, $"Expected 409 Conflict, got {diffResult.GetType().Name}.");
        Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, conflict.Value);
        Assert.IsNull(diffManager.EventJson);

        var sameStore = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            rawSurrogate, rawSurrogate, parentId: "retry-not-stored", includeParent: false);
        var sameManager = new CapturingManagerClient();
        var sameResult = await CreateEventImplementation(sameStore, sameManager).PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<OkResult>(sameResult);
        Assert.AreEqual(rawSurrogate, sameManager.EventJson);
    }

    [TestMethod]
    public async Task Parent_presence_check_requires_exact_id_and_endpoint_even_when_payloads_differ()
    {
        // 1. Exact parent is present in history under this endpoint, even with a different payload:
        //    proves the guard does not stop when the parent is actually recorded.
        var presentStore = new InMemoryMessageStore();
        await presentStore.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await presentStore.StoreMessage(Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", PayloadA,
            CoreConstants.ManagerId, Endpoint, "err-1", "req-1"));
        var presentResp = Message("resp-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, "resub-1", "req-1", errorText: "boom");
        await presentStore.StoreMessage(presentResp);
        await SeedRowAsync(presentStore, presentResp, ResolutionStatus.Failed);
        var presentManager = new CapturingManagerClient();
        Assert.IsInstanceOfType<OkResult>(
            await CreateEventImplementation(presentStore, presentManager).PostResubmitEventIdsAsync(EventId, "resp-2"));
        Assert.AreEqual(PayloadA, presentManager.EventJson);

        // 2. Parent id exists in history only with different casing: Ordinal mismatch -> stops.
        var casingStore = new InMemoryMessageStore();
        await casingStore.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await casingStore.StoreMessage(Message("RESUB-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", PayloadA,
            CoreConstants.ManagerId, Endpoint, "err-1", "req-1"));
        var casingResp = Message("resp-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, "resub-1", "req-1", errorText: "boom");
        await casingStore.StoreMessage(casingResp);
        await SeedRowAsync(casingStore, casingResp, ResolutionStatus.Failed);
        var casingManager = new CapturingManagerClient();
        var casingResult = await CreateEventImplementation(casingStore, casingManager).PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<ConflictObjectResult>(casingResult);
        Assert.IsNull(casingManager.EventJson);

        // 3. Parent id exists in history only under another endpoint -> stops.
        var otherEpStore = new InMemoryMessageStore();
        await otherEpStore.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        var otherEpParent = Message("resub-1", MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", PayloadB,
            CoreConstants.ManagerId, "OtherEndpoint", "err-1", "req-1");
        otherEpParent.EndpointId = "OtherEndpoint";
        await otherEpStore.StoreMessage(otherEpParent);
        var otherEpResp = Message("resp-2", MessageType.ErrorResponse, "2026-06-01T10:05:05Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, "resub-1", "req-1", errorText: "boom");
        await otherEpStore.StoreMessage(otherEpResp);
        await SeedRowAsync(otherEpStore, otherEpResp, ResolutionStatus.Failed);
        var otherEpManager = new CapturingManagerClient();
        var otherEpResult = await CreateEventImplementation(otherEpStore, otherEpManager).PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<ConflictObjectResult>(otherEpResult);
        Assert.IsNull(otherEpManager.EventJson);
    }

    [TestMethod]
    public async Task Unreadable_JSON_stops_only_when_texts_differ()
    {
        var sameText = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            "{not-json", "{not-json", parentId: "retry-1", includeParent: false);
        var managerSame = new CapturingManagerClient();
        var okResult = await CreateEventImplementation(sameText, managerSame).PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<OkResult>(okResult);
        Assert.AreEqual("{not-json", managerSame.EventJson);

        var diffText = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, "{not-json", parentId: "resub-missing", includeParent: false);
        var managerDiff = new CapturingManagerClient();
        var conflictResult = await CreateEventImplementation(diffText, managerDiff).PostResubmitEventIdsAsync(EventId, "resp-2");
        Assert.IsInstanceOfType<ConflictObjectResult>(conflictResult);
        Assert.IsNull(managerDiff.EventJson);
    }

    [TestMethod]
    public async Task Ordinary_handoff_CloudEvent_dead_letter_and_old_rows_are_not_stopped()
    {
        // 1. Failed hand-off (ErrorResponse carries no event JSON)
        var handoffStore = new InMemoryMessageStore();
        await handoffStore.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", PayloadA,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await handoffStore.StoreMessage(Message("pending-1", MessageType.PendingHandoffResponse, "2026-06-01T10:00:01Z", PayloadA,
            Endpoint, CoreConstants.ResolverId, "req-1", "req-1"));
        var errHf = Message("err-hf", MessageType.ErrorResponse, "2026-06-01T10:01:01Z", eventJson: null,
            Endpoint, CoreConstants.ResolverId, "hf-missing", "req-1", errorText: "external failed");
        await handoffStore.StoreMessage(errHf);
        await SeedRowAsync(handoffStore, errHf, ResolutionStatus.Failed);
        var hfManager = new CapturingManagerClient();
        Assert.IsInstanceOfType<OkResult>(await CreateEventImplementation(handoffStore, hfManager).PostResubmitEventIdsAsync(EventId, "err-hf"));
        Assert.AreEqual(PayloadA, hfManager.EventJson);

        // 2. CloudEvent parked without native EventRequest JSON
        var ceStore = new InMemoryMessageStore();
        await ceStore.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", eventJson: null,
            "external", Endpoint, CoreConstants.Self, CoreConstants.Self));
        await ceStore.StoreMessage(Message("pending-1", MessageType.PendingHandoffResponse, "2026-06-01T10:00:01Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, "req-1", "req-1"));
        var ceErr = Message("err-ce", MessageType.ErrorResponse, "2026-06-01T10:01:01Z", PayloadB,
            Endpoint, CoreConstants.ResolverId, "hf-missing", "req-1", errorText: "handoff failed");
        await ceStore.StoreMessage(ceErr);
        await SeedRowAsync(ceStore, ceErr, ResolutionStatus.Failed);
        var ceManager = new CapturingManagerClient();
        Assert.IsInstanceOfType<OkResult>(await CreateEventImplementation(ceStore, ceManager).PostResubmitEventIdsAsync(EventId, "err-ce"));
        Assert.AreEqual(PayloadB, ceManager.EventJson);

        // 3. Ordinary dead letter (parent req-1 is in history)
        var dlqStore = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.DeadLettered,
            PayloadA, PayloadA, parentId: "req-1", includeParent: false);
        var dlqManager = new CapturingManagerClient();
        Assert.IsInstanceOfType<OkResult>(await CreateEventImplementation(dlqStore, dlqManager).PostResubmitEventIdsAsync(EventId, "resp-2"));
        Assert.AreEqual(PayloadA, dlqManager.EventJson);

        // 4. Old rows without a real parent (null or "self")
        foreach (var legacyParent in new string?[] { null, CoreConstants.Self })
        {
            var oldStore = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
                PayloadA, PayloadB, parentId: legacyParent!, includeParent: false);
            var oldManager = new CapturingManagerClient();
            Assert.IsInstanceOfType<OkResult>(await CreateEventImplementation(oldStore, oldManager).PostResubmitEventIdsAsync(EventId, "resp-2"));
            Assert.AreEqual(PayloadA, oldManager.EventJson);
        }
    }

    [TestMethod]
    public async Task Human_resubmit_with_changes_from_page_is_not_stopped_when_history_is_incomplete()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager);

        var result = await sut.PostResubmitWithChangesEventIdsAsync(
            new ResubmitWithChanges { EventTypeId = EventTypeId, EventContent = PayloadB }, EventId, "resp-2");

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(PayloadB, manager.EventJson);
    }

    [TestMethod]
    public async Task Unauthorized_caller_still_gets_forbidden_before_incomplete_history_check()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var manager = new CapturingManagerClient();
        var sut = CreateEventImplementation(store, manager, contributor: false);

        var result = await sut.PostResubmitEventIdsAsync(EventId, "resp-2");

        Assert.IsInstanceOfType<ForbidResult>(result);
        Assert.IsNull(manager.EventJson);
    }

    [TestMethod]
    public async Task Concurrent_change_before_incomplete_history_refusal_returns_Stale_and_ordinary_resubmit_makes_no_extra_read()
    {
        // 1. Another operator skips the event between lookup and ResubmitAsync: returns Stale, not incomplete-history Conflict.
        var raceStore = new CountingEventReadStore();
        await SeedIntoAsync(raceStore, MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var raceManager = new CapturingManagerClient();
        var raceCoordinator = CreateCoordinator(raceStore, raceManager);

        var lookup = await raceCoordinator.FindByMessageAsync(EventId, "resp-2");
        Assert.AreEqual(OperatorCommandStatus.Accepted, lookup.Status);

        var skipped = Message("skip-1", MessageType.SkipResponse, "2026-06-01T10:06:00Z", null,
            Endpoint, CoreConstants.ResolverId, "skip-req-1", "req-1");
        await raceStore.StoreMessage(skipped);
        await SeedRowAsync(raceStore, skipped, ResolutionStatus.Skipped);

        raceStore.ResetGetEventCalls();
        var raceResult = await raceCoordinator.ResubmitAsync(lookup.Target!, new OperatorCommandContext(OperatorChannel.WebApp));
        Assert.AreEqual(OperatorCommandStatus.Stale, raceResult.Status);
        Assert.AreEqual(1, raceStore.GetEventCalls, "One version recheck runs on the way to a refusal.");
        Assert.IsNull(raceManager.EventJson);

        // 2. Ordinary resubmit (no refusal) makes ZERO extra GetEvent reads.
        var ordinaryStore = new CountingEventReadStore();
        await SeedIntoAsync(ordinaryStore, MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadAReformatted, parentId: "retry-not-stored", includeParent: false);
        var ordinaryManager = new CapturingManagerClient();
        var ordinaryCoordinator = CreateCoordinator(ordinaryStore, ordinaryManager);

        var ordinaryLookup = await ordinaryCoordinator.FindByMessageAsync(EventId, "resp-2");
        Assert.AreEqual(OperatorCommandStatus.Accepted, ordinaryLookup.Status);

        ordinaryStore.ResetGetEventCalls();
        var ordinaryResult = await ordinaryCoordinator.ResubmitAsync(ordinaryLookup.Target!, new OperatorCommandContext(OperatorChannel.WebApp));
        Assert.AreEqual(OperatorCommandStatus.Accepted, ordinaryResult.Status);
        Assert.AreEqual(0, ordinaryStore.GetEventCalls, "Ordinary resubmits must not perform an extra GetEvent read.");
        Assert.AreEqual(PayloadA, ordinaryManager.EventJson);
    }

    [TestMethod]
    public void Frontend_incomplete_history_constant_matches_server_detail()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? tsPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "NimBus.WebApp", "ClientApp", "src", "functions", "operator-command.functions.ts");
            if (File.Exists(candidate))
            {
                tsPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.IsNotNull(tsPath, "Could not locate operator-command.functions.ts from test output directory.");
        var source = File.ReadAllText(tsPath);
        var match = Regex.Match(source, @"export const INCOMPLETE_HISTORY_MESSAGE\s*=\s*""([^""]+)"";");
        Assert.IsTrue(match.Success, "INCOMPLETE_HISTORY_MESSAGE constant not found in operator-command.functions.ts.");
        Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, match.Groups[1].Value);
    }

    [TestMethod]
    public async Task Bulk_resubmit_counts_incomplete_history_event_as_not_sent_with_the_sentence()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        (await store.GetEvent(Endpoint, EventId))!.UpdatedAt = DateTime.UtcNow.AddMinutes(-25);

        var manager = new CapturingManagerClient();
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
            operatorCommands: CreateCoordinator(store, manager));

        var result = await admin.BulkResubmitFailedAsync(Endpoint);

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        Assert.IsTrue(result.Errors.Any(e => e.Contains(OperatorCommandCoordinator.IncompleteHistoryDetail, StringComparison.Ordinal)));
        Assert.IsNull(manager.EventJson);
        Assert.IsNotNull(await store.GetEvent(Endpoint, EventId), "Row must remain unarchived.");
    }

    [TestMethod]
    public async Task Mcp_resubmit_stops_with_ActionNotAllowed_and_exact_sentence_when_history_is_incomplete()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var manager = new CapturingManagerClient();
        await using var host = await StartMcpHostAsync(store, manager);

        await using var client = await host.CreateClientAsync();
        var msg = await client.CallToolAsync("nimbus_get_message", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
        });
        Assert.IsFalse(msg.IsError == true);
        var messageVersion = JsonSerializer.SerializeToElement(msg.StructuredContent).GetProperty("messageVersion").GetString()!;

        var prepared = await client.CallToolAsync("nimbus_prepare_action", new Dictionary<string, object?>
        {
            ["action"] = "resubmit",
            ["endpointId"] = Endpoint,
            ["eventId"] = EventId,
            ["messageVersion"] = messageVersion,
        });
        Assert.IsFalse(prepared.IsError == true);
        var token = JsonSerializer.SerializeToElement(prepared.StructuredContent).GetProperty("actionToken").GetString()!;

        var executed = await client.CallToolAsync("nimbus_resubmit_message", new Dictionary<string, object?>
        {
            ["actionToken"] = token,
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["reason"] = "Retry",
        });

        Assert.IsTrue(executed.IsError == true);
        var text = string.Join(" ", executed.Content.OfType<TextContentBlock>().Select(c => c.Text));
        StringAssert.Contains(text, "[ActionNotAllowed]", StringComparison.Ordinal);
        StringAssert.Contains(text, OperatorCommandCoordinator.IncompleteHistoryDetail, StringComparison.Ordinal);
        Assert.IsNull(manager.EventJson);
        Assert.IsNotNull(await store.GetEvent(Endpoint, EventId));
    }

    [TestMethod]
    public async Task Mcp_ticket_resubmit_returns_Refused_matching_operation_journal_when_history_is_incomplete()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        await store.SetEventReport(Endpoint, EventId, true, "tester", "OPS-42");

        var manager = new CapturingManagerClient();
        await using var host = await StartMcpHostAsync(store, manager);
        await using var client = await host.CreateClientAsync();

        var prepared = await client.CallToolAsync("nimbus_prepare_action", new Dictionary<string, object?>
        {
            ["action"] = "resubmit",
            ["endpointId"] = Endpoint,
            ["ticketId"] = "OPS-42",
        });
        Assert.IsFalse(prepared.IsError == true);
        var token = JsonSerializer.SerializeToElement(prepared.StructuredContent).GetProperty("actionToken").GetString()!;

        var executed = await client.CallToolAsync("nimbus_resubmit_message", new Dictionary<string, object?>
        {
            ["actionToken"] = token,
            ["idempotencyKey"] = Guid.NewGuid().ToString(),
            ["reason"] = "Retry ticket",
        });
        Assert.IsFalse(executed.IsError == true);
        var item = JsonSerializer.SerializeToElement(executed.StructuredContent).GetProperty("items")[0];
        Assert.AreEqual("Refused", item.GetProperty("status").GetString());
        Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, item.GetProperty("detail").GetString());
        var opId = item.GetProperty("operationId").GetString()!;

        var op = await store.GetOperatorOperation(opId);
        Assert.IsNotNull(op);
        Assert.AreEqual(OperatorOperationStatus.Refused, op.Status);
        Assert.IsNull(manager.EventJson);
        Assert.IsNotNull(await store.GetEvent(Endpoint, EventId));
    }

    [TestMethod]
    public async Task Approval_filing_stops_with_the_same_sentence_when_history_is_incomplete()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        await store.SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = Endpoint,
            CorrectionSettings = [new CorrectionSetting { EventTypeId = EventTypeId, PayloadPath = "$.Amount" }],
        });

        var platform = new TestPlatform();
        var manager = new CapturingManagerClient();
        var coordinator = CreateCoordinator(store, manager, platform);
        var service = new ApprovalRequestService(
            [store], store, store, coordinator,
            new OperatorOperationJournal([store], store, manager, NullLogger<OperatorOperationJournal>.Instance),
            platform, new EventJsonMasker(platform), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new NoOpApprovalNotifier(), NullLogger<ApprovalRequestService>.Instance);

        var filing = await service.FileAsync(new ApprovalFiling(
            EndpointId: Endpoint, EventId: EventId, MessageId: "resp-2",
            Fields: [new ApprovalFilingField("$.Amount", "wrong amount", null, null)],
            Summary: "Fix amount", IdempotencyKey: Guid.NewGuid().ToString(),
            TenantId: "t", Caller: "agent", ClientId: "c", IsWorkload: false, RequestedBy: "agent"));

        Assert.AreEqual(ApprovalFilingOutcome.Invalid, filing.Outcome);
        Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, filing.Detail);

        // An already-filed approval also stops before rebuilding when history is incomplete at decision time.
        var existing = new ApprovalRequest
        {
            RequestId = "req-existing",
            EndpointId = Endpoint,
            EventId = EventId,
            MessageId = "resp-2",
            EventTypeId = EventTypeId,
            State = ApprovalRequestState.Pending,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            Fields = [new ApprovalSuspectField { Path = "$.Amount", Reason = "wrong amount" }],
        };
        await store.TryCreateApprovalRequest(existing);
        var decided = await service.ApproveAsync(existing.RequestId,
            [new ApprovalFieldValue { Path = "$.Amount", Value = "250" }], "Approved", "reviewer");

        Assert.AreEqual(ApprovalDecisionOutcome.Invalid, decided.Outcome);
        Assert.AreEqual(OperatorCommandCoordinator.IncompleteHistoryDetail, decided.Detail);
        Assert.IsNull(manager.EventJson);
    }

    [TestMethod]
    public async Task Saved_approval_execution_recovers_OutcomeUnknown_link_when_history_is_incomplete()
    {
        var store = await SeedAsync(MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var platform = new TestPlatform();
        var manager = new CapturingManagerClient();
        var coordinator = CreateCoordinator(store, manager, platform);
        var journal = new OperatorOperationJournal([store], store, manager, NullLogger<OperatorOperationJournal>.Instance);
        var service = new ApprovalRequestService(
            [store], store, store, coordinator, journal,
            platform, new EventJsonMasker(platform), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new NoOpApprovalNotifier(), NullLogger<ApprovalRequestService>.Instance);

        const string requestId = "req-outcome-unknown";
        var approved = new ApprovalRequest
        {
            RequestId = requestId,
            EndpointId = Endpoint,
            EventId = EventId,
            MessageId = "resp-2",
            EventTypeId = EventTypeId,
            State = ApprovalRequestState.Approved,
            DecidedBy = "reviewer",
            DecidedAtUtc = DateTime.UtcNow.AddMinutes(-5),
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            Fields = [new ApprovalSuspectField { Path = "$.Amount", Reason = "wrong amount" }],
            Values = [new ApprovalFieldValue { Path = "$.Amount", Value = "250" }],
        };
        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, (await store.TryCreateApprovalRequest(approved)).Outcome);

        // Simulate an earlier publish timeout that left an OutcomeUnknown operation before the
        // request was linked to it (OperationId is still null on the Approved request).
        var opId = ApprovalRequestService.OperationIdFor(requestId, attempt: 0);
        var createdOp = await journal.CreateAsync(new OperatorOperation
        {
            OperationId = opId,
            TenantId = "t",
            Caller = "agent",
            ClientId = "c",
            ActorName = "reviewer",
            IdempotencyKey = requestId,
            ArgumentsHash = "hash",
            Action = OperatorOperationAction.ResubmitWithChanges,
            EndpointId = Endpoint,
            EventId = EventId,
            SessionId = SessionId,
            SourceMessageId = "resp-2",
            MessageVersion = OperatorMessageVersion.From((await store.GetEvent(Endpoint, EventId))!).Encode(),
            Reason = "Approval",
        });
        Assert.IsTrue(createdOp.Created);
        var tracker = journal.Track(createdOp.Operation);
        await tracker.ClaimedAsync();
        await tracker.PublishingAsync();
        await tracker.PublishFailedAsync(new TimeoutException("timed out"));

        await service.RunDueAsync(checkMessages: false);

        var afterRun = await store.GetApprovalRequest(requestId);
        Assert.IsNotNull(afterRun);
        Assert.AreEqual(ApprovalRequestState.Approved, afterRun.State);
        Assert.AreEqual(opId, afterRun.OperationId);
        StringAssert.Contains(afterRun.Detail, "TimeoutException", StringComparison.Ordinal);
        Assert.IsNull(manager.EventJson, "Must not send a duplicate command.");
    }

    [TestMethod]
    public async Task Approval_filing_and_deciding_return_Stale_when_event_is_skipped_during_history_read()
    {
        // 1. Concurrent skip during filing's history read returns Stale.
        var fileStore = new CountingEventReadStore();
        await SeedIntoAsync(fileStore, MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        await fileStore.SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = Endpoint,
            CorrectionSettings = [new CorrectionSetting { EventTypeId = EventTypeId, PayloadPath = "$.Amount" }],
        });
        var filePlatform = new TestPlatform();
        var fileManager = new CapturingManagerClient();
        var fileService = new ApprovalRequestService(
            [fileStore], fileStore, fileStore, CreateCoordinator(fileStore, fileManager, filePlatform),
            new OperatorOperationJournal([fileStore], fileStore, fileManager, NullLogger<OperatorOperationJournal>.Instance),
            filePlatform, new EventJsonMasker(filePlatform), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new NoOpApprovalNotifier(), NullLogger<ApprovalRequestService>.Instance);

        fileStore.AfterHistoryRead = async () =>
        {
            var skipped = Message("skip-file", MessageType.SkipResponse, "2026-06-01T10:06:00Z", null,
                Endpoint, CoreConstants.ResolverId, "skip-req-file", "req-1");
            await fileStore.StoreMessage(skipped);
            await SeedRowAsync(fileStore, skipped, ResolutionStatus.Skipped);
        };

        var filing = await fileService.FileAsync(new ApprovalFiling(
            EndpointId: Endpoint, EventId: EventId, MessageId: "resp-2",
            Fields: [new ApprovalFilingField("$.Amount", "wrong amount", null, null)],
            Summary: "Fix amount", IdempotencyKey: Guid.NewGuid().ToString(),
            TenantId: "t", Caller: "agent", ClientId: "c", IsWorkload: false, RequestedBy: "agent"));
        Assert.AreEqual(ApprovalFilingOutcome.Stale, filing.Outcome);

        // 2. Concurrent skip during deciding's history read marks the pending request Stale.
        var decideStore = new CountingEventReadStore();
        await SeedIntoAsync(decideStore, MessageType.ErrorResponse, ResolutionStatus.Failed,
            PayloadA, PayloadB, parentId: "resub-missing", includeParent: false);
        var decidePlatform = new TestPlatform();
        var decideManager = new CapturingManagerClient();
        var decideService = new ApprovalRequestService(
            [decideStore], decideStore, decideStore, CreateCoordinator(decideStore, decideManager, decidePlatform),
            new OperatorOperationJournal([decideStore], decideStore, decideManager, NullLogger<OperatorOperationJournal>.Instance),
            decidePlatform, new EventJsonMasker(decidePlatform), new NoOpAuditLogService(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new NoOpApprovalNotifier(), NullLogger<ApprovalRequestService>.Instance);

        var pending = new ApprovalRequest
        {
            RequestId = "req-decide-race",
            EndpointId = Endpoint,
            EventId = EventId,
            MessageId = "resp-2",
            EventTypeId = EventTypeId,
            State = ApprovalRequestState.Pending,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
            Fields = [new ApprovalSuspectField { Path = "$.Amount", Reason = "wrong amount" }],
        };
        Assert.AreEqual(ApprovalRequestCreateOutcome.Created, (await decideStore.TryCreateApprovalRequest(pending)).Outcome);

        decideStore.AfterHistoryRead = async () =>
        {
            var skipped = Message("skip-decide", MessageType.SkipResponse, "2026-06-01T10:06:00Z", null,
                Endpoint, CoreConstants.ResolverId, "skip-req-decide", "req-1");
            await decideStore.StoreMessage(skipped);
            await SeedRowAsync(decideStore, skipped, ResolutionStatus.Skipped);
        };

        var decided = await decideService.ApproveAsync(pending.RequestId,
            [new ApprovalFieldValue { Path = "$.Amount", Value = "250" }], "Approved", "reviewer");
        Assert.AreEqual(ApprovalDecisionOutcome.Stale, decided.Outcome);
        var stored = await decideStore.GetApprovalRequest(pending.RequestId);
        Assert.IsNotNull(stored);
        Assert.AreEqual(ApprovalRequestState.Stale, stored.State);
        Assert.IsNull(decideManager.EventJson);
    }

    private static async Task<InMemoryMessageStore> SeedAsync(
        MessageType responseType,
        ResolutionStatus status,
        string requestJson,
        string? responseJson,
        string? parentId,
        bool includeParent)
    {
        var store = new InMemoryMessageStore();
        await SeedIntoAsync(store, responseType, status, requestJson, responseJson, parentId, includeParent);
        return store;
    }

    private static async Task SeedIntoAsync(
        InMemoryMessageStore store,
        MessageType responseType,
        ResolutionStatus status,
        string requestJson,
        string? responseJson,
        string? parentId,
        bool includeParent)
    {
        await store.StoreMessage(Message("req-1", MessageType.EventRequest, "2026-06-01T10:00:00Z", requestJson,
            "CrmEndpoint", Endpoint, CoreConstants.Self, CoreConstants.Self));
        if (includeParent && parentId is not null)
        {
            await store.StoreMessage(Message(parentId, MessageType.ResubmissionRequest, "2026-06-01T10:05:00Z", responseJson,
                CoreConstants.ManagerId, Endpoint, "err-1", "req-1"));
        }

        var response = Message("resp-2", responseType, "2026-06-01T10:05:05Z", responseJson,
            Endpoint, CoreConstants.ResolverId, parentId!, "req-1", errorText: "boom");
        await store.StoreMessage(response);
        await SeedRowAsync(store, response, status);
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
            MessageContent = terminal.MessageContent,
        };

        var written = status switch
        {
            ResolutionStatus.Failed => await store.UploadFailedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.DeadLettered => await store.UploadDeadletteredMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Unsupported => await store.UploadUnsupportedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Deferred => await store.UploadDeferredMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            ResolutionStatus.Skipped => await store.UploadSkippedMessage(terminal.EventId, terminal.SessionId!, terminal.EndpointId!, row),
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
        };
        Assert.IsTrue(written);
    }

    private static MessageEntity Message(
        string messageId, MessageType type, string enqueuedUtc, string? eventJson,
        string from, string to, string? parentMessageId, string originatingMessageId, string? errorText = null) =>
        new()
        {
            EventId = EventId,
            MessageId = messageId,
            EndpointId = Endpoint,
            SessionId = SessionId,
            MessageType = type,
            EnqueuedTimeUtc = DateTime.Parse(enqueuedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
            EventTypeId = EventTypeId,
            From = from,
            To = to,
            ParentMessageId = parentMessageId,
            OriginatingMessageId = originatingMessageId,
            MessageContent = new MessageContent
            {
                EventContent = eventJson is null ? null : new EventContent { EventTypeId = EventTypeId, EventJson = eventJson },
                ErrorContent = errorText is null ? null : new ErrorContent { ErrorType = "TestException", ErrorText = errorText },
            },
        };

    private static Task<McpTestHost> StartMcpHostAsync(InMemoryMessageStore store, CapturingManagerClient managerClient) =>
        McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            McpTestHost.UseStore(services, store);
            services.AddSingleton<IManagerClient>(managerClient);
            var endpoints = InterfaceFake<IEndpointApiController>.Create();
            endpoints.On(nameof(IEndpointApiController.GetEndpointSessionIdAsync), _ => Task.FromResult<ActionResult<SessionStatus>>(
                new OkObjectResult(new SessionStatus { SessionId = SessionId, PendingEvents = [], DeferredEvents = [] })));
            services.AddSingleton(endpoints.Instance);
            services.AddSingleton(new McpTestHost.StubAccess { PiiReader = true, Contributor = true });
            services.AddSingleton<IEventJsonMasker>(NullEventJsonMasker.Instance);
            services.AddScoped<IEventApiController>(sp => new EventImplementation(
                applicationInsightsService: null!,
                platform: sp.GetRequiredService<IPlatform>(),
                managerClient: managerClient,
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
        IMessageTrackingStore store, IManagerClient managerClient, IPlatform? platform = null, bool contributor = true) =>
        new(
            store, managerClient, new ConfigurableAuthorizationService(contributor),
            new NoOpAuditLogService(), new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            platform ?? new TestPlatform(), NullLogger<OperatorCommandCoordinator>.Instance);

    private static EventImplementation CreateEventImplementation(
        IMessageTrackingStore store, IManagerClient managerClient, bool contributor = true)
    {
        var platform = new TestPlatform();
        return new(
            applicationInsightsService: null!,
            platform: platform,
            managerClient: managerClient,
            handoffClientFactory: null!,
            logger: NullLogger<EventImplementation>.Instance,
            messageStore: store,
            authorizationService: new ConfigurableAuthorizationService(contributor),
            adminService: null!,
            serviceBusClient: null!,
            auditLogService: new NoOpAuditLogService(),
            handoffSettlement: null!,
            httpContextAccessor: new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            payloadRedaction: new PayloadRedaction(NullEventJsonMasker.Instance, platform),
            masker: NullEventJsonMasker.Instance);
    }

    private sealed class TestPlatform : Platform
    {
        public TestPlatform() { AddEndpoint(new ErpEndpoint()); }
    }

    private sealed class ErpEndpoint : NimBus.Core.Endpoints.Endpoint
    {
        public ErpEndpoint() { Produces<OrderEvent>(); }
    }

    private sealed class OrderEvent : Event
    {
        public string? OrderId { get; set; }
        public int Amount { get; set; }
    }

    private sealed class CapturingManagerClient : IManagerClient, IManagerCommandClient
    {
        public string? EventJson { get; private set; }
        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson) =>
            Resubmit(errorResponse, endpoint, eventTypeId, eventJson, null);
        public Task Resubmit(MessageEntity errorResponse, string endpoint, string eventTypeId, string eventJson, string? messageId)
        {
            EventJson = eventJson;
            return Task.CompletedTask;
        }
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId) => throw new NotSupportedException();
        public Task Skip(MessageEntity errorResponse, string endpoint, string eventTypeId, string? messageId) => throw new NotSupportedException();
    }

    private sealed class NoOpAuditLogService : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoOpApprovalNotifier : IApprovalNotifier
    {
        public Task NotifyAsync(ApprovalRequest request, HttpRequest? httpRequest, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ConfigurableAuthorizationService(bool contributor) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) =>
            Task.FromResult(required == AccessRole.Reader || contributor);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess { SiteRole = contributor ? AccessRole.Owner : AccessRole.Reader, IsPiiReader = true });
        public string? GetCurrentUserName() => "test-user";
    }

    private sealed class CountingEventReadStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int GetEventCalls { get; private set; }
        public Func<Task>? AfterHistoryRead { get; set; }
        public void ResetGetEventCalls() => GetEventCalls = 0;

        Task<UnresolvedEvent?> IMessageTrackingStore.GetEvent(string endpointId, string eventId)
        {
            GetEventCalls++;
            return base.GetEvent(endpointId, eventId);
        }

        async Task<IEnumerable<MessageEntity>> IMessageTrackingStore.GetEventHistory(string eventId)
        {
            var history = await base.GetEventHistory(eventId);
            var hook = AfterHistoryRead;
            AfterHistoryRead = null;
            if (hook is not null)
                await hook();
            return history;
        }
    }
}
