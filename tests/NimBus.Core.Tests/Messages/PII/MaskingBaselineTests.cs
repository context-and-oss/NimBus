#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static NimBus.Core.Tests.Messages.PII.MaskingBaselineShapes;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>A payload that can be read in more than one way is masked for every reading, by the strictest mark.</summary>
[TestClass]
public class MaskingBaselineTests
{
    [TestMethod]
    [DataRow(typeof(ObjectBagEvent), """{"M":{"Owner":{"Name":"12345678","Code":"A"}}}""", "M.Owner.Name", "***", DisplayName = "A dictionary class written as an object is read by its members")]
    [DataRow(typeof(ObjectBagEvent), """{"M":{"Owner":{"Name":"x","Code":"12345678"}}}""", "M.Owner.Code", "12345678", DisplayName = "and not by its entries")]
    [DataRow(typeof(ObjectListEvent), """{"M":{"owner":{"name":"12345678"}}}""", "M.owner.name", "***", DisplayName = "A list class written as an object is read by its members")]
    [DataRow(typeof(PlainBagEvent), """{"M":{"Owner":{"Name":"12345678"}}}""", "M.Owner.Name", "***", DisplayName = "A dictionary class's own property")]
    [DataRow(typeof(PlainBagEvent), """{"M":{"Owner":{"Code":"12345678"}}}""", "M.Owner.Code", "***", DisplayName = "or an entry under that key")]
    [DataRow(typeof(PartialRowsEvent), """{"M":[{"Contact":{"Name":"12345678"}}]}""", "M[0].Contact.Name", "***", DisplayName = "A nested mark wins over the list class's")]
    [DataRow(typeof(PartialRowsEvent), """{"M":[{"Contact":{"City":"12345678"}}]}""", "M[0].Contact.City", "****5678", DisplayName = "The list class's mark reaches unmarked nested members")]
    [DataRow(typeof(RedactRowsEvent), """{"M":[{"Contact":{"Phone":"12345678"}}]}""", "M[0].Contact.Phone", "****5678", DisplayName = "A nested mark wins over the list class's, the other way round")]
    [DataRow(typeof(PartialMapEvent), """{"M":{"a":{"Contact":{"Name":"12345678"}}}}""", "M.a.Contact.Name", "***", DisplayName = "A nested mark in a marked dictionary class")]
    [DataRow(typeof(RedactMapEvent), """{"M":{"a":{"Contact":{"Phone":"12345678"}}}}""", "M.a.Contact.Phone", "***", DisplayName = "A marked dictionary class covers a weaker nested mark")]
    [DataRow(typeof(FieldAliasEvent), """{"Name":"12345678"}""", "Name", "***", DisplayName = "A field's JSON name that is a marked property's name")]
    [DataRow(typeof(PropertyAliasEvent), """{"contact":{"Name":"12345678"}}""", "contact.Name", "***", DisplayName = "A property's JSON name that is another property's name")]
    [DataRow(typeof(BackingFieldEvent), """{"value":"12345678"}""", "value", "***", DisplayName = "A serialized field behind a marked property")]
    [DataRow(typeof(ModeAliasEvent), """{"Iban":"12345678"}""", "Iban", "******78", DisplayName = "The strictest of two marks applies")]
    [DataRow(typeof(ShadowingEvent), """{"M":{"Value":{"City":"12345678"}}}""", "M.Value.City", "***", DisplayName = "A marked property hidden by one of another type")]
    [DataRow(typeof(HidingEvent), """{"M":{"value":{"number":"12345678"}}}""", "M.value.number", "***", DisplayName = "The marks inside the type that hides a property")]
    [DataRow(typeof(HidingEvent), """{"M":{"Value":{"Country":"12345678"}}}""", "M.Value.Country", "12345678", DisplayName = "An unmarked property hidden by one of another type")]
    [DataRow(typeof(HidingEvent), """{"M":{"Late":"12345678"}}""", "M.Late", "***", DisplayName = "A marked property that hides one of another type")]
    [DataRow(typeof(HidingEvent), """{"M":{"Same":"12345678"}}""", "M.Same", "***", DisplayName = "A marked property hidden by one of the same type")]
    [DataRow(typeof(ValueStructEvent), """{"M":{"Value":{"Secret":"12345678"}}}""", "M.Value.Secret", "***", DisplayName = "A nullable struct written as its wrapper")]
    [DataRow(typeof(ValueStructEvent), """{"M":{"Value":1,"Secret":"12345678"}}""", "M.Secret", "***", DisplayName = "A nullable struct with a member named as the wrapper's")]
    [DataRow(typeof(MarkedExtensionEvent), """{"display_name":"a","Name":"12345678"}""", "Name", "***", DisplayName = "An extension entry named as a renamed property")]
    [DataRow(typeof(MarkedExtensionEvent), """{"display_name":"12345678","Name":"a"}""", "display_name", "12345678", DisplayName = "The renamed property beside it stays")]
    [DataRow(typeof(MarkedExtensionEvent), """{"display_name":"a","DISPLAY_NAME":"12345678"}""", "DISPLAY_NAME", "***", DisplayName = "An extension entry that differs in casing only")]
    [DataRow(typeof(MarkedExtensionEvent), """{"Display_Name":"12345678"}""", "Display_Name", "***", DisplayName = "An extension entry named as an omitted member, in another casing")]
    [DataRow(typeof(MarkedExtensionEvent), """{"Dropped":"12345678"}""", "Dropped", "***", DisplayName = "An extension entry named as an ignored property")]
    [DataRow(typeof(MarkedClassExtensionEvent), """{"M":{"other":"12345678"}}""", "M.other", "***", DisplayName = "Extension data in a marked class takes the stricter mark")]
    public void Every_reading_of_a_name_is_masked(Type type, string json, string path, string expected)
    {
        var masker = MaskerFor(type);
        var masked = expected != "12345678";

        Assert.AreEqual(expected, (string?)JObject.Parse(masker.Mask(type.Name, json)).SelectToken(path));
        Assert.AreEqual(masked ? "***" : expected, (string?)JObject.Parse(masker.Redact(type.Name, json)).SelectToken(path));
        Assert.IsTrue(masker.TryCollectSensitiveValues(type.Name, json, out var values));
        Assert.AreEqual(masked ? 1 : 0, values.Count(value => value == "12345678"), "Collected once when masked.");
        Assert.AreEqual(masked, masker.ContainsRedactPlaceholder(type.Name, json.Replace("12345678", "***", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void The_strictest_of_two_marks_is_the_one_that_shows_least_of_the_value()
        => Assert.AreEqual("***", (string?)JObject.Parse(MaskerFor(typeof(ModeAliasEvent)).Mask(nameof(ModeAliasEvent), """{"Iban":"1234"}""")).SelectToken("Iban"),
            "The last 6 characters of 4 are never shown, so the last 2 are not either.");

    // Each level can be read in two ways, or has a type of its own.
    [TestMethod]
    [Timeout(20000, CooperativeCancellation = false)]
    [DataRow(typeof(LeftRightEvent), DisplayName = "Two types that lead to each other")]
    [DataRow(typeof(GrowingEvent), DisplayName = "A generic type that grows as it nests")]
    public void A_deep_payload_is_masked_to_the_end(Type type)
    {
        var level = new JObject { ["Code"] = "12345678" };
        for (var i = 0; i < 60; i++) level = new JObject { ["Next"] = level };

        var masked = MaskerFor(type).Mask(type.Name, new JObject { ["M"] = level }.ToString());

        Assert.IsFalse(masked.Contains("12345678", StringComparison.Ordinal), masked);
    }

    /// <summary>masking-baseline.json says how it was made. The masker may hide more than it lists, never less.</summary>
    [TestMethod]
    public void Nothing_that_was_masked_or_collected_before_is_left_out()
    {
        using var stream = typeof(MaskingBaselineTests).Assembly.GetManifestResourceStream("masking-baseline.json")!;
        using var reader = new StreamReader(stream);
        var cases = (JArray)JObject.Parse(reader.ReadToEnd())["cases"]!;
        Assert.AreEqual(162, cases.Count);

        var problems = new List<string>();
        foreach (var entry in cases)
        {
            var type = typeof(MaskingBaselineShapes).GetNestedType((string)entry["type"]!)!;
            var masker = MaskerFor(type);
            var payload = entry["payload"]!.ToString(Formatting.None);
            var masked = Leaves(masker.Mask(type.Name, payload));
            var redacted = Leaves(masker.Redact(type.Name, payload));
            Assert.IsTrue(masker.TryCollectSensitiveValues(type.Name, payload, out var collected));
            var after = Leaves(payload).Select((value, index) => (value, index)).ToDictionary(leaf => leaf.value, leaf => (Masked: masked[leaf.index], Redacted: redacted[leaf.index]));

            foreach (var group in ((JObject)entry["masked"]!).Properties())
            {
                foreach (var value in group.Value.Select(token => (string)token!))
                {
                    var (mask, redaction) = after[value];
                    if (Shown(value, mask) > Shown(group.Name) || redaction != "***" || !collected.Contains(value))
                        problems.Add($"{type.Name} {value}: was {group.Name}, is {mask}, {redaction}, collected {collected.Contains(value)} in {payload}");

                    var leftover = JObject.Parse(payload);
                    foreach (var leaf in leftover.Descendants().OfType<JValue>().Where(leaf => leaf.Type == JTokenType.String && (string?)leaf == value).ToList()) leaf.Value = "***";
                    if (!masker.ContainsRedactPlaceholder(type.Name, leftover.ToString(Formatting.None)))
                        problems.Add($"{type.Name} {value}: a mask in its place is not found in {payload}");
                }
            }
        }

        Assert.AreEqual(string.Empty, string.Join(System.Environment.NewLine, problems.Take(10)), $"{problems.Count} values");
    }

    private static List<string> Leaves(string json)
        => JObject.Parse(json).Descendants().OfType<JValue>().Where(value => value.Type == JTokenType.String).Select(value => (string)value!).ToList();

    // Nothing, a hash, or the number of last characters.
    private static int Shown(string how) => how switch { "***" => 0, "hash" => 1, _ => 1 + int.Parse(how.AsSpan("last ".Length), CultureInfo.InvariantCulture) };
    private static int Shown(string value, string mask) => mask == "***" ? 0 : mask == value ? int.MaxValue : mask.Length == 64 ? 1 : 1 + mask.TrimStart('*').Length;

    private sealed class ShapeEndpoint<T> : Endpoint where T : IEvent, new() { public ShapeEndpoint() { Produces<T>(); } }
    private sealed class ShapePlatform<T> : Platform where T : IEvent, new() { public ShapePlatform() { AddEndpoint(new ShapeEndpoint<T>()); } }

    private static EventJsonMasker MaskerFor(Type type)
        => new((IPlatform)Activator.CreateInstance(typeof(ShapePlatform<>).MakeGenericType(type))!);
}
