#pragma warning disable CA1707, CA2007

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// Whatever Newtonsoft writes for an instance of an event class, every value under a mark is masked,
/// redacted, collected and found by the placeholder scan. The instances are filled by reflection, each
/// place with a value of its own, so no payload here is one the serializer would not write.
/// </summary>
[TestClass]
public class RoundTripTests
{
    public static IEnumerable<object[]> EveryShape
        => new[] { typeof(SensitiveShapeTests), typeof(MaskingBaselineShapes), typeof(RoundTripShapes) }
            .SelectMany(owner => owner.GetNestedTypes(BindingFlags.Public))
            .Where(type => typeof(IEvent).IsAssignableFrom(type) && !type.IsAbstract && type.GetConstructor([]) != null)
            // Newtonsoft writes a name twice here, which has a test of its own.
            .Where(type => !type.Name.StartsWith("Duplicate", StringComparison.Ordinal))
            .Select(type => new object[] { type });

    [TestMethod]
    [DynamicData(nameof(EveryShape))]
    public void Every_marked_place_is_honoured(Type type)
    {
        var filler = new Filler();
        var json = JsonConvert.SerializeObject(filler.Create(type, marked: false, depth: 0));
        var leaves = Leaves(json);
        var masker = MaskerFor(type);
        var masked = Leaves(masker.Mask(type.Name, json));
        var redacted = Leaves(masker.Redact(type.Name, json));
        Assert.IsTrue(masker.TryCollectSensitiveValues(type.Name, json, out var collected));

        var problems = new List<string>();
        foreach (var (path, value) in leaves.Where(leaf => filler.Secrets.Contains(leaf.Value)))
        {
            if (masked[path] == value) problems.Add($"Mask left {path}");
            if (redacted[path] != "***") problems.Add($"Redact left {path}");
            if (!collected.Contains(value)) problems.Add($"Collect missed {path}");
            var scanned = json.Replace($"\"{value}\"", "\"***\"", StringComparison.Ordinal);
            if (scanned != json && !masker.ContainsRedactPlaceholder(type.Name, scanned)) problems.Add($"Scan missed {path}");
        }

        Assert.AreEqual(string.Empty, string.Join("; ", problems), json);
        if (!WritesNoMarkedValue.Contains(type.Name))
            Assert.IsTrue(leaves.Values.Any(filler.Secrets.Contains), $"No marked place was written: {json}");
    }

    // By the class's own choice, or because the filler has nothing to put in it.
    private static readonly HashSet<string> WritesNoMarkedValue =
    [
        nameof(SensitiveShapeTests.Undescribed), nameof(MaskingBaselineShapes.TwoSequencesEvent), nameof(MaskingBaselineShapes.RowMapEvent),
        nameof(MaskingBaselineShapes.OptInEvent), nameof(MaskingBaselineShapes.DynamicEvent), nameof(MaskingBaselineShapes.LeftRightEvent),
        nameof(MaskingBaselineShapes.GrowingEvent), nameof(RoundTripShapes.LastExtensionDataBase), nameof(RoundTripShapes.ExplicitInterfaceMember),
        nameof(RoundTripShapes.ExplicitlyImplementedMark),
    ];

    public static IEnumerable<object[]> ConvertedShapes => RoundTripShapes.Converted.Select(type => new object[] { type });

    [TestMethod]
    [DynamicData(nameof(ConvertedShapes))]
    public void What_a_converter_wrote_is_covered_as_a_whole(Type type)
    {
        var json = JsonConvert.SerializeObject(Activator.CreateInstance(type));
        var masker = MaskerFor(type);
        StringAssert.Contains(json, "secret-", StringComparison.Ordinal);

        foreach (var hidden in new[] { masker.Mask(type.Name, json), masker.Redact(type.Name, json) })
            Assert.IsFalse(hidden.Contains("secret-", StringComparison.Ordinal), hidden);
        Assert.IsTrue(masker.TryCollectSensitiveValues(type.Name, json, out var values));
        CollectionAssert.IsSubsetOf(Leaves(json).Values.Where(value => value.StartsWith("secret-", StringComparison.Ordinal)).ToList(), values.ToList());
        foreach (var value in values.Where(value => value.Length > 0))
            Assert.IsTrue(masker.ContainsRedactPlaceholder(type.Name, json.Replace($"\"{value}\"", "\"***\"", StringComparison.Ordinal)), value);
    }

