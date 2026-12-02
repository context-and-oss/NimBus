using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NimBus.HealthChecks;

namespace NimBus.MessageStore.SqlServer;

/// <summary>
/// Health check that verifies SQL Server connectivity and the presence of the
/// schema's journal table (which proves DbUp ran). Mirrors the Cosmos provider's
/// CosmosDbHealthCheck contract so the WebApp's /ready endpoint behaves identically
/// regardless of provider.
/// </summary>
/// <remarks>
/// The result, healthy or not, is cached for
/// <see cref="SqlServerMessageStoreOptions.HealthCheckCacheDuration"/>, so frequent
/// <c>/health</c> and <c>/ready</c> hits don't each open a connection, and one check is bounded by
/// <see cref="SqlServerMessageStoreOptions.HealthCheckTimeout"/>. The cache needs a singleton
/// registration, which <c>AddSqlServerMessageStore</c> provides.
/// </remarks>
public sealed class SqlServerMessageStoreHealthCheck : IHealthCheck
{
    private const string FailureDescription = "SQL Server message store unreachable.";

    private readonly SqlServerMessageStoreOptions _options;
    private readonly CachedHealthProbe _cache;
    private readonly Func<CancellationToken, Task<HealthCheckResult>> _probe;

    /// <summary>Creates the check with the system clock.</summary>
    /// <param name="options">The store options: connection, schema, cache duration and timeout.</param>
    public SqlServerMessageStoreHealthCheck(IOptions<SqlServerMessageStoreOptions> options)
        : this(options, TimeProvider.System)
    {
    }

    /// <summary>Creates the check with the given clock for the cache and the timeout.</summary>
    /// <param name="options">The store options: connection, schema, cache duration and timeout.</param>
    /// <param name="timeProvider">The clock for the cache and the timeout.</param>
    public SqlServerMessageStoreHealthCheck(IOptions<SqlServerMessageStoreOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _cache = new CachedHealthProbe(_options.HealthCheckCacheDuration, _options.HealthCheckTimeout, timeProvider);
        _probe = ProbeAsync;
    }

    // Test seam: the same cache and timeout around a probe that doesn't need a server.
    internal SqlServerMessageStoreHealthCheck(
        SqlServerMessageStoreOptions options,
        TimeProvider timeProvider,
        Func<CancellationToken, Task<HealthCheckResult>> probe)
    {
        _options = options;
        _cache = new CachedHealthProbe(options.HealthCheckCacheDuration, options.HealthCheckTimeout, timeProvider);
        _probe = probe;
    }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        _cache.GetAsync(_probe, FailureDescription, cancellationToken);

    private async Task<HealthCheckResult> ProbeAsync(CancellationToken cancellationToken)
    {
        await using var conn = new SqlConnection(_options.ConnectionString);
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"SELECT CASE WHEN OBJECT_ID('[{_options.Schema}].[DbUpJournal]', 'U') IS NOT NULL THEN 1 ELSE 0 END";
        var present = (int?)await cmd.ExecuteScalarAsync(cancellationToken);
        return present == 1
            ? HealthCheckResult.Healthy("SQL Server message store is reachable and schema is present.")
            : HealthCheckResult.Degraded($"Connected but schema '{_options.Schema}' is not provisioned. Run DbUp.");
    }
}
