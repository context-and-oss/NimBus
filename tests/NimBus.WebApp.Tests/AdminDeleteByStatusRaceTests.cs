#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using CoreEndpoint = NimBus.Core.Endpoints.Endpoint;
using CoreMessageContent = NimBus.Core.Messages.MessageContent;
using CoreMessageType = NimBus.Core.Messages.MessageType;
using StoreResolutionStatus = NimBus.MessageStore.ResolutionStatus;
using StoreSearchResponse = NimBus.MessageStore.States.SearchResponse;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Regression tests for <see cref="AdminService.DeleteByStatusAsync"/>: Pending and Deferred rows
/// use conditional <see cref="IMessageTrackingStore.TryArchiveUnresolvedEvent"/> so a concurrent
/// transition to Failed or Pending+Handoff is kept and reported as changed (in result and audit),
/// while DeadLettered, Unsupported, Completed, and Skipped keep <see cref="IMessageTrackingStore.RemoveMessage"/>.
/// </summary>
[TestClass]
public sealed class AdminDeleteByStatusRaceTests
{
    private const string EndpointId = "OrdersEndpoint";

    [TestMethod]
    public async Task Delete_by_status_keeps_pending_event_that_turns_failed_after_query()
    {
        var store = new RacingStore();
        await store.UploadPendingMessage("evt-1", "s1", EndpointId, PendingRow("evt-1", "s1", "req-1"));

        store.AfterFilterRead = () =>
            store.UploadFailedMessage("evt-1", "s1", EndpointId, FailedRow("evt-1", "s1", "err-1", "req-1"));

        var result = await CreateAdmin(store).DeleteByStatusAsync(EndpointId, [nameof(StoreResolutionStatus.Pending)]);

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(0, result.Failed, "Changed rows are reported as changed, not as store errors.");
        Assert.AreEqual(1, result.Processed);
        Assert.IsTrue(result.Errors.Any(e => e.Contains("1 event changed while deleting and was kept; look again", StringComparison.Ordinal)),
            string.Join(" | ", result.Errors));
        var row = await store.GetEvent(EndpointId, "evt-1");
        Assert.IsNotNull(row, "The newly failed event must stay visible.");
        Assert.AreEqual(StoreResolutionStatus.Failed, row.ResolutionStatus);
        Assert.AreEqual(0, store.RemoveMessageCalls, "Never follow TryArchiveUnresolvedEvent with RemoveMessage.");
    }

    [TestMethod]
    public async Task Delete_by_status_keeps_pending_event_that_turns_pending_handoff_after_query()
    {
        var store = new RacingStore();
        await store.UploadPendingMessage("evt-1", "s1", EndpointId, PendingRow("evt-1", "s1", "req-1"));

        store.AfterFilterRead = () =>
            store.UploadPendingMessage("evt-1", "s1", EndpointId, PendingHandoffRow("evt-1", "s1", "ph-1", "req-1"));

        var result = await CreateAdmin(store).DeleteByStatusAsync(EndpointId, [nameof(StoreResolutionStatus.Pending)]);

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(1, result.Processed);
        Assert.IsTrue(result.Errors.Any(e => e.Contains("1 event changed while deleting and was kept; look again", StringComparison.Ordinal)));
        var row = await store.GetEvent(EndpointId, "evt-1");
        Assert.IsNotNull(row, "The newly parked hand-off must stay visible.");
        Assert.IsTrue(BlockedEventRules.BlocksItsSession(row));
        Assert.AreEqual(0, store.RemoveMessageCalls);
    }

    [TestMethod]
    public async Task Delete_by_status_uses_guarded_archive_for_deferred_and_keeps_changed_row()
    {
        var store = new RacingStore();
        await store.UploadDeferredMessage("evt-ok", "s1", EndpointId, DeferredRow("evt-ok", "s1", "def-1"));
        await store.UploadDeferredMessage("evt-race", "s2", EndpointId, DeferredRow("evt-race", "s2", "def-2"));

        store.AfterFilterRead = () =>
            store.UploadFailedMessage("evt-race", "s2", EndpointId, FailedRow("evt-race", "s2", "err-2", "def-2"));

        var result = await CreateAdmin(store).DeleteByStatusAsync(EndpointId, [nameof(StoreResolutionStatus.Deferred)]);

        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(2, result.Processed);
        Assert.IsNull(await store.GetEvent(EndpointId, "evt-ok"));
        Assert.AreEqual(StoreResolutionStatus.Failed, (await store.GetEvent(EndpointId, "evt-race"))!.ResolutionStatus);
        Assert.AreEqual(0, store.RemoveMessageCalls);
    }

