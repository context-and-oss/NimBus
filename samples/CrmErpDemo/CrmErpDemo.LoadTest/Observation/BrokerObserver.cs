using Azure.Identity;
using Azure.Messaging.ServiceBus.Administration;
using CrmErpDemo.LoadTest.Targets;

namespace CrmErpDemo.LoadTest.Observation;

/// <summary>Reads every subscription's counts from the broker.</summary>
internal interface IBrokerObserver
{
    /// <summary>Active and dead-letter counts for every subscription of every topic, and scheduled counts per topic.</summary>
    Task<BrokerSnapshot> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Which broker this is, for the report: <c>emulator</c>, or the namespace's tier.</summary>
    Task<string> DescribeAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IBrokerObserver"/> over <see cref="ServiceBusAdministrationClient"/>. The emulator serves
/// the same administration API, so one implementation covers both. The <c>Resolver</c> topic's
/// subscription is the Resolver's lag.
/// </summary>
internal sealed class ServiceBusBrokerObserver(ServiceBusAdministrationClient admin, bool isEmulator) : IBrokerObserver
{
    /// <summary>Creates the observer for a profile: its connection string, or its namespace with Entra sign-in.</summary>
    public static ServiceBusBrokerObserver Create(TargetProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var client = profile.ServiceBusConnectionString is { Length: > 0 } connectionString
            ? new ServiceBusAdministrationClient(connectionString)
            : new ServiceBusAdministrationClient(profile.ServiceBusNamespace, new DefaultAzureCredential());
        return new ServiceBusBrokerObserver(client, profile.IsEmulator);
    }

    /// <inheritdoc />
    public async Task<BrokerSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var scheduled = new Dictionary<string, long>(StringComparer.Ordinal);
        await foreach (var topic in admin.GetTopicsRuntimePropertiesAsync(cancellationToken))
            scheduled[topic.Name] = topic.ScheduledMessageCount;

        var depths = new List<QueueDepth>();
        foreach (var topic in scheduled.Keys.Order(StringComparer.Ordinal))
        {
            await foreach (var subscription in admin.GetSubscriptionsRuntimePropertiesAsync(topic, cancellationToken))
            {
                depths.Add(new QueueDepth(
                    topic,
                    subscription.SubscriptionName,
                    subscription.ActiveMessageCount,
                    subscription.DeadLetterMessageCount));
            }
        }

        return new BrokerSnapshot(depths, scheduled);
    }

    /// <inheritdoc />
    public async Task<string> DescribeAsync(CancellationToken cancellationToken)
    {
        if (isEmulator) return "emulator";
        var properties = await admin.GetNamespacePropertiesAsync(cancellationToken);
        return $"Service Bus {properties.Value.MessagingSku}";
    }
}
