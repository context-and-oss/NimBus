#pragma warning disable CA1707, CA2007
using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

/// <summary>
/// Pins the receiver defaults an adapter gets when it sets nothing. An event without a session key
/// gets a session of its own, so most sessions hold one message, and the processor keeps a drained
/// session's slot for <see cref="NimBusReceiverOptions.SessionIdleTimeout"/> before it takes the
/// next one. At the old 30 s that capped a receiver at about
/// <c>MaxConcurrentSessions / 30 s</c>: 8 slots, roughly 0.3 messages per second.
/// </summary>
[TestClass]
public sealed class NimBusReceiverOptionsDefaultsTests
{
    [TestMethod]
    public void A_drained_session_releases_its_slot_after_one_second()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(1), new NimBusReceiverOptions().SessionIdleTimeout);
    }

    [TestMethod]
    public void Concurrency_and_prefetch_keep_their_conservative_defaults()
    {
        var options = new NimBusReceiverOptions();

        Assert.AreEqual(8, options.MaxConcurrentSessions, "Raising it adds load on the handler's downstream systems.");
        Assert.AreEqual(0, options.PrefetchCount, "Prefetch hurts slow handlers, so it stays opt-in.");
    }
}
