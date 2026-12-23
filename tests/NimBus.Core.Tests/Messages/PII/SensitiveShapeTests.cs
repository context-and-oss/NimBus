#pragma warning disable CA1707, CA2007, CA1051

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// Each member shape a declared type can describe: masking, full redaction, value collection, the
/// placeholder scan and the type inspector must all find every sensitive value in it, and leave the
/// public ones. A fixture writes its sensitive values as "secret-…" and its public ones as "public-…".
/// </summary>
[TestClass]
public partial class SensitiveShapeTests
{
    // -------- Building blocks --------

    public class Item(string id)
    {
        [Sensitive] public string Secret { get; set; } = "secret-" + id;
        public string Public { get; set; } = "public-" + id;
        [Sensitive] public string? Missing { get; set; }
    }

    public struct ItemStruct(string id)
    {
        [Sensitive] public string Secret { get; set; } = "secret-" + id;
        public string Public { get; set; } = "public-" + id;
    }

    public record ItemRecord([property: Sensitive] string Secret, string Public);

    public class ReadOnlyItem
    {
        [Sensitive] public string InitOnly { get; init; } = "secret-init";
        [Sensitive] public string GetOnly { get; } = "secret-get";
        public string Public { get; init; } = "public-init";
    }

    [JsonObject(NamingStrategyType = typeof(SnakeCaseNamingStrategy))]
    public class SnakeItem
    {
        [Sensitive] public string SecretName { get; set; } = "secret-snake";
        public string PublicName { get; set; } = "public-snake";
    }

    [Sensitive]
    public class PrivateNote(string id) { public string Text { get; set; } = "secret-" + id; }

    [Sensitive]
    public class PrivateNames : Collection<string>;

    [Sensitive]
    [JsonConverter(typeof(EmailConverter))]
    public class Email { public string Address { get; set; } = "secret-email"; }

    public sealed class EmailConverter : JsonConverter<Email>
    {
        public override Email? ReadJson(JsonReader reader, Type objectType, Email? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => new() { Address = (string)reader.Value! };
        public override void WriteJson(JsonWriter writer, Email? value, JsonSerializer serializer) => writer.WriteValue(value!.Address);
    }