    [TestMethod]
    public void A_marked_class_with_a_converter_keeps_its_mark_unless_a_stricter_one_is_inside()
        => Assert.AreEqual("""{"M":"****5678","N":"***","$piiMasked":true}""",
            MaskerFor(typeof(RoundTripShapes.Phones)).Mask(nameof(RoundTripShapes.Phones), JsonConvert.SerializeObject(new RoundTripShapes.Phones())));

    [TestMethod]
    public void A_payload_with_a_name_twice_is_withheld_when_its_type_has_sensitive_values()
    {
        var json = JsonConvert.SerializeObject(new RoundTripShapes.DuplicateName());
        Assert.AreEqual("""{"Name":"public-a","Name":"secret-a"}""", json);

        AssertWithheld(typeof(RoundTripShapes.DuplicateName), json);
        var plain = MaskerFor(typeof(RoundTripShapes.DuplicateUnmarkedName));
        Assert.AreEqual("""{"Name":"public-b"}""", plain.Mask(nameof(RoundTripShapes.DuplicateUnmarkedName), JsonConvert.SerializeObject(new RoundTripShapes.DuplicateUnmarkedName())));
    }

    [TestMethod]
    [DataRow(60, false)]
    [DataRow(60, true)]
    [DataRow(80, false)]
    [DataRow(80, true)]
    public void A_mask_left_in_a_deep_payload_is_found(int levels, bool masked)
    {
        var json = Deep(levels).Replace("Jane", masked ? "***" : "Jane", StringComparison.Ordinal);
        var masker = MaskerFor(typeof(DeepEvent));

        Assert.AreEqual(masked, masker.ContainsRedactPlaceholder(nameof(DeepEvent), json));
        Assert.IsFalse(masker.Mask(nameof(DeepEvent), json).Contains("Jane", StringComparison.Ordinal));
    }

    public class Level { public Level? Next { get; set; } [Sensitive] public string? Name { get; set; } }
    public class DeepEvent : Event { public Level? M { get; set; } }

    private static string Deep(int levels)
    {
        var level = new Level { Name = "Jane" };
        for (var i = 0; i < levels; i++) level = new Level { Next = level };
        return JsonConvert.SerializeObject(new DeepEvent { M = level });
    }

