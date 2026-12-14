using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NimBus.Core.Outbox;
using System;

namespace NimBus.Outbox.SqlServer;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the SQL Server transactional outbox with the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">The SQL Server connection string.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusSqlServerOutbox(this IServiceCollection services, string connectionString)
    {
        return services.AddNimBusSqlServerOutbox(options => options.ConnectionString = connectionString);
    }

    /// <summary>
    /// Registers the SQL Server transactional outbox with the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configuration callback for the outbox options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddNimBusSqlServerOutbox(this IServiceCollection services, Action<SqlServerOutboxOptions> configure)
    {
        var options = new SqlServerOutboxOptions();
        configure(options);

        if (string.IsNullOrEmpty(options.ConnectionString))
            throw new ArgumentException("ConnectionString must be specified.", nameof(configure));

        // Validate identifiers eagerly so invalid schema/table options fail at registration time.
        _ = new SqlServerOutbox(options);

        services.TryAddSingleton(sp => new SqlServerOutbox(options, sp.GetService<ILogger<SqlServerOutbox>>()));
        services.TryAddSingleton<IOutbox>(sp => sp.GetRequiredService<SqlServerOutbox>());
        services.TryAddSingleton<IOutboxCleanup>(sp => sp.GetRequiredService<SqlServerOutbox>());
        services.TryAddSingleton<IOutboxMetricsQuery>(sp => sp.GetRequiredService<SqlServerOutbox>());

        return services;
    }
}
