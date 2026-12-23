#pragma warning disable CA1707, CA2007, CA1708

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// Events with a dictionary, as the SDK writes them: masking, full redaction, value collection and the
/// placeholder scan must all find every sensitive value in it, and leave the public ones. A fixture
/// writes its sensitive values as "secret-…" and its public ones as "public-…".
/// </summary>
[TestClass]
public partial class SensitiveShapeTests
{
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

    public interface IContact { [Sensitive] string Secret { get; } string Public { get; } }
    public class Contact : IContact
    {
        public string Secret { get; set; } = "secret-contact";
        public string Public { get; set; } = "public-contact";
    }

    [Sensitive]
    public class PrivateNote(string id) { public string Text { get; set; } = "secret-" + id; }

    public class ItemsByName : Dictionary<string, Item>;

    public enum Region { North, South }

    // -------- Dictionaries --------

    public class DictionaryOfObjects : Event { public Dictionary<string, Item> M { get; set; } = new() { ["a"] = new("a"), ["b"] = new("b") }; }
    public class DictionaryInterface : Event { public IDictionary<string, Item> M { get; set; } = new Dictionary<string, Item> { ["a"] = new("a") }; }
    public class ReadOnlyDictionaryInterface : Event { public IReadOnlyDictionary<string, Item> M { get; set; } = new Dictionary<string, Item> { ["a"] = new("a") }; }
    public class DerivedDictionary : Event { public ItemsByName M { get; set; } = new() { ["a"] = new("a") }; }
    public class DictionaryByNumber : Event { public Dictionary<int, Item> M { get; set; } = new() { [7] = new("a") }; }
    public class DictionaryByGuid : Event { public Dictionary<Guid, Item> M { get; set; } = new() { [Guid.Empty] = new("a") }; }
    public class DictionaryByEnum : Event { public Dictionary<Region, Item> M { get; set; } = new() { [Region.South] = new("a") }; }
    public class ImmutableDictionaryOfObjects : Event { public ImmutableDictionary<string, Item> M { get; set; } = ImmutableDictionary<string, Item>.Empty.Add("a", new("a")); }
    public class DictionaryOfLists : Event { public Dictionary<string, List<Item>> M { get; set; } = new() { ["a"] = [new("a"), new("b")] }; }
    public class NestedDictionaries : Event { public Dictionary<string, Dictionary<string, Item>> M { get; set; } = new() { ["a"] = new() { ["b"] = new("a") } }; }
    public class ListOfDictionaries : Event { public List<Dictionary<string, Item>> M { get; set; } = [new() { ["a"] = new("a") }, new() { ["a"] = new("b") }]; }
    public class DictionaryOfStructs : Event { public Dictionary<string, ItemStruct> M { get; set; } = new() { ["a"] = new("a") }; }
    public class DictionaryOfNullableStructs : Event { public IReadOnlyDictionary<string, ItemStruct?> M { get; set; } = new Dictionary<string, ItemStruct?> { ["a"] = new("a"), ["b"] = null }; }
    public class NestedReadOnlyDictionaries : Event { public IReadOnlyDictionary<string, IReadOnlyDictionary<string, ItemStruct?>> M { get; set; } = new Dictionary<string, IReadOnlyDictionary<string, ItemStruct?>> { ["a"] = new Dictionary<string, ItemStruct?> { ["b"] = new("a") } }; }
    public class ListOfReadOnlyDictionaries : Event { public List<IReadOnlyDictionary<string, ItemStruct?>> M { get; set; } = [new Dictionary<string, ItemStruct?> { ["a"] = new("a") }]; }
    public class DictionaryOfInterfaces : Event { public Dictionary<string, IContact> M { get; set; } = new() { ["a"] = new Contact() }; }
    public class DictionaryOfSensitiveClass : Event { public Dictionary<string, PrivateNote> M { get; set; } = new() { ["a"] = new("a") }; }
    public class DictionaryKeyNamedAsMember : Event { public Dictionary<string, Item> M { get; set; } = new() { ["Values"] = new("a"), ["Item"] = new("b"), ["Count"] = new("c") }; }
    public class DictionaryKeyNamedAsMarker : Event { public Dictionary<string, Item> M { get; set; } = new() { [EventJsonMasker.PiiMaskedMarker] = new("a") }; }
    public class RenamedDictionary : Event { [JsonProperty("other_name")] public Dictionary<string, Item> M { get; set; } = new() { ["a"] = new("a") }; }

