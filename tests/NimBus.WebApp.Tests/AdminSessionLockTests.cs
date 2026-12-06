#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.Testing.Conformance;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using CoreConstants = NimBus.Core.Messages.Constants;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Session purge and deferred reprocess change nothing when they cannot lock the main session
/// (Maturity 4a): another receiver holds it, so its messages and state are out of reach.
/// </summary>
[TestClass]
public sealed class AdminSessionLockTests
{
    private const string EndpointId = "Crm";
    private const string SessionId = "session-1";

    [TestMethod]
    public async Task Purge_of_a_busy_session_changes_nothing_and_reports_the_session_busy()
    {
        var store = await StoreWithSessionRows();
        var bus = new LockingBus { MainSessionFailure = Busy() };

        var result = await NewAdminService(store, bus).PurgeSessionAsync(EndpointId, SessionId);

        await AssertPurgeChangedNothing(result, store, bus);
        Assert.AreEqual(1, result.Errors.Count);
        StringAssert.StartsWith(result.Errors[0], "Session is busy");
    }

    [TestMethod]
    public async Task Purge_that_cannot_accept_the_session_for_another_reason_changes_nothing()
    {
        var store = await StoreWithSessionRows();
        var bus = new LockingBus { MainSessionFailure = new InvalidOperationException("link refused") };

        var result = await NewAdminService(store, bus).PurgeSessionAsync(EndpointId, SessionId);

        await AssertPurgeChangedNothing(result, store, bus);
        CollectionAssert.AreEqual(new[] { "Could not accept session: link refused" }, result.Errors);
    }

    [TestMethod]
    public async Task Purge_that_hits_a_different_service_bus_failure_changes_nothing()
    {
        var store = await StoreWithSessionRows();
        var bus = new LockingBus { MainSessionFailure = new ServiceBusException("gone", ServiceBusFailureReason.ServiceTimeout) };

        var result = await NewAdminService(store, bus).PurgeSessionAsync(EndpointId, SessionId);

        await AssertPurgeChangedNothing(result, store, bus);
        Assert.AreEqual(1, result.Errors.Count);
        StringAssert.StartsWith(result.Errors[0], "Could not accept session");
    }

    [TestMethod]
    public async Task Purge_succeeds_once_the_session_is_free()
    {
        var store = await StoreWithSessionRows();
        var bus = new LockingBus { MainSessionFailure = Busy() };
        var sut = NewAdminService(store, bus);
        await sut.PurgeSessionAsync(EndpointId, SessionId);

        bus.MainSessionFailure = null;
        var result = await sut.PurgeSessionAsync(EndpointId, SessionId);

        Assert.IsTrue(result.SessionStateCleared);
        Assert.AreEqual(0, result.Errors.Count, string.Join("; ", result.Errors));
        Assert.AreEqual(2, result.CosmosEventsRemoved);
        Assert.IsNull(await store.GetEvent(EndpointId, "evt-1"));
        Assert.IsNull(await store.GetEvent(EndpointId, "evt-2"));
        CollectionAssert.Contains(bus.Accepted, CoreConstants.DeferredSubscriptionName);
    }

    [TestMethod]
    public async Task Reprocess_of_a_busy_session_sends_nothing_and_reports_the_session_busy()
    {
        var bus = new LockingBus { MainSessionFailure = Busy() };

        var result = await NewAdminService(new InMemoryMessageStore(), bus).ReprocessDeferredAsync(EndpointId, SessionId);

        Assert.IsFalse(result.SessionStateCleared);
        Assert.IsFalse(result.ProcessRequestSent);
        Assert.AreEqual(1, result.Errors.Count);
        StringAssert.StartsWith(result.Errors[0], "Session is busy");
        Assert.AreEqual(0, bus.Sent.Count);
    }

    [TestMethod]
    public async Task Reprocess_succeeds_once_the_session_is_free()
    {
        var bus = new LockingBus { MainSessionFailure = Busy() };
        var sut = NewAdminService(new InMemoryMessageStore(), bus);
        await sut.ReprocessDeferredAsync(EndpointId, SessionId);

        bus.MainSessionFailure = null;
        var result = await sut.ReprocessDeferredAsync(EndpointId, SessionId);

        Assert.IsTrue(result.SessionStateCleared);
        Assert.IsTrue(result.ProcessRequestSent);
        Assert.AreEqual(0, result.Errors.Count, string.Join("; ", result.Errors));
        Assert.AreEqual(1, bus.Sent.Count);
        Assert.AreEqual(EndpointId, bus.Sent[0].Entity);
        Assert.AreEqual(SessionId, bus.Sent[0].Message.SessionId);
        Assert.AreEqual(NimBus.Core.Messages.MessageType.ProcessDeferredRequest.ToString(),
            bus.Sent[0].Message.ApplicationProperties[UserPropertyName.MessageType.ToString()]);
    }

