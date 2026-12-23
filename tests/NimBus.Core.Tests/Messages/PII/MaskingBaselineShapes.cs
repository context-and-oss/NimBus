#pragma warning disable CA1707, CA2007, CA1051, CA1507, CA1710, CA2237, CS0649

using System;
using System.Collections;
using System.Collections.Generic;
using System.Dynamic;
using System.Runtime.Serialization;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// Event classes whose stored JSON can be read in more than one way: a class written as another kind
/// than it derives from, a JSON name that is another member's property name, a wrapper with members of
/// its own, a marked collection class around marked members, extension data beside renamed members.
/// </summary>
public static class MaskingBaselineShapes
{
    public class Row
    {
        [Sensitive] public string? Code { get; set; }
        public string? Text { get; set; }
        public Person? Contact { get; set; }
    }

    public class Person
    {
        [Sensitive] public string? Name { get; set; }
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string? Phone { get; set; }
        [Sensitive(Mode = MaskMode.Hash)] public string? Email { get; set; }
        public string? City { get; set; }
    }

    // -------- Written as another kind than the base class --------

    [JsonObject(MemberSerialization.OptIn)]
    public class ObjectBag : Dictionary<string, Row> { [JsonProperty] public Person? Owner { get; set; } public Person? Unlisted { get; set; } }

    [JsonObject]
    public class ObjectList : List<Row> { public Person? Owner { get; set; } }

    [JsonArray]
    public class ArrayBag : Dictionary<string, Row> { public Person? Owner { get; set; } }

    public class PlainBag : Dictionary<string, Row> { public Person? Owner { get; set; } [Sensitive] public string? Pin { get; set; } }
    public class PlainList : List<Row> { public Person? Owner { get; set; } [Sensitive] public string? Pin { get; set; } }

    public interface IRowMap : IDictionary<string, Row> { Person? Owner { get; } }

    public class TwoSequences : IEnumerable<Row>, IEnumerable<Person>
    {
        IEnumerator<Row> IEnumerable<Row>.GetEnumerator() => new List<Row>().GetEnumerator();
        IEnumerator<Person> IEnumerable<Person>.GetEnumerator() => new List<Person>().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => new List<Row>().GetEnumerator();
    }

    public class ObjectBagEvent : Event { public ObjectBag? M { get; set; } }
    public class ObjectListEvent : Event { public ObjectList? M { get; set; } }
    public class ArrayBagEvent : Event { public ArrayBag? M { get; set; } }
    public class PlainBagEvent : Event { public PlainBag? M { get; set; } }
    public class PlainListEvent : Event { public PlainList? M { get; set; } }
    public class RowMapEvent : Event { public IRowMap? M { get; set; } }
    public class TwoSequencesEvent : Event { public TwoSequences? M { get; set; } }

