using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace NimBus.Core.Messages.PII;

/// <summary>
/// What a CLR type says about the JSON written for it: which <see cref="SensitiveAttribute"/> applies
/// and which type each member, dictionary value and collection element has. Read once per type from
/// Newtonsoft's contract, and shared by <see cref="EventJsonMasker"/> and
/// <see cref="SensitiveTypeInspector"/> so the two agree on what a payload can hold.
/// </summary>
internal sealed class PayloadShape
{
    private static readonly DefaultContractResolver Resolver = new();
    private static readonly ConcurrentDictionary<Type, PayloadShape> Cache = new();

    private readonly Dictionary<string, PayloadMember> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PayloadMember> _anyCase = new(StringComparer.OrdinalIgnoreCase);
    private readonly Type? _entryType;

    private PayloadShape(Type declaredType)
    {
        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        Mark = type.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        IsUndescribed = type == typeof(object) || (typeof(JToken).IsAssignableFrom(type) && type.Assembly == typeof(JToken).Assembly);
        if (IsUndescribed) return;

        ElementType = SensitiveTypeInspector.GetEnumerableElementType(type);
        var contract = Contract(type);
        // A payload stored while a list member was still a dictionary has an object in the list's place.
        _entryType = (contract as JsonDictionaryContract)?.DictionaryValueType ?? PairValueType(ElementType)
            ?? (contract is JsonArrayContract ? ElementType : null);

        foreach (var property in (contract as JsonObjectContract)?.Properties ?? Enumerable.Empty<JsonProperty>())
        {
            var member = new PayloadMember(
                property.AttributeProvider?.GetAttributes(typeof(SensitiveAttribute), inherit: true).OfType<SensitiveAttribute>().FirstOrDefault(),
                property.PropertyType);
            _exact.TryAdd(property.PropertyName!, member);
            _anyCase.TryAdd(property.PropertyName!, member);
            // Extension data is written beside the other members, under names of its own.
            if (property.AttributeProvider?.GetAttributes(typeof(JsonExtensionDataAttribute), inherit: true).Count > 0)
                ExtensionDataMark = member.Mark;
        }

        // A stored payload can use a name the contract no longer has, such as a renamed property's.
        foreach (var property in ClrProperties(type).Concat(ClrProperties(declaredType)))
            _anyCase.TryAdd(property.Name, new PayloadMember(property.GetCustomAttribute<SensitiveAttribute>(inherit: true), property.PropertyType));
    }

    /// <summary>The mark on the class itself; it applies to every member without one of its own.</summary>
    public SensitiveAttribute? Mark { get; }

    /// <summary>Whether the type says nothing about its content, as <see cref="object"/> and JSON tokens do.</summary>
    public bool IsUndescribed { get; }

    /// <summary>The type of a collection's elements; null when the type is not a collection.</summary>
    public Type? ElementType { get; }

    /// <summary>The mark on the member that holds the names the class does not declare.</summary>
    public SensitiveAttribute? ExtensionDataMark { get; }

    /// <summary>Every type and mark found in the class: its members and its entries.</summary>
    public IEnumerable<PayloadMember> Members => _exact.Values.Concat(_anyCase.Values).Append(new PayloadMember(ExtensionDataMark, _entryType));

    /// <summary>The shape of <paramref name="type"/>; a nullable value has that of its underlying type.</summary>
    public static PayloadShape Of(Type type) => Cache.GetOrAdd(type, static t => new PayloadShape(t));

    /// <summary>
    /// The member a JSON name stands for: the serialized name, else the CLR name, in any casing. In a
    /// dictionary every name is a key, so the value has the dictionary's value type. A name the type
    /// does not declare has no <see cref="PayloadMember.Type"/>.
    /// </summary>
    public PayloadMember Find(string name)
    {
        var declared = _exact.TryGetValue(name, out var member) || _anyCase.TryGetValue(name, out member);
        if (_entryType is { } entryType && !(declared && Of(entryType).IsUndescribed))
            return new PayloadMember(member.Mark, entryType);
        return declared ? member : new PayloadMember(ExtensionDataMark, null);
    }

    private static JsonContract? Contract(Type type)
    {
        try
        {
            return Resolver.ResolveContract(type);
        }
#pragma warning disable CA1031 // A type the resolver cannot describe is read by its CLR properties alone.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    // The value type when a collection's elements are pairs, whatever contract the type has.
    private static Type? PairValueType(Type? elementType)
        => elementType is { IsGenericType: true } && elementType.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)
            ? elementType.GetGenericArguments()[1]
            : null;

    // An indexer is not a member of the payload. An interface does not list what it inherits.
    private static IEnumerable<PropertyInfo> ClrProperties(Type type)
        => (type.IsInterface ? type.GetInterfaces().Prepend(type) : [type])
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            .Where(property => property.GetIndexParameters().Length == 0);
}

/// <summary>A member's own mark and its declared type; no type when the class does not declare it.</summary>
internal readonly record struct PayloadMember(SensitiveAttribute? Mark, Type? Type);
