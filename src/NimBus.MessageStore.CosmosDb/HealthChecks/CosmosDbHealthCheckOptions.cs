namespace NimBus.MessageStore.HealthChecks;

/// <summary>Options for <see cref="CosmosDbHealthCheck"/>.</summary>
public sealed class CosmosDbHealthCheckOptions
{
    /// <summary>The default cache duration: 30 seconds.</summary>
    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>The default probe timeout: 5 seconds.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long an account read result, healthy or not, is reused before the account is read
    /// again. <see cref="TimeSpan.Zero"/> reads on every check. Defaults to <see cref="DefaultCacheDuration"/>.
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = DefaultCacheDuration;

    /// <summary>
    /// How long the account read may take before the check reports Unhealthy. Keep it below the
    /// orchestrator's probe interval. Defaults to <see cref="DefaultTimeout"/>.
    /// </summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;
}