    public static IEnumerable<object[]> Dictionaries => new[]
    {
        typeof(DictionaryOfObjects), typeof(DictionaryInterface), typeof(ReadOnlyDictionaryInterface), typeof(DerivedDictionary),
        typeof(DictionaryByNumber), typeof(DictionaryByGuid), typeof(DictionaryByEnum), typeof(ImmutableDictionaryOfObjects),
        typeof(DictionaryOfLists), typeof(NestedDictionaries), typeof(ListOfDictionaries), typeof(DictionaryOfStructs),
        typeof(DictionaryOfNullableStructs), typeof(NestedReadOnlyDictionaries), typeof(ListOfReadOnlyDictionaries),
        typeof(DictionaryOfInterfaces), typeof(DictionaryOfSensitiveClass),
        typeof(DictionaryKeyNamedAsMember), typeof(DictionaryKeyNamedAsMarker), typeof(RenamedDictionary),
    }.Select(type => new object[] { type });

    [TestMethod]
    [DynamicData(nameof(Dictionaries))]
    public void Every_sensitive_value_is_found(Type type)
        => AssertEveryValueIsFound(type, JsonConvert.SerializeObject(Activator.CreateInstance(type)));

    [TestMethod]
    [DynamicData(nameof(Dictionaries))]
    public void Every_sensitive_value_is_found_in_another_casing(Type type)
    {
        var root = JObject.Parse(JsonConvert.SerializeObject(Activator.CreateInstance(type)));
        // Children first, so a renamed property's children are renamed already.
        foreach (var property in root.Descendants().OfType<JProperty>().Reverse().ToList())
            property.Replace(new JProperty(property.Name.ToLowerInvariant(), property.Value));

        AssertEveryValueIsFound(type, root.ToString(Formatting.None));
    }

    [TestMethod]
    [DynamicData(nameof(Dictionaries))]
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
        problems.AddRange(secrets.Except(collected).Select(value => $"not collected: {value}"));
        problems.AddRange(collected.Except(secrets).Select(value => $"collected: {value}"));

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

    // -------- One key that is also a member of the dictionary class --------

    public class HashedPhone { [Sensitive(Mode = MaskMode.Hash)] public string Number { get; set; } = "12345678"; public string Kind { get; set; } = "public"; }
    public class OwnedPhone { [Sensitive(Mode = MaskMode.Hash)] public string Number { get; set; } = "12345678"; [Sensitive] public string Kind { get; set; } = "public"; }
    public class Phones : Dictionary<string, HashedPhone> { public OwnedPhone? Owner { get; set; } }
    public class PhonesEvent : Event { public Phones M { get; set; } = new() { ["a"] = new(), ["Item"] = new(), ["Owner"] = new() }; }

    [TestMethod]
    public void A_value_is_masked_once_when_its_key_is_also_a_member_of_the_dictionary_class()
    {
        var masked = JObject.Parse(MaskerFor(typeof(PhonesEvent)).Mask(nameof(PhonesEvent), JsonConvert.SerializeObject(new PhonesEvent())));

        var hash = (string?)masked.SelectToken("M.a.Number");
        Assert.AreEqual(64, hash!.Length);
        Assert.AreEqual(hash, (string?)masked.SelectToken("M.Item.Number"));
        Assert.AreEqual(hash, (string?)masked.SelectToken("M.Owner.Number"));
        Assert.AreEqual("***", (string?)masked.SelectToken("M.Owner.Kind"), "The member's own type counts too.");
    }

    public class RedactPin { [Sensitive] public string Pin { get; set; } = ""; }
    public class PartialPin { [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string Pin { get; set; } = ""; }
    public class HashPin { [Sensitive(Mode = MaskMode.Hash)] public string Pin { get; set; } = ""; }

    public class Pins<TOwner, TValue> : Dictionary<string, TValue> { public TOwner? Owner { get; set; } }
    public class MarkedOwner : Dictionary<string, RedactPin> { [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public PartialPin? Owner { get; set; } }

