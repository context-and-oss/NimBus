#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json.Linq;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// Generic classes that lead to ever deeper ones. A walk over their types without a bound ends the test
/// process, so a failure here shows as an aborted run.
/// </summary>
[TestClass]
public class GrowingTypeTests
{
    public class Node<T> { public Node<Node<T>>? Next { get; set; } public T? Value { get; set; } }
    public class Wide<T> { public Wide<List<T>>? A { get; set; } public Wide<T[]>? B { get; set; } public Wide<(T, T)>? C { get; set; } public Wide<Dictionary<string, T>>? D { get; set; } public Wide<Wide<T>>? E { get; set; } }
    public class Unchecked<T> { public Unchecked<Unchecked<T>>? Next { get; set; } [Sensitive(Mode = MaskMode.PartialReveal)] public string? Phone { get; set; } }

    public class NodeEvent : Event { public Node<int>? Tree { get; set; } [Sensitive] public string? Name { get; set; } }
    public class WideEvent : Event { public Wide<int>? Tree { get; set; } [Sensitive] public string? Name { get; set; } }
    public class PlainEvent : Event { public Node<int>? Tree { get; set; } public Wide<int>? Other { get; set; } }
    public class UncheckedEvent : Event { public Unchecked<int>? Tree { get; set; } }
    public class UncheckedLastEvent : Event { public Node<int>? Tree { get; set; } [Sensitive(Mode = MaskMode.PartialReveal)] public string? Phone { get; set; } }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = false)]
    [DataRow(typeof(NodeEvent), true)]
    [DataRow(typeof(WideEvent), true)]
    [DataRow(typeof(PlainEvent), false)]
    public void The_masker_starts_and_the_inspector_answers(Type type, bool sensitive)
    {
        var masked = JObject.Parse(MaskerFor(type).Mask(type.Name, """{"Tree":{"Next":{"Next":{"Value":1}}},"Name":"Jane"}"""));

        Assert.AreEqual(sensitive ? "***" : "Jane", (string?)masked["Name"]);
        Assert.AreEqual(sensitive, SensitiveTypeInspector.ContainsSensitiveData(type));
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = false)]
    [DataRow(typeof(UncheckedEvent), DisplayName = "In the type that grows")]
    [DataRow(typeof(UncheckedLastEvent), DisplayName = "Beside it")]
    public void A_partial_reveal_without_a_length_is_still_refused_at_startup(Type type)
    {
        var error = Assert.Throws<Exception>(() => MaskerFor(type));

        StringAssert.Contains((error.InnerException ?? error).Message, "Phone uses PartialReveal but Reveal=0", StringComparison.Ordinal);
    }

    private sealed class GrowingEndpoint<T> : Endpoint where T : IEvent, new() { public GrowingEndpoint() { Produces<T>(); } }
    private sealed class GrowingPlatform<T> : Platform where T : IEvent, new() { public GrowingPlatform() { AddEndpoint(new GrowingEndpoint<T>()); } }

    private static EventJsonMasker MaskerFor(Type type)
        => new((IPlatform)Activator.CreateInstance(typeof(GrowingPlatform<>).MakeGenericType(type))!);
}
