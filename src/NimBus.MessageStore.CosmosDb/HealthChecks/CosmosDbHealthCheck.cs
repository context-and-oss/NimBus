using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NimBus.HealthChecks;

namespace NimBus.MessageStore.HealthChecks;

/// <summary>
/// Readiness check for the Cosmos DB account. The account round-trip is cached
/// (healthy and unhealthy alike) for <see cref="CosmosDbHealthCheckOptions.CacheDuration"/>
/// (30 seconds by default) so frequent <c>/ready</c> probes don't each pay a
/// <see cref="CosmosClient.ReadAccountAsync"/> call, and a read that runs past
/// <see cref="CosmosDbHealthCheckOptions.Timeout"/> reports Unhealthy. Requires a
/// singleton registration (see <see cref="HealthCheckExtensions.AddCosmosDbHealthCheck(Microsoft.Extensions.DependencyInjection.IHealthChecksBuilder)"/>)
/// — a per-probe instance would defeat the cache.
/// </summary>
public class CosmosDbHealthCheck : IHealthCheck
{
    private readonly CosmosClient _client;
    private readonly CachedHealthProbe _cache;

    /// <summary>Creates the check with the default options and the system clock.</summary>
    /// <param name="client">The Cosmos DB client.</param>
    public CosmosDbHealthCheck(CosmosClient client)
        : this(client, TimeProvider.System)
    {
    }

    /// <summary>Creates the check with the default options.</summary>
    /// <param name="client">The Cosmos DB client.</param>
    /// <param name="timeProvider">The clock for the cache and the timeout.</param>
    public CosmosDbHealthCheck(CosmosClient client, TimeProvider timeProvider)
        : this(client, new CosmosDbHealthCheckOptions(), timeProvider)
    {
    }

    /// <summary>Creates the check with the given options.</summary>
    /// <param name="client">The Cosmos DB client.</param>
    /// <param name="options">The cache duration and the timeout.</param>
    /// <param name="timeProvider">The clock for the cache and the timeout.</param>
    public CosmosDbHealthCheck(CosmosClient client, CosmosDbHealthCheckOptions options, TimeProvider timeProvider)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _cache = new CachedHealthProbe(options.CacheDuration, options.Timeout, timeProvider);
    }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) =>
        _cache.GetAsync(ReadAccountAsync, "Cosmos DB is not accessible.", cancellationToken);

    // ReadAccountAsync takes no cancellation token; the cache stops waiting at the timeout.
    private async Task<HealthCheckResult> ReadAccountAsync(CancellationToken cancellationToken)
    {
        var response = await _client.ReadAccountAsync();
        return HealthCheckResult.Healthy($"Cosmos DB is accessible. Account: {response.Id}");
    }
}
