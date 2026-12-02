#pragma warning disable CA1707, CA2007
using System.Diagnostics.CodeAnalysis;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.ServiceBus.HealthChecks;

namespace NimBus.ServiceBus.Tests;

/// <summary>
/// The readiness check must reach the broker: checking only <c>ServiceBusClient.IsClosed</c> kept
/// <c>/ready</c> Healthy through an outage, a DNS failure or revoked access. It peeks one message
/// on an entity the app can read, caches the result and bounds the probe with a timeout.
/// </summary>
[TestClass]
public sealed class ServiceBusHealthCheckTests
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task Healthy_when_the_peek_succeeds_on_an_empty_entity()
    {
        var client = new PeekingServiceBusClient();
        var check = CreateCheck(client, new FakeTimeProvider());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Healthy, result.Status);
        Assert.AreEqual(1, client.Receiver.Peeks);
        Assert.AreEqual("Resolver/Resolver", client.ReceiverEntity, "The default probe peeks the Resolver's subscription.");
    }

    [TestMethod]
    public async Task Healthy_when_the_peek_returns_a_message()
    {
        var client = new PeekingServiceBusClient();
        client.Receiver.Peeked = ServiceBusModelFactory.ServiceBusReceivedMessage(messageId: "m-1");
        var check = CreateCheck(client, new FakeTimeProvider());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Healthy, result.Status);
    }

    [TestMethod]
    public async Task Unhealthy_when_the_peek_fails()
    {
        var client = new PeekingServiceBusClient();
        client.Receiver.Failure = new ServiceBusException("unauthorized", ServiceBusFailureReason.ServiceCommunicationProblem);
        var check = CreateCheck(client, new FakeTimeProvider());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Unhealthy, result.Status);
        Assert.AreSame(client.Receiver.Failure, result.Exception);
        StringAssert.Contains(result.Description, "Resolver/subscriptions/Resolver", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Unhealthy_without_a_probe_when_the_client_is_closed()
    {
        var client = new PeekingServiceBusClient { Closed = true };
        var check = CreateCheck(client, new FakeTimeProvider());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Unhealthy, result.Status);
        Assert.AreEqual(0, client.Receiver.Peeks);
    }

    [TestMethod]
    public async Task Unhealthy_when_the_peek_does_not_respond_within_the_timeout()
    {
        var time = new FakeTimeProvider();
        var client = new PeekingServiceBusClient();
        client.Receiver.Hang = true;
        var check = CreateCheck(client, time);

        var pending = check.CheckHealthAsync(new HealthCheckContext());
        Assert.IsFalse(pending.IsCompleted);
        time.Advance(Timeout);
        var result = await pending;

        Assert.AreEqual(HealthStatus.Unhealthy, result.Status);
        StringAssert.Contains(result.Description, "did not respond within 5 s", StringComparison.Ordinal);
        Assert.IsTrue(client.Receiver.LastToken.IsCancellationRequested, "The peek is cancelled at the timeout.");
    }

    [TestMethod]
    public async Task Result_is_cached_within_the_cache_duration_and_refreshed_after_it()
    {
        var time = new FakeTimeProvider();
        var client = new PeekingServiceBusClient();
        var check = CreateCheck(client, time);

        await check.CheckHealthAsync(new HealthCheckContext());
        time.Advance(CacheDuration - TimeSpan.FromSeconds(1));
        await check.CheckHealthAsync(new HealthCheckContext());
        Assert.AreEqual(1, client.Receiver.Peeks, "A check inside the cache duration reuses the result.");

        time.Advance(TimeSpan.FromSeconds(1));
        await check.CheckHealthAsync(new HealthCheckContext());
        Assert.AreEqual(2, client.Receiver.Peeks, "A check after the cache duration probes again.");
        Assert.AreEqual(1, client.ReceiversCreated, "The receiver is created once and reused.");
    }

    [TestMethod]
    public async Task Unhealthy_result_is_cached_and_recovers_after_the_cache_duration()
    {
        var time = new FakeTimeProvider();
        var client = new PeekingServiceBusClient();
        client.Receiver.Failure = new InvalidOperationException("broker unreachable");
        var check = CreateCheck(client, time);

        var first = await check.CheckHealthAsync(new HealthCheckContext());
        client.Receiver.Failure = null;
        var second = await check.CheckHealthAsync(new HealthCheckContext());
        time.Advance(CacheDuration);
        var third = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Unhealthy, first.Status);
        Assert.AreEqual(HealthStatus.Unhealthy, second.Status, "An unhealthy result is cached too.");
        Assert.AreEqual(HealthStatus.Healthy, third.Status);
        Assert.AreEqual(2, client.Receiver.Peeks);
    }

    [TestMethod]
    public async Task Caller_cancellation_is_rethrown_and_not_cached()
    {
        var time = new FakeTimeProvider();
        var client = new PeekingServiceBusClient();
        client.Receiver.Hang = true;
        var check = CreateCheck(client, time);
        using var cts = new CancellationTokenSource();

        var pending = check.CheckHealthAsync(new HealthCheckContext(), cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);

        client.Receiver.Hang = false;
        var result = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.AreEqual(HealthStatus.Healthy, result.Status);
        Assert.AreEqual(2, client.Receiver.Peeks);
    }

    [TestMethod]
    public async Task Options_choose_a_queue_to_peek()
    {
        var client = new PeekingServiceBusClient();
        var check = new ServiceBusHealthCheck(
            client,
            new ServiceBusHealthCheckOptions { EntityPath = "orders", SubscriptionName = null },
            new FakeTimeProvider());

        await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual("orders", client.ReceiverEntity);
    }

    [TestMethod]
    public async Task Legacy_constructor_still_probes_the_broker()
    {
        var client = new PeekingServiceBusClient();
        var check = new ServiceBusHealthCheck(client);

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.AreEqual(HealthStatus.Healthy, result.Status);
        Assert.AreEqual(1, client.Receiver.Peeks);
    }

    [TestMethod]
    public async Task Extension_registers_a_singleton_check_with_the_configured_options()
    {
        var client = new PeekingServiceBusClient();
        var time = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<ServiceBusClient>(client);
        services.AddSingleton<TimeProvider>(time);
        services.AddHealthChecks().AddServiceBusHealthCheck(o => o.CacheDuration = TimeSpan.FromMinutes(2));
        await using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<ServiceBusHealthCheck>();
        var second = provider.GetRequiredService<ServiceBusHealthCheck>();
        await first.CheckHealthAsync(new HealthCheckContext());
        time.Advance(TimeSpan.FromSeconds(90));
        await second.CheckHealthAsync(new HealthCheckContext());

        Assert.AreSame(first, second);
        Assert.AreEqual(1, client.Receiver.Peeks, "The configured two-minute cache applies.");
        var registration = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Single();
        Assert.AreEqual("servicebus", registration.Name);
        Assert.Contains("ready", registration.Tags);
    }

    [TestMethod]
    public async Task Parameterless_extension_keeps_its_registration()
    {
        var client = new PeekingServiceBusClient();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ServiceBusClient>(client);
        services.AddHealthChecks().AddServiceBusHealthCheck();
        await using var provider = services.BuildServiceProvider();

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.AreEqual(HealthStatus.Healthy, report.Entries["servicebus"].Status);
        Assert.AreEqual(1, client.Receiver.Peeks);
    }

    private static ServiceBusHealthCheck CreateCheck(ServiceBusClient client, TimeProvider time) =>
        new(client, new ServiceBusHealthCheckOptions { CacheDuration = CacheDuration, Timeout = Timeout }, time);

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class PeekingServiceBusClient : ServiceBusClient
    {
        public PeekingReceiver Receiver { get; } = new();

        public bool Closed { get; set; }

        public string? ReceiverEntity { get; private set; }

        public int ReceiversCreated { get; private set; }

        public override bool IsClosed => Closed;

        public override string FullyQualifiedNamespace => "test.servicebus.windows.net";

        public override ServiceBusReceiver CreateReceiver(string queueName)
        {
            ReceiverEntity = queueName;
            ReceiversCreated++;
            return Receiver;
        }

        public override ServiceBusReceiver CreateReceiver(string topicName, string subscriptionName)
        {
            ReceiverEntity = $"{topicName}/{subscriptionName}";
            ReceiversCreated++;
            return Receiver;
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose", Justification = "Test double avoids disposing uninitialized SDK internals.")]
    private sealed class PeekingReceiver : ServiceBusReceiver
    {
        public int Peeks { get; private set; }

        public Exception? Failure { get; set; }

        public bool Hang { get; set; }

        public ServiceBusReceivedMessage? Peeked { get; set; }

        public CancellationToken LastToken { get; private set; }

        public override bool IsClosed => false;

        public override async Task<ServiceBusReceivedMessage?> PeekMessageAsync(long? fromSequenceNumber = null, CancellationToken cancellationToken = default)
        {
            Peeks++;
            LastToken = cancellationToken;
            if (Hang)
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Failure is not null)
            {
                throw Failure;
            }

            return Peeked;
        }

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
