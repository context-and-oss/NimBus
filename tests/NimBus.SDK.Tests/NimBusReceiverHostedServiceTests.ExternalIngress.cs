#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.CloudEvents;
using NimBus.SDK.Extensions;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

/// <summary>
/// The receiver side of <see cref="ExternalIngressOptions"/>: a refused message is dead-lettered
/// without reaching the subscriber pipeline, and a receiver on a topic other than the endpoint's
/// own says so when it has no allow-list.
/// </summary>
public partial class NimBusReceiverHostedServiceTests
{
    [TestMethod]
    public async Task ExternalIngress_RefusedMessage_IsDeadLettered_AndNeverReachesThePipeline()
    {
        var adapter = new RecordingServiceBusAdapter();
        var service = IngressReceiver(adapter, new CloudEventReadOptions());
        var sessionReceiver = new RecordingSessionReceiver();

        // What the review described: a partner allowed to send leads names another handler's event.
        await service.OnMessageAsync(ExternalIngressGuardTests.Args(
            ExternalIngressGuardTests.PartnerCloudEvent(type: "x.ErpCustomerDeleted"),
            sessionReceiver));

        Assert.AreEqual(0, adapter.HandledMessages, "A refused message must not reach the subscriber pipeline");
        Assert.AreEqual(1, sessionReceiver.DeadLetters.Count);
        Assert.AreEqual("ExternalIngressRejected", sessionReceiver.DeadLetters[0].Reason);
        StringAssert.Contains(sessionReceiver.DeadLetters[0].Description, "PartnerInbound/CrmEndpoint", StringComparison.Ordinal);
        StringAssert.Contains(sessionReceiver.DeadLetters[0].Description, "'ErpCustomerDeleted' is not accepted", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ExternalIngress_ForgedManagerCommand_IsDeadLettered()
    {
        var adapter = new RecordingServiceBusAdapter();
        var service = IngressReceiver(adapter, new CloudEventReadOptions());
        var sessionReceiver = new RecordingSessionReceiver();
        var forged = ExternalIngressGuardTests.NativeEvent();
        forged["MessageType"] = "SkipRequest";
        forged["From"] = "Manager";

        await service.OnMessageAsync(ExternalIngressGuardTests.Args(forged, sessionReceiver));

        Assert.AreEqual(0, adapter.HandledMessages);
        Assert.AreEqual(1, sessionReceiver.DeadLetters.Count);
    }

    [TestMethod]
    public async Task ExternalIngress_AllowedEvent_IsHandedToThePipeline()
    {
        var adapter = new RecordingServiceBusAdapter();
        var service = IngressReceiver(adapter, new CloudEventReadOptions());
        var sessionReceiver = new RecordingSessionReceiver();

        await service.OnMessageAsync(ExternalIngressGuardTests.Args(
            ExternalIngressGuardTests.PartnerCloudEvent(),
            sessionReceiver));

        Assert.AreEqual(1, adapter.HandledMessages);
        Assert.AreEqual(0, sessionReceiver.DeadLetters.Count);
    }

    [TestMethod]
    public async Task WithoutExternalIngress_EveryMessageIsHandedToThePipeline()
    {
        // The endpoint's own subscription: unchanged, including Manager commands.
        var adapter = new RecordingServiceBusAdapter();
        var service = new NimBusReceiverHostedService(
            new RecordingServiceBusClient(),
            adapter,
            new NimBusReceiverOptions { TopicName = "CrmEndpoint", SubscriptionName = "CrmEndpoint" },
            NullLogger<NimBusReceiverHostedService>.Instance);
        var command = ExternalIngressGuardTests.NativeEvent();
        command["MessageType"] = "SkipRequest";
        command["From"] = "Manager";

        await service.OnMessageAsync(ExternalIngressGuardTests.Args(command, new RecordingSessionReceiver()));

        Assert.AreEqual(1, adapter.HandledMessages);
    }

    [TestMethod]
    public async Task AddNimBusReceiver_GivesTheGuardTheSubscribersCloudEventsOptions()
    {
        // The guard must read a CloudEvent the way the subscriber pipeline will; a guard without
        // the subscriber's options would refuse every CloudEvent.
        var subscriber = new RecordingSubscriberClient();
        using var provider = IngressProvider(subscriber, options => options.UseCloudEvents(_ => { }));
        var receiver = provider.GetServices<IHostedService>().OfType<NimBusReceiverHostedService>().Single();
        var sessionReceiver = new RecordingSessionReceiver();

        await receiver.OnMessageAsync(ExternalIngressGuardTests.Args(
            ExternalIngressGuardTests.PartnerCloudEvent(),
            sessionReceiver));
        await receiver.OnMessageAsync(ExternalIngressGuardTests.Args(
            ExternalIngressGuardTests.PartnerCloudEvent(type: "x.ErpCustomerDeleted"),
            sessionReceiver));

        Assert.AreEqual(1, subscriber.HandledMessages);
        Assert.AreEqual(1, sessionReceiver.DeadLetters.Count);
    }

    [TestMethod]
    public async Task AddNimBusReceiver_WithoutCloudEventsOnTheSubscriber_RefusesCloudEvents()
    {
        var subscriber = new RecordingSubscriberClient();
        using var provider = IngressProvider(subscriber, _ => { });
        var receiver = provider.GetServices<IHostedService>().OfType<NimBusReceiverHostedService>().Single();
        var sessionReceiver = new RecordingSessionReceiver();

        await receiver.OnMessageAsync(ExternalIngressGuardTests.Args(
            ExternalIngressGuardTests.PartnerCloudEvent(),
            sessionReceiver));

        Assert.AreEqual(0, subscriber.HandledMessages);
        Assert.AreEqual(1, sessionReceiver.DeadLetters.Count);
    }

    [TestMethod]
    public void AddNimBusReceiver_WithAnEmptyAllowList_Throws()
    {
        var services = new ServiceCollection();

        var exception = Assert.ThrowsExactly<ArgumentException>(() => services.AddNimBusReceiver(opts =>
        {
            opts.TopicName = "PartnerInbound";
            opts.SubscriptionName = "CrmEndpoint";
            opts.ExternalIngress = new ExternalIngressOptions();
        }));

        StringAssert.Contains(exception.Message, "AllowedEventTypes", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Start_WarnsAboutAReceiverOnAnotherTopicWithoutAnAllowList()
    {
        var logger = new MessageRecordingLogger();
        var service = new NimBusReceiverHostedService(
            new RecordingServiceBusClient(),
            new RecordingServiceBusAdapter(),
            new NimBusReceiverOptions { TopicName = "PartnerInbound", SubscriptionName = "CrmEndpoint" },
            logger,
            circuitBreaker: null,
            cloudEventReadOptions: null,
            subscriberEndpoint: "CrmEndpoint");

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        var warning = logger.Warnings.Single(message => message.Contains("ExternalIngress", StringComparison.Ordinal));
        StringAssert.Contains(warning, "PartnerInbound/CrmEndpoint", StringComparison.Ordinal);
        StringAssert.Contains(warning, "endpoint CrmEndpoint", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("CrmEndpoint", false, DisplayName = "the endpoint's own topic")]
    [DataRow("crmendpoint", false, DisplayName = "the endpoint's own topic in another case")]
    [DataRow("PartnerInbound", true, DisplayName = "another topic with an allow-list")]
    public async Task Start_DoesNotWarn_ForTheEndpointsOwnTopic_OrAGuardedTopic(string topicName, bool guarded)
    {
        var logger = new MessageRecordingLogger();
        var service = new NimBusReceiverHostedService(
            new RecordingServiceBusClient(),
            new RecordingServiceBusAdapter(),
            new NimBusReceiverOptions
            {
                TopicName = topicName,
                SubscriptionName = "CrmEndpoint",
                ExternalIngress = guarded ? new ExternalIngressOptions().Allow("PartnerLeadSubmitted") : null,
            },
            logger,
            circuitBreaker: null,
            cloudEventReadOptions: null,
            subscriberEndpoint: "CrmEndpoint");

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        Assert.IsFalse(
            logger.Warnings.Any(message => message.Contains("ExternalIngress", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, logger.Warnings));
    }

    private static NimBusReceiverHostedService IngressReceiver(
        RecordingServiceBusAdapter adapter,
        CloudEventReadOptions? cloudEvents) =>
        new(
            new RecordingServiceBusClient(),
            adapter,
            new NimBusReceiverOptions
            {
                TopicName = "PartnerInbound",
                SubscriptionName = "CrmEndpoint",
                ExternalIngress = new ExternalIngressOptions().Allow("PartnerLeadSubmitted"),
            },
            NullLogger<NimBusReceiverHostedService>.Instance,
            circuitBreaker: null,
            cloudEvents,
            subscriberEndpoint: "CrmEndpoint");

    private static ServiceProvider IngressProvider(
        RecordingSubscriberClient subscriber,
        Action<NimBusSubscriberOptions> configureSubscriber)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ServiceBusClient>(new RecordingServiceBusClient());
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        // Registered first, so the subscriber factory's TryAdd keeps it: the test observes what
        // the receiver hands on without composing the real pipeline.
        services.AddSingleton<ISubscriberClient>(subscriber);
        services.AddNimBusSubscriber(
            options =>
            {
                options.Endpoint = "CrmEndpoint";
                configureSubscriber(options);
            },
            _ => { });
        services.AddNimBusReceiver(opts =>
        {
            opts.TopicName = "PartnerInbound";
            opts.SubscriptionName = "CrmEndpoint";
            opts.ExternalIngress = new ExternalIngressOptions().Allow("PartnerLeadSubmitted");
        });

        return services.BuildServiceProvider();
    }

    private sealed class RecordingSessionReceiver : ServiceBusSessionReceiver
    {
        public List<(string Reason, string Description)> DeadLetters { get; } = new();

        public override Task DeadLetterMessageAsync(
            ServiceBusReceivedMessage message,
            string deadLetterReason,
            string? deadLetterErrorDescription = null,
            CancellationToken cancellationToken = default)
        {
            DeadLetters.Add((deadLetterReason, deadLetterErrorDescription ?? string.Empty));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSubscriberClient : ISubscriberClient
    {
        private int _handledMessages;

        public int HandledMessages => Volatile.Read(ref _handledMessages);

        public void RegisterHandler<TEvent>(Func<NimBus.SDK.EventHandlers.IEventHandler<TEvent>> eventHandlerFactory)
            where TEvent : NimBus.Core.Events.IEvent
        {
        }

        [Obsolete("Mirrors the obsolete interface member.")]
        public Task Handle(ServiceBusReceivedMessage message, Microsoft.Azure.Functions.Worker.ServiceBusSessionMessageActions sessionActions, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task Handle(ServiceBusReceivedMessage message, Microsoft.Azure.Functions.Worker.ServiceBusMessageActions messageActions, Microsoft.Azure.Functions.Worker.ServiceBusSessionMessageActions sessionActions, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task Handle(ServiceBusReceivedMessage message, ServiceBusSessionReceiver sessionReceiver, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task Handle(ProcessSessionMessageEventArgs args, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _handledMessages);
            return Task.CompletedTask;
        }
    }

    private sealed class MessageRecordingLogger : ILogger<NimBusReceiverHostedService>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _warnings = new();

        public IReadOnlyCollection<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                _warnings.Enqueue(formatter(state, exception));
        }
    }
}
