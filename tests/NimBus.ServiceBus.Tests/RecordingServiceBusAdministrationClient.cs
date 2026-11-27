#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// In-memory <see cref="ServiceBusAdministrationClient"/> for exercising the real
/// <c>ServiceBusManagement</c>. It records every overridden call with its arguments, returns
/// canned <see cref="ServiceBusModelFactory"/> values, can throw a configured exception, and
/// serves list calls as multi-page <see cref="AsyncPageable{T}"/>. It never touches the network.
/// </summary>
internal sealed class RecordingServiceBusAdministrationClient : ServiceBusAdministrationClient
{
    /// <summary>A recorded call: the client method name and the arguments it received.</summary>
    internal sealed record Call(string Method, params object?[] Arguments);

    private readonly List<Call> _calls = [];

    /// <summary>Every call made to the client, in order.</summary>
    public IReadOnlyList<Call> Calls => _calls;

    /// <summary>When set, every overridden method throws this instead of returning.</summary>
    public Exception? ThrowOnCall { get; set; }

    /// <summary>The subscription <see cref="GetSubscriptionAsync"/> returns.</summary>
    public SubscriptionProperties Subscription { get; set; } = CreateSubscription();

    /// <summary>The topic <see cref="GetTopicAsync"/> returns.</summary>
    public TopicProperties Topic { get; set; } = CreateTopic();

    public IReadOnlyList<IReadOnlyList<TopicProperties>> TopicPages { get; set; } = [];
    public IReadOnlyList<IReadOnlyList<SubscriptionProperties>> SubscriptionPages { get; set; } = [];
    public IReadOnlyList<IReadOnlyList<RuleProperties>> RulePages { get; set; } = [];
    public IReadOnlyList<IReadOnlyList<TopicRuntimeProperties>> TopicRuntimePages { get; set; } = [];
    public IReadOnlyList<IReadOnlyList<SubscriptionRuntimeProperties>> SubscriptionRuntimePages { get; set; } = [];

    /// <summary>The single call recorded for <paramref name="method"/>; fails if there isn't exactly one.</summary>
    public Call Single(string method) => _calls.Single(c => c.Method == method);

    public static SubscriptionProperties CreateSubscription(
        string topic = "topic",
        string subscription = "subscription",
        EntityStatus? status = null,
        string forwardTo = "",
        string userMetadata = "") =>
        ServiceBusModelFactory.SubscriptionProperties(
            topic, subscription,
            lockDuration: TimeSpan.FromSeconds(30),
            requiresSession: true,
            defaultMessageTimeToLive: TimeSpan.FromDays(14),
            autoDeleteOnIdle: TimeSpan.MaxValue,
            deadLetteringOnMessageExpiration: false,
            maxDeliveryCount: 10,
            enableBatchedOperations: true,
            status: status ?? EntityStatus.Active,
            forwardTo: forwardTo,
            forwardDeadLetteredMessagesTo: string.Empty,
            userMetadata: userMetadata);

    public static TopicProperties CreateTopic(string name = "topic", EntityStatus? status = null) =>
        ServiceBusModelFactory.TopicProperties(
            name,
            maxSizeInMegabytes: 1024,
            requiresDuplicateDetection: true,
            defaultMessageTimeToLive: TimeSpan.FromDays(14),
            autoDeleteOnIdle: TimeSpan.MaxValue,
            duplicateDetectionHistoryTimeWindow: TimeSpan.FromMinutes(10),
            enableBatchedOperations: true,
            status: status ?? EntityStatus.Active,
            enablePartitioning: false);

    public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(
        CreateSubscriptionOptions options, CancellationToken cancellationToken = default)
    {
        Record(nameof(CreateSubscriptionAsync), options);
        return Task.FromResult(Response.FromValue(Subscription, StubResponse.Instance));
    }

