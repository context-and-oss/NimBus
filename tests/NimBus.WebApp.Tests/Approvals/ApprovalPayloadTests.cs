#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.WebApp.Services.Approvals;

namespace NimBus.WebApp.Tests.Approvals;

/// <summary>
/// Spec 051 §3.5, §3.6: reading the values an approval request names from a stored payload, and
/// writing the values a person entered as the JSON each field's type takes.
/// </summary>
[TestClass]
public class ApprovalPayloadTests
{
    private enum Tier { Basic, Gold }

    private const string Stored =
        """{"Name":"Ada","Count":3,"Ratio":1.50,"Active":false,"Since":"2026-01-02T03:04:05.1234567+01:00","Nothing":null,"Address":{"City":"Aarhus"},"Tags":["a","b"]}""";

    [TestMethod]
    [DataRow(typeof(string), ApprovalValueKind.Text)]
    [DataRow(typeof(Guid), ApprovalValueKind.Text)]
    [DataRow(typeof(DateTime?), ApprovalValueKind.Text)]
    [DataRow(typeof(Tier), ApprovalValueKind.Text)]
    [DataRow(typeof(int), ApprovalValueKind.Number)]
    [DataRow(typeof(long?), ApprovalValueKind.Number)]
    [DataRow(typeof(decimal), ApprovalValueKind.Number)]
    [DataRow(typeof(double?), ApprovalValueKind.Number)]
    [DataRow(typeof(bool), ApprovalValueKind.Boolean)]
    [DataRow(typeof(bool?), ApprovalValueKind.Boolean)]
    [DataRow(null, ApprovalValueKind.Text)]
    public void The_kind_follows_the_fields_type(Type? type, ApprovalValueKind expected)
        => Assert.AreEqual(expected, ApprovalPayload.KindOf(type));

    [TestMethod]
    [DataRow("$.Name", "Ada")]
    [DataRow("$.Count", "3")]
    [DataRow("$.Ratio", "1.50")]
    [DataRow("$.Active", "false")]
    [DataRow("$.Since", "2026-01-02T03:04:05.1234567+01:00", DisplayName = "a date is read as it was stored")]
    [DataRow("$.Address.City", "Aarhus")]
    [DataRow("$.address.city", "Aarhus", DisplayName = "whatever the case")]
    [DataRow("$.Nothing", null, DisplayName = "null")]
    [DataRow("$.Missing", null)]
    [DataRow("$.Address.Missing", null)]
    [DataRow("$.Name.Deeper", null, DisplayName = "under a value")]
    [DataRow("$.Address", null, DisplayName = "an object is no value")]
    [DataRow("$.Tags", null, DisplayName = "a list is no value")]
    public void A_value_is_read_as_text(string path, string? expected)
        => Assert.AreEqual(expected, ApprovalPayload.ReadValue(ApprovalPayload.Parse(Stored), path));

    [TestMethod]
    [DataRow(null)]
    [DataRow(" ")]
    [DataRow("not json")]
    [DataRow("[1,2]")]
    [DataRow("\"text\"")]
    public void A_payload_that_is_no_json_object_parses_as_none(string? payload)
    {
        Assert.IsNull(ApprovalPayload.Parse(payload));
        Assert.IsNull(ApprovalPayload.ReadValue(null, "$.Name"));
    }

