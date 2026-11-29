#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.Management.ServiceBus;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// Pins what <see cref="ServiceBusManagement"/> sends to the Service Bus administration client
/// today, using <see cref="RecordingServiceBusAdministrationClient"/> in place of a namespace.
/// </summary>
[TestClass]
public class ServiceBusManagementTests
{
    private const string Topic = "topic";
    private const string Subscription = "subscription";
    private const string Rule = "rule";
    private const string InvalidName = "bad name";

    private RecordingServiceBusAdministrationClient _client = null!;
    private ServiceBusManagement _management = null!;

    [TestInitialize]
    public void Setup()
    {
        _client = new RecordingServiceBusAdministrationClient();
        _management = new ServiceBusManagement(_client);
    }

    private static Exception NotFound(string kind) => kind switch
    {
        "servicebus" => new ServiceBusException("not found", ServiceBusFailureReason.MessagingEntityNotFound),
        "http404" => new RequestFailedException(404, "not found"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static EntityStatus Status(string name) => name switch
    {
        nameof(EntityStatus.Active) => EntityStatus.Active,
        nameof(EntityStatus.Disabled) => EntityStatus.Disabled,
        nameof(EntityStatus.ReceiveDisabled) => EntityStatus.ReceiveDisabled,
        nameof(EntityStatus.SendDisabled) => EntityStatus.SendDisabled,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    // ---- CreateSubscription ----

    [TestMethod]
    public async Task CreateSubscription_sends_one_session_subscription_with_nimbus_settings()
    {
        await _management.CreateSubscription(Topic, Subscription);

        Assert.HasCount(1, _client.Calls);
        var options = (CreateSubscriptionOptions)_client.Single(nameof(ServiceBusAdministrationClient.CreateSubscriptionAsync)).Arguments[0]!;
        Assert.AreEqual(Topic, options.TopicName);
        Assert.AreEqual(Subscription, options.SubscriptionName);
        Assert.IsTrue(options.RequiresSession);
        Assert.AreEqual(Constants.ServiceBusMaxDeliveryCount, options.MaxDeliveryCount);
        Assert.AreEqual(TimeSpan.FromSeconds(30), options.LockDuration);
        Assert.IsTrue(options.EnableBatchedOperations);
        Assert.IsTrue(options.EnableDeadLetteringOnFilterEvaluationExceptions);
    }

    [TestMethod]
    public async Task CreateSubscription_client_exception_propagates_unchanged()
    {
        var expected = new InvalidOperationException("boom");
        _client.ThrowOnCall = expected;

        var actual = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _management.CreateSubscription(Topic, Subscription));

        Assert.AreSame(expected, actual);
    }

    // ---- Delete operations ----

    [TestMethod]
    public async Task DeleteSubscription_forwards_names()
    {
        await _management.DeleteSubscription(Topic, Subscription);

        CollectionAssert.AreEqual(
            new object[] { Topic, Subscription },
            _client.Single(nameof(ServiceBusAdministrationClient.DeleteSubscriptionAsync)).Arguments);
    }

    [TestMethod]
    public async Task DeleteTopic_forwards_name()
    {
        await _management.DeleteTopic(Topic);

        CollectionAssert.AreEqual(
            new object[] { Topic },
            _client.Single(nameof(ServiceBusAdministrationClient.DeleteTopicAsync)).Arguments);
    }

    [TestMethod]
    public async Task DeleteRule_forwards_names()
    {
        await _management.DeleteRule(Topic, Subscription, Rule);

        CollectionAssert.AreEqual(
            new object[] { Topic, Subscription, Rule },
            _client.Single(nameof(ServiceBusAdministrationClient.DeleteRuleAsync)).Arguments);
    }

    [TestMethod]
    [DataRow("subscription")]
    [DataRow("topic")]
    [DataRow("rule")]
    public async Task Delete_client_exception_propagates_unchanged(string entity)
    {
        var expected = new InvalidOperationException("boom");
        _client.ThrowOnCall = expected;

        Func<Task> act = entity switch
        {
            "subscription" => () => _management.DeleteSubscription(Topic, Subscription),
            "topic" => () => _management.DeleteTopic(Topic),
            _ => () => _management.DeleteRule(Topic, Subscription, Rule),
        };

        var actual = await Assert.ThrowsExactlyAsync<InvalidOperationException>(act);
        Assert.AreSame(expected, actual);
    }

    // Current behaviour, not a no-op: the WebApp reports this as a failed detach.
    [TestMethod]
    [DataRow("servicebus")]
    [DataRow("http404")]
    public async Task DeleteRule_unknown_rule_propagates_not_found(string kind)
    {
        var expected = NotFound(kind);
        _client.ThrowOnCall = expected;

        var actual = await Assert.ThrowsAsync<Exception>(() => _management.DeleteRule(Topic, Subscription, Rule));

        Assert.AreSame(expected, actual);
    }

    // ---- CreateCustomRule ----

    [TestMethod]
    public async Task CreateCustomRule_with_action_sends_sql_filter_and_sql_action()
    {
        await _management.CreateCustomRule(Topic, Subscription, Rule, "user.Kind = 'a'", "SET user.Seen = 1");

        var call = _client.Single(nameof(ServiceBusAdministrationClient.CreateRuleAsync));
        Assert.AreEqual(Topic, call.Arguments[0]);
        Assert.AreEqual(Subscription, call.Arguments[1]);
        var options = (CreateRuleOptions)call.Arguments[2]!;
        Assert.AreEqual(Rule, options.Name);
        Assert.AreEqual("user.Kind = 'a'", Assert.IsInstanceOfType<SqlRuleFilter>(options.Filter).SqlExpression);
        Assert.AreEqual("SET user.Seen = 1", Assert.IsInstanceOfType<SqlRuleAction>(options.Action).SqlExpression);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    public async Task CreateCustomRule_without_action_leaves_sdk_default(string? action)
    {
        var sdkDefault = new CreateRuleOptions().Action;

        await _management.CreateCustomRule(Topic, Subscription, Rule, "1=1", action);

        var options = (CreateRuleOptions)_client.Single(nameof(ServiceBusAdministrationClient.CreateRuleAsync)).Arguments[2]!;
        Assert.AreEqual(Rule, options.Name);
        Assert.AreEqual("1=1", Assert.IsInstanceOfType<SqlRuleFilter>(options.Filter).SqlExpression);
        Assert.IsNotInstanceOfType<SqlRuleAction>(options.Action);
        Assert.AreEqual(sdkDefault, options.Action);
    }

    // ---- Status toggles ----

    [TestMethod]
    [DataRow(true, "Active")]
    [DataRow(false, "ReceiveDisabled")]
    public async Task Subscription_toggle_writes_status_and_keeps_other_properties(bool enable, string expectedStatus)
    {
        var expected = Status(expectedStatus);
        var start = enable ? EntityStatus.ReceiveDisabled : EntityStatus.Active;
        _client.Subscription = RecordingServiceBusAdministrationClient.CreateSubscription(
            status: start, forwardTo: "target", userMetadata: "meta");

        if (enable)
        {
            await _management.EnableSubscription(Topic, Subscription);
        }
        else
        {
            await _management.DisableSubscription(Topic, Subscription);
        }

        CollectionAssert.AreEqual(
            new[] { nameof(ServiceBusAdministrationClient.GetSubscriptionAsync), nameof(ServiceBusAdministrationClient.UpdateSubscriptionAsync) },
            _client.Calls.Select(c => c.Method).ToArray());
        var written = (SubscriptionProperties)_client.Single(nameof(ServiceBusAdministrationClient.UpdateSubscriptionAsync)).Arguments[0]!;
        Assert.AreEqual(expected, written.Status);
        Assert.AreEqual(Topic, written.TopicName);
        Assert.AreEqual(Subscription, written.SubscriptionName);
        Assert.AreEqual("target", written.ForwardTo);
        Assert.AreEqual("meta", written.UserMetadata);
        Assert.IsTrue(written.RequiresSession);
        Assert.AreEqual(10, written.MaxDeliveryCount);
        Assert.AreEqual(TimeSpan.FromSeconds(30), written.LockDuration);
    }

    [TestMethod]
    [DataRow(true, "Active")]
    [DataRow(false, "SendDisabled")]
    public async Task Topic_send_toggle_writes_status_and_keeps_other_properties(bool enable, string expectedStatus)
    {
        var expected = Status(expectedStatus);
        var start = enable ? EntityStatus.SendDisabled : EntityStatus.Active;
        _client.Topic = RecordingServiceBusAdministrationClient.CreateTopic(status: start);

        if (enable)
        {
            await _management.EnableTopicSend(Topic);
        }
        else
        {
            await _management.DisableTopicSend(Topic);
        }

        CollectionAssert.AreEqual(
            new[] { nameof(ServiceBusAdministrationClient.GetTopicAsync), nameof(ServiceBusAdministrationClient.UpdateTopicAsync) },
            _client.Calls.Select(c => c.Method).ToArray());
        var written = (TopicProperties)_client.Single(nameof(ServiceBusAdministrationClient.UpdateTopicAsync)).Arguments[0]!;
        Assert.AreEqual(expected, written.Status);
        Assert.AreEqual(Topic, written.Name);
        Assert.AreEqual(1024, written.MaxSizeInMegabytes);
        Assert.IsTrue(written.RequiresDuplicateDetection);
        Assert.AreEqual(TimeSpan.FromMinutes(10), written.DuplicateDetectionHistoryTimeWindow);
        Assert.IsTrue(written.EnableBatchedOperations);
    }

    // ---- UpdateForwardTo / UpdateSubscription ----

    [TestMethod]
    public async Task UpdateForwardTo_writes_given_destination()
    {
        _client.Subscription = RecordingServiceBusAdministrationClient.CreateSubscription(forwardTo: "old");

        await _management.UpdateForwardTo(Topic, Subscription, "new-target");

        var written = (SubscriptionProperties)_client.Single(nameof(ServiceBusAdministrationClient.UpdateSubscriptionAsync)).Arguments[0]!;
        Assert.AreEqual("new-target", written.ForwardTo);
        Assert.AreEqual(EntityStatus.Active, written.Status);
    }

    [TestMethod]
    [DataRow("Active", true, "new-target", "new-target")]
    [DataRow("ReceiveDisabled", true, null, "")]
    [DataRow("Disabled", true, "", "")]
    [DataRow("ReceiveDisabled", false, "new-target", "existing")]
    [DataRow("Active", false, null, "existing")]
    public async Task UpdateSubscription_writes_status_and_forwarding_in_one_update(
        string statusName, bool changeForwardTo, string? forwardTo, string expectedForwardTo)
    {
        var status = Status(statusName);
        _client.Subscription = RecordingServiceBusAdministrationClient.CreateSubscription(
            status: status == EntityStatus.Active ? EntityStatus.ReceiveDisabled : EntityStatus.Active,
            forwardTo: "existing",
            userMetadata: "old-meta");

        await _management.UpdateSubscription(Topic, Subscription, status, forwardTo, changeForwardTo);

        var written = (SubscriptionProperties)_client.Single(nameof(ServiceBusAdministrationClient.UpdateSubscriptionAsync)).Arguments[0]!;
        Assert.AreEqual(status, written.Status);
        Assert.AreEqual(expectedForwardTo, written.ForwardTo);
        Assert.AreEqual("old-meta", written.UserMetadata, "the five-argument overload leaves UserMetadata alone");
    }

    [TestMethod]
    [DataRow("new-meta", "new-meta")]
    [DataRow("", "")]
    [DataRow(null, "old-meta")]
    public async Task UpdateSubscription_with_metadata_writes_everything_in_one_update(
        string? userMetadata, string expectedMetadata)
    {
        _client.Subscription = RecordingServiceBusAdministrationClient.CreateSubscription(
            status: EntityStatus.Active, forwardTo: "existing", userMetadata: "old-meta");

        await _management.UpdateSubscription(
            Topic, Subscription, EntityStatus.ReceiveDisabled, "new-target", changeForwardTo: true, userMetadata);

        var written = (SubscriptionProperties)_client.Single(nameof(ServiceBusAdministrationClient.UpdateSubscriptionAsync)).Arguments[0]!;
        Assert.AreEqual(EntityStatus.ReceiveDisabled, written.Status);
        Assert.AreEqual("new-target", written.ForwardTo);
        Assert.AreEqual(expectedMetadata, written.UserMetadata);
    }

    // ---- State queries ----

    [TestMethod]
    [DataRow("Active", SubscriptionState.Active, true)]
    [DataRow("ReceiveDisabled", SubscriptionState.Disabled, false)]
    [DataRow("Disabled", SubscriptionState.Disabled, false)]
    public async Task Subscription_state_maps_entity_status(string statusName, SubscriptionState expected, bool expectedActive)
    {
        var status = Status(statusName);
        _client.Subscription = RecordingServiceBusAdministrationClient.CreateSubscription(status: status);

        Assert.AreEqual(expected, await _management.GetSubscriptionState(Topic, Subscription));
        Assert.AreEqual(expectedActive, await _management.IsSubscriptionActive(Topic, Subscription));
    }

    [TestMethod]
    [DataRow("servicebus")]
    [DataRow("http404")]
    public async Task Subscription_not_found_maps_to_NotFound_false_and_null(string kind)
    {
        _client.ThrowOnCall = NotFound(kind);

        Assert.AreEqual(SubscriptionState.NotFound, await _management.GetSubscriptionState(Topic, Subscription));
        Assert.IsFalse(await _management.IsSubscriptionActive(Topic, Subscription));
        Assert.IsNull(await _management.GetSubscription(Topic, Subscription));
    }

    [TestMethod]
    public async Task Subscription_queries_propagate_other_exceptions()
    {
        var expected = new RequestFailedException(500, "server error");
        _client.ThrowOnCall = expected;

        Assert.AreSame(expected, await Assert.ThrowsExactlyAsync<RequestFailedException>(
            () => _management.GetSubscriptionState(Topic, Subscription)));
        Assert.AreSame(expected, await Assert.ThrowsExactlyAsync<RequestFailedException>(
            () => _management.GetSubscription(Topic, Subscription)));
    }

    [TestMethod]
    public async Task Subscription_queries_propagate_non_not_found_service_bus_exception()
    {
        var expected = new ServiceBusException("busy", ServiceBusFailureReason.ServiceBusy);
        _client.ThrowOnCall = expected;

        Assert.AreSame(expected, await Assert.ThrowsExactlyAsync<ServiceBusException>(
            () => _management.GetSubscriptionState(Topic, Subscription)));
        Assert.AreSame(expected, await Assert.ThrowsExactlyAsync<ServiceBusException>(
            () => _management.GetSubscription(Topic, Subscription)));
    }

    [TestMethod]
    [DataRow("Active", TopicSendState.Enabled)]
    [DataRow("SendDisabled", TopicSendState.SendDisabled)]
    [DataRow("Disabled", TopicSendState.SendDisabled)]
    public async Task Topic_send_state_maps_entity_status(string statusName, TopicSendState expected)
    {
        var status = Status(statusName);
        _client.Topic = RecordingServiceBusAdministrationClient.CreateTopic(status: status);

        Assert.AreEqual(expected, await _management.GetTopicSendState(Topic));
        CollectionAssert.AreEqual(new object[] { Topic }, _client.Single(nameof(ServiceBusAdministrationClient.GetTopicAsync)).Arguments);
    }

    [TestMethod]
    [DataRow("servicebus")]
    [DataRow("http404")]
    public async Task Topic_not_found_maps_to_NotFound(string kind)
    {
        _client.ThrowOnCall = NotFound(kind);

        Assert.AreEqual(TopicSendState.NotFound, await _management.GetTopicSendState(Topic));
    }

    // ---- List members ----

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> source)
    {
        var items = new List<T>();
        await foreach (var item in source)
        {
            items.Add(item);
        }

        return items;
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task ListTopicsAsync_returns_every_page_in_order()
    {
        var topics = new[] { "a", "b", "c" }.Select(n => RecordingServiceBusAdministrationClient.CreateTopic(n)).ToArray();
        _client.TopicPages = [[topics[0], topics[1]], [topics[2]]];

        var result = await Collect(_management.ListTopicsAsync());

        CollectionAssert.AreEqual(topics, result);
        Assert.HasCount(0, _client.Single(nameof(ServiceBusAdministrationClient.GetTopicsAsync)).Arguments);
    }

    [TestMethod]
    public async Task ListSubscriptionsAsync_returns_every_page_in_order()
    {
        var subs = new[] { "a", "b", "c" }.Select(n => RecordingServiceBusAdministrationClient.CreateSubscription(subscription: n)).ToArray();
        _client.SubscriptionPages = [[subs[0]], [subs[1], subs[2]]];

        var result = await Collect(_management.ListSubscriptionsAsync(Topic));

        CollectionAssert.AreEqual(subs, result);
        CollectionAssert.AreEqual(new object[] { Topic }, _client.Single(nameof(ServiceBusAdministrationClient.GetSubscriptionsAsync)).Arguments);
    }

    [TestMethod]
    public async Task ListRulesAsync_returns_every_page_in_order()
    {
        var rules = new[] { "a", "b", "c" }
            .Select(n => ServiceBusModelFactory.RuleProperties(n, new SqlRuleFilter("1=1"), null))
            .ToArray();
        _client.RulePages = [[rules[0], rules[1]], [rules[2]]];

        var result = await Collect(_management.ListRulesAsync(Topic, Subscription));

        CollectionAssert.AreEqual(rules, result);
        CollectionAssert.AreEqual(new object[] { Topic, Subscription }, _client.Single(nameof(ServiceBusAdministrationClient.GetRulesAsync)).Arguments);
    }

    [TestMethod]
    public async Task ListTopicRuntimePropertiesAsync_returns_every_page_in_order()
    {
        var topics = new[] { "a", "b", "c" }
            .Select(n => ServiceBusModelFactory.TopicRuntimeProperties(n, 0, 0, 1, Now, Now, Now))
            .ToArray();
        _client.TopicRuntimePages = [[topics[0]], [topics[1]], [topics[2]]];

        var result = await Collect(_management.ListTopicRuntimePropertiesAsync());

        CollectionAssert.AreEqual(topics, result);
        Assert.HasCount(0, _client.Single(nameof(ServiceBusAdministrationClient.GetTopicsRuntimePropertiesAsync)).Arguments);
    }

    [TestMethod]
    public async Task ListSubscriptionRuntimePropertiesAsync_returns_every_page_in_order()
    {
        var subs = new[] { "a", "b", "c" }
            .Select(n => ServiceBusModelFactory.SubscriptionRuntimeProperties(Topic, n, 0, 0, 0, 0, 0, Now, Now, Now))
            .ToArray();
        _client.SubscriptionRuntimePages = [[subs[0], subs[1]], [subs[2]]];

        var result = await Collect(_management.ListSubscriptionRuntimePropertiesAsync(Topic));

        CollectionAssert.AreEqual(subs, result);
        CollectionAssert.AreEqual(new object[] { Topic }, _client.Single(nameof(ServiceBusAdministrationClient.GetSubscriptionsRuntimePropertiesAsync)).Arguments);
    }

    // ---- Validation before I/O ----

    public static IEnumerable<object[]> InvalidNameCalls() =>
    [
        ["CreateSubscription(topic)", (Func<ServiceBusManagement, Task>)(m => m.CreateSubscription(InvalidName, Subscription))],
        ["CreateSubscription(subscription)", (Func<ServiceBusManagement, Task>)(m => m.CreateSubscription(Topic, InvalidName))],
        ["DeleteSubscription", (Func<ServiceBusManagement, Task>)(m => m.DeleteSubscription(Topic, InvalidName))],
        ["DeleteTopic", (Func<ServiceBusManagement, Task>)(m => m.DeleteTopic(InvalidName))],
        ["CreateCustomRule(rule)", (Func<ServiceBusManagement, Task>)(m => m.CreateCustomRule(Topic, Subscription, InvalidName, "1=1", null))],
        ["DeleteRule(rule)", (Func<ServiceBusManagement, Task>)(m => m.DeleteRule(Topic, Subscription, InvalidName))],
        ["EnableSubscription", (Func<ServiceBusManagement, Task>)(m => m.EnableSubscription(Topic, InvalidName))],
        ["DisableSubscription", (Func<ServiceBusManagement, Task>)(m => m.DisableSubscription(InvalidName, Subscription))],
        ["EnableTopicSend", (Func<ServiceBusManagement, Task>)(m => m.EnableTopicSend(InvalidName))],
        ["DisableTopicSend", (Func<ServiceBusManagement, Task>)(m => m.DisableTopicSend(InvalidName))],
        ["GetTopicSendState", (Func<ServiceBusManagement, Task>)(m => m.GetTopicSendState(InvalidName))],
        ["GetSubscriptionState", (Func<ServiceBusManagement, Task>)(m => m.GetSubscriptionState(Topic, InvalidName))],
        ["IsSubscriptionActive", (Func<ServiceBusManagement, Task>)(m => m.IsSubscriptionActive(InvalidName, Subscription))],
        ["GetSubscription", (Func<ServiceBusManagement, Task>)(m => m.GetSubscription(Topic, InvalidName))],
        ["UpdateForwardTo(forwardTo)", (Func<ServiceBusManagement, Task>)(m => m.UpdateForwardTo(Topic, Subscription, InvalidName))],
        ["UpdateSubscription(subscription)", (Func<ServiceBusManagement, Task>)(m => m.UpdateSubscription(Topic, InvalidName, EntityStatus.Active, null, false))],
        ["UpdateSubscription(forwardTo)", (Func<ServiceBusManagement, Task>)(m => m.UpdateSubscription(Topic, Subscription, EntityStatus.Active, InvalidName, true, null))],
        ["ListSubscriptionsAsync", (Func<ServiceBusManagement, Task>)(m => Collect(m.ListSubscriptionsAsync(InvalidName)))],
        ["ListRulesAsync", (Func<ServiceBusManagement, Task>)(m => Collect(m.ListRulesAsync(Topic, InvalidName)))],
        ["ListSubscriptionRuntimePropertiesAsync", (Func<ServiceBusManagement, Task>)(m => Collect(m.ListSubscriptionRuntimePropertiesAsync(InvalidName)))],
    ];

    [TestMethod]
    [DynamicData(nameof(InvalidNameCalls))]
    public async Task Invalid_name_throws_before_any_client_call(string member, Func<ServiceBusManagement, Task> call)
    {
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => call(_management), member);

        Assert.HasCount(0, _client.Calls, member);
    }

    [TestMethod]
    public async Task UpdateSubscription_does_not_validate_forwardTo_when_not_changing_it()
    {
        await _management.UpdateSubscription(Topic, Subscription, EntityStatus.Active, InvalidName, changeForwardTo: false);

        var written = (SubscriptionProperties)_client.Single(nameof(ServiceBusAdministrationClient.UpdateSubscriptionAsync)).Arguments[0]!;
        Assert.AreEqual(string.Empty, written.ForwardTo);
    }
}
