#pragma warning disable CA1051, CA1010, CA1033, CA1710, CA2229, CA2237, SYSLIB0050, SYSLIB0051

using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static NimBus.Core.Tests.Messages.PII.SensitiveShapeTests;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// Event classes Newtonsoft does not write member by member under their own names: extension data,
/// serialized fields, reference and type names, several dimensions, dynamic objects and converters.
/// Sensitive values are "secret-…", public ones "public-…".
/// </summary>
public static class RoundTripShapes
{
    // -------- Extension data --------

    public class PrivateExtensionBase : Event { [Sensitive][JsonExtensionData] private IDictionary<string, JToken> Extra { get; } = new Dictionary<string, JToken> { ["email"] = "secret-a", ["nested"] = new JObject { ["x"] = "secret-b" } }; }
    public class PrivateExtensionData : PrivateExtensionBase { public string Known { get; set; } = "public-known"; }

    public class LastExtensionDataBase : Event { [JsonExtensionData] public IDictionary<string, JToken>? Unused { get; set; } }
    public class LastExtensionData : LastExtensionDataBase { [Sensitive][JsonExtensionData] protected Dictionary<string, object> Extra { get; } = new() { ["email"] = "secret-a" }; public string Known { get; set; } = "public-known"; }

    public class ExtensionBesideOmitted : Event
    {
        [JsonProperty("display_name", NullValueHandling = NullValueHandling.Ignore)] public string? Name { get; set; }
        public string Known { get; set; } = "public-known";
        [Sensitive][JsonExtensionData] public IDictionary<string, JToken> Extra { get; set; } = new Dictionary<string, JToken> { ["DISPLAY_NAME"] = "secret-a", ["display_name"] = "secret-b", ["Name"] = "secret-c", ["known"] = "secret-d" };
    }

    public class ExtensionBesideConditional : Event
    {
        public string? Name { get; set; }
        public bool ShouldSerializeName() => Name != null;
        [Sensitive][JsonExtensionData] public IDictionary<string, JToken> Extra { get; set; } = new Dictionary<string, JToken> { ["Name"] = "secret-a" };
    }

    public class ExtensionInMarkedClass : Event { public Marked M { get; set; } = new(); [Sensitive] public class Marked { [JsonExtensionData] public Dictionary<string, object> Extra { get; } = new() { ["x"] = "secret-a" }; } }

    /// <summary>Newtonsoft writes the name twice.</summary>
    public class DuplicateName : Event
    {
        public string Name { get; set; } = "public-a";
        [Sensitive][JsonExtensionData] public IDictionary<string, JToken> Extra { get; set; } = new Dictionary<string, JToken> { ["Name"] = "secret-a" };
    }

    public class DuplicateUnmarkedName : Event { public string Name { get; set; } = "public-a"; [JsonExtensionData] public IDictionary<string, JToken> Extra { get; set; } = new Dictionary<string, JToken> { ["Name"] = "public-b" }; }

    // -------- Members under other names --------

    [JsonObject(MemberSerialization.Fields)]
    public class ByFields { [Sensitive] public string Secret { get; set; } = "secret-a"; [Sensitive] private string Hidden { get; set; } = "secret-b"; public string Public { get; set; } = "public-a"; public Item Nested { get; set; } = new("c"); }
    public class FieldSerialization : Event { public ByFields M { get; set; } = new(); }

    [JsonObject(MemberSerialization.Fields)]
    public record ByFieldsRecord([property: Sensitive] string Secret, string Public);
    public class FieldSerializedRecord : Event { public ByFieldsRecord M { get; set; } = new("secret-a", "public-a"); }

    public interface INamed { [Sensitive] string Name { get; } string City { get; } }
    public class ExplicitlyNamed : INamed { [Sensitive][JsonProperty("name")] string INamed.Name => "secret-a"; public string City => "public-a"; }
    public class ExplicitInterfaceMember : Event { public ExplicitlyNamed M { get; set; } = new(); }
    public class Named : INamed { [JsonProperty("full_name")] public string Name { get; set; } = "secret-a"; public string City { get; set; } = "public-a"; }
    public class MarkedByInterface : Event { public Named M { get; set; } = new(); public List<Named> Many { get; set; } = [new()]; }

