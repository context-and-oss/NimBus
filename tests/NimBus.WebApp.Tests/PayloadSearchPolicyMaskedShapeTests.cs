#pragma warning disable CA1707, CA2007
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;
using NimBus.WebApp.Services;
using Endpoint = NimBus.Core.Endpoints.Endpoint;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Where the payload search rule says that a contract has no sensitive member, the masker masks nothing
/// in a stored payload of that contract. Each case is one shape of contract, named for the shape.
/// </summary>
[TestClass]
public class PayloadSearchPolicyMaskedShapeTests
{
    private const string Secret = "alex@example.com";
    private const string Email = $$$"""{"Email":"{{{Secret}}}"}""";
    private const string ContactEmail = $$$"""{"Contact":{"Email":"{{{Secret}}}"}}""";

    [TestMethod]
    [DataRow(typeof(SensitivePropertyHidesPlainBaseProperty), Email)]
    [DataRow(typeof(PlainOverrideOfSensitiveVirtualProperty), Email)]
    [DataRow(typeof(SensitiveIndexer), $$$"""{"Item":"{{{Secret}}}"}""")]
    [DataRow(typeof(SensitivePropertyOnFieldsSerializedClass), Email)]
    [DataRow(typeof(SensitivePropertyOnFieldsSerializedNestedClass), ContactEmail)]
    [DataRow(typeof(SensitivePropertyOnCollectionClass), $$$"""{"Contacts":{"Owner":"{{{Secret}}}"}}""")]
    [DataRow(typeof(StructWithSensitivePropertyOnCollectionClass), $$$"""{"Contacts":{"Owner":{"Email":"{{{Secret}}}"} } }""")]
    [DataRow(typeof(SensitiveElementOfCollectionSerializedAsObject), $$$"""{"Contacts":[{"Email":"{{{Secret}}}"}]}""")]
    [DataRow(typeof(SensitiveElementOfMultidimensionalArray), $$$"""{"Contacts":[{"Email":"{{{Secret}}}"}]}""")]
    [DataRow(typeof(SensitiveElementOfArraySegment), $$$"""{"Contacts":[{"Email":"{{{Secret}}}"}]}""")]
    [DataRow(typeof(SensitivePropertyOnClassWithTypeConverter), ContactEmail)]
    [DataRow(typeof(RetiredPropertyWithItsJsonName), $$$"""{"contact_email":"{{{Secret}}}"}""")]
    public void Masked_shape_requires_pii(Type eventType, string storedPayload)
    {
        Assert.IsFalse(Mask(eventType, storedPayload).Contains(Secret, StringComparison.Ordinal), "The masker masks this shape.");

        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(NewReceiver(eventType)));
        Assert.IsFalse(PayloadSearchPolicy.IsNonSensitive(eventType), "Search and error text use one rule.");
    }

    [TestMethod]
    public void Plain_property_that_hides_a_sensitive_base_property_is_neither_masked_nor_counted()
    {
        var eventType = typeof(PlainPropertyHidesSensitiveBaseProperty);

        Assert.IsTrue(Mask(eventType, Email).Contains(Secret, StringComparison.Ordinal), "The masker finds the derived property.");

        CollectionAssert.AreEqual(new[] { eventType.Name }, PayloadSearchPolicy.GetNonSensitiveReceivedTypes(NewReceiver(eventType)));
        Assert.IsTrue(PayloadSearchPolicy.IsNonSensitive(eventType));
    }

    [TestMethod]
    public void Retired_property_without_its_json_name_is_not_masked_but_counts()
    {
        var eventType = typeof(RetiredPropertyWithoutItsJsonName);

        Assert.IsTrue(Mask(eventType, $$$"""{"contact_email":"{{{Secret}}}"}""").Contains(Secret, StringComparison.Ordinal),
            "The masker can't match the stored name to the property.");

        Assert.IsFalse(PayloadSearchPolicy.IsNonSensitive(eventType));
    }

    [TestMethod]
    [DataRow(typeof(ContractWithDuplicateJsonNames))]
    [DataRow(typeof(ContractWithUnserializedMemberOfDuplicateJsonNames))]
    public void Contract_that_cannot_be_resolved_requires_pii(Type eventType)
    {
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(NewReceiver(eventType)));
        Assert.IsFalse(PayloadSearchPolicy.IsNonSensitive(eventType));
    }

    [TestMethod]
    [DataRow(typeof(ExpandingGenericProperty))]
    [DataRow(typeof(BranchingExpandingGenericProperty))]
    public void Generic_member_that_expands_without_end_requires_pii(Type eventType)
    {
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(NewReceiver(eventType)));
        Assert.IsFalse(PayloadSearchPolicy.IsNonSensitive(eventType));
    }

    [TestMethod]
    public void Generic_field_that_expands_without_end_requires_pii()
    {
        Assert.IsNull(PayloadSearchPolicy.GetNonSensitiveReceivedTypes(NewReceiver(typeof(ExpandingGenericField))));
        Assert.IsFalse(PayloadSearchPolicy.IsNonSensitive(typeof(ExpandingGenericField)));
    }

    [TestMethod]
    [DataRow(typeof(PlainFrameworkMembers))]
    [DataRow(typeof(PlainSelfReference))]
    public void Plain_shape_is_allowed(Type eventType)
        => CollectionAssert.AreEqual(new[] { eventType.Name }, PayloadSearchPolicy.GetNonSensitiveReceivedTypes(NewReceiver(eventType)));

    private static string Mask(Type eventType, string payload)
        => new EventJsonMasker(new ReceiverPlatform(NewReceiver(eventType))).Mask(eventType.Name, payload);

    private static Endpoint NewReceiver(Type eventType)
        => (Endpoint)Activator.CreateInstance(typeof(Receiver<>).MakeGenericType(eventType))!;

    public class PlainEmail : Event { public string Email { get; set; } = ""; }
    public class SensitiveEmail : Event { [Sensitive] public string Email { get; set; } = ""; }
    public class SensitiveVirtualEmail : Event { [Sensitive] public virtual string Email { get; set; } = ""; }
    public struct SensitiveContact { [Sensitive] public string Email { get; set; } }

    public class SensitivePropertyHidesPlainBaseProperty : PlainEmail { [Sensitive, JsonIgnore] public new string Email { get; set; } = ""; }
    public class PlainPropertyHidesSensitiveBaseProperty : SensitiveEmail { public new string Email { get; set; } = ""; }
    public class PlainOverrideOfSensitiveVirtualProperty : SensitiveVirtualEmail { [JsonIgnore] public override string Email { get; set; } = ""; }

    public class SensitiveIndexer : Event
    {
        [Sensitive] public string this[string key] { get => key; set => _ = value; }
    }

    [JsonObject(MemberSerialization.Fields)]
    public class SensitivePropertyOnFieldsSerializedClass : Event { [Sensitive] public string Email { get; set; } = ""; }
    public class SensitivePropertyOnFieldsSerializedNestedClass : Event { public FieldsSerializedContact? Contact { get; set; } }
    [JsonObject(MemberSerialization.Fields)]
    public class FieldsSerializedContact { [Sensitive] public string Email { get; set; } = ""; }

    public class SensitivePropertyOnCollectionClass : Event { public OwnedContacts? Contacts { get; set; } }
    public class OwnedContacts : List<string> { [Sensitive] public string Owner { get; set; } = ""; }

    public class StructWithSensitivePropertyOnCollectionClass : Event { public StructOwnedContacts? Contacts { get; set; } }
    public class StructOwnedContacts : List<string> { public SensitiveContact Owner { get; set; } }

    public class SensitiveElementOfCollectionSerializedAsObject : Event { public ContactBook? Contacts { get; set; } }
    [JsonObject]
    public class ContactBook : IEnumerable<SensitiveContact>
    {
        public string Title { get; set; } = "";
        public IEnumerator<SensitiveContact> GetEnumerator() => Enumerable.Empty<SensitiveContact>().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class SensitiveElementOfMultidimensionalArray : Event { public FieldsSerializedContact[,]? Contacts { get; set; } }
    public class SensitiveElementOfArraySegment : Event { public ArraySegment<FieldsSerializedContact> Contacts { get; set; } }

    public class SensitivePropertyOnClassWithTypeConverter : Event { public ConvertedContact? Contact { get; set; } }
    [TypeConverter(typeof(ContactConverter))]
    public class ConvertedContact { [Sensitive] public string Email { get; set; } = ""; }
    public class ContactConverter : TypeConverter
    {
        public override bool CanConvertTo(ITypeDescriptorContext? context, Type? destinationType) => destinationType == typeof(string);
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) => sourceType == typeof(string);
        public override object? ConvertTo(ITypeDescriptorContext? context, CultureInfo? culture, object? value, Type destinationType)
            => (value as ConvertedContact)?.Email;
    }

    public class RetiredPropertyWithItsJsonName : Event { [Sensitive, JsonProperty("contact_email"), JsonIgnore] public string Email { get; set; } = ""; }
    public class RetiredPropertyWithoutItsJsonName : Event { [Sensitive, JsonIgnore] public string Email { get; set; } = ""; }

    public class ContractWithDuplicateJsonNames : Event
    {
        [JsonProperty("label")] public string First { get; set; } = "";
        [JsonProperty("label")] public string Second { get; set; } = "";
    }
    public class ContractWithUnserializedMemberOfDuplicateJsonNames : Event { [JsonIgnore] public ContractWithDuplicateJsonNames? Details { get; set; } }

    public interface INode<T> { INode<INode<T>>? Next { get; } }
    public class ExpandingGenericProperty : Event { public INode<int>? Root { get; set; } }
    public interface IBranch<T> { IBranch<IBranch<T>>? Left { get; } IBranch<List<T>>? Right { get; } }
    public class BranchingExpandingGenericProperty : Event { public IBranch<int>? Root { get; set; } }
#pragma warning disable CA1051 // Reached through the JSON contract only: the public properties don't lead to it.
    public class FieldNode<T> { public FieldNode<FieldNode<T>>? Next; }
    public class ExpandingGenericField : Event { public FieldNode<int>? Root; }
#pragma warning restore CA1051

    public class PlainFrameworkMembers : Event
    {
        public Guid Id { get; set; }
        public DateTimeOffset At { get; set; }
        public decimal? Amount { get; set; }
        public Uri? Link { get; set; }
        public Type? Kind { get; set; }
        public CultureInfo? Culture { get; set; }
        public Dictionary<string, List<PlainEmail>> Contacts { get; set; } = [];
        public string this[int index] { get => ""; set => _ = value; }
    }
    public class PlainSelfReference : Event { public List<PlainSelfReference> Children { get; set; } = []; }

    private sealed class Receiver<T> : Endpoint where T : IEvent, new()
    {
        public Receiver() { Consumes<T>(); }
    }

    private sealed class ReceiverPlatform : NimBus.Core.Platform
    {
        public ReceiverPlatform(Endpoint endpoint) { AddEndpoint(endpoint); }
    }
}
