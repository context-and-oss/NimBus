using Microsoft.Extensions.Configuration;
using NimBus.SDK.Hosting;

namespace CrmErpDemo.Contracts.Hosting;

/// <summary>
/// Optional overrides for a worker host's session receiver, read from the <c>Receiver</c> section
/// (<c>Receiver__MaxConcurrentSessions</c>, <c>Receiver__SessionIdleTimeout</c>,
/// <c>Receiver__PrefetchCount</c>). The load-test switch in the AppHost sets them; a normal demo run
/// sets none, and every value the host chose stays as it was.
/// </summary>
public static class ReceiverSettings
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Receiver";

    /// <summary>
    /// Overwrites each option the section names and leaves the rest. Call it after the host has set
    /// its own values, so those values are the fallback.
    /// </summary>
    public static void Apply(NimBusReceiverOptions options, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(Section);
        options.MaxConcurrentSessions = section.GetValue("MaxConcurrentSessions", options.MaxConcurrentSessions);
        options.SessionIdleTimeout = section.GetValue("SessionIdleTimeout", options.SessionIdleTimeout);
        options.PrefetchCount = section.GetValue("PrefetchCount", options.PrefetchCount);
    }
}
