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

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>What the masker masks and collects for payloads made of the member names in many event types.</summary>
[TestClass]
public class MaskingBaselineTests
{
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
