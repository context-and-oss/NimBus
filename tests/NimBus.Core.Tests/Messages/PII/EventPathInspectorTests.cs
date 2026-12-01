#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NimBus.Core.Tests.Messages.PII;

/// <summary>
/// <see cref="EventPathInspector"/> tells whether a dotted payload path names one value that is
/// not sensitive (Spec 051 §4). It resolves names as the masker does, so the two agree.
/// </summary>
[TestClass]
public class EventPathInspectorTests
{
    public enum Tier { Basic, Gold }

    public class Address
    {
        public string Street { get; set; } = null!;

        [Sensitive]
        public string Door { get; set; } = null!;
    }

    [Sensitive]
    public class SecretBlock
    {
        public string Code { get; set; } = null!;
    }

    public class AccountCreated : Event
    {
        public string Name { get; set; } = null!;

        [JsonProperty("country_code")]
        public string CountryCode { get; set; } = null!;

        public int Employees { get; set; }

        public decimal? Revenue { get; set; }

        public bool Active { get; set; }

        public DateTime Since { get; set; }

        public Guid AccountId { get; set; }

        public Tier Tier { get; set; }

        [Sensitive]
        public string Cpr { get; set; } = null!;

        public Address Address { get; set; } = null!;

        [Sensitive]
        public Address Home { get; set; } = null!;

        public SecretBlock Secret { get; set; } = null!;

        public List<string> Tags { get; set; } = null!;

        public Dictionary<string, string> Extra { get; set; } = null!;

        public JObject Raw { get; set; } = null!;

        [JsonConverter(typeof(UpperConverter))]
        public string Shouted { get; set; } = null!;
    }

    [Sensitive]
    public class AllSecret : Event
    {
        public string Name { get; set; } = null!;
    }

    public sealed class UpperConverter : JsonConverter<string>
    {
        public override string? ReadJson(JsonReader reader, Type objectType, string? existingValue, bool hasExistingValue, JsonSerializer serializer)
            => ((string?)reader.Value)?.ToLowerInvariant();

        public override void WriteJson(JsonWriter writer, string? value, JsonSerializer serializer)
            => writer.WriteValue(value?.ToUpperInvariant());
    }

    [TestMethod]
    [DataRow("$.Name", DisplayName = "string")]
    [DataRow("$.name", DisplayName = "name in another case")]
    [DataRow("$.country_code", DisplayName = "JSON property name")]
    [DataRow("$.Employees", DisplayName = "int")]
    [DataRow("$.Revenue", DisplayName = "nullable decimal")]
    [DataRow("$.Active", DisplayName = "bool")]
    [DataRow("$.Since", DisplayName = "DateTime")]
    [DataRow("$.AccountId", DisplayName = "Guid")]
    [DataRow("$.Tier", DisplayName = "enum")]
    [DataRow("$.Address.Street", DisplayName = "nested value")]
    public void A_path_to_one_plain_value_is_a_value(string path)
        => Assert.AreEqual(EventPathKind.Value, EventPathInspector.Inspect(typeof(AccountCreated), path));

    [TestMethod]
    [DataRow("$.Cpr", DisplayName = "sensitive property")]
    [DataRow("$.Address.Door", DisplayName = "sensitive nested property")]
    [DataRow("$.Home.Street", DisplayName = "under a sensitive property")]
    [DataRow("$.Secret.Code", DisplayName = "in a sensitive class")]
    public void A_path_to_a_sensitive_value_is_sensitive(string path)
        => Assert.AreEqual(EventPathKind.Sensitive, EventPathInspector.Inspect(typeof(AccountCreated), path));

    public class StatusBase : Event
    {
        public string Status { get; set; } = null!;
    }

    public class StatusHidden : StatusBase
    {
        public new string Status { get; set; } = null!;

        [JsonIgnore]
        public string Internal { get; set; } = null!;
    }

    [TestMethod]
    public void A_path_must_use_the_name_the_payload_carries()
    {
        Assert.AreEqual(EventPathKind.Unknown, EventPathInspector.Inspect(typeof(AccountCreated), "$.CountryCode"),
            "CountryCode is serialized as country_code, so $.CountryCode names nothing in the payload.");
        Assert.AreEqual(EventPathKind.Value, EventPathInspector.Inspect(typeof(AccountCreated), "$.Country_Code"));
    }