    public class PinsEvent : Event
    {
        public Pins<PartialPin, RedactPin>? PartialThenRedact { get; set; }
        public Pins<RedactPin, PartialPin>? RedactThenPartial { get; set; }
        public Pins<RedactPin, HashPin>? RedactThenHash { get; set; }
        public Pins<PartialPin, HashPin>? PartialThenHash { get; set; }
        public MarkedOwner? MarkedThenRedact { get; set; }
    }

    [TestMethod]
    [DataRow("PartialThenRedact", "123456", "***")]
    [DataRow("RedactThenPartial", "123456", "***")]
    [DataRow("MarkedThenRedact", "123456", "***")]
    [DataRow("PartialThenHash", "123456", "**3456", DisplayName = "Without a Redact mark the first one stays")]
    [DataRow("RedactThenHash", "***", "***", DisplayName = "A value that equals its mask")]
    public void A_redact_mark_wins_in_an_entry_that_is_read_as_two_types(string member, string pin, string expected)
    {
        var json = $$$$"""{"{{{{member}}}}":{"Owner":{"Pin":"{{{{pin}}}}"}}}""";

        var masked = JObject.Parse(MaskerFor(typeof(PinsEvent)).Mask(nameof(PinsEvent), json));

        Assert.AreEqual(expected, (string?)masked.SelectToken(member + ".Owner.Pin"));
    }

    // Each "Next" is an entry and a property, with two more types at every level.
    public interface IBranch<A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P>
        : IReadOnlyDictionary<string, IBranch<B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, string>>
    {
        IBranch<B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, int> Next { get; }
        [Sensitive] string Code { get; }
    }

    public class BranchEvent : Event
    {
        public IBranch<string, string, string, string, string, string, string, string, string, string, string, string, string, string, string, string>? M { get; set; }
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = false)]
    [DataRow(3, 1 + 2 + 4 + 8, DisplayName = "One object is read as up to eight types")]
    [DataRow(4, null, DisplayName = "One more withholds the payload")]
    [DataRow(16, null, DisplayName = "also when the types would double sixteen times")]
    public void The_number_of_types_an_object_is_read_as_is_limited(int levels, int? readings)
    {
        var json = """{"Code":"12345678"}""";
        for (var level = 0; level < levels; level++) json = $$"""{"Code":"12345678","Next":{{json}}}""";
        json = $$"""{"M":{{json}}}""";
        var masker = MaskerFor(typeof(BranchEvent));

        // Each reading of an object collects its code.
        Assert.AreEqual(readings != null, masker.TryCollectSensitiveValues(nameof(BranchEvent), json, out var values));
        Assert.AreEqual(readings, values?.Count);
        Assert.AreEqual(readings == null, masker.Mask(nameof(BranchEvent), json) == EventJsonMasker.InvalidJsonMarker);
        Assert.AreEqual(readings == null, masker.Redact(nameof(BranchEvent), json) == EventJsonMasker.InvalidJsonMarker);
        Assert.AreEqual(readings == null, masker.ContainsRedactPlaceholder(nameof(BranchEvent), json));
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = false)]
    public void Each_level_of_entries_named_as_a_member_is_read_once_per_type()
    {
        // "Next" is an entry of the one dictionary class and a property of the other type, at each level.
        const int levels = 30;
        var json = "null";
        for (var level = levels; level > 0; level--) json = $$"""{"Code":"secret-{{level}}","Next":{{json}}}""";
        json = $$"""{"M":{{json}}}""";
        var masker = MaskerFor(typeof(MaskingBaselineShapes.LeftRightEvent));
        const string type = nameof(MaskingBaselineShapes.LeftRightEvent);

        // A value is collected each time its object is read as the type that marks it.
        Assert.IsTrue(masker.TryCollectSensitiveValues(type, json, out var values));
        CollectionAssert.AreEquivalent(Values(json, "secret-"), values.ToList());
        Assert.AreEqual(0, Values(masker.Mask(type, json), "secret-").Count);
        Assert.AreEqual(0, Values(masker.Redact(type, json), "secret-").Count);
        Assert.IsTrue(masker.ContainsRedactPlaceholder(type, json.Replace($"\"secret-{levels}\"", "\"***\"", StringComparison.Ordinal)));
        Assert.IsFalse(masker.ContainsRedactPlaceholder(type, json));
    }

