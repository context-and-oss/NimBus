#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Regression tests for deleting events while their status changes concurrently:
/// a Pending event that transitions to Failed or Pending+Handoff between inspection and delete
/// must stay visible and be reported as kept rather than as a store error.
/// </summary>
[TestClass]
public sealed class AdminDeleteByStatusRaceTests
{
    private const string Endpoint = "Crm";

    [TestMethod]
    public async Task Delete_by_status_keeps_pending_event_that_turns_failed_after_query()
    {
        var store = new InterceptingStore();
        await SeedPendingAsync(store, "evt-1", "sess-1", "req-1");
        store.AfterGetEventsByFilter = () => store.UploadFailedMessage("evt-1", "sess-1", Endpoint, new UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = Endpoint,
            LastMessageId = "err-1",
            ParentMessageId = "req-1",
            MessageType = MessageType.ErrorResponse,
            ResolutionStatus = ResolutionStatus.Failed,
            EnqueuedTimeUtc = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            MessageContent = new MessageContent(),
        });

        var result = await CreateAdminService(store).DeleteByStatusAsync(Endpoint, new List<string> { "Pending" });

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        Assert.AreEqual(1, result.Processed);
        Assert.IsTrue(result.Errors!.Any(e => e.Contains("changed while deleting", StringComparison.Ordinal) && e.Contains("kept", StringComparison.Ordinal)),
            string.Join(" | ", result.Errors!));
        Assert.IsFalse(result.Errors!.Any(e => e.Contains("remove returned false", StringComparison.Ordinal)),
            string.Join(" | ", result.Errors!));

