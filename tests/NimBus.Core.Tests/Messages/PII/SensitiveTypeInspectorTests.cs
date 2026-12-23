#pragma warning disable CA1707, CA2007

using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Events;
using NimBus.Core.Messages.PII;

namespace NimBus.Core.Tests.Messages.PII;

[TestClass]
public class SensitiveTypeInspectorTests
{
    // -------- Test fixtures --------

    public class PlainEvent : Event
    {
        public string EmployeeNumber { get; set; } = null!;
    }

    public class DirectSensitiveEvent : Event
    {
        [Sensitive]
        public string Cpr { get; set; } = null!;
    }

    [Sensitive]
    public class ClassLevelSensitiveEvent : Event
    {
        public string Anything { get; set; } = null!;
    }

    [Sensitive]
    public class PrivateAddress
    {
        public string Street { get; set; } = null!;
    }

    public class NestedSensitiveEvent : Event
    {
        public string EmployeeNumber { get; set; } = null!;
        public PrivateAddress Address { get; set; } = null!;
    }

    public class CollectionItem
    {
        [Sensitive]
        public string Secret { get; set; } = null!;
    }

    public class CollectionSensitiveEvent : Event
    {
        public List<CollectionItem> Items { get; set; } = null!;
    }

    public class PlainNested
    {
        public string Street { get; set; } = null!;
    }

    public class PlainNestedEvent : Event
    {
        public PlainNested Address { get; set; } = null!;
        public List<PlainNested> History { get; set; } = null!;
    }

    public class SelfReferencing
    {
        public SelfReferencing Parent { get; set; } = null!;
        public string Name { get; set; } = null!;
    }

    public class CyclicPlainEvent : Event
    {
        public SelfReferencing Node { get; set; } = null!;
    }

    // -------- Tests --------

    [TestMethod]
    public void Null_Type_Is_Not_Sensitive()
    {
        Assert.IsFalse(SensitiveTypeInspector.ContainsSensitiveData(null!));
    }

    [TestMethod]
    public void Plain_Event_Is_Not_Sensitive()
    {
        Assert.IsFalse(SensitiveTypeInspector.ContainsSensitiveData(typeof(PlainEvent)));
    }

    [TestMethod]
    public void Property_Level_Attribute_Is_Detected()
    {
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(typeof(DirectSensitiveEvent)));
    }

    [TestMethod]
    public void Class_Level_Attribute_Is_Detected()
    {
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(typeof(ClassLevelSensitiveEvent)));
    }

    [TestMethod]
    public void Sensitive_Nested_Object_Is_Detected()
    {
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(typeof(NestedSensitiveEvent)));
    }

    [TestMethod]
    public void Sensitive_Collection_Element_Is_Detected()
    {
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(typeof(CollectionSensitiveEvent)));
    }

    [TestMethod]
    public void Plain_Nested_Types_Are_Not_Sensitive()
    {
        Assert.IsFalse(SensitiveTypeInspector.ContainsSensitiveData(typeof(PlainNestedEvent)));
    }

    [TestMethod]
    public void Self_Referencing_Types_Do_Not_Loop()
    {
        Assert.IsFalse(SensitiveTypeInspector.ContainsSensitiveData(typeof(CyclicPlainEvent)));
    }

    public struct GrowingNode<T>
    {
        public IReadOnlyDictionary<string, GrowingNode<List<T>>> Children { get; set; }
    }

    public class GrowingEvent : Event
    {
        public GrowingNode<int> Tree { get; set; }

        public IReadOnlyDictionary<string, GrowingNode<int>> Trees { get; set; } = null!;
    }

    [TestMethod]
    public void A_dictionary_whose_generic_value_type_grows_as_it_nests_counts_as_sensitive()
    {
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(typeof(GrowingEvent)));
    }

    public class ChainNode<T>
    {
        public ChainNode<List<T>>? Next { get; set; }
    }

    public struct ChainRow
    {
        public ChainNode<int>? Child { get; set; }
    }

    public class ChainInDictionaryEvent : Event
    {
        public IReadOnlyDictionary<string, ChainRow>? Rows { get; set; }
    }

    public struct Pair<T>
    {
        public T First { get; set; }

        public T Second { get; set; }
    }

    public class DoublingNode<T>
    {
        public DoublingNode<Pair<T>>? Next { get; set; }

        public T? Value { get; set; }
    }

    public struct DoublingRow
    {
        public DoublingNode<int>? Child { get; set; }
    }

    public class DoublingInDictionaryEvent : Event
    {
        public IReadOnlyDictionary<string, DoublingRow>? Rows { get; set; }
    }

    public class ChainEvent : Event
    {
        public ChainNode<int>? Child { get; set; }
    }

    [TestMethod]
    [DataRow(typeof(ChainInDictionaryEvent))]
    [DataRow(typeof(ChainEvent))]
    public void A_property_whose_generic_type_grows_as_it_nests_counts_as_sensitive(Type type)
    {
        Assert.IsTrue(SensitiveTypeInspector.ContainsSensitiveData(type));
    }

    public struct PlainRow
    {
        public CollectionItem? Marked { get; set; }

        public Exception? Error { get; set; }
    }

    public class LargePlainEvent : Event
    {
        public System.Data.DataTable? Table { get; set; }

        public System.Globalization.CultureInfo? Culture { get; set; }

        public IReadOnlyDictionary<string, List<Exception>>? Errors { get; set; }
    }

    public class RowsEvent : Event
    {
        public IReadOnlyDictionary<string, PlainRow>? Rows { get; set; }
    }

    [TestMethod]
    [DataRow(typeof(LargePlainEvent), false)]
    [DataRow(typeof(RowsEvent), true)]
    public void A_type_that_does_not_grow_is_inspected_to_its_end(Type type, bool expected)
    {
        Assert.AreEqual(expected, SensitiveTypeInspector.ContainsSensitiveData(type));
    }
}