    [TestMethod]
    public async Task Delete_by_status_audit_records_changed_rows_in_audit_text()
    {
        var store = new RacingStore();
        await store.UploadPendingMessage("evt-1", "s1", EndpointId, PendingRow("evt-1", "s1", "req-1"));
        store.AfterFilterRead = () =>
            store.UploadFailedMessage("evt-1", "s1", EndpointId, FailedRow("evt-1", "s1", "err-1", "req-1"));

        var audit = new RecordingAuditLog();
        var controller = new AdminImplementation(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            CreateAdmin(store),
            null!,
            new SingleEndpointPlatform(),
            null!,
            audit,
            new OwnerAuthorization(),
            null!,
            NullLogger<AdminImplementation>.Instance);

        var response = await controller.PostAdminDeleteByStatusAsync(EndpointId, new DeleteByStatusRequest
        {
            Statuses = [AdminDeleteStatus.Pending],
        });

        Assert.IsInstanceOfType<OkObjectResult>(response.Result);
        var entry = audit.Logged.Single();
        var data = JObject.Parse(entry.Data!);
        Assert.AreEqual("delete-by-status", (string?)data["action"]);
        Assert.AreEqual(1, (int?)data["processed"]);
        Assert.AreEqual(0, (int?)data["succeeded"]);
        Assert.AreEqual(0, (int?)data["failed"]);
        Assert.AreEqual("1 event changed while deleting and was kept; look again", (string?)data["changed"]);
    }

    [TestMethod]
    public async Task Delete_by_status_falls_back_to_RemoveMessage_only_on_NotSupportedException()
    {
        var unsupported = new RacingStore { ArchiveException = new NotSupportedException("not supported") };
        await unsupported.UploadPendingMessage("evt-1", "s1", EndpointId, PendingRow("evt-1", "s1", "req-1"));
        var ok = await CreateAdmin(unsupported).DeleteByStatusAsync(EndpointId, [nameof(StoreResolutionStatus.Pending)]);
        Assert.AreEqual(1, ok.Succeeded);
        Assert.AreEqual(0, ok.Failed);
        Assert.AreEqual(1, unsupported.RemoveMessageCalls);
        Assert.IsNull(await unsupported.GetEvent(EndpointId, "evt-1"));

        // Fallback RemoveMessage returning false still counts as a failure with "remove returned false".
        var fallbackFalse = new RacingStore
        {
            ArchiveException = new NotSupportedException("not supported"),
            ForceRemoveMessageFalse = true,
        };
        await fallbackFalse.UploadPendingMessage("evt-2", "s1", EndpointId, PendingRow("evt-2", "s1", "req-2"));
        var falseResult = await CreateAdmin(fallbackFalse).DeleteByStatusAsync(EndpointId, [nameof(StoreResolutionStatus.Pending)]);
        Assert.AreEqual(0, falseResult.Succeeded);
        Assert.AreEqual(1, falseResult.Failed);
        Assert.IsTrue(falseResult.Errors.Any(e => e.Contains("remove returned false", StringComparison.Ordinal)));

        // Any other exception from TryArchiveUnresolvedEvent does NOT fall back to RemoveMessage.
        var failing = new RacingStore { ArchiveException = new InvalidOperationException("transient error") };
        await failing.UploadPendingMessage("evt-3", "s1", EndpointId, PendingRow("evt-3", "s1", "req-3"));
        var err = await CreateAdmin(failing).DeleteByStatusAsync(EndpointId, [nameof(StoreResolutionStatus.Pending)]);
        Assert.AreEqual(0, err.Succeeded);
        Assert.AreEqual(1, err.Failed);
        Assert.AreEqual(0, failing.RemoveMessageCalls);
        Assert.IsNotNull(await failing.GetEvent(EndpointId, "evt-3"));
    }

