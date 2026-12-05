using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace NimBus.ServiceBus.HealthChecks;

/// <summary>Registers <see cref="ServiceBusHealthCheck"/>.</summary>
public static class ServiceBusHealthCheckExtensions
{
    private static readonly string[] ReadyTags = ["ready"];

    /// <summary>
    /// Adds the <c>servicebus</c> readiness check (tag <c>ready</c>) with the default options: it
    /// peeks the Resolver's subscription, caches the result for 30 seconds and times out after
    /// 5 seconds. The <see cref="ServiceBusClient"/> is resolved from DI.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    public static IHealthChecksBuilder AddServiceBusHealthCheck(this IHealthChecksBuilder builder) =>
        builder.AddServiceBusHealthCheck(_ => { });

    /// <summary>
    /// Adds the <c>servicebus</c> readiness check (tag <c>ready</c>) with the given options.
    /// The <see cref="ServiceBusClient"/> is resolved from DI, and a <see cref="TimeProvider"/>
    /// too when one is registered.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="configure">Sets the entity to peek, the cache duration and the timeout.</param>
    public static IHealthChecksBuilder AddServiceBusHealthCheck(
        this IHealthChecksBuilder builder,
        Action<ServiceBusHealthCheckOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new ServiceBusHealthCheckOptions();
        configure(options);

        // The singleton registration is load-bearing: without it AddCheck<T> activates a fresh
        // instance per probe, so the result cache never hits and every probe opens a new link.
        builder.Services.AddSingleton(sp => new ServiceBusHealthCheck(
            sp.GetRequiredService<ServiceBusClient>(),
            options,
            sp.GetService<TimeProvider>() ?? TimeProvider.System));

        return builder.AddCheck<ServiceBusHealthCheck>(
            "servicebus",
            failureStatus: HealthStatus.Unhealthy,
            tags: ReadyTags);
    }
}