    private static async Task AssertPurgeChangedNothing(SessionPurgeResult result, InMemoryMessageStore store, LockingBus bus)
    {
        Assert.AreEqual(SessionId, result.SessionId);
        Assert.AreEqual(0, result.ActiveMessagesRemoved);
        Assert.AreEqual(0, result.DeferredMessagesRemoved);
        Assert.AreEqual(0, result.DeferredSubscriptionMessagesRemoved);
        Assert.AreEqual(0, result.CosmosEventsRemoved);
        Assert.IsFalse(result.SessionStateCleared);
        CollectionAssert.DoesNotContain(bus.Accepted, CoreConstants.DeferredSubscriptionName);
        Assert.IsNotNull(await store.GetEvent(EndpointId, "evt-1"));
        Assert.IsNotNull(await store.GetEvent(EndpointId, "evt-2"));
    }

    private static ServiceBusException Busy() =>
        new("Session locked", ServiceBusFailureReason.SessionCannotBeLocked);

    private static async Task<InMemoryMessageStore> StoreWithSessionRows()
    {
        var store = new InMemoryMessageStore();
        foreach (var eventId in new[] { "evt-1", "evt-2" })
        {
            await store.UploadPendingMessage(eventId, SessionId, EndpointId, new UnresolvedEvent
            {
                EventId = eventId,
                SessionId = SessionId,
                EndpointId = EndpointId,
                EventTypeId = "OrderPlaced",
                UpdatedAt = DateTime.UtcNow,
                EnqueuedTimeUtc = DateTime.UtcNow,
            });
        }
        return store;
    }

    private static AdminService NewAdminService(InMemoryMessageStore store, ServiceBusClient bus) => new(
        platform: null!,
        messageStore: store,
        capabilities: null!,
        sbAdmin: null!,
        sbClient: bus,
        managerClient: null!,
        subscriptionAdmin: null!,
        logger: NullLogger<AdminService>.Instance,
        rawCosmosClient: null);

    /// <summary>
    /// A <see cref="ServiceBusClient"/> whose main session (subscription named after the topic)
    /// fails to accept while <see cref="MainSessionFailure"/> is set, with empty sessions
    /// otherwise; it records the subscriptions accepted and the messages sent.
    /// </summary>
    private sealed class LockingBus : ServiceBusClient
    {
        public Exception? MainSessionFailure { get; set; }

        public List<string> Accepted { get; } = new();

        public List<(string Entity, ServiceBusMessage Message)> Sent { get; } = new();

        public override Task<ServiceBusSessionReceiver> AcceptSessionAsync(
            string topicName,
            string subscriptionName,
            string sessionId,
            ServiceBusSessionReceiverOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (subscriptionName == topicName && MainSessionFailure is not null)
                throw MainSessionFailure;
            Accepted.Add(subscriptionName);
            return Task.FromResult<ServiceBusSessionReceiver>(new EmptySessionReceiver());
        }

        public override ServiceBusSender CreateSender(string queueOrTopicName) => new RecordingSender(this, queueOrTopicName);

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        private sealed class EmptySessionReceiver : ServiceBusSessionReceiver
        {
            public override Task<IReadOnlyList<ServiceBusReceivedMessage>> ReceiveMessagesAsync(
                int maxMessages, TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(Array.Empty<ServiceBusReceivedMessage>());

            public override Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekMessagesAsync(
                int maxMessages, long? fromSequenceNumber = null, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ServiceBusReceivedMessage>>(Array.Empty<ServiceBusReceivedMessage>());

            public override Task<BinaryData> GetSessionStateAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<BinaryData>(null!);

            public override Task SetSessionStateAsync(BinaryData sessionState, CancellationToken cancellationToken = default) =>
                Task.CompletedTask;

            public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
        private sealed class RecordingSender(LockingBus bus, string entity) : ServiceBusSender
        {
            public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
            {
                bus.Sent.Add((entity, message));
                return Task.CompletedTask;
            }

            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