    public class OnlyMarkedByInterface : INamed { [JsonProperty("n")] string INamed.Name => "secret-a"; public string City => "public-a"; }
    public class ExplicitlyImplementedMark : Event { public OnlyMarkedByInterface M { get; set; } = new(); }

    // The mark is on the property, the value is written from its field.
    [JsonObject(MemberSerialization.Fields)]
    public class ByOwnFields { private string _secret = "secret-a"; private readonly string _other = "secret-b"; [Sensitive] public string Secret { get => _secret; set => _secret = value; } [Sensitive] public string Another => _other; }
    public class OwnFieldSerialization : Event { public ByOwnFields M { get; set; } = new(); }
    public class FieldBehindProperty : Event { [JsonProperty] private string _email = "secret-a"; [JsonProperty("pin")] private readonly string m_code = "secret-b"; [Sensitive][JsonIgnore] public string Email { get => _email; set => _email = value; } [Sensitive][JsonIgnore] public string Code => m_code; public string Known { get; set; } = "public-a"; }

    public class PrivateNested : Event { [JsonProperty] private Item M { get; set; } = new("a"); [JsonProperty("list")] private protected List<Dictionary<string, Item>> N { get; set; } = [new() { ["a"] = new("b") }]; }
    public class LongTuple : Event { public (int, int, int, int, int, int, int, Item, Item) M { get; set; } = (1, 2, 3, 4, 5, 6, 7, new("a"), new("b")); }

    // -------- Arrays of several dimensions, reference and type names --------

    private static Dictionary<string, Item> Entry(string id) => new() { ["buyer"] = new(id) };

    public class RectangularDictionaries : Event { public Dictionary<string, Item>[,] M { get; set; } = { { Entry("a"), Entry("b") }, { Entry("c"), Entry("d") } }; }
    public class CubeOfDictionaries : Event { public Dictionary<string, Item>[,,] M { get; set; } = { { { Entry("a") }, { Entry("b") } } }; }
    public class RectangularLists : Event { public List<Item>[,] M { get; set; } = { { [new("a")], [new("b"), new("c")] } }; }
    public class CubeOfLists : Event { public List<Item>[,,] M { get; set; } = { { { [new("a")] } } }; }
    public class RectangularJagged : Event { public Dictionary<string, Item>[,][] M { get; set; } = { { [Entry("a")] } }; public Dictionary<string, Item>[][,] N { get; set; } = [new[,] { { Entry("b") } }]; }

    public class ReferencedCollections : Event
    {
        [JsonProperty(IsReference = true)] public List<Dictionary<string, Item>> List { get; set; } = [Entry("a")];
        [JsonProperty(IsReference = true)] public Dictionary<string, Item> Map { get; set; } = Entry("b");
        [JsonProperty(ItemIsReference = true)] public List<List<Item>> Items { get; set; } = [[new("c")]];
        [JsonProperty(IsReference = true)] public List<Item>[,] Grid { get; set; } = { { [new("d")] } };
    }

    public class TypeNamedCollections : Event
    {
        [JsonProperty(TypeNameHandling = TypeNameHandling.All)] public List<Dictionary<string, Item>> List { get; set; } = [Entry("a")];
        [JsonProperty(TypeNameHandling = TypeNameHandling.All)] public Dictionary<string, Item>[,] Grid { get; set; } = { { Entry("b") } };
        [JsonProperty(ItemTypeNameHandling = TypeNameHandling.All)] public Dictionary<string, List<Item>> Map { get; set; } = new() { ["a"] = [new("c")] };
    }