    [TestMethod]
    [Timeout(20000, CooperativeCancellation = false)]
    [DataRow(typeof(SensitiveTypeInspectorTests.ChainInDictionaryEvent), DisplayName = "One that stays small")]
    [DataRow(typeof(SensitiveTypeInspectorTests.DoublingInDictionaryEvent), DisplayName = "One that becomes too large for the runtime")]
    public void A_generic_type_that_grows_inside_a_dictionary_value_is_masked_and_inspected_to_an_end(Type type)
    {
        const string json = """{"Rows":{"a":{"Child":null}}}""";

        // The constructor checks the marks of every event type.
        var masker = MaskerFor(type);
        Assert.AreEqual(json, masker.Mask(type.Name, json));
        Assert.AreEqual(json, masker.Redact(type.Name, json));
        Assert.IsTrue(masker.TryCollectSensitiveValues(type.Name, json, out var values));
        Assert.AreEqual(0, values.Count);
        Assert.IsFalse(masker.ContainsRedactPlaceholder(type.Name, json));
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(type));
    }

    // -------- What stays as it was --------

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

    public class Place { public string City { get; set; } = "Aarhus"; public decimal Area { get; set; } = 91.50m; public DateTime Since { get; set; } = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc); }

    public class Unmarked : Event
    {
        public Dictionary<string, Place> Places { get; set; } = new() { ["a"] = new(), ["Item"] = new() };
        public Dictionary<string, List<Place>> Lists { get; set; } = new() { ["a"] = [new()] };
        public Dictionary<int, decimal> Numbers { get; set; } = new() { [1] = 2.50m };
        public Dictionary<string, string> Texts { get; set; } = new() { ["Count"] = "æ \"x\"", [EventJsonMasker.PiiMaskedMarker] = "no" };
        public object Any { get; set; } = new Item("a");
        public JObject Token { get; set; } = new() { ["item"] = 1, ["Root"] = new JObject { ["b"] = 2 } };
        public Dictionary<string, object> Bag { get; set; } = new() { ["item"] = new Item("b") };
        public List<JObject> Tokens { get; set; } = [new() { ["Item"] = 1 }];
    }

    [TestMethod]
    public void A_payload_without_marks_is_returned_as_the_parser_reads_it()
    {
        var json = JsonConvert.SerializeObject(new Unmarked());
        var masker = MaskerFor(typeof(Unmarked));
        var expected = JObject.Parse(json).ToString(Formatting.None);

        Assert.AreEqual(expected, masker.Mask(nameof(Unmarked), json));
        Assert.AreEqual(expected, masker.Redact(nameof(Unmarked), json));
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(Unmarked), json, out var values));
        Assert.AreEqual(0, values.Count);
        Assert.IsFalse(masker.ContainsRedactPlaceholder(nameof(Unmarked), json));
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public class ConvertedItems : Dictionary<string, Item>;

    public class Converted : Event
    {
        [JsonConverter(typeof(StringEnumConverter))] public Dictionary<string, Item>? Member { get; set; }
        [JsonConverter(typeof(StringEnumConverter))] public List<Dictionary<string, Item>>? List { get; set; }
        public ConvertedItems? Class { get; set; }
    }

    [TestMethod]
    [DataRow("""{"Member":{"a":{"Secret":"x"}}}""")]
    [DataRow("""{"List":[{"a":{"Secret":"x"}}]}""")]
    [DataRow("""{"Class":{"a":{"Secret":"x"}}}""")]
    public void What_a_converter_writes_for_a_dictionary_is_not_read_as_its_entries(string json)
    {
        var masker = MaskerFor(typeof(Converted));

        Assert.AreEqual(json, masker.Mask(nameof(Converted), json));
        Assert.AreEqual(json, masker.Redact(nameof(Converted), json));
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(Converted), json, out var values));
        Assert.AreEqual(0, values.Count);
        Assert.IsFalse(masker.ContainsRedactPlaceholder(nameof(Converted), json.Replace("\"x\"", "\"***\"", StringComparison.Ordinal)));
    }

    /// <summary>Writes the number of secrets, under the name the secret has in an <see cref="Item"/>.</summary>
    public sealed class CountConverter : JsonConverter<Dictionary<string, Item>>
    {
        public override Dictionary<string, Item>? ReadJson(JsonReader reader, Type objectType, Dictionary<string, Item>? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => throw new NotSupportedException();
        public override void WriteJson(JsonWriter writer, Dictionary<string, Item>? value, JsonSerializer serializer)
            => new JObject(value!.Keys.Select(key => new JProperty(key, new JObject { ["Secret"] = "one" }))).WriteTo(writer);
    }

    public class Counted : Event { [JsonConverter(typeof(CountConverter))] public Dictionary<string, Item> M { get; set; } = new() { ["a"] = new("a") }; }

    [TestMethod]
    public void What_a_dictionary_converter_wrote_is_returned_as_it_is()
    {
        var json = JsonConvert.SerializeObject(new Counted());
        var masker = MaskerFor(typeof(Counted));

        Assert.AreEqual("""{"M":{"a":{"Secret":"one"}}}""", json);
        Assert.AreEqual(json, masker.Mask(nameof(Counted), json));
        Assert.AreEqual(json, masker.Redact(nameof(Counted), json));
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(Counted), json, out var values));
        Assert.AreEqual(0, values.Count);
        Assert.IsFalse(masker.ContainsRedactPlaceholder(nameof(Counted), json.Replace("one", "***", StringComparison.Ordinal)));
    }

    // The entry "Owner" is also read as the class's own property, whose members have converters.
    public class EnumDay { [JsonConverter(typeof(StringEnumConverter))] public DayOfWeek Day { get; set; } }
    public class CountedDay { [JsonConverter(typeof(CountConverter))] public Dictionary<string, Item>? Day { get; set; } }
    public class ItemsOfDay { public Dictionary<string, Item> Day { get; set; } = new() { ["a"] = new("a") }; }
    public class EnumDayOwner : Event { public Pins<EnumDay, ItemsOfDay> M { get; set; } = new() { ["Owner"] = new() }; }
    public class CountedDayOwner : Event { public Pins<CountedDay, ItemsOfDay> M { get; set; } = new() { ["Owner"] = new() }; }

    [TestMethod]
    [DataRow(typeof(EnumDayOwner))]
    [DataRow(typeof(CountedDayOwner))]
    public void A_converter_counts_only_for_the_member_that_has_it(Type type)
        => AssertEveryValueIsFound(type, JsonConvert.SerializeObject(Activator.CreateInstance(type)));

    // -------- A name that several members share --------

    public class TwoIndexers
    {
        [Sensitive] public string this[int index] => "";
        public Item this[string name] => new(name);
        [Sensitive] public string Secret { get; set; } = "";
    }

    public class OneIndexer { [Sensitive] public string this[int index] => ""; }

    public class HiddenBase
    {
        [Sensitive] public string? Marked { get; set; }
        public string? Open { get; set; }
        public string? Late { get; set; }
    }

    public class Hiding : HiddenBase
    {
        public new Place? Marked { get; set; }
        public new Item? Open { get; set; }
        [Sensitive] public new int? Late { get; set; }
    }

    public class Casing
    {
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string? Name { get; set; }
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 2)] public string? NAME { get; set; }
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string? Same { get; set; }
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)] public string? SAME { get; set; }
        public Item? Contact { get; set; }
        public Place? contact { get; set; }
    }

    public class NamesEvent : Event
    {
        public TwoIndexers? Two { get; set; }
        public OneIndexer? One { get; set; }
        public Hiding? Hiding { get; set; }
        public Casing? Casing { get; set; }
    }

    [TestMethod]
    [DataRow("""{"Two":{"item":"12345678"}}""", "Two.item", "12345678", DisplayName = "Two indexers do not describe an item")]
    [DataRow("""{"Two":{"Item":{"Secret":"12345678"}}}""", "Two.Item.Secret", "12345678", DisplayName = "nor what is in it")]
    [DataRow("""{"Two":{"item":1,"Secret":"12345678"}}""", "Two.Secret", "***", DisplayName = "The members beside an item are masked")]
    [DataRow("""{"One":{"item":"12345678"}}""", "One.item", "***", DisplayName = "One marked indexer masks an item")]
    [DataRow("""{"Hiding":{"Marked":{"City":"12345678"}}}""", "Hiding.Marked.City", "***", DisplayName = "A marked property hidden by one of another type")]
    [DataRow("""{"Hiding":{"Open":{"Secret":"12345678"}}}""", "Hiding.Open.Secret", "***", DisplayName = "The marks in the type of the property that hides another")]
    [DataRow("""{"Hiding":{"Open":{"Public":"12345678"}}}""", "Hiding.Open.Public", "12345678", DisplayName = "and not what is unmarked in it")]
    [DataRow("""{"Hiding":{"Late":"12345678"}}""", "Hiding.Late", "***", DisplayName = "A marked property that hides one of another type")]
    [DataRow("""{"Casing":{"Name":"12345678"}}""", "Casing.Name", "***", DisplayName = "Two marks that differ mask the whole value")]
    [DataRow("""{"Casing":{"Same":"12345678"}}""", "Casing.Same", "****5678", DisplayName = "Two marks that are the same apply")]
    [DataRow("""{"Casing":{"Contact":{"Secret":"12345678"}}}""", "Casing.Contact.Secret", "***", DisplayName = "Without a mark the member in the same casing")]
    [DataRow("""{"Casing":{"contact":{"Secret":"12345678"}}}""", "Casing.contact.Secret", "12345678", DisplayName = "and not the one in another casing")]
    public void A_name_that_several_members_share_is_read(string json, string path, string expected)
    {
        var masker = MaskerFor(typeof(NamesEvent));
        var masked = expected != "12345678";

        Assert.AreEqual(expected, (string?)JObject.Parse(masker.Mask(nameof(NamesEvent), json)).SelectToken(path));
        Assert.AreEqual(masked ? "***" : expected, (string?)JObject.Parse(masker.Redact(nameof(NamesEvent), json)).SelectToken(path));
        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(NamesEvent), json, out var values));
        Assert.AreEqual(masked, values.Contains("12345678"));
        Assert.AreEqual(masked, masker.ContainsRedactPlaceholder(nameof(NamesEvent), json.Replace("12345678", "***", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void A_short_value_is_masked_whole_when_two_marks_differ()
    {
        var masked = JObject.Parse(MaskerFor(typeof(NamesEvent)).Mask(nameof(NamesEvent), """{"Casing":{"Name":"ABC","NAME":"123456"}}"""));

        Assert.AreEqual("***", (string?)masked["Casing"]!["Name"]);
        Assert.AreEqual("***", (string?)masked["Casing"]!["NAME"]);
    }

    // -------- A text the parser cannot read --------

    [TestMethod]
    [DataRow("{\"M\":{\"a\":", false, DisplayName = "Not JSON")]
    [DataRow("{\"Reference\":\"/Date(253402300800000)/\"}", true, DisplayName = "A text in the form of a date after the year 9999")]
    public void A_payload_the_parser_cannot_read_is_withheld(string json, bool mayHoldMask)
    {
        var masker = MaskerFor(typeof(DictionaryOfObjects));

        Assert.AreEqual(EventJsonMasker.InvalidJsonMarker, masker.Mask(nameof(DictionaryOfObjects), json));
        Assert.AreEqual(EventJsonMasker.InvalidJsonMarker, masker.Redact(nameof(DictionaryOfObjects), json));
        Assert.IsFalse(masker.TryCollectSensitiveValues(nameof(DictionaryOfObjects), json, out _));
        Assert.AreEqual(mayHoldMask, masker.ContainsRedactPlaceholder(nameof(DictionaryOfObjects), json));
        Assert.AreEqual(json, masker.StripMaskedMarker(json));
    }

    // -------- Event catalog --------

    private sealed class ShapeEndpoint<T> : Endpoint where T : IEvent, new() { public ShapeEndpoint() { Produces<T>(); } }
    private sealed class ShapePlatform<T> : Platform where T : IEvent, new() { public ShapePlatform() { AddEndpoint(new ShapeEndpoint<T>()); } }

    private static EventJsonMasker MaskerFor(Type type)
        => new((IPlatform)Activator.CreateInstance(typeof(ShapePlatform<>).MakeGenericType(type))!);
}