    [TestMethod]
    public async Task Delete_by_status_keeps_RemoveMessage_for_DeadLettered_Unsupported_Completed_and_Skipped()
    {
        var store = new RacingStore();
        await store.UploadDeadletteredMessage("evt-dlq", "s1", EndpointId, SimpleRow("evt-dlq", "s1", CoreMessageType.ErrorResponse));
        await store.UploadUnsupportedMessage("evt-uns", "s2", EndpointId, SimpleRow("evt-uns", "s2", CoreMessageType.UnsupportedResponse));
        await store.UploadCompletedMessage("evt-done", "s3", EndpointId, SimpleRow("evt-done", "s3", CoreMessageType.ResolutionResponse));
        await store.UploadSkippedMessage("evt-skip", "s4", EndpointId, SimpleRow("evt-skip", "s4", CoreMessageType.SkipResponse));

        var result = await CreateAdmin(store).DeleteByStatusAsync(EndpointId,
        [
            nameof(StoreResolutionStatus.DeadLettered),
            nameof(StoreResolutionStatus.Unsupported),
            nameof(StoreResolutionStatus.Completed),
            nameof(StoreResolutionStatus.Skipped),
        ]);

        Assert.AreEqual(4, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(0, store.TryArchiveCalls, "DeadLettered, Unsupported, Completed, and Skipped must stay on RemoveMessage.");
        Assert.AreEqual(4, store.RemoveMessageCalls);
    }

    private static AdminService CreateAdmin(IMessageTrackingStore store) =>
        new(
            platform: new SingleEndpointPlatform(),
            messageStore: store,
            capabilities: null!,
            sbAdmin: null!,
            sbClient: null!,
            managerClient: null!,
            subscriptionAdmin: null!,
            logger: NullLogger<AdminService>.Instance);

    private static UnresolvedEvent PendingRow(string eventId, string sessionId, string lastMessageId) => new()
    {
        EventId = eventId, SessionId = sessionId, EndpointId = EndpointId,
        LastMessageId = lastMessageId, MessageType = CoreMessageType.EventRequest,
        EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new CoreMessageContent(),
    };

    private static UnresolvedEvent DeferredRow(string eventId, string sessionId, string lastMessageId) => new()
    {
        EventId = eventId, SessionId = sessionId, EndpointId = EndpointId,
        LastMessageId = lastMessageId, MessageType = CoreMessageType.DeferralResponse,
        EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new CoreMessageContent(),
    };

    private static UnresolvedEvent FailedRow(string eventId, string sessionId, string lastMessageId, string parentId) => new()
    {
        EventId = eventId, SessionId = sessionId, EndpointId = EndpointId,
        LastMessageId = lastMessageId, ParentMessageId = parentId, MessageType = CoreMessageType.ErrorResponse,
        EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new CoreMessageContent(),
    };

    private static UnresolvedEvent PendingHandoffRow(string eventId, string sessionId, string lastMessageId, string parentId) => new()
    {
        EventId = eventId, SessionId = sessionId, EndpointId = EndpointId,
        LastMessageId = lastMessageId, ParentMessageId = parentId, MessageType = CoreMessageType.PendingHandoffResponse,
        PendingSubStatus = "Handoff", EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new CoreMessageContent(),
    };

    private static UnresolvedEvent SimpleRow(string eventId, string sessionId, CoreMessageType type) => new()
    {
        EventId = eventId, SessionId = sessionId, EndpointId = EndpointId,
        LastMessageId = $"msg-{eventId}", MessageType = type,
        EnqueuedTimeUtc = DateTime.UtcNow, MessageContent = new CoreMessageContent(),
    };

    private sealed class RacingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public Func<Task>? AfterFilterRead { get; set; }
        public Exception? ArchiveException { get; set; }
        public bool ForceRemoveMessageFalse { get; set; }
        public int TryArchiveCalls { get; private set; }
        public int RemoveMessageCalls { get; private set; }

        async Task<StoreSearchResponse> IMessageTrackingStore.GetEventsByFilter(
            NimBus.MessageStore.EventFilter filter, string continuationToken, int maxSearchItemsCount)
        {
            var result = await base.GetEventsByFilter(filter, continuationToken, maxSearchItemsCount);
            var hook = AfterFilterRead;
            AfterFilterRead = null;
            if (hook is not null) await hook();
            return result;
        }

        Task<bool> IMessageTrackingStore.TryArchiveUnresolvedEvent(string eventId, string sessionId, string endpointId,
            StoreResolutionStatus expectedStatus, string? expectedLastMessageId, DateTime expectedUpdatedAt)
        {
            TryArchiveCalls++;
            if (ArchiveException is not null) throw ArchiveException;
            return base.TryArchiveUnresolvedEvent(eventId, sessionId, endpointId, expectedStatus, expectedLastMessageId, expectedUpdatedAt);
        }

        Task<bool> IMessageTrackingStore.RemoveMessage(string eventId, string sessionId, string endpointId)
        {
            RemoveMessageCalls++;
            if (ForceRemoveMessageFalse) return Task.FromResult(false);
            return base.RemoveMessage(eventId, sessionId, endpointId);
        }
    }

    private sealed class SingleEndpointPlatform : Platform
    {
        public SingleEndpointPlatform() { AddEndpoint(new OrdersEndpoint()); }
        private sealed class OrdersEndpoint : CoreEndpoint { }
    }

    private sealed class OwnerAuthorization : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(true);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess { SiteRole = AccessRole.Owner, IsPiiReader = true });
        public string? GetCurrentUserName() => "test-owner";
    }

    private sealed class RecordingAuditLog : IAuditLogService
    {
        public List<(MessageAuditType Type, string? Data)> Logged { get; } = [];
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
        {
            Logged.Add((type, data));
            return Task.CompletedTask;
        }
    }
}
