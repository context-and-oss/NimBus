#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using CoreConstants = NimBus.Core.Messages.Constants;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Operations → Delete all events wipes an endpoint: its own and Deferred subscriptions are
/// rebuilt empty, and both its stored events and its message history are deleted.
/// </summary>
[TestClass]
public sealed class AdminDeleteAllEventsTests
{
    private const string EndpointId = "endpoint-a";
    private const string OtherEndpointId = "endpoint-b";

    [TestMethod]
    public async Task Delete_all_recreates_both_subscriptions_and_wipes_events_and_message_history()
    {
        var store = new InMemoryMessageStore();
        await store.UploadPendingMessage("evt-1", "s1", EndpointId, Event(EndpointId, "evt-1"));
        await store.UploadFailedMessage("evt-2", "s1", EndpointId, Event(EndpointId, "evt-2"));
        await store.UploadPendingMessage("evt-3", "s1", OtherEndpointId, Event(OtherEndpointId, "evt-3"));
        await store.StoreMessage(Message("evt-1", "msg-1", EndpointId));
        await store.StoreMessage(Message("evt-2", "msg-2", EndpointId));
        await store.StoreMessage(Message("evt-3", "msg-3", OtherEndpointId));
        var subscriptions = new RecordingSubscriptionAdminService();

        var result = await CreateAdminService(store, subscriptions).DeleteAllEventsAsync(EndpointId);

        CollectionAssert.AreEqual(
            new[] { $"{EndpointId}/{EndpointId}", $"{EndpointId}/{CoreConstants.DeferredSubscriptionName}" },
            subscriptions.Recreated);
        Assert.AreEqual(4, result.Processed);
        Assert.AreEqual(4, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(0, result.Errors.Count);
        Assert.IsNull(result.RowsDeleted, "only Purge subscription reports deleted rows");
        CollectionAssert.AreEqual(
            new[]
            {
                $"Subscription {EndpointId}/{EndpointId}: Recreated.",
                $"Subscription {EndpointId}/{CoreConstants.DeferredSubscriptionName}: Recreated.",
                "Stored events: Deleted.",
                "Message history: 2 records deleted.",
            },
            result.Steps.Select(step => $"{step.Name}: {step.Detail}").ToList());
        Assert.IsTrue(result.Steps.All(step => step.Succeeded));

        Assert.IsNull(await store.GetEvent(EndpointId, "evt-1"));
        Assert.IsNull(await store.GetEvent(EndpointId, "evt-2"));
        Assert.IsFalse((await store.GetEventHistory("evt-1")).Any());
        Assert.IsFalse((await store.GetEventHistory("evt-2")).Any());

        // Another endpoint's data is untouched.
        Assert.IsNotNull(await store.GetEvent(OtherEndpointId, "evt-3"));
        Assert.AreEqual(1, (await store.GetEventHistory("evt-3")).Count());
    }

    [TestMethod]
    public async Task A_failed_subscription_rebuild_is_reported_and_storage_is_still_wiped()
    {
        var store = new InMemoryMessageStore();
        await store.UploadPendingMessage("evt-1", "s1", EndpointId, Event(EndpointId, "evt-1"));
        await store.StoreMessage(Message("evt-1", "msg-1", EndpointId));
        var subscriptions = new RecordingSubscriptionAdminService
        {
            FailOn = CoreConstants.DeferredSubscriptionName,
        };

        var result = await CreateAdminService(store, subscriptions).DeleteAllEventsAsync(EndpointId);

        Assert.AreEqual(4, result.Processed);
        Assert.AreEqual(3, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        Assert.IsTrue(
            result.Errors.Any(error => error.Contains($"{EndpointId}/{CoreConstants.DeferredSubscriptionName}", StringComparison.Ordinal)),
            "The error names the subscription that could not be rebuilt.");
        CollectionAssert.AreEqual(
            new[] { true, false, true, true },
            result.Steps.Select(step => step.Succeeded).ToList(),
            "Each step reports its own outcome, so the ones that went through are told apart from the one that did not.");
        Assert.AreEqual("Subscription was deleted but could not be recreated.", result.Steps[1].Detail);
        Assert.IsNull(await store.GetEvent(EndpointId, "evt-1"));
        Assert.IsFalse((await store.GetEventHistory("evt-1")).Any());
    }

    // An endpoint that holds nothing is already wiped: the operator got what they asked for.
    [TestMethod]
    public async Task Delete_all_succeeds_on_an_endpoint_with_nothing_stored()
    {
        var store = new InMemoryMessageStore();
        await store.UploadPendingMessage("evt-3", "s1", OtherEndpointId, Event(OtherEndpointId, "evt-3"));

        var result = await CreateAdminService(store, new RecordingSubscriptionAdminService()).DeleteAllEventsAsync(EndpointId);

        Assert.AreEqual(4, result.Processed);
        Assert.AreEqual(4, result.Succeeded);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(0, result.Errors.Count);
        Assert.AreEqual("Nothing left to delete.", Step(result, "Stored events").Detail);
        Assert.AreEqual("Nothing to delete.", Step(result, "Message history").Detail);
        Assert.IsNotNull(await store.GetEvent(OtherEndpointId, "evt-3"));
    }

    [TestMethod]
    public async Task Events_the_store_did_not_delete_fail_their_step_with_the_number_left()
    {
        var store = new PurgeFailingStore();
        await store.UploadPendingMessage("evt-1", "s1", EndpointId, Event(EndpointId, "evt-1"));
        await store.UploadFailedMessage("evt-2", "s1", EndpointId, Event(EndpointId, "evt-2"));
        await store.StoreMessage(Message("evt-1", "msg-1", EndpointId));

        var result = await CreateAdminService(store, new RecordingSubscriptionAdminService()).DeleteAllEventsAsync(EndpointId);

        Assert.AreEqual(3, result.Succeeded);
        Assert.AreEqual(1, result.Failed);
        var events = Step(result, "Stored events");
        Assert.IsFalse(events.Succeeded);
        StringAssert.Contains(events.Detail, "still holds 2 ");
        CollectionAssert.AreEqual(new[] { $"Stored events: {events.Detail}" }, result.Errors.ToList());
        Assert.AreEqual("1 record deleted.", Step(result, "Message history").Detail);
    }

    [TestMethod]
    public async Task A_step_that_throws_fails_with_the_error_and_the_rest_still_run()
    {
        var store = new PurgeFailingStore { Error = new InvalidOperationException("The store is unavailable.") };
        await store.StoreMessage(Message("evt-1", "msg-1", EndpointId));

        var result = await CreateAdminService(store, new RecordingSubscriptionAdminService()).DeleteAllEventsAsync(EndpointId);

        Assert.AreEqual(1, result.Failed);
        Assert.AreEqual("The store is unavailable.", Step(result, "Stored events").Detail);
        Assert.IsTrue(Step(result, "Message history").Succeeded);
    }

    // The WebApp's own counts leave archived events out, so a failed purge with only those left
    // looks like an endpoint with nothing stored unless everything in the container is counted.
    [TestMethod]
    public async Task Archived_events_a_failed_Cosmos_purge_left_behind_fail_the_step()
    {
        var connection = Environment.GetEnvironmentVariable("NIMBUS_COSMOS_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
        {
            if (Environment.GetEnvironmentVariable("NIMBUS_COSMOS_TEST_REQUIRED") == "1") Assert.Fail("Cosmos test connection required.");
            Assert.Inconclusive("Cosmos test connection not configured.");
        }

        using var cosmos = new CosmosClient(connection, new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true });
        await cosmos.CreateDatabaseIfNotExistsAsync("MessageDatabase");
        var endpointId = "delete-all-" + Guid.NewGuid().ToString("N");
        var store = new CosmosDbClient(cosmos);
        try
        {
            await store.UploadFailedMessage("evt-1", "s1", endpointId, Event(endpointId, "evt-1"));
            await store.ArchiveFailedEvent("evt-1", "s1", endpointId);
            var visible = await store.CountEventsByFilter(new NimBus.MessageStore.EventFilter { EndPointId = endpointId }, DateTime.MaxValue);
            Assert.AreEqual(0, visible.Total, "The event has to be archived for this test to show anything.");

            var failed = await CreateAdminService(FailedPurge.Of(store), new RecordingSubscriptionAdminService(), cosmos).DeleteAllEventsAsync(endpointId);

            var events = Step(failed, "Stored events");
            Assert.IsFalse(events.Succeeded, events.Detail);
            StringAssert.Contains(events.Detail, "still holds 1 of the endpoint's events, counting archived ones");

            var deleted = await CreateAdminService(store, new RecordingSubscriptionAdminService(), cosmos).DeleteAllEventsAsync(endpointId);
            Assert.AreEqual("Deleted.", Step(deleted, "Stored events").Detail);

            var empty = await CreateAdminService(store, new RecordingSubscriptionAdminService(), cosmos).DeleteAllEventsAsync(endpointId);
            Assert.IsTrue(Step(empty, "Stored events").Succeeded);
            Assert.AreEqual("Nothing left to delete.", Step(empty, "Stored events").Detail);
        }
        finally
        {
            using var cleanup = await cosmos.GetContainer("MessageDatabase", endpointId).DeleteContainerStreamAsync();
        }
    }

    [TestMethod]
    public async Task Another_provider_is_not_counted_in_a_Cosmos_client_registered_beside_it()
    {
        using var unrelated = UnreachableCosmosClient();

        var result = await CreateAdminService(new InMemoryMessageStore(), new RecordingSubscriptionAdminService(), unrelated, cosmosActive: false)
            .DeleteAllEventsAsync(EndpointId);

        Assert.IsTrue(Step(result, "Stored events").Succeeded, Step(result, "Stored events").Detail);
    }

    [TestMethod]
    public async Task A_Cosmos_purge_that_cannot_be_checked_fails_the_step()
    {
        var result = await CreateAdminService(new InMemoryMessageStore(), new RecordingSubscriptionAdminService(), cosmos: null, cosmosActive: true)
            .DeleteAllEventsAsync(EndpointId);

        var events = Step(result, "Stored events");
        Assert.IsFalse(events.Succeeded, events.Detail);
        StringAssert.Contains(events.Detail, "can't be checked");
    }

    // The store refuses such an id and answers false; its container holds the store's own data.
    [TestMethod]
    public async Task An_endpoint_id_the_Cosmos_store_reserves_fails_the_step()
    {
        using var cosmos = UnreachableCosmosClient();

        var result = await CreateAdminService(new InMemoryMessageStore(), new RecordingSubscriptionAdminService(), cosmos, cosmosActive: true)
            .DeleteAllEventsAsync("messages");

        var events = Step(result, "Stored events");
        Assert.IsFalse(events.Succeeded, events.Detail);
        StringAssert.Contains(events.Detail, "reserved");
    }

    // Nothing listens there, so a test that reaches for it fails.
    private static CosmosClient UnreachableCosmosClient() => new(
        "https://127.0.0.1:1/",
        Convert.ToBase64String(new byte[64]),
        new CosmosClientOptions { ConnectionMode = ConnectionMode.Gateway, LimitToEndpoint = true, RequestTimeout = TimeSpan.FromSeconds(1) });

    private static OperationStepResult Step(BulkOperationResult result, string name) =>
        result.Steps.Single(step => step.Name == name);

    private static UnresolvedEvent Event(string endpointId, string eventId) => new()
    {
        EventId = eventId,
        SessionId = "s1",
        EndpointId = endpointId,
        EventTypeId = "OrderPlaced",
        UpdatedAt = DateTime.UtcNow,
        EnqueuedTimeUtc = DateTime.UtcNow,
    };

    private static MessageEntity Message(string eventId, string messageId, string endpointId) => new()
    {
        EventId = eventId,
        MessageId = messageId,
        EndpointId = endpointId,
        EnqueuedTimeUtc = DateTime.UtcNow,
        MessageContent = new NimBus.Core.Messages.MessageContent(),
    };

    // Answers as the Cosmos DB provider does when a delete fails: false, with the events still
    // stored. With Error set, throws as the SQL Server provider does.
    private sealed class PurgeFailingStore : InMemoryMessageStore, IMessageTrackingStore
    {
        public Exception? Error { get; init; }

        Task<bool> IMessageTrackingStore.PurgeMessages(string endpointId) =>
            Error is null ? Task.FromResult(false) : Task.FromException<bool>(Error);
    }

    // The real Cosmos DB store, except that deleting the endpoint's events fails.
    public class FailedPurge : DispatchProxy
    {
        private IMessageTrackingStore _inner = null!;

        public static IMessageTrackingStore Of(IMessageTrackingStore inner)
        {
            var proxy = Create<IMessageTrackingStore, FailedPurge>();
            ((FailedPurge)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IMessageTrackingStore.PurgeMessages)
                ? Task.FromResult(false)
                : targetMethod.Invoke(_inner, args);
    }

    private static AdminService CreateAdminService(
        IMessageTrackingStore store, ISubscriptionAdminService subscriptions, CosmosClient? cosmos = null, bool? cosmosActive = null) =>
        new(
            platform: null!,
            messageStore: store,
            capabilities: new Capabilities(cosmosActive ?? cosmos is not null),
            sbAdmin: null!,
            sbClient: null!,
            managerClient: null!,
            subscriptionAdmin: subscriptions,
            logger: NullLogger<AdminService>.Instance,
            rawCosmosClient: cosmos);

    private sealed class Capabilities(bool cosmosActive) : IStorageProviderCapabilities
    {
        public bool SupportsCrossAccountCopy => cosmosActive;
    }

    private sealed class RecordingSubscriptionAdminService : ISubscriptionAdminService
    {
        public List<string> Recreated { get; } = new();

        public string? FailOn { get; init; }

        public Task<SubscriptionActionResult> RecreateSubscriptionAsync(string topicName, string subscriptionName)
        {
            Recreated.Add($"{topicName}/{subscriptionName}");
            var failed = string.Equals(subscriptionName, FailOn, StringComparison.Ordinal);
            return Task.FromResult(new SubscriptionActionResult
            {
                TopicName = topicName,
                SubscriptionName = subscriptionName,
                Action = "recreate",
                Succeeded = !failed,
                Message = failed ? "Subscription was deleted but could not be recreated." : "Recreated.",
                Errors = new List<string>(),
            });
        }

        public Task<IEnumerable<ServiceBusTopicOverview>> GetTopicOverviewAsync() => throw Unexpected();
        public Task<SubscriptionActionResult> DeleteTopicAsync(string topicName) => throw Unexpected();
        public Task<IEnumerable<ServiceBusSubscriptionInfo>> GetSubscriptionsAsync(string topicName) => throw Unexpected();
        public Task<DeadLetterOverview> GetResolverDeadLettersAsync(string subscriptionName, CancellationToken cancellationToken = default) => throw Unexpected();
        public Task<BulkOperationResult> ResubmitResolverDeadLettersAsync(string subscriptionName, bool all, string? reason, CancellationToken cancellationToken = default) => throw Unexpected();
        public Task<SubscriptionActionResult> SetSubscriptionStatusAsync(string topicName, string subscriptionName, bool enable) => throw Unexpected();
        public Task<BulkOperationResult> PurgeSubscriptionAsync(string topicName, string subscriptionName) => throw Unexpected();
        public Task<BulkOperationResult> PurgeDeadLetterQueueAsync(string topicName, string subscriptionName) => throw Unexpected();
        public Task<SubscriptionActionResult> DeleteSubscriptionAsync(string topicName, string subscriptionName) => throw Unexpected();
        public Task<SubscriptionActionResult> DeleteRuleAsync(string topicName, string subscriptionName, string ruleName) => throw Unexpected();
        public Task<SubscriptionActionResult> RestoreRulesAsync(string topicName, string subscriptionName) => throw Unexpected();

        private static Exception Unexpected() => new AssertFailedException("Unexpected subscription admin call.");
    }
}
