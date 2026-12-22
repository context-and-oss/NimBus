#pragma warning disable CA1707, CA2007
using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

/// <summary>
/// Pins the receiver defaults an adapter gets when it sets nothing. Changing a default changes
/// what a published receiver does without a compile error, which the versioning policy reserves
/// for a major version.
/// </summary>
[TestClass]
public sealed class NimBusReceiverOptionsDefaultsTests
{
    [TestMethod]
    public void A_drained_session_releases_its_slot_after_1_second()
    {
        Assert.AreEqual(
            TimeSpan.FromSeconds(1),
            new NimBusReceiverOptions().SessionIdleTimeout,
            "Most sessions hold one message, and a drained session processes nothing while it holds a slot.");
    }

    [TestMethod]
    public void Concurrency_and_prefetch_keep_their_conservative_defaults()
    {
        var options = new NimBusReceiverOptions();

        Assert.AreEqual(8, options.MaxConcurrentSessions, "Raising it adds load on the handler's downstream systems.");
        Assert.AreEqual(0, options.PrefetchCount, "Prefetch hurts slow handlers, so it stays opt-in.");
    }
}