    [TestMethod]
    [DataRow("DK", typeof(string), JTokenType.String, "DK")]
    [DataRow("42", typeof(string), JTokenType.String, "42", DisplayName = "digits stay text in a text field")]
    [DataRow("42", typeof(int), JTokenType.Integer, "42")]
    [DataRow("-7", typeof(long?), JTokenType.Integer, "-7")]
    [DataRow("12.50", typeof(decimal), JTokenType.Float, "12.50")]
    [DataRow("3", typeof(double), JTokenType.Integer, "3")]
    [DataRow("true", typeof(bool), JTokenType.Boolean, "True")]
    [DataRow("FALSE", typeof(bool?), JTokenType.Boolean, "False")]
    [DataRow("2026-12-01T10:00:00Z", typeof(DateTime), JTokenType.String, "2026-12-01T10:00:00Z")]
    [DataRow("2026-12-01", typeof(DateTime?), JTokenType.String, "2026-12-01")]
    [DataRow("6f9619ff-8b86-d011-b42d-00c04fc964ff", typeof(Guid), JTokenType.String, "6f9619ff-8b86-d011-b42d-00c04fc964ff")]
    [DataRow("Gold", typeof(Tier), JTokenType.String, "Gold", DisplayName = "an enum by name")]
    [DataRow("1", typeof(Tier), JTokenType.Integer, "1", DisplayName = "an enum by number, as the payload carries it")]
    [DataRow("anything", null, JTokenType.String, "anything", DisplayName = "an unknown type takes text")]
    public void A_typed_value_becomes_the_json_the_field_takes(string text, Type? type, JTokenType expectedType, string expected)
    {
        Assert.IsTrue(ApprovalPayload.TryConvert(text, type, out var value, out var problem), problem);

        Assert.AreEqual(expectedType, value.Type);
        Assert.AreEqual(expected, Convert.ToString(value.Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.IsNull(problem);
    }

    [TestMethod]
    [DataRow("many", typeof(int), "not a number")]
    [DataRow("1,5", typeof(decimal), "not a number", DisplayName = "a decimal comma")]
    [DataRow("2.5", typeof(int), "not a valid", DisplayName = "a fraction for a whole number")]
    [DataRow("99999999999", typeof(int), "not a valid", DisplayName = "too large for the field")]
    [DataRow("yes", typeof(bool), "true or false")]
    [DataRow("someday", typeof(DateTime), "not a valid date")]
    [DataRow("not-a-guid", typeof(Guid), "not a valid GUID")]
    [DataRow("Platinum", typeof(Tier), "not a valid value of Tier")]
    public void A_value_the_field_cannot_read_is_refused_with_why(string text, Type type, string expected)
    {
        Assert.IsFalse(ApprovalPayload.TryConvert(text, type, out _, out var problem));

        StringAssert.Contains(problem, expected, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Only_the_entered_paths_change_and_the_rest_is_sent_as_it_was_stored()
    {
        var payload = ApprovalPayload.Parse(Stored)!;

        var applied = ApprovalPayload.TryApply(payload,
            [("$.Name", new JValue("Grace")), ("$.address.city", new JValue("Odense")), ("$.New", new JValue(5))], out var patched, out var missing);

        Assert.IsTrue(applied);
        Assert.IsNull(missing);
        var json = ApprovalPayload.Serialize(patched);
        Assert.AreEqual(
            """{"Name":"Grace","Count":3,"Ratio":1.50,"Active":false,"Since":"2026-01-02T03:04:05.1234567+01:00","Nothing":null,"Address":{"City":"Odense"},"Tags":["a","b"],"New":5}""",
            json);
        // The stored spelling won: no second property beside the first.
        Assert.AreEqual(1, ((JObject)patched["Address"]!).Properties().Count());
        // The original was not touched.
        Assert.AreEqual("Ada", (string?)payload["Name"]);
    }

    [TestMethod]
    public void A_number_keeps_every_digit_it_was_stored_with()
    {
        const string stored = """{"Amount":12345678901234567.8900,"Huge":1e40,"Name":"x"}""";

        Assert.IsTrue(ApprovalPayload.TryApply(ApprovalPayload.Parse("""{"Amount":12345678901234567.8900,"Name":"x"}""")!,
            [("$.Name", new JValue("y"))], out var patched, out _));
        Assert.AreEqual("""{"Amount":12345678901234567.8900,"Name":"y"}""", ApprovalPayload.Serialize(patched));
        // A number no decimal holds still parses.
        Assert.AreEqual("x", ApprovalPayload.ReadValue(ApprovalPayload.Parse(stored), "$.Name"));
    }

    [TestMethod]
    [DataRow("$.Missing.City", DisplayName = "no such object")]
    [DataRow("$.Nothing.City", DisplayName = "the object is null")]
    [DataRow("$.Name.City", DisplayName = "the parent is a value")]
    [DataRow("$.Tags.City", DisplayName = "the parent is a list")]
    public void A_value_whose_parent_object_is_missing_is_not_written(string path)
    {
        var applied = ApprovalPayload.TryApply(ApprovalPayload.Parse(Stored)!, [(path, new JValue("x"))], out _, out var missing);

        Assert.IsFalse(applied);
        Assert.AreEqual(path, missing);
    }

    [TestMethod]
    [DataRow("fine text", null)]
    [DataRow("line one\nline two\ttabbed", null)]
    [DataRow("", "is required")]
    [DataRow("   ", "is required")]
    [DataRow("bell\u0007", "control characters")]
    [DataRow("Failed.\n   at Crm.Mapper.Map() in Mapper.cs:line 4", "stack trace")]
    public void Free_text_is_plain_bounded_text(string text, string? expected)
    {
        var problem = ApprovalText.Check("summary", text, 100);

        if (expected is null)
            Assert.IsNull(problem);
        else
            StringAssert.Contains(problem, expected, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Free_text_longer_than_its_limit_is_refused()
        => StringAssert.Contains(ApprovalText.Check("fields[0].reason", new string('x', 21), 20), "at most 20", StringComparison.Ordinal);

    [TestMethod]
    public void Scrubbing_replaces_the_messages_sensitive_values_longest_first_and_redacts_credentials()
    {
        var scrubbed = ApprovalText.Scrub("jane@example.com wrote to jane; SharedAccessKey=abc123 was pasted.", ["jane", "jane@example.com", " "], 200);

        Assert.AreEqual("*** wrote to ***; SharedAccessKey=[redacted] was pasted.", scrubbed);
    }

    [TestMethod]
    [DataRow(null, null)]
    [DataRow("  ", null)]
    [DataRow("  Checked.\u0007 ", "Checked.")]
    [DataRow("two\nlines", "two\nlines")]
    public void A_reviewers_note_is_trimmed_plain_text(string? note, string? expected)
        => Assert.AreEqual(expected, ApprovalText.Note(note));

    [TestMethod]
    public void A_reviewers_note_is_bounded()
        => Assert.AreEqual(ApprovalText.MaxNoteLength, ApprovalText.Note(new string('x', 5000))!.Length);
}
