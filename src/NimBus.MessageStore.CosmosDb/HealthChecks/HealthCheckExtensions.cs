using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace NimBus.MessageStore.HealthChecks;

/// <summary>Registers <see cref="CosmosDbHealthCheck"/>.</summary>
public static class HealthCheckExtensions
{
    private static readonly string[] ReadyTags = ["ready"];

    /// <summary>
    /// Adds the <c>cosmosdb</c> readiness check (tag <c>ready</c>) with the default options: the
    /// account read is cached for 30 seconds and times out after 5 seconds.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    public static IHealthChecksBuilder AddCosmosDbHealthCheck(this IHealthChecksBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The singleton registration is load-bearing: without it AddCheck<T>
        // activates a fresh instance per probe and the result cache never hits.
        builder.Services.AddSingleton<CosmosDbHealthCheck>();
        return builder.AddCheck<CosmosDbHealthCheck>(
            "cosmosdb",
            failureStatus: HealthStatus.Unhealthy,
            tags: ReadyTags);
    }

    /// <summary>
    /// Adds the <c>cosmosdb</c> readiness check (tag <c>ready</c>) with the given cache duration
    /// and timeout. The <see cref="CosmosClient"/> is resolved from DI, and a
    /// <see cref="TimeProvider"/> too when one is registered.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="configure">Sets the cache duration and the timeout.</param>
    public static IHealthChecksBuilder AddCosmosDbHealthCheck(
        this IHealthChecksBuilder builder,
        Action<CosmosDbHealthCheckOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new CosmosDbHealthCheckOptions();
        configure(options);

        builder.Services.AddSingleton(sp => new CosmosDbHealthCheck(
            sp.GetRequiredService<CosmosClient>(),
            options,
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        return builder.AddCheck<CosmosDbHealthCheck>(
            "cosmosdb",
            failureStatus: HealthStatus.Unhealthy,
            tags: ReadyTags);
    }
}
