using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NimBus.HealthChecks;

namespace NimBus.ServiceBus.HealthChecks;

/// <summary>
/// Readiness check for the Service Bus namespace. It peeks one message on an entity the app can
/// read (the Resolver's subscription by default), so a broker outage, a DNS or network failure,
/// revoked access or a missing entity reports Unhealthy.
/// </summary>
/// <remarks>
/// <para>Peek needs only the <c>Listen</c> claim, which the apps' data-plane role already grants,
/// and it locks, settles and changes nothing. An empty entity is healthy.</para>
/// <para>The result is cached for <see cref="ServiceBusHealthCheckOptions.CacheDuration"/> and a
/// probe is bounded by <see cref="ServiceBusHealthCheckOptions.Timeout"/>. The receiver is created
/// once and reused. Both need a singleton registration, which
/// <see cref="ServiceBusHealthCheckExtensions.AddServiceBusHealthCheck(Microsoft.Extensions.DependencyInjection.IHealthChecksBuilder)"/>
/// provides.</para>
/// </remarks>
public class ServiceBusHealthCheck : IHealthCheck, IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly string _entityPath;
    private readonly string? _subscriptionName;
    private readonly CachedHealthProbe _probe;
    private ServiceBusReceiver? _receiver;

    /// <summary>
    /// Creates a check that peeks the Resolver's subscription with the default cache duration and
    /// timeout (see <see cref="ServiceBusHealthCheckOptions"/>).
    /// </summary>
    /// <param name="client">The app's Service Bus client.</param>
    public ServiceBusHealthCheck(ServiceBusClient client)
        : this(client, new ServiceBusHealthCheckOptions(), TimeProvider.System)
    {
    }

    /// <summary>Creates a check with the given options.</summary>
    /// <param name="client">The app's Service Bus client.</param>
    /// <param name="options">The entity to peek, the cache duration and the timeout.</param>
    /// <param name="timeProvider">The clock for the cache and the timeout.</param>
    public ServiceBusHealthCheck(ServiceBusClient client, ServiceBusHealthCheckOptions options, TimeProvider timeProvider)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (string.IsNullOrWhiteSpace(options.EntityPath))
        {
            throw new ArgumentException("The health check needs an entity to peek.", nameof(options));
        }

        _entityPath = options.EntityPath;
        _subscriptionName = string.IsNullOrWhiteSpace(options.SubscriptionName) ? null : options.SubscriptionName;
        _probe = new CachedHealthProbe(options.CacheDuration, options.Timeout, timeProvider);
    }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (_client.IsClosed)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("Service Bus client is closed."));
        }

        return _probe.GetAsync(
            PeekAsync,
            $"Service Bus namespace {_client.FullyQualifiedNamespace} is not reachable through {EntityDescription}.",
            cancellationToken);
    }

    /// <summary>Closes the receiver the probe reuses.</summary>
    public async ValueTask DisposeAsync()
    {
        var receiver = Interlocked.Exchange(ref _receiver, null);
        if (receiver is not null)
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }

    private string EntityDescription => _subscriptionName is null
        ? _entityPath
        : $"{_entityPath}/subscriptions/{_subscriptionName}";

    // Runs inside the probe's single-flight lock, so the receiver is created at most once.
    private async Task<HealthCheckResult> PeekAsync(CancellationToken cancellationToken)
    {
        var receiver = _receiver;
        if (receiver is null || receiver.IsClosed)
        {
            receiver = _subscriptionName is null
                ? _client.CreateReceiver(_entityPath)
                : _client.CreateReceiver(_entityPath, _subscriptionName);
            _receiver = receiver;
        }

        await receiver.PeekMessageAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return HealthCheckResult.Healthy(
            $"Service Bus is reachable. FQNS: {_client.FullyQualifiedNamespace}, peeked {EntityDescription}.");
    }
}