    [TestMethod]
    public void An_ignored_property_is_unknown()
        => Assert.AreEqual(EventPathKind.Unknown, EventPathInspector.Inspect(typeof(StatusHidden), "$.Internal"));

    [TestMethod]
    public void A_property_hidden_with_new_resolves_without_throwing()
        => Assert.AreEqual(EventPathKind.Value, EventPathInspector.Inspect(typeof(StatusHidden), "$.Status"));

    [TestMethod]
    [DataRow("$.name", "$.Name", DisplayName = "case")]
    [DataRow("$.COUNTRY_CODE", "$.country_code", DisplayName = "JSON name")]
    [DataRow("$.address.street", "$.Address.Street", DisplayName = "nested")]
    public void A_value_path_is_given_in_the_payload_spelling(string path, string canonical)
    {
        Assert.AreEqual(EventPathKind.Value, EventPathInspector.Inspect(typeof(AccountCreated), path, out var spelled));
        Assert.AreEqual(canonical, spelled);
    }

    [TestMethod]
    public void A_path_in_a_sensitive_event_class_is_sensitive()
        => Assert.AreEqual(EventPathKind.Sensitive, EventPathInspector.Inspect(typeof(AllSecret), "$.Name"));

    [TestMethod]
    [DataRow("$.Address", DisplayName = "object")]
    [DataRow("$.Tags", DisplayName = "list")]
    [DataRow("$.Extra", DisplayName = "dictionary")]
    public void A_path_to_an_object_or_a_collection_is_not_a_value(string path)
        => Assert.AreEqual(EventPathKind.NotAValue, EventPathInspector.Inspect(typeof(AccountCreated), path));

    [TestMethod]
    [DataRow("$.Missing", DisplayName = "no such property")]
    [DataRow("$.Name.Length", DisplayName = "below a value")]
    [DataRow("$.Tags.Count", DisplayName = "below a collection")]
    [DataRow("$.Raw.Anything", DisplayName = "below a JObject")]
    [DataRow("$.Raw", DisplayName = "a JObject")]
    [DataRow("$.Shouted", DisplayName = "a custom converter")]
    [DataRow("Name", DisplayName = "not a dotted path")]
    [DataRow("$.Tags[0]", DisplayName = "an index")]
    [DataRow("", DisplayName = "empty")]
    public void A_path_that_cannot_be_resolved_is_unknown(string path)
        => Assert.AreEqual(EventPathKind.Unknown, EventPathInspector.Inspect(typeof(AccountCreated), path));

    [TestMethod]
    [DataRow("$.Name", typeof(string))]
    [DataRow("$.Employees", typeof(int))]
    [DataRow("$.Revenue", typeof(decimal), DisplayName = "a nullable value gives its underlying type")]
    [DataRow("$.Active", typeof(bool))]
    [DataRow("$.Since", typeof(DateTime))]
    [DataRow("$.AccountId", typeof(Guid))]
    [DataRow("$.Tier", typeof(Tier))]
    [DataRow("$.Address.Street", typeof(string))]
    public void A_value_gives_the_type_it_is_read_into(string path, Type expected)
    {
        var kind = EventPathInspector.Inspect(typeof(AccountCreated), path, out var canonical, out var valueType);

        Assert.AreEqual(EventPathKind.Value, kind);
        Assert.AreEqual(path, canonical);
        Assert.AreEqual(expected, valueType);
    }

    [TestMethod]
    [DataRow("$.Cpr", DisplayName = "sensitive")]
    [DataRow("$.Address", DisplayName = "an object")]
    [DataRow("$.NoSuchField", DisplayName = "unknown")]
    public void Anything_but_a_value_gives_no_type(string path)
    {
        var kind = EventPathInspector.Inspect(typeof(AccountCreated), path, out var canonical, out var valueType);

        Assert.AreNotEqual(EventPathKind.Value, kind);
        Assert.IsNull(canonical);
        Assert.IsNull(valueType);
    }
}
