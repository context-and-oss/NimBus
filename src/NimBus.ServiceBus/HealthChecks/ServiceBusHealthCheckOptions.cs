namespace NimBus.ServiceBus.HealthChecks;

/// <summary>
/// Options for <see cref="ServiceBusHealthCheck"/>: which entity it peeks, how long a result is
/// cached, and how long a probe may take.
/// </summary>
public sealed class ServiceBusHealthCheckOptions
{
    /// <summary>The default cache duration: 30 seconds.</summary>
    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>The default probe timeout: 5 seconds.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The queue or topic the probe peeks. Defaults to the Resolver's topic, which every NimBus
    /// deployment provisions. The app's identity needs the <c>Listen</c> claim on it
    /// (<c>Azure Service Bus Data Receiver</c> or <c>Data Owner</c>).
    /// </summary>
    public string EntityPath { get; set; } = NimBus.Core.Messages.Constants.ResolverId;

    /// <summary>
    /// The subscription to peek when <see cref="EntityPath"/> is a topic, or <c>null</c> when it
    /// is a queue. Defaults to the Resolver's subscription.
    /// </summary>
    public string? SubscriptionName { get; set; } = NimBus.Core.Messages.Constants.ResolverId;

    /// <summary>
    /// How long a probe result, healthy or not, is reused before the broker is probed again.
    /// <see cref="TimeSpan.Zero"/> probes on every check. Defaults to <see cref="DefaultCacheDuration"/>.
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = DefaultCacheDuration;

    /// <summary>
    /// How long a probe may take before the check reports Unhealthy. Keep it below the
    /// orchestrator's probe interval. Defaults to <see cref="DefaultTimeout"/>.
    /// </summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;
}