    /// <summary>Writes a dictionary as an array of its pairs.</summary>
    public sealed class PairsConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => true;
        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) => throw new NotSupportedException();
        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) => serializer.Serialize(writer, ((Dictionary<string, Item>)value!).ToArray());
    }

    public interface IContact { [Sensitive] string Secret { get; } }
    public interface INamedContact : IContact { string Public { get; } }
    public class Contact : INamedContact
    {
        public string Secret { get; set; } = "secret-contact";
        public string Public { get; set; } = "public-contact";
    }

    public class Marked { [Sensitive] public virtual string Secret { get; set; } = "secret-base"; }
    public class Overriding : Marked { public override string Secret { get; set; } = "secret-override"; }

    public enum Region { North, South }

    // -------- Resolvable shapes --------

    public class DictionaryOfObjects : Event { public Dictionary<string, Item> M { get; set; } = new() { ["a"] = new("a"), ["b"] = new("b") }; }
    public class DictionaryInterface : Event { public IReadOnlyDictionary<string, Item> M { get; set; } = new Dictionary<string, Item> { ["a"] = new("a") }; }
    public class DictionaryByNumber : Event { public Dictionary<int, Item> M { get; set; } = new() { [7] = new("a") }; }
    public class DictionaryByGuid : Event { public Dictionary<Guid, Item> M { get; set; } = new() { [Guid.Empty] = new("a") }; }
    public class DictionaryByEnum : Event { public Dictionary<Region, Item> M { get; set; } = new() { [Region.South] = new("a") }; }
    public class ImmutableDictionaryOfObjects : Event { public ImmutableDictionary<string, Item> M { get; set; } = ImmutableDictionary<string, Item>.Empty.Add("a", new("a")); }
    public class DictionaryOfLists : Event { public Dictionary<string, List<Item>> M { get; set; } = new() { ["a"] = [new("a"), new("b")] }; }
    public class NestedDictionaries : Event { public Dictionary<string, Dictionary<string, Item>> M { get; set; } = new() { ["a"] = new() { ["b"] = new("a") } }; }
    public class ListOfDictionaries : Event { public List<Dictionary<string, Item>> M { get; set; } = [new() { ["a"] = new("a") }, new() { ["a"] = new("b") }]; }
    public class JaggedArrayOfDictionaries : Event { public Dictionary<string, Item>[][] M { get; set; } = [[new() { ["a"] = new("a") }], [new() { ["a"] = new("b") }]]; }
    public class DictionaryOfStructs : Event { public Dictionary<string, ItemStruct> M { get; set; } = new() { ["a"] = new("a") }; }
    public class DictionaryOfSensitiveClass : Event { public Dictionary<string, PrivateNote> M { get; set; } = new() { ["a"] = new("a") }; }
    public class DictionaryKeyNamedAsMember : Event { public Dictionary<string, Item> M { get; set; } = new() { ["Values"] = new("a"), ["Item"] = new("b"), ["Count"] = new("c") }; }
    public class DictionaryKeyNamedAsMarker : Event { public Dictionary<string, Item> M { get; set; } = new() { [EventJsonMasker.PiiMaskedMarker] = new("a") }; }
    public class DictionaryWrittenAsPairs : Event { [JsonConverter(typeof(PairsConverter))] public Dictionary<string, Item> M { get; set; } = new() { ["a"] = new("a") }; }
    public class ListOfPairs : Event { public List<KeyValuePair<string, Item>> M { get; set; } = [new("a", new("a"))]; }
    public class SensitiveDictionaryOfStrings : Event { [Sensitive] public Dictionary<string, string> M { get; set; } = new() { ["a"] = "secret-a" }; }

    [Sensitive]
    public class SensitiveClassWithDictionary : Event { public Dictionary<string, string> M { get; set; } = new() { ["a"] = "secret-a" }; }

    public class ListOfObjects : Event { public List<Item> M { get; set; } = [new("a")]; }
    public class ListOfLists : Event { public List<List<Item>> M { get; set; } = [[new("a")], [new("b")]]; }
    public class TwoDimensionalArray : Event { public Item[,] M { get; set; } = { { new("a"), new("b") } }; }
    public class StructMember : Event { public ItemStruct M { get; set; } = new("a"); }
    public class NullableStructMember : Event { public ItemStruct? M { get; set; } = new("a"); }
    public class ListOfStructs : Event { public List<ItemStruct> M { get; set; } = [new("a")]; }
    public class ListOfNullableStructs : Event { public List<ItemStruct?> M { get; set; } = [new("a"), null]; }
    public class RecordMember : Event { public ItemRecord M { get; set; } = new("secret-a", "public-a"); }
    public class ReadOnlyMember : Event { public ReadOnlyItem M { get; } = new(); }
    public class SnakeCaseMember : Event { public Dictionary<string, SnakeItem> M { get; set; } = new() { ["a"] = new() }; }
    public class TupleMember : Event { public Tuple<Item, string> M { get; set; } = new(new("a"), "public-x"); }
    public class ValueTupleMember : Event { public (Item First, string Second) M { get; set; } = (new("a"), "public-x"); }
    public class RenamedMember : Event { [Sensitive][JsonProperty("other_name")] public string M { get; set; } = "secret-a"; }
    public class RenamedDictionary : Event { [JsonProperty("other_name")] public Dictionary<string, Item> M { get; set; } = new() { ["a"] = new("a") }; }
    public class InterfaceMember : Event { public IContact M { get; set; } = new Contact(); }
    public class InheritedInterfaceMember : Event { public INamedContact M { get; set; } = new Contact(); }
    public class OverriddenMember : Event { public Dictionary<string, Overriding> M { get; set; } = new() { ["a"] = new() }; }
    public class ScalarSensitiveClass : Event { public Email M { get; set; } = new(); }
    public class ListOfScalarSensitiveClass : Event { public List<Email> M { get; set; } = [new()]; }
    public class SensitiveListClass : Event { public PrivateNames M { get; set; } = ["secret-a", "secret-b"]; }
    public class FieldMember : Event { public Item M = new("a"); }
    public class NonPublicMember : Event { [Sensitive][JsonProperty] internal string M { get; set; } = "secret-a"; }

    public class SensitiveExtensionData : Event
    {
        public string Known { get; set; } = "public-known";
        [Sensitive][JsonExtensionData] public IDictionary<string, JToken> M { get; set; } = new Dictionary<string, JToken> { ["extra"] = "secret-a" };
    }

    // [Sensitive] on a member covers it whatever its type says about the value.
    public class SensitiveObjectMember : Event { [Sensitive] public object M { get; set; } = new Dictionary<string, object> { ["a"] = "secret-a", ["b"] = new[] { "secret-b" } }; }
    public class SensitiveTokenMember : Event { [Sensitive] public JToken M { get; set; } = new JObject { ["item"] = "secret-a", ["b"] = new JArray("secret-b") }; }
    public class SensitiveDictionaryOfAnything : Event { [Sensitive] public Dictionary<string, object> M { get; set; } = new() { ["a"] = "secret-a", ["b"] = new Item("b") { Public = "secret-c" } }; }

    public static IEnumerable<object[]> ResolvableShapes => new[]
    {
        typeof(DictionaryOfObjects), typeof(DictionaryInterface), typeof(DictionaryByNumber), typeof(DictionaryByGuid),
        typeof(DictionaryByEnum), typeof(ImmutableDictionaryOfObjects), typeof(DictionaryOfLists), typeof(NestedDictionaries),
        typeof(ListOfDictionaries), typeof(JaggedArrayOfDictionaries), typeof(DictionaryOfStructs), typeof(DictionaryOfSensitiveClass),
        typeof(DictionaryKeyNamedAsMember), typeof(DictionaryKeyNamedAsMarker), typeof(ListOfPairs),
        typeof(SensitiveDictionaryOfStrings), typeof(SensitiveClassWithDictionary), typeof(ListOfObjects), typeof(ListOfLists), typeof(TwoDimensionalArray),
        typeof(StructMember), typeof(NullableStructMember), typeof(ListOfStructs), typeof(ListOfNullableStructs), typeof(RecordMember),
        typeof(ReadOnlyMember), typeof(SnakeCaseMember), typeof(TupleMember), typeof(ValueTupleMember), typeof(RenamedMember),
        typeof(RenamedDictionary), typeof(InterfaceMember), typeof(InheritedInterfaceMember), typeof(OverriddenMember),
        typeof(ScalarSensitiveClass), typeof(ListOfScalarSensitiveClass), typeof(SensitiveListClass), typeof(FieldMember),
        typeof(NonPublicMember), typeof(SensitiveExtensionData), typeof(SensitiveObjectMember), typeof(SensitiveTokenMember),
        typeof(SensitiveDictionaryOfAnything),
    }.Concat(RoundTripShapes.All).Select(type => new object[] { type });

    // A name in another casing than a member's can be an entry of the extension data, so with a mark on that it is masked.
    public static IEnumerable<object[]> ShapesInAnyCasing => ResolvableShapes.Where(shape => !((Type)shape[0]).Name.Contains("Extension", StringComparison.Ordinal));

    [TestMethod]
    [DynamicData(nameof(ResolvableShapes))]
    public void Every_sensitive_value_is_found(Type type)
        => AssertEveryValueIsFound(type, JsonConvert.SerializeObject(Activator.CreateInstance(type)));

    [TestMethod]
    [DynamicData(nameof(ShapesInAnyCasing))]
    public void Every_sensitive_value_is_found_in_another_casing(Type type)
    {
        var root = JObject.Parse(JsonConvert.SerializeObject(Activator.CreateInstance(type)));
        // Children first, so a renamed property's children are renamed already.
        foreach (var property in root.Descendants().OfType<JProperty>().Reverse().ToList())
            property.Replace(new JProperty(property.Name.ToLowerInvariant(), property.Value));

        AssertEveryValueIsFound(type, root.ToString(Formatting.None));
    }

    [TestMethod]
    [DynamicData(nameof(ResolvableShapes))]
    public void The_inspector_reports_the_event_type(Type type)
        => Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(type));

    private static void AssertEveryValueIsFound(Type type, string json)
    {
        var secrets = Values(json, "secret-");
        Assert.AreNotEqual(0, secrets.Count, json);
        var masker = MaskerFor(type);

        var problems = new List<string>();
        foreach (var (name, output) in new[] { ("Mask", masker.Mask(type.Name, json)), ("Redact", masker.Redact(type.Name, json)) })
        {
            problems.AddRange(Values(output, "secret-").Select(value => $"{name} left {value}"));
            problems.AddRange(Values(json, "public-").Except(Values(output, "public-")).Select(value => $"{name} hid {value}"));
        }

        Assert.IsTrue(masker.TryCollectSensitiveValues(type.Name, json, out var collected));
        CollectionAssert.AreEquivalent(secrets, collected.ToList(), json);

        // One value still masked, all others re-entered.
        problems.AddRange(secrets.Where(secret => !masker.ContainsRedactPlaceholder(type.Name, json.Replace($"\"{secret}\"", "\"***\"", StringComparison.Ordinal)))
            .Select(secret => $"placeholder missed at {secret}"));
        Assert.IsFalse(masker.ContainsRedactPlaceholder(type.Name, PublicValue().Replace(json, "\"***\"")), "A public value may be ***.");
        Assert.AreEqual(string.Empty, string.Join("; ", problems), json);
    }

    private static List<string> Values(string json, string prefix)
        => JObject.Parse(json).Descendants().OfType<JValue>().Select(value => value.Value as string).OfType<string>()
            .Where(value => value.StartsWith(prefix, StringComparison.Ordinal)).ToList();

    [GeneratedRegex("\"public-[^\"]*\"")]
    private static partial Regex PublicValue();

    // -------- Values that are not strings --------

    public class ScalarItem
    {
        [Sensitive] public int? Number { get; set; } = 4711;
        [Sensitive] public Region? Area { get; set; } = Region.South;
        [Sensitive][JsonConverter(typeof(StringEnumConverter))] public Region Named { get; set; } = Region.South;
        [Sensitive] public bool? Unset { get; set; }
        public int? Public { get; set; } = 12;
    }

    public class DictionaryOfScalars : Event { public Dictionary<string, ScalarItem?> M { get; set; } = new() { ["a"] = new(), ["b"] = null }; }

    [TestMethod]
    public void Numbers_and_enums_are_masked_and_nulls_stay_null()
    {
        var json = JsonConvert.SerializeObject(new DictionaryOfScalars());
        var masker = MaskerFor(typeof(DictionaryOfScalars));

        foreach (var output in new[] { masker.Mask(nameof(DictionaryOfScalars), json), masker.Redact(nameof(DictionaryOfScalars), json) })
        {
            StringAssert.Contains(output, """{"M":{"a":{"Number":"***","Area":"***","Named":"***","Unset":null,"Public":12},"b":null}""", StringComparison.Ordinal);
        }

        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(DictionaryOfScalars), json, out var values));
        CollectionAssert.AreEquivalent(new[] { "4711", "1", "South" }, values.ToList());
    }

    public class AnyScalar : Event { [Sensitive] public object? M { get; set; } }

    [TestMethod]
    [DataRow("\"2026-01-02T03:04:05Z\"", DisplayName = "A timestamp")]
    [DataRow("true", DisplayName = "A boolean")]
    [DataRow("12.50", DisplayName = "A fraction")]
    [DataRow("new Date(12)", DisplayName = "A constructor")]
    [DataRow("undefined", DisplayName = "An undefined value")]
    public void A_value_of_any_kind_is_masked_as_a_string(string value)
    {
        var masker = MaskerFor(typeof(AnyScalar));

        foreach (var output in new[] { masker.Mask(nameof(AnyScalar), $"{{\"M\":[{value}]}}"), masker.Redact(nameof(AnyScalar), $"{{\"M\":[{value}]}}") })
            Assert.AreEqual("""{"M":["***"],"$piiMasked":true}""", output);
    }

    // -------- Which mark applies --------

    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]
    public class PartialClass
    {
        [Sensitive] public string Hidden { get; set; } = "12345678";
        public string Partial { get; set; } = "12345678";
    }

    [Sensitive]
    public class RedactClass
    {
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string Partial { get; set; } = "12345678";
        public string Hidden { get; set; } = "12345678";
    }

    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)]
    public class PartialList : Collection<RedactClass>;

    public class Precedence : Event
    {
        public PartialClass Partial { get; set; } = new();
        public RedactClass Redact { get; set; } = new();
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public RedactClass MarkedMember { get; set; } = new();
        public Dictionary<string, PartialClass> PartialEntries { get; set; } = new() { ["a"] = new() };
        public Dictionary<string, RedactClass> RedactEntries { get; set; } = new() { ["a"] = new() };
        public PartialList List { get; set; } = [new()];
    }

    [TestMethod]
    [DataRow("Partial.Hidden", "***", DisplayName = "A property's mark wins over its class's")]
    [DataRow("Partial.Partial", "****5678", DisplayName = "An unmarked property takes its class's mark")]
    [DataRow("Redact.Partial", "****5678", DisplayName = "A property's mark wins over its class's, the other way round")]
    [DataRow("Redact.Hidden", "***", DisplayName = "An unmarked property takes its class's mark, the other way round")]
    [DataRow("MarkedMember.Hidden", "****5678", DisplayName = "A marked member's mark covers all of it")]
    [DataRow("MarkedMember.Partial", "****5678", DisplayName = "A marked member's mark covers marked properties too")]
    [DataRow("PartialEntries.a.Hidden", "***", DisplayName = "In a dictionary a property's mark wins")]
    [DataRow("PartialEntries.a.Partial", "****5678", DisplayName = "In a dictionary an unmarked property takes its class's mark")]
    [DataRow("RedactEntries.a.Partial", "****5678", DisplayName = "In a dictionary a property's mark wins, the other way round")]
    [DataRow("RedactEntries.a.Hidden", "***", DisplayName = "In a dictionary an unmarked property takes its class's mark, the other way round")]
    [DataRow("List[0].Hidden", "***", DisplayName = "An element's class mark wins over the list's")]
    [DataRow("List[0].Partial", "****5678", DisplayName = "An element's property mark wins over the list's")]
    public void The_nearest_mark_applies(string path, string expected)
    {
        var masked = MaskerFor(typeof(Precedence)).Mask(nameof(Precedence), JsonConvert.SerializeObject(new Precedence()));

        Assert.AreEqual(expected, (string?)JObject.Parse(masked).SelectToken(path));
    }

    public struct UncheckedStruct { [Sensitive(Mode = MaskMode.PartialReveal)] public string Phone { get; set; } }
    public class UncheckedMode : Event { public UncheckedStruct? M { get; set; } = new UncheckedStruct { Phone = "12345678" }; }

    [TestMethod]
    public void A_partial_reveal_the_startup_check_does_not_reach_masks_the_whole_value()
    {
        var masked = MaskerFor(typeof(UncheckedMode)).Mask(nameof(UncheckedMode), JsonConvert.SerializeObject(new UncheckedMode()));

        Assert.AreEqual("***", (string?)JObject.Parse(masked).SelectToken("M.Phone"));
    }

    // -------- Members the contract does not name --------

    public class History
    {
        [Sensitive][JsonIgnore] public string Dropped { get; set; } = "";
        [Sensitive][JsonProperty("newName")] public string Renamed { get; set; } = "";
    }

    public class HistoryEvent : Event { public Dictionary<string, History> M { get; set; } = []; }

    [TestMethod]
    [DataRow("Dropped", DisplayName = "A property that is no longer serialized")]
    [DataRow("renamed", DisplayName = "A renamed property under its class name")]
    public void A_stored_payload_may_use_an_earlier_name(string name)
    {
        var json = new JObject { ["M"] = new JObject { ["a"] = new JObject { [name] = "secret-a" } } }.ToString(Formatting.None);

        AssertEveryValueIsFound(typeof(HistoryEvent), json);
    }

    [TestMethod]
    [DataRow(typeof(DictionaryOfObjects), typeof(ListOfObjects), DisplayName = "The dictionary is a list now")]
    [DataRow(typeof(DictionaryKeyNamedAsMember), typeof(ListOfObjects), DisplayName = "The dictionary is a list now, keys named as its members")]
    [DataRow(typeof(ListOfPairs), typeof(DictionaryOfObjects), DisplayName = "The list of pairs is a dictionary now")]
    public void A_stored_payload_may_have_the_earlier_shape_of_a_collection(Type stored, Type current)
        => AssertEveryValueIsFound(current, JsonConvert.SerializeObject(Activator.CreateInstance(stored)));

    // -------- Values the declared type does not describe --------

    public class Party { public string Public { get; set; } = "public-a"; }
    public class Person : Party { [Sensitive] public string Secret { get; set; } = "value-a"; }

    public class Undescribed : Event
    {
        public object Any { get; set; } = new Item("a");
        public JObject Token { get; set; } = new() { ["item"] = 1, ["Root"] = new JObject { ["b"] = 2 } };
        public Dictionary<string, object> Bag { get; set; } = new() { ["item"] = new Item("b") };
        public List<JObject> Tokens { get; set; } = [new() { ["Item"] = 1 }];
        public Party Party { get; set; } = new Person();
    }

    [TestMethod]
    public void An_unmarked_value_its_declared_type_does_not_describe_is_returned_as_it_is()
    {
        var json = JsonConvert.SerializeObject(new Undescribed());
        var masker = MaskerFor(typeof(Undescribed));

        Assert.AreEqual(json, masker.Mask(nameof(Undescribed), json));
        Assert.AreEqual(json, masker.Redact(nameof(Undescribed), json));
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(Undescribed), json, out var values));
        Assert.AreEqual(0, values.Count);
        Assert.IsFalse(masker.ContainsRedactPlaceholder(nameof(Undescribed), json));
    }

    // -------- Dictionary keys --------

    public class SensitiveKeys : Event { [Sensitive] public Dictionary<string, string> M { get; set; } = new() { ["key-a"] = "secret-a" }; }

    [TestMethod]
    public void A_dictionary_key_is_never_masked()
    {
        var json = JsonConvert.SerializeObject(new SensitiveKeys());
        var masker = MaskerFor(typeof(SensitiveKeys));

        StringAssert.Contains(masker.Mask(nameof(SensitiveKeys), json), """{"key-a":"***"}""", StringComparison.Ordinal);
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(SensitiveKeys), json, out var values));
        CollectionAssert.AreEqual(new[] { "secret-a" }, values.ToList());
    }

    // -------- Event catalog --------

    private sealed class ShapeEndpoint<T> : Endpoint where T : IEvent, new() { public ShapeEndpoint() { Produces<T>(); } }
    private sealed class ShapePlatform<T> : Platform where T : IEvent, new() { public ShapePlatform() { AddEndpoint(new ShapeEndpoint<T>()); } }

    private static EventJsonMasker MaskerFor(Type type)
        => new((IPlatform)Activator.CreateInstance(typeof(ShapePlatform<>).MakeGenericType(type))!);
}
