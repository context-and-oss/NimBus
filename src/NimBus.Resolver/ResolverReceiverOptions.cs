using System;
using Microsoft.Extensions.Configuration;
using NimBus.SDK.Hosting;

namespace NimBus.Resolver;

/// <summary>
/// The session receiver settings of the Resolver worker (<c>NimBus.Resolver.Host</c>). They match
/// the Functions Resolver's host.json, so both hosts have the same capacity.
/// </summary>
internal static class ResolverReceiverOptions
{
    /// <summary>The default for <c>Resolver:MaxConcurrentSessions</c>.</summary>
    internal const int DefaultMaxConcurrentSessions = 16;

    /// <summary>The default for <c>Resolver:SessionIdleTimeout</c>.</summary>
    internal static readonly TimeSpan DefaultSessionIdleTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Builds the receiver options for the Resolver's topic and subscription, both named
    /// <paramref name="resolverId"/>. <c>Resolver:MaxConcurrentSessions</c> and
    /// <c>Resolver:SessionIdleTimeout</c> override the defaults.
    /// </summary>
    /// <remarks>
    /// The idle timeout is short because the Resolver sees one session per aggregate, or per
    /// event when the event has no session key: a slot waits that long on a drained session before
    /// it takes the next one, so it bounds throughput at about
    /// <c>sessions / (handler time + idle timeout)</c>. Sessions stay at 16 because every message
    /// ends in store writes, and the store's budget is the Resolver's real limit.
    /// </remarks>
    internal static NimBusReceiverOptions Create(IConfiguration configuration, string resolverId)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolverId);

        return new NimBusReceiverOptions
        {
            TopicName = resolverId,
            SubscriptionName = resolverId,
            MaxConcurrentSessions = configuration.GetValue("Resolver:MaxConcurrentSessions", DefaultMaxConcurrentSessions),
            SessionIdleTimeout = configuration.GetValue("Resolver:SessionIdleTimeout", DefaultSessionIdleTimeout),
        };
    }
}
