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
    public class PlainEvent : Event { public Node<int>? Tree { get; set; } }
    public class PlainWideEvent : Event { public Wide<int>? Tree { get; set; } }
    public class Wider<T> { public Wider<List<T>>? A { get; set; } public Wider<T[]>? B { get; set; } public Wider<(T, T)>? C { get; set; } public Wider<Dictionary<string, T>>? D { get; set; } public Wider<Wider<T>>? E { get; set; } public Wider<HashSet<T>>? F { get; set; } }
    public class PlainWiderEvent : Event { public Wider<int>? Tree { get; set; } }

    // Each class nests its argument deeper, and none of them comes back.
    public class A<T> { public B<T[]>? Next { get; set; } }
    public class B<T> { public C<T[]>? Next { get; set; } }
    public class C<T> { public D<T[]>? Next { get; set; } }
    public class D<T> { public E<T[]>? Next { get; set; } }
    public class E<T> { public F<T[]>? Next { get; set; } }
    public class F<T> { public G<T[]>? Next { get; set; } }
    public class G<T> { public H<T[]>? Next { get; set; } [Sensitive] public string? Name { get; set; } }
    public class H<T> { public T? Value { get; set; } }
    public class UncheckedEnd<T> { [Sensitive(Mode = MaskMode.PartialReveal)] public string? Phone { get; set; } }
    public class ChainEvent : Event { public A<int>? Tree { get; set; } }
    public class UncheckedChainEvent : Event { public A2<int>? Tree { get; set; } }
    public class A2<T> { public B2<T[]>? Next { get; set; } }
    public class B2<T> { public C2<T[]>? Next { get; set; } }
    public class C2<T> { public D2<T[]>? Next { get; set; } }
    public class D2<T> { public E2<T[]>? Next { get; set; } }
    public class E2<T> { public F2<T[]>? Next { get; set; } }
    public class F2<T> { public G2<T[]>? Next { get; set; } }
    public class G2<T> { public UncheckedEnd<T[]>? Next { get; set; } }

    // The mark is found on the second way round a cycle of three classes.
    public class Ring1<T> { public Ring2<List<T>>? Next { get; set; } public T? Value { get; set; } }
    public class Ring2<T> { public Ring3<(T, T)>? Next { get; set; } }
    public class Ring3<T> { public Ring1<Holder<T>>? Next { get; set; } }
    public class Holder<T> { [Sensitive] public string? Name { get; set; } }
    public class RingEvent : Event { public Ring1<int>? Tree { get; set; } }
    public class UncheckedEvent : Event { public Unchecked<int>? Tree { get; set; } }
    public class UncheckedLastEvent : Event { public Node<int>? Tree { get; set; } [Sensitive(Mode = MaskMode.PartialReveal)] public string? Phone { get; set; } }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = false)]
    [DataRow(typeof(NodeEvent), true)]
    [DataRow(typeof(WideEvent), true)]
    [DataRow(typeof(PlainEvent), false)]
    [DataRow(typeof(PlainWideEvent), false)]
    [DataRow(typeof(PlainWiderEvent), true)]
    [DataRow(typeof(ChainEvent), true)]
    [DataRow(typeof(RingEvent), true)]
    public void The_masker_starts_and_the_inspector_answers(Type type, bool sensitive)
    {
        var masked = JObject.Parse(MaskerFor(type).Mask(type.Name, """{"Tree":{"Next":{"Next":{"Value":1}}},"Name":"Jane"}"""));

        Assert.AreEqual(type.GetProperty("Name") != null ? "***" : "Jane", (string?)masked["Name"]);
        Assert.AreEqual(sensitive, SensitiveTypeInspector.ContainsSensitiveData(type), "True also when there are too many types to tell.");
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = false)]
    [DataRow(typeof(UncheckedEvent), DisplayName = "In the type that grows")]
    [DataRow(typeof(UncheckedLastEvent), DisplayName = "Beside it")]
    [DataRow(typeof(UncheckedChainEvent), DisplayName = "At the end of a chain of generic classes")]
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
