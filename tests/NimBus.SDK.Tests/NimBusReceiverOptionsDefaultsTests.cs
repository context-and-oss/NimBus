#pragma warning disable CA1707, CA2007
using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.SDK.Hosting;

namespace NimBus.SDK.Tests;

/// <summary>
/// Pins the receiver defaults an adapter gets when it sets nothing. Changing a default changes
/// what a published receiver does without a compile error, which the versioning policy reserves
/// for a major version: the idle timeout stays 30 s until then, although 1 s suits the
/// single-message sessions most adapters have.
/// </summary>
[TestClass]
public sealed class NimBusReceiverOptionsDefaultsTests
{
    [TestMethod]
    public void A_drained_session_keeps_its_slot_for_30_seconds_until_the_next_major()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(30), new NimBusReceiverOptions().SessionIdleTimeout);
    }

    [TestMethod]
    public void Concurrency_and_prefetch_keep_their_conservative_defaults()
    {
        var options = new NimBusReceiverOptions();

        Assert.AreEqual(8, options.MaxConcurrentSessions, "Raising it adds load on the handler's downstream systems.");
        Assert.AreEqual(0, options.PrefetchCount, "Prefetch hurts slow handlers, so it stays opt-in.");
    }
}