    [Sensitive]
    public class WeakPrivateMark : Event
    {
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 2)][JsonProperty("pin")] private string Pin { get; set; } = "12345678";
        [Sensitive(Mode = MaskMode.Hash)][JsonProperty("code")] private string Code { get; set; } = "12345678";
        [Sensitive(Mode = MaskMode.PartialReveal, Reveal = 2)] public string Phone { get; set; } = "12345678";
    }

    [TestMethod]
    public void A_weaker_mark_on_a_private_member_does_not_show_more_than_its_class_does()
        => Assert.AreEqual("""{"pin":"***","code":"***","Phone":"******78","$piiMasked":true}""",
            MaskerFor(typeof(WeakPrivateMark)).Mask(nameof(WeakPrivateMark), JsonConvert.SerializeObject(new WeakPrivateMark())));

    // -------- The work one payload can ask for --------

    public class Ambiguous<T>
    {
        [JsonProperty("Next")] public Ambiguous<List<T>>? Left { get; set; }
        [JsonProperty("old")] public Ambiguous<T[]>? Next { get; set; }
        [Sensitive] public string? Name { get; set; }
    }

    public class AmbiguousEvent : Event { public Ambiguous<int>? M { get; set; } }

    private static string Nested(int levels)
    {
        var level = new JObject { ["Name"] = "Jane" };
        for (var i = 0; i < levels; i++) level = new JObject { ["Next"] = level };
        return new JObject { ["M"] = level }.ToString(Formatting.None);
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = false)]
    public void A_payload_that_takes_too_much_work_is_withheld_by_every_operation()
    {
        var before = GC.GetTotalMemory(forceFullCollection: true);

        foreach (var levels in new[] { 30, 45, 60 }) AssertWithheld(typeof(AmbiguousEvent), Nested(levels));

        Assert.IsTrue(GC.GetTotalMemory(forceFullCollection: true) - before < 100_000_000);
        StringAssert.Contains(MaskerFor(typeof(AmbiguousEvent)).Mask(nameof(AmbiguousEvent), Nested(4)), "\"Name\":\"***\"", StringComparison.Ordinal);
    }

    // Long, wide and as deep as a payload can be: all of it is read.
    [TestMethod]
    [Timeout(60000, CooperativeCancellation = false)]
    public void A_large_payload_is_masked_in_full()
    {
        var entries = new JObject();
        for (var i = 0; i < 100_000; i++) entries["k" + i] = new JObject { ["Secret"] = "s" + i, ["Public"] = i };
        var json = new JObject { ["M"] = entries }.ToString(Formatting.None);
        var masker = MaskerFor(typeof(SensitiveShapeTests.DictionaryOfObjects));

        Assert.IsTrue(masker.TryCollectSensitiveValues(nameof(SensitiveShapeTests.DictionaryOfObjects), json, out var values));
        Assert.AreEqual(100_000, values.Count);
    }

    private static void AssertWithheld(Type type, string json)
    {
        var masker = MaskerFor(type);
        Assert.AreEqual(EventJsonMasker.InvalidJsonMarker, masker.Mask(type.Name, json));
        Assert.AreEqual(EventJsonMasker.InvalidJsonMarker, masker.Redact(type.Name, json));
        Assert.IsFalse(masker.TryCollectSensitiveValues(type.Name, json, out _));
        Assert.IsTrue(masker.ContainsRedactPlaceholder(type.Name, json));
    }

    private static Dictionary<string, string> Leaves(string json)
        => JObject.Parse(json).Descendants().Where(token => token is JValue && token.Type is not (JTokenType.Null or JTokenType.Boolean))
            .ToDictionary(token => token.Path, token => token.Type == JTokenType.String ? (string)token! : token.ToString(Formatting.None));

    /// <summary>Creates an instance with a different value in every place, and remembers the ones under a mark.</summary>
    private sealed class Filler
    {
        private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private int _count = 10_000_000;

        public HashSet<string> Secrets { get; } = [];

        public object? Create(Type type, bool marked, int depth)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(string)) return Next(marked);
            if (type == typeof(int)) return int.Parse(Next(marked), System.Globalization.CultureInfo.InvariantCulture);
            if (type == typeof(object)) return Next(marked);
            if (type == typeof(JObject)) return new JObject { ["item"] = Next(marked) };
            if (type == typeof(JToken)) return new JArray(Next(marked), new JObject { ["x"] = Next(marked) });
            if (type.IsPrimitive || type.IsEnum || type == typeof(decimal) || type == typeof(Guid)) return Activator.CreateInstance(type);
            if (depth > 6 || type == typeof(Type) || type == typeof(Exception) || type == typeof(System.Globalization.CultureInfo)) return null;

            if (type.IsArray)
            {
                var array = Array.CreateInstance(type.GetElementType()!, Enumerable.Repeat(1, type.GetArrayRank()).ToArray());
                array.SetValue(Create(type.GetElementType()!, marked, depth + 1), new int[type.GetArrayRank()]);
                return array;
            }

            marked |= IsMarked(type);
            if (type.IsInterface)
            {
                if (type.IsGenericType && type.GetGenericArguments() is [var key, var item]) type = typeof(Dictionary<,>).MakeGenericType(key, item);
                else if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type)) type = typeof(List<>).MakeGenericType(type.GetGenericArguments());
                else if (type.DeclaringType?.GetNestedTypes().FirstOrDefault(candidate => candidate.IsClass && type.IsAssignableFrom(candidate)) is { } implementation) type = implementation;
                else return null;
            }

            if (type.Namespace == "System.Collections.Immutable") return Immutable(type, marked, depth);

            var instance = type.IsValueType || type.GetConstructor([]) != null ? Activator.CreateInstance(type)! : RuntimeHelpers.GetUninitializedObject(type);
            AddEntry(instance, type, marked, depth);
            for (var current = type; current != null && current != typeof(object) && current != typeof(Event) && !IsCollection(current); current = current.BaseType)
                Fill(instance, type, current, marked, depth);
            return instance;
        }

        private static bool IsCollection(Type type) => type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true && typeof(IEnumerable).IsAssignableFrom(type);

        private object Immutable(Type type, bool marked, int depth)
        {
            var arguments = type.GetGenericArguments();
            return type.GetMethod("Add")!.Invoke(type.GetField("Empty")!.GetValue(null), [KeyFor(arguments[0]), Create(arguments[1], marked, depth + 1)])!;
        }

        private static object KeyFor(Type type) => type == typeof(string) ? "key" : Activator.CreateInstance(type)!;

        private void AddEntry(object instance, Type type, bool marked, int depth)
        {
            foreach (var contract in type.GetInterfaces().Where(contract => contract.IsGenericType))
            {
                var arguments = contract.GetGenericArguments();
                if (contract.GetGenericTypeDefinition() == typeof(IDictionary<,>))
                {
                    contract.GetProperty("Item")!.SetValue(instance, Create(arguments[1], marked, depth + 1), [KeyFor(arguments[0])]);
                    return;
                }
            }

            foreach (var contract in type.GetInterfaces().Where(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(ICollection<>)))
            {
                contract.GetMethod("Clear")!.Invoke(instance, null);
                contract.GetMethod("Add")!.Invoke(instance, [Create(contract.GetGenericArguments()[0], marked, depth + 1)]);
            }
        }

        private void Fill(object instance, Type type, Type current, bool marked, int depth)
        {
            foreach (var property in current.GetProperties(Declared).Where(property => property.GetIndexParameters().Length == 0))
            {
                var field = new[] { $"<{property.Name}>k__BackingField", $"m_{property.Name}", char.ToLowerInvariant(property.Name[0]) + property.Name[1..] }
                    .Select(name => current.GetField(name, Declared)).FirstOrDefault(candidate => candidate != null);
                if (field == null && property.SetMethod == null) continue;

                var sensitive = marked || IsMarked(property) || type.GetInterfaces().Any(contract => contract.GetProperty(property.Name) is { } implemented && IsMarked(implemented));
                object? value;
                if (property.IsDefined(typeof(JsonExtensionDataAttribute)))
                {
                    var data = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), property.PropertyType.GetGenericArguments()[1]))!;
                    data["extra"] = property.PropertyType.GetGenericArguments()[1] == typeof(object) ? Next(sensitive) : new JValue(Next(sensitive));
                    value = data;
                }
                else
                {
                    value = Create(property.PropertyType, sensitive, depth + 1);
                }

                if (property.SetMethod != null) property.SetValue(instance, value);
                else field!.SetValue(instance, value);
            }

            foreach (var field in current.GetFields(Declared).Where(field => (field.IsPublic || field.IsDefined(typeof(JsonPropertyAttribute))) && !field.Name.StartsWith('<')))
            {
                // The field behind the property of its name holds what that property set.
                if (field.IsPublic) field.SetValue(instance, Create(field.FieldType, marked, depth + 1));
            }
        }

        private static bool IsMarked(MemberInfo member) => member.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null;

        private string Next(bool marked)
        {
            var value = (++_count).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (marked) Secrets.Add(value);
            return value;
        }
    }

    private sealed class ShapeEndpoint<T> : Endpoint where T : IEvent, new() { public ShapeEndpoint() { Produces<T>(); } }
    private sealed class ShapePlatform<T> : Platform where T : IEvent, new() { public ShapePlatform() { AddEndpoint(new ShapeEndpoint<T>()); } }

    private static EventJsonMasker MaskerFor(Type type)
        => new((IPlatform)Activator.CreateInstance(typeof(ShapePlatform<>).MakeGenericType(type))!);
}
