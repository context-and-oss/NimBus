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
    private static readonly PayloadMember[] Undeclared = [default];

    private readonly Dictionary<string, PayloadMember[]> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PayloadMember[]> _anyCase = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _serialized = new(StringComparer.Ordinal);
    private readonly PayloadMember[] _undeclared = Undeclared;
    private readonly PayloadMember? _extensionData;

    private PayloadShape(Type declaredType)
    {
        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        Mark = type.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        IsUndescribed = type == typeof(object) || (typeof(JToken).IsAssignableFrom(type) && type.Assembly == typeof(JToken).Assembly);
        if (IsUndescribed) return;

        ElementType = SensitiveTypeInspector.GetEnumerableElementType(type);
        var contract = Contract(type);
        var serialized = (contract as JsonObjectContract)?.Properties;
        // A payload stored while a list member was still a dictionary has an object in the list's place.
        var entryType = (contract as JsonDictionaryContract)?.DictionaryValueType ?? PairValueType(ElementType)
            ?? (contract is JsonArrayContract ? ElementType : null);
        PayloadMember[] entry = entryType is null ? [] : [new PayloadMember(null, entryType)];
        if (entry.Length > 0) _undeclared = entry;

        foreach (var property in serialized ?? Enumerable.Empty<JsonProperty>())
        {
            if (!property.Ignored) _serialized.Add(property.PropertyName!);
            // Extension data is written beside the other members, under names of its own.
            if (property.AttributeProvider?.GetAttributes(typeof(JsonExtensionDataAttribute), inherit: true).Count > 0)
                _extensionData = new PayloadMember(Member(property).Mark, null);
        }

        // A nullable value can also be stored as its wrapper, with a Value.
        var properties = ClrProperties(type).Concat(type == declaredType ? [] : ClrProperties(declaredType)).ToList();
        // A class written as an object is read by its members; any other collection's names are also its keys.
        var alwaysAnEntry = serialized is null ? entry : [];
        foreach (var name in (serialized?.Select(property => property.PropertyName!) ?? []).Concat(properties.Select(property => property.Name)))
        {
            _exact.TryAdd(name, Readings(serialized?.GetClosestMatchProperty(name), name, StringComparison.Ordinal));
            _anyCase.TryAdd(name, Readings(serialized?.GetProperty(name, StringComparison.OrdinalIgnoreCase), name, StringComparison.OrdinalIgnoreCase));
        }

        // Every member a name can stand for: the one serialized under it, the property that one is
        // declared as, and the properties of that name, which a payload stored earlier can hold.
        PayloadMember[] Readings(JsonProperty? property, string name, StringComparison comparison)
            => (property is null ? [] : Named(property.UnderlyingName, StringComparison.Ordinal).Prepend(Member(property)))
                .Concat(Named(name, comparison))
                .Concat(alwaysAnEntry)
                .DistinctBy(member => (member.Type, member.Mark?.Mode, member.Mark?.Reveal))
                .ToArray();

        IEnumerable<PayloadMember> Named(string? name, StringComparison comparison)
        {
            var found = properties.Where(property => string.Equals(property.Name, name, comparison)).ToList();
            if (found.Count == 0) found = properties.Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            return found.Select(property => new PayloadMember(property.GetCustomAttribute<SensitiveAttribute>(inherit: true), property.PropertyType));
        }
    }

    /// <summary>The mark on the class itself; it applies to every member without one of its own.</summary>
    public SensitiveAttribute? Mark { get; }

    /// <summary>Whether the type says nothing about its content, as <see cref="object"/> and JSON tokens do.</summary>
    public bool IsUndescribed { get; }

    /// <summary>The type of a collection's elements; null when the type is not a collection.</summary>
    public Type? ElementType { get; }

    /// <summary>Every type and mark found in the class: its members, its entries and its extension data.</summary>
    public IEnumerable<PayloadMember> Members
        => _exact.Values.Concat(_anyCase.Values).SelectMany(members => members).Concat(_undeclared)
            .Concat(_extensionData is { } extensionData ? [extensionData] : []).Distinct();

    /// <summary>The shape of <paramref name="type"/>; a nullable value has that of its underlying type.</summary>
    public static PayloadShape Of(Type type) => Cache.GetOrAdd(type, static t => new PayloadShape(t));

    /// <summary>
    /// Every member the name of <paramref name="property"/> can stand for, at least one. A payload does
    /// not say which one wrote it, so a caller reads the value as each of them. A name the type does not
    /// declare has no <see cref="PayloadMember.Type"/>, unless the type is a dictionary.
    /// </summary>
    public IReadOnlyList<PayloadMember> Find(JProperty property)
    {
        var members = _exact.TryGetValue(property.Name, out var found) || _anyCase.TryGetValue(property.Name, out found) ? found : _undeclared;
        return _extensionData is { } extensionData && !IsSerialized(property) ? [.. members, extensionData] : members;
    }

    // In another casing the name is the member's only when the object does not hold the member as well.
    private bool IsSerialized(JProperty property)
        => _serialized.Contains(property.Name)
            || _serialized.Any(name => string.Equals(name, property.Name, StringComparison.OrdinalIgnoreCase)
                && (property.Parent as JObject)?.Property(name, StringComparison.Ordinal) is null);

    private static PayloadMember Member(JsonProperty property)
        => new(property.AttributeProvider?.GetAttributes(typeof(SensitiveAttribute), inherit: true).OfType<SensitiveAttribute>().FirstOrDefault(), property.PropertyType);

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

    // Every declaration, so a property hidden by a new one counts beside it; an overridden one does not.
    // An indexer is not a member of the payload. An interface does not list what it inherits.
    private static IEnumerable<PropertyInfo> ClrProperties(Type type)
        => (type.IsInterface ? type.GetInterfaces().Prepend(type) : BaseTypes(type))
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(property => property.GetIndexParameters().Length == 0)
            .DistinctBy(property => (property.Name, property.GetAccessors()[0].GetBaseDefinition()));

    private static IEnumerable<Type> BaseTypes(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType) yield return current;
    }
}

/// <summary>A member's own mark and its declared type; no type when the class does not declare it.</summary>
internal readonly record struct PayloadMember(SensitiveAttribute? Mark, Type? Type);
