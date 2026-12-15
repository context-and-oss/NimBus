#pragma warning disable CA1707, CA1515, CA2007
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.Resolver.Tests;

/// <summary>
/// The session receiver of the Resolver worker (<c>NimBus.Resolver.Host</c>, the
/// <c>nimbus-resolver</c> tool that local Aspire stacks run) matches the Functions Resolver's
/// host.json: 16 sessions and a 1 s idle timeout. The Resolver sees one session per aggregate (or
/// per event, when the event has no session key), so a slot that waits 30 s on a drained session
/// caps it at a fraction of a message per second.
/// </summary>
[TestClass]
public sealed class ResolverReceiverOptionsTests
{
    [TestMethod]
    public void Defaults_match_the_Functions_Resolver()
    {
        var options = ResolverReceiverOptions.Create(Configuration(new Dictionary<string, string?>()), "Resolver");

        Assert.AreEqual("Resolver", options.TopicName);
        Assert.AreEqual("Resolver", options.SubscriptionName);
        Assert.AreEqual(16, options.MaxConcurrentSessions);
        Assert.AreEqual(TimeSpan.FromSeconds(1), options.SessionIdleTimeout);
    }

    [TestMethod]
    public void Configuration_overrides_sessions_and_idle_timeout()
    {
        var options = ResolverReceiverOptions.Create(
            Configuration(new Dictionary<string, string?>
            {
                ["Resolver:MaxConcurrentSessions"] = "32",
                ["Resolver:SessionIdleTimeout"] = "00:00:00.500",
            }),
            "ResolverB");

        Assert.AreEqual("ResolverB", options.TopicName);
        Assert.AreEqual(32, options.MaxConcurrentSessions);
        Assert.AreEqual(TimeSpan.FromMilliseconds(500), options.SessionIdleTimeout);
    }

    private static IConfiguration Configuration(IDictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
}