    public override Task<Response> DeleteSubscriptionAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        Record(nameof(DeleteSubscriptionAsync), topicName, subscriptionName);
        return Task.FromResult<Response>(StubResponse.Instance);
    }

    public override Task<Response> DeleteTopicAsync(string name, CancellationToken cancellationToken = default)
    {
        Record(nameof(DeleteTopicAsync), name);
        return Task.FromResult<Response>(StubResponse.Instance);
    }

    public override Task<Response<RuleProperties>> CreateRuleAsync(
        string topicName, string subscriptionName, CreateRuleOptions options, CancellationToken cancellationToken = default)
    {
        Record(nameof(CreateRuleAsync), topicName, subscriptionName, options);
        var rule = ServiceBusModelFactory.RuleProperties(options.Name, options.Filter, options.Action);
        return Task.FromResult(Response.FromValue(rule, StubResponse.Instance));
    }

    public override Task<Response> DeleteRuleAsync(
        string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default)
    {
        Record(nameof(DeleteRuleAsync), topicName, subscriptionName, ruleName);
        return Task.FromResult<Response>(StubResponse.Instance);
    }

    public override Task<Response<SubscriptionProperties>> GetSubscriptionAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        Record(nameof(GetSubscriptionAsync), topicName, subscriptionName);
        return Task.FromResult(Response.FromValue(Subscription, StubResponse.Instance));
    }

    public override Task<Response<SubscriptionProperties>> UpdateSubscriptionAsync(
        SubscriptionProperties subscription, CancellationToken cancellationToken = default)
    {
        Record(nameof(UpdateSubscriptionAsync), subscription);
        return Task.FromResult(Response.FromValue(subscription, StubResponse.Instance));
    }

    public override Task<Response<TopicProperties>> GetTopicAsync(string name, CancellationToken cancellationToken = default)
    {
        Record(nameof(GetTopicAsync), name);
        return Task.FromResult(Response.FromValue(Topic, StubResponse.Instance));
    }

    public override Task<Response<TopicProperties>> UpdateTopicAsync(
        TopicProperties topic, CancellationToken cancellationToken = default)
    {
        Record(nameof(UpdateTopicAsync), topic);
        return Task.FromResult(Response.FromValue(topic, StubResponse.Instance));
    }

    public override AsyncPageable<TopicProperties> GetTopicsAsync(CancellationToken cancellationToken = default)
    {
        Record(nameof(GetTopicsAsync));
        return ToPageable(TopicPages);
    }

    public override AsyncPageable<SubscriptionProperties> GetSubscriptionsAsync(
        string topicName, CancellationToken cancellationToken = default)
    {
        Record(nameof(GetSubscriptionsAsync), topicName);
        return ToPageable(SubscriptionPages);
    }

    public override AsyncPageable<RuleProperties> GetRulesAsync(
        string topicName, string subscriptionName, CancellationToken cancellationToken = default)
    {
        Record(nameof(GetRulesAsync), topicName, subscriptionName);
        return ToPageable(RulePages);
    }

    public override AsyncPageable<TopicRuntimeProperties> GetTopicsRuntimePropertiesAsync(
        CancellationToken cancellationToken = default)
    {
        Record(nameof(GetTopicsRuntimePropertiesAsync));
        return ToPageable(TopicRuntimePages);
    }

    public override AsyncPageable<SubscriptionRuntimeProperties> GetSubscriptionsRuntimePropertiesAsync(
        string topicName, CancellationToken cancellationToken = default)
    {
        Record(nameof(GetSubscriptionsRuntimePropertiesAsync), topicName);
        return ToPageable(SubscriptionRuntimePages);
    }

    private void Record(string method, params object?[] arguments)
    {
        _calls.Add(new Call(method, arguments));
        if (ThrowOnCall is not null)
        {
            throw ThrowOnCall;
        }
    }

    private static AsyncPageable<T> ToPageable<T>(IReadOnlyList<IReadOnlyList<T>> pages) where T : notnull =>
        AsyncPageable<T>.FromPages(pages.Select((values, index) =>
            Page<T>.FromValues(values, index < pages.Count - 1 ? $"page-{index + 1}" : null, StubResponse.Instance)));

    /// <summary>A minimal 200 response; the management code never inspects it.</summary>
    private sealed class StubResponse : Response
    {
        public static readonly StubResponse Instance = new();

        public override int Status => 200;
        public override string ReasonPhrase => "OK";
        public override System.IO.Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }
}