        var remaining = await store.GetFailedEvent(Endpoint, "evt-1", "sess-1");
        Assert.IsNotNull(remaining, "A newly failed event must remain visible so its session can be recovered.");
        Assert.AreEqual(ResolutionStatus.Failed, remaining.ResolutionStatus);
    }

    [TestMethod]
    public async Task Delete_by_status_keeps_pending_event_that_turns_pending_handoff_after_query()
    {
        var store = new InterceptingStore();
        await SeedPendingAsync(store, "evt-1", "sess-1", "req-1");
        store.AfterGetEventsByFilter = () => store.UploadPendingMessage("evt-1", "sess-1", Endpoint, new UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = Endpoint,
            LastMessageId = "handoff-1",
            ParentMessageId = "req-1",
            MessageType = MessageType.PendingHandoffResponse,
            ResolutionStatus = ResolutionStatus.Pending,
            PendingSubStatus = "Handoff",
            EnqueuedTimeUtc = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            MessageContent = new MessageContent(),
        });

        var result = await CreateAdminService(store).DeleteByStatusAsync(Endpoint, new List<string> { "Pending" });

        Assert.AreEqual(0, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        Assert.IsTrue(result.Errors!.Any(e => e.Contains("changed while deleting", StringComparison.Ordinal) && e.Contains("kept", StringComparison.Ordinal)),
            string.Join(" | ", result.Errors!));

        var remaining = await store.GetPendingEvent(Endpoint, "evt-1", "sess-1");
        Assert.IsNotNull(remaining, "A newly parked pending hand-off must remain visible so its session can be settled.");
        Assert.IsTrue(BlockedEventRules.BlocksItsSession(remaining));
    }

    [TestMethod]
    public async Task Delete_by_status_deletes_all_rows_across_multiple_pages_without_skipping()
    {
        var store = new InterceptingStore();
        const int total = 125; // Exceeds AdminService PageSize (100) so offset paging spans 2 pages.
        for (var i = 0; i < total; i++)
        {
            await SeedPendingAsync(store, $"evt-{i:D3}", $"sess-{i:D3}", $"req-{i:D3}");
        }

        var result = await CreateAdminService(store).DeleteByStatusAsync(Endpoint, new List<string> { "Pending" });

        Assert.AreEqual(total, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        var leftover = await store.GetEventsByFilter(
            new EventFilter { EndPointId = Endpoint, ResolutionStatus = new List<string> { "Pending" } },
            string.Empty, 200);
        Assert.AreEqual(0, leftover.Events.Count(), "Deleting across pages must not skip rows on page 2+.");
    }

    [TestMethod]
    public async Task Delete_by_status_falls_back_to_RemoveMessage_only_on_NotSupportedException()
    {
        var store = new NotSupportedArchiveStore();
        await SeedPendingAsync(store, "evt-1", "sess-1", "req-1");

        var result = await CreateAdminService(store).DeleteByStatusAsync(Endpoint, new List<string> { "Pending" });

        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(1, store.RemoveMessageCalls);
        Assert.IsNull(await store.GetEvent(Endpoint, "evt-1"));

        // Any other exception from TryArchiveUnresolvedEvent must NOT fall back to unconditional RemoveMessage.
        var failingStore = new ThrowingArchiveStore();
        await SeedPendingAsync(failingStore, "evt-2", "sess-2", "req-2");

        var failedResult = await CreateAdminService(failingStore).DeleteByStatusAsync(Endpoint, new List<string> { "Pending" });

        Assert.AreEqual(0, failedResult.Succeeded);
        Assert.AreEqual(1, failedResult.Failed);
        Assert.AreEqual(0, failingStore.RemoveMessageCalls);
        Assert.IsNotNull(await failingStore.GetEvent(Endpoint, "evt-2"));
    }

    [TestMethod]
    public async Task Delete_by_status_still_deletes_completed_and_skipped_via_RemoveMessage()
    {
        var store = new CompletedTrackingStore();
        await store.UploadCompletedMessage("evt-done", "s1", Endpoint, new UnresolvedEvent
        {
            EventId = "evt-done", SessionId = "s1", EndpointId = Endpoint, LastMessageId = "res-1",
            MessageType = MessageType.ResolutionResponse, ResolutionStatus = ResolutionStatus.Completed,
            EnqueuedTimeUtc = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, MessageContent = new MessageContent(),
        });
        await store.UploadSkippedMessage("evt-skip", "s2", Endpoint, new UnresolvedEvent
        {
            EventId = "evt-skip", SessionId = "s2", EndpointId = Endpoint, LastMessageId = "skip-1",
            MessageType = MessageType.SkipResponse, ResolutionStatus = ResolutionStatus.Skipped,
            EnqueuedTimeUtc = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, MessageContent = new MessageContent(),
        });

        var result = await CreateAdminService(store).DeleteByStatusAsync(Endpoint, new List<string> { "Completed", "Skipped" });

        Assert.AreEqual(2, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(0, store.TryArchiveCalls, "Completed and Skipped must keep using RemoveMessage.");
        Assert.AreEqual(2, store.RemoveMessageCalls);
    }

    [TestMethod]
    public async Task Delete_single_event_keeps_row_and_returns_conflict_when_pending_turns_failed_after_read()
    {
        var store = new InterceptingStore();
        await SeedPendingAsync(store, "evt-1", "sess-1", "req-1");
        store.AfterGetEvent = () => store.UploadFailedMessage("evt-1", "sess-1", Endpoint, new UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = Endpoint,
            LastMessageId = "err-1",
            ParentMessageId = "req-1",
            MessageType = MessageType.ErrorResponse,
            ResolutionStatus = ResolutionStatus.Failed,
            EnqueuedTimeUtc = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            MessageContent = new MessageContent(),
        });

        var controller = CreateController(CreateAdminService(store));
        var response = await controller.DeleteAdminEventAsync(Endpoint, "evt-1");

        var conflict = Assert.IsInstanceOfType<ConflictObjectResult>(response);
        StringAssert.Contains((string)conflict.Value!, "changed", StringComparison.OrdinalIgnoreCase);
        Assert.IsNotNull(await store.GetFailedEvent(Endpoint, "evt-1", "sess-1"), "The newly failed event must stay visible.");
    }

    [TestMethod]
    public async Task Purge_subscription_keeps_pending_row_that_turns_failed_after_read()
    {
        var store = new InterceptingStore();
        await SeedPendingAsync(store, "evt-1", "sess-1", "req-1");
        store.AfterGetEvent = () => store.UploadFailedMessage("evt-1", "sess-1", Endpoint, new UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = Endpoint,
            LastMessageId = "err-1",
            ParentMessageId = "req-1",
            MessageType = MessageType.ErrorResponse,
            ResolutionStatus = ResolutionStatus.Failed,
            EnqueuedTimeUtc = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            MessageContent = new MessageContent(),
        });

        var bus = new SingleMessagePurgeBus("sess-1", "evt-1");
        var result = await CreateAdminService(store, bus).PurgeSubscriptionAsync(
            Endpoint, Endpoint, new List<string> { "active" }, before: null);

        Assert.AreEqual(1, result.Succeeded);
        Assert.AreEqual(0, result.RowsDeleted);
        Assert.IsTrue(result.Errors!.Any(e => e.Contains("changed while deleting", StringComparison.Ordinal) && e.Contains("kept", StringComparison.Ordinal)),
            string.Join(" | ", result.Errors!));
        Assert.IsNotNull(await store.GetFailedEvent(Endpoint, "evt-1", "sess-1"), "The newly failed event must stay visible.");
    }

    private static async Task SeedPendingAsync(IMessageTrackingStore store, string eventId, string sessionId, string messageId)
    {
        var ok = await store.UploadPendingMessage(eventId, sessionId, Endpoint, new UnresolvedEvent
        {
            EventId = eventId,
            SessionId = sessionId,
            EndpointId = Endpoint,
            LastMessageId = messageId,
            MessageType = MessageType.EventRequest,
            ResolutionStatus = ResolutionStatus.Pending,
            EnqueuedTimeUtc = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            MessageContent = new MessageContent(),
        });
        Assert.IsTrue(ok);
    }

    private static AdminService CreateAdminService(IMessageTrackingStore store, ServiceBusClient? sbClient = null) =>
        new(
            platform: new SingleEndpointPlatform(),
            messageStore: store,
            capabilities: null!,
            sbAdmin: null!,
            sbClient: sbClient!,
            managerClient: null!,
            subscriptionAdmin: null!,
            logger: NullLogger<AdminService>.Instance);

    private static AdminImplementation CreateController(IAdminService adminService)
    {
        var platform = new SingleEndpointPlatform();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim("groups", "EIP_Management") }, authenticationType: "Test")),
            },
        };
        var configuration = new ConfigurationBuilder().Build();
        var authorization = new EndpointAuthorizationService(
            accessor,
            platform,
            NullLogger<EndpointAuthorizationService>.Instance,
            configuration,
            new AccessControlSnapshotProvider(new InMemoryMessageStore(), NullLogger<AccessControlSnapshotProvider>.Instance));

        return new AdminImplementation(
            accessor,
            adminService,
            subscriptionAdminService: null!,
            platform,
            configuration,
            new NoAudit(),
            authorization,
            heartbeatService: null!);
    }

    private sealed class InterceptingStore : InMemoryMessageStore
    {
        public Func<Task>? AfterGetEventsByFilter { get; set; }
        public Func<Task>? AfterGetEvent { get; set; }

        public override async Task<SearchResponse> GetEventsByFilter(EventFilter filter, string continuationToken, int maxSearchItemsCount)
        {
            var result = await base.GetEventsByFilter(filter, continuationToken, maxSearchItemsCount);
            var hook = AfterGetEventsByFilter;
            AfterGetEventsByFilter = null;
            if (hook is not null)
                await hook();
            return result;
        }

        public override async Task<UnresolvedEvent?> GetEvent(string endpointId, string eventId)
        {
            var result = await base.GetEvent(endpointId, eventId);
            var hook = AfterGetEvent;
            AfterGetEvent = null;
            if (hook is not null)
                await hook();
            return result;
        }
    }

    private sealed class NotSupportedArchiveStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int RemoveMessageCalls { get; private set; }

        Task<bool> IMessageTrackingStore.TryArchiveUnresolvedEvent(string eventId, string sessionId, string endpointId,
            ResolutionStatus expectedStatus, string? expectedLastMessageId, DateTime expectedUpdatedAt) =>
            throw new NotSupportedException("Custom store without conditional archive.");

        Task<bool> IMessageTrackingStore.RemoveMessage(string eventId, string sessionId, string endpointId)
        {
            RemoveMessageCalls++;
            return RemoveMessage(eventId, sessionId, endpointId);
        }
    }

    private sealed class ThrowingArchiveStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int RemoveMessageCalls { get; private set; }

        Task<bool> IMessageTrackingStore.TryArchiveUnresolvedEvent(string eventId, string sessionId, string endpointId,
            ResolutionStatus expectedStatus, string? expectedLastMessageId, DateTime expectedUpdatedAt) =>
            throw new InvalidOperationException("Transient storage error.");

        Task<bool> IMessageTrackingStore.RemoveMessage(string eventId, string sessionId, string endpointId)
        {
            RemoveMessageCalls++;
            return RemoveMessage(eventId, sessionId, endpointId);
        }
    }

    private sealed class CompletedTrackingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public int TryArchiveCalls { get; private set; }
        public int RemoveMessageCalls { get; private set; }

        Task<bool> IMessageTrackingStore.TryArchiveUnresolvedEvent(string eventId, string sessionId, string endpointId,
            ResolutionStatus expectedStatus, string? expectedLastMessageId, DateTime expectedUpdatedAt)
        {
            TryArchiveCalls++;
            return TryArchiveUnresolvedEvent(eventId, sessionId, endpointId, expectedStatus, expectedLastMessageId, expectedUpdatedAt);
        }

        Task<bool> IMessageTrackingStore.RemoveMessage(string eventId, string sessionId, string endpointId)
        {
            RemoveMessageCalls++;
            return RemoveMessage(eventId, sessionId, endpointId);
        }
    }

    private sealed class SingleMessagePurgeBus : ServiceBusClient
    {
        private readonly ServiceBusReceivedMessage _message;
        private bool _completed;

        public SingleMessagePurgeBus(string sessionId, string eventId)
        {
            _message = ServiceBusModelFactory.ServiceBusReceivedMessage(
                body: BinaryData.FromString("{}"),
                messageId: "sb-" + eventId,
                sessionId: sessionId,
                sequenceNumber: 1,
                enqueuedTime: DateTimeOffset.UtcNow.AddMinutes(-5),
                properties: new Dictionary<string, object> { [UserPropertyName.EventId.ToString()] = eventId });
        }

        public override ServiceBusReceiver CreateReceiver(string topicName, string subscriptionName) => new PeekReceiver(this);

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(
            string topicName, string subscriptionName, string sessionId,
            ServiceBusSessionReceiverOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<ServiceBusSessionReceiver>(new SessionReceiver(this));

        private sealed class PeekReceiver(SingleMessagePurgeBus bus) : ServiceBusReceiver
        {
            public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(
                int maxMessages, long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(
                    fromSequenceNumber is null or <= 1 && !bus._completed ? new[] { bus._message } : Array.Empty<ServiceBusReceivedMessage>());

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class SessionReceiver(SingleMessagePurgeBus bus) : ServiceBusSessionReceiver
        {
            public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
                int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(
                    !bus._completed ? new[] { bus._message } : Array.Empty<ServiceBusReceivedMessage>());

            public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
            {
                bus._completed = true;
                return Task.CompletedTask;
            }

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class SingleEndpointPlatform : Platform { public SingleEndpointPlatform() => AddEndpoint(new Crm()); }
    private sealed class Crm : NimBus.Core.Endpoints.Endpoint { }
    private sealed class NoAudit : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