    // The items are of the type the contract does not name first.
    public class Mixed : IEnumerable<int>, ICollection<Item>
    {
        private readonly List<Item> _items = [new("a")];
        public int Count => _items.Count;
        public bool IsReadOnly => false;
        public void Add(Item item) => _items.Add(item);
        public void Clear() => _items.Clear();
        public bool Contains(Item item) => _items.Contains(item);
        public void CopyTo(Item[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
        public bool Remove(Item item) => _items.Remove(item);
        IEnumerator<Item> IEnumerable<Item>.GetEnumerator() => _items.GetEnumerator();
        IEnumerator<int> IEnumerable<int>.GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
    }

    public class SeveralElementTypes : Event { public Mixed M { get; set; } = new(); }

    // -------- Dynamic objects --------

    public class DynamicContact : DynamicObject
    {
        [Sensitive][JsonProperty("full_name")] public string Name { get; set; } = "secret-a";
        [Sensitive][JsonProperty] private string Pin { get; set; } = "secret-b";
        [JsonProperty("items")] public Dictionary<string, Item> Items { get; set; } = Entry("c");
        public string City { get; set; } = "public-a";
        public override IEnumerable<string> GetDynamicMemberNames() => ["extra"];
        public override bool TryGetMember(GetMemberBinder binder, out object? result) { result = "public-dynamic"; return true; }
    }

    public class DynamicMember : Event { public DynamicContact M { get; set; } = new(); }

    // -------- Classes and members that a converter writes, or that write themselves --------

    [Serializable]
    public class SelfWritten : ISerializable
    {
        [Sensitive] public string Name { get; set; } = "secret-a";
        public SelfWritten() { }
        protected SelfWritten(SerializationInfo info, StreamingContext context) { }
        public void GetObjectData(SerializationInfo info, StreamingContext context) { info.AddValue("n", Name); info.AddValue("Name", Name + "2"); info.AddValue("inner", new Item("b")); }
    }

    public class SerializableMember : Event { public SelfWritten M { get; set; } = new(); public List<SelfWritten> Many { get; set; } = [new() { Name = "secret-c" }]; }

    public class TextConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => true;
        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) => throw new NotSupportedException();
        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) => writer.WriteValue(Secret(value));
        protected static string Secret(object? value) => value switch { Item item => item.Secret, IText text => text.Secret, Dictionary<string, Item> map => map.Values.First().Secret, _ => "public-unknown" };
    }

    public class RenamingConverter : TextConverter
    {
        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) => serializer.Serialize(writer, new Dictionary<string, object> { ["s"] = Secret(value), ["deep"] = new[] { new { t = Secret(value) + "2" } } });
    }

    public interface IText { string Secret { get; } }
    [JsonConverter(typeof(TextConverter))] public class AsText : IText { [Sensitive] public string Secret { get; set; } = "secret-text"; }
    [JsonConverter(typeof(RenamingConverter))] public class Renamed : IText { [Sensitive] public string Secret { get; set; } = "secret-renamed"; }
    [JsonConverter(typeof(TextConverter))] public class NestedAsText : IText { public Item Inner { get; set; } = new("inner"); string IText.Secret => Inner.Secret; }

    [TypeConverter(typeof(CodeConverter))]
    public class Code { [Sensitive] public string Secret { get; set; } = "secret-code"; }
    public class CodeConverter : TypeConverter
    {
        public override bool CanConvertTo(ITypeDescriptorContext? context, Type? destinationType) => destinationType == typeof(string);
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) => sourceType == typeof(string);
        public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType) => ((Code)value!).Secret;
    }

    public class ConvertedClasses : Event { public AsText Text { get; set; } = new(); public Dictionary<string, Renamed> Renamed { get; set; } = new() { ["a"] = new() }; public List<NestedAsText> Nested { get; set; } = [new()]; public Code Code { get; set; } = new(); }

    public class ConvertedMembers : Event
    {
        [JsonConverter(typeof(TextConverter))] public Item Text { get; set; } = new("a");
        [JsonConverter(typeof(RenamingConverter))] public Item Renamed { get; set; } = new("b");
        [JsonConverter(typeof(TextConverter))] public Dictionary<string, Item> Map { get; set; } = Entry("c");
        [JsonProperty(ItemConverterType = typeof(TextConverter))] public List<Item> Items { get; set; } = [new("d")];
        [JsonProperty(ItemConverterType = typeof(RenamingConverter))] public Dictionary<string, Item> Entries { get; set; } = Entry("e");
    }

    [JsonObject(ItemConverterType = typeof(RenamingConverter))] public class ConvertsItems { public Item One { get; set; } = new("a"); }
    [JsonDictionary(ItemConverterType = typeof(TextConverter))] public class ConvertsEntries : Dictionary<string, Item>;
    [JsonArray(ItemConverterType = typeof(TextConverter))] public class ConvertsElements : List<Item>;
    public class ItemsConverted : Event { public ConvertsItems M { get; set; } = new(); public ConvertsEntries N { get; set; } = new() { ["a"] = new("b") }; public ConvertsElements O { get; set; } = [new("c")]; }

    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)][JsonConverter(typeof(PhoneConverter))] public class Phone { public string Number { get; set; } = "12345678"; }
    [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 4)][JsonConverter(typeof(PhoneConverter))] public class StricterPhone : Phone { [Sensitive] public string Pin { get; set; } = "0000"; }
    public class PhoneConverter : TextConverter { public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) => writer.WriteValue(((Phone)value!).Number); }
    public class Phones : Event { public Phone M { get; set; } = new(); public StricterPhone N { get; set; } = new(); }

    /// <summary>A converter that only reads leaves the writing to the serializer.</summary>
    public class ReadingConverter : TextConverter { public override bool CanWrite => false; }
    [JsonConverter(typeof(ReadingConverter))] public class ReadConverted { [Sensitive] public string Secret { get; set; } = "secret-a"; public string Public { get; set; } = "public-a"; }
    public class ConvertedOnRead : Event { public ReadConverted M { get; set; } = new(); [JsonConverter(typeof(ReadingConverter))] public Item N { get; set; } = new("b"); }

    /// <summary>A converter on a type without sensitive values leaves it readable.</summary>
    [JsonConverter(typeof(MoneyConverter))] public record Money(decimal Amount, string Currency);
    public class MoneyConverter : JsonConverter<Money>
    {
        public override Money? ReadJson(JsonReader reader, Type objectType, Money? existingValue, bool hasExistingValue, JsonSerializer serializer) => throw new NotSupportedException();
        public override void WriteJson(JsonWriter writer, Money? value, JsonSerializer serializer) => writer.WriteValue("public-" + value!.Currency);
    }

    public class ConvertedPublic : Event { public Money Total { get; set; } = new(1, "DKK"); public Exception Error { get; set; } = new InvalidOperationException("public-error"); public Type Kind { get; set; } = typeof(string); public CultureInfo Culture { get; set; } = CultureInfo.InvariantCulture; [Sensitive] public string Name { get; set; } = "secret-a"; }

    /// <summary>Every shape that keeps its public values apart.</summary>
    public static readonly Type[] All =
    [
        typeof(PrivateExtensionData), typeof(LastExtensionData), typeof(ExtensionBesideOmitted), typeof(ExtensionBesideConditional), typeof(ExtensionInMarkedClass),
        typeof(FieldSerialization), typeof(FieldSerializedRecord), typeof(ExplicitInterfaceMember), typeof(MarkedByInterface), typeof(PrivateNested), typeof(LongTuple),
        typeof(ExplicitlyImplementedMark), typeof(OwnFieldSerialization), typeof(FieldBehindProperty),
        typeof(RectangularDictionaries), typeof(CubeOfDictionaries), typeof(RectangularLists), typeof(CubeOfLists), typeof(RectangularJagged),
        typeof(ReferencedCollections), typeof(TypeNamedCollections), typeof(SeveralElementTypes), typeof(DynamicMember),
        typeof(ConvertedPublic), typeof(ConvertedOnRead),
    ];

    /// <summary>What a converter wrote is masked as a whole, public values too.</summary>
    public static readonly Type[] Converted = [typeof(SerializableMember), typeof(ConvertedClasses), typeof(ConvertedMembers), typeof(ItemsConverted), typeof(DictionaryWrittenAsPairs)];
}