    // -------- Marked collection classes around marked members --------

    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public class PartialRows : List<Row>;
    [Sensitive] public class RedactRows : List<Row>;
    [Sensitive(Mode = MaskMode.Hash)] public class HashRows : List<List<Row>>;
    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public class PartialMap : Dictionary<string, Row>;
    [Sensitive] public class RedactMap : Dictionary<string, Row>;
    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 2)] public class MarkedPerson : Person { public string? Note { get; set; } public Person? Next { get; set; } }

    public class PartialRowsEvent : Event { public PartialRows? M { get; set; } }
    public class RedactRowsEvent : Event { public RedactRows? M { get; set; } }
    public class HashRowsEvent : Event { public HashRows? M { get; set; } }
    public class PartialMapEvent : Event { public PartialMap? M { get; set; } }
    public class RedactMapEvent : Event { public RedactMap? M { get; set; } }
    public class MarkedPersonEvent : Event { public MarkedPerson? M { get; set; } public List<MarkedPerson>? Many { get; set; } }

    // -------- A JSON name that is another member's property name --------

    public class FieldAliasEvent : Event
    {
        [Sensitive][JsonProperty("full_name")] public string? Name { get; set; }
        [JsonProperty("Name")] public object? Label;
    }

    public class PropertyAliasEvent : Event
    {
        [JsonProperty("Contact")] public Row? Holder { get; set; }
        [JsonProperty("contact_v2")] public Person? Contact { get; set; }
    }

    public class BackingFieldEvent : Event
    {
        [JsonProperty("value")] private string? name;
        [Sensitive][JsonIgnore] public string? Name { get => name; set => name = value; }
    }

    public class ModeAliasEvent : Event
    {
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 6)][JsonProperty("Iban")] public string? Account { get; set; }
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 2)][JsonProperty("iban_v2")] public string? Iban { get; set; }
    }

    public class ShadowBase { [Sensitive] public string? Value { get; set; } public Row? Item2 { get; set; } }
    public class Shadowing : ShadowBase { public new Person? Value { get; set; } }
    public class ShadowingEvent : Event { public Shadowing? M { get; set; } }

    public class OpenBase { public string? Value { get; set; } [Sensitive] public string? Same { get; set; } public string? Late { get; set; } }
    public struct Phone { [Sensitive] public string? Number { get; set; } public string? Country { get; set; } }
    public class Hiding : OpenBase { public new Phone Value { get; set; } public new string? Same { get; set; } [Sensitive] public new int? Late { get; set; } }
    public class HidingEvent : Event { public Hiding? M { get; set; } }

    [JsonObject(MemberSerialization.OptIn)]
    public class OptIn { [JsonProperty("id")] public string? Id { get; set; } [Sensitive] public string? Name { get; set; } public Person? Contact { get; set; } }
    public class OptInEvent : Event { public OptIn? M { get; set; } }

    [DataContract]
    public class Contracted { [DataMember(Name = "n")][Sensitive] public string? Name { get; set; } [DataMember] public Person? Contact { get; set; } public Row? Dropped { get; set; } }
    public class ContractedEvent : Event { public Contracted? M { get; set; } }

    // -------- Wrappers with members of their own --------

    public struct ValueStruct { public int Value { get; set; } public bool HasValue { get; set; } [Sensitive] public string? Secret { get; set; } public Person? Contact { get; set; } }
    public class ValueStructEvent : Event { public ValueStruct? M { get; set; } public List<ValueStruct?>? Many { get; set; } }
    public class PairEvent : Event { public KeyValuePair<Person, Row> M { get; set; } public KeyValuePair<string, Row>? Maybe { get; set; } }
    public class TupleEvent : Event { public Tuple<Person, Row>? M { get; set; } public (Person A, Row B)? Maybe { get; set; } }
    public class Dynamic : DynamicObject { [Sensitive] public string? Name { get; set; } public Person? Contact { get; set; } }
    public class DynamicEvent : Event { public Dynamic? M { get; set; } }

    // -------- Types that lead to each other or grow --------

    public class Left : Dictionary<string, Left> { public Right? Next { get; set; } [Sensitive] public string? Code { get; set; } }
    public class Right : Dictionary<string, Right> { public Left? Next { get; set; } }
    public class LeftRightEvent : Event { public Left? M { get; set; } }

    public interface IGrowing<T> { IGrowing<List<T>>? Next { get; } [Sensitive] string? Code { get; } }
    public class GrowingEvent : Event { public IGrowing<int>? M { get; set; } }

    // -------- Extension data --------

    public class MarkedExtensionEvent : Event
    {
        [JsonProperty("display_name")] public string? Name { get; set; }
        [JsonIgnore] public string? Dropped { get; set; }
        [Sensitive][JsonExtensionData] public IDictionary<string, JToken>? Extra { get; set; }
    }

    public class PlainExtensionEvent : Event
    {
        [JsonProperty("display_name")][Sensitive] public string? Name { get; set; }
        public Person? Contact { get; set; }
        [JsonExtensionData] public IDictionary<string, JToken>? Extra { get; set; }
    }

    [Sensitive]
    public class MarkedClassExtension { public string? Known { get; set; } [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)][JsonExtensionData] public IDictionary<string, JToken>? Extra { get; set; } }
    public class MarkedClassExtensionEvent : Event { public MarkedClassExtension? M { get; set; } }
}
