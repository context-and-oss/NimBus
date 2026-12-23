using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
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
    // Types a payload keeps leading to, such as ever deeper generic ones, are described again each time
    // once this many are kept.
    private const int MaxCached = 10_000;

    private static readonly SensitiveAttribute Redact = new();
    private static readonly DefaultContractResolver Resolver = new();
    private static readonly ConcurrentDictionary<Type, PayloadShape> Cache = new();
    private static int s_cached;

    private readonly Dictionary<string, PayloadMember[]> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PayloadMember[]> _anyCase = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _alwaysWritten = new(StringComparer.Ordinal);
    private readonly PayloadMember[] _undeclared = [default];
    private readonly PayloadMember? _extensionData;
    private readonly PayloadMember _self;
    private readonly Lazy<SensitiveAttribute?> _convertedMark;

    private PayloadShape(Type declaredType, IContractResolver resolver)
    {
        var type = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        _self = new PayloadMember(null, type);
        _convertedMark = new Lazy<SensitiveAttribute?>(FindConvertedMark);
        Mark = type.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        IsUndescribed = type == typeof(object) || (typeof(JToken).IsAssignableFrom(type) && type.Assembly == typeof(JToken).Assembly);
        if (IsUndescribed) return;

        ElementTypes = SensitiveTypeInspector.GetEnumerableElementTypes(type);
        Rank = type.IsArray ? type.GetArrayRank() : 1;
        var contract = Contract(type, resolver);
        IsConverted = contract is JsonISerializableContract or JsonStringContract
            || Writes(contract?.Converter) || Writes((contract as JsonContainerContract)?.ItemConverter);
        var serialized = (contract as JsonObjectContract)?.Properties ?? (contract as JsonDynamicContract)?.Properties;

        // A payload stored while a list member was still a dictionary has an object in the list's place.
        var entries = ElementTypes.Select(PairValueType).Prepend((contract as JsonDictionaryContract)?.DictionaryValueType)
            .Concat(contract is JsonArrayContract ? ElementTypes : [])
            .OfType<Type>().Distinct().Select(entryType => new PayloadMember(null, entryType)).ToArray();
        if (entries.Length > 0) _undeclared = entries;

        if (contract is JsonObjectContract written)
        {
            _extensionData = ExtensionData(type);
            _alwaysWritten.UnionWith(written.Properties.Where(property => !CanBeLeftOut(property, written)).Select(property => property.PropertyName!));
        }

        var properties = ClrProperties(type).ToList();
        // A nullable value can also be stored as its wrapper, with a Value.
        var wrapper = type == declaredType ? [] : ClrProperties(declaredType).ToList();
        // A class written as an object is read by its members; any other collection's names are also its keys.
        var alwaysAnEntry = serialized is null ? entries : [];
        // Which of the fields a marked property gets its value from is only known when the compiler made it.
        IsConverted |= contract is JsonObjectContract { MemberSerialization: MemberSerialization.Fields } byFields
            && properties.Exists(property => SensitiveMark(property) is not null && !byFields.Properties.Any(field => PropertyName(field) == property.Name));
        foreach (var name in (serialized?.Select(property => property.PropertyName!) ?? []).Concat(properties.Concat(wrapper).Select(property => property.Name)))
        {
            _exact.TryAdd(name, Readings(serialized?.GetClosestMatchProperty(name), name, StringComparison.Ordinal));
            _anyCase.TryAdd(name, Readings(serialized?.GetProperty(name, StringComparison.OrdinalIgnoreCase), name, StringComparison.OrdinalIgnoreCase));
        }

        // Every member a name can stand for: the one serialized under it, the property that one is
        // declared as, and the properties of that name, which a payload stored earlier can hold.
        PayloadMember[] Readings(JsonProperty? property, string name, StringComparison comparison)
        {
            var declared = Named(name, comparison).ToList();
            var readings = new List<PayloadMember>();
            if (property is not null)
            {
                declared.InsertRange(0, Named(property.UnderlyingName, StringComparison.Ordinal).Concat(Named(PropertyName(property), StringComparison.Ordinal)));
                readings.Add(Member(property));
                // The mark on a member that is not public never shows more than its class's does.
                if (Mark is not null && declared.TrueForAll(candidate => candidate.DeclaringType!.IsInterface)) readings.Add(new PayloadMember(Mark, null));
            }

            return readings
                .Concat(declared.Concat(wrapper.Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)))
                    .Select(candidate => new PayloadMember(SensitiveMark(candidate), candidate.PropertyType)))
                .Concat(alwaysAnEntry)
                .DistinctBy(member => (member.Type, member.IsConverted, member.Mark?.Mode, member.Mark?.Reveal))
                .ToArray();
        }

        IEnumerable<PropertyInfo> Named(string? name, StringComparison comparison)
        {
            var found = properties.Where(property => string.Equals(property.Name, name, comparison)).ToList();
            return found.Count > 0 ? found : properties.Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>The mark on the class itself; it applies to every member without one of its own.</summary>
    public SensitiveAttribute? Mark { get; }

    /// <summary>Whether the type says nothing about its content, as <see cref="object"/> and JSON tokens do.</summary>
    public bool IsUndescribed { get; }

    /// <summary>Whether a converter or the class itself writes its JSON, so its members do not describe it.</summary>
    public bool IsConverted { get; }

    /// <summary>
    /// The mark for all of a value that a converter wrote: any part of it can be any of the sensitive
    /// values it was written from. Null when no mark can be found from the type.
    /// </summary>
    public SensitiveAttribute? ConvertedMark => _convertedMark.Value;

    /// <summary>The types a collection's elements can have; empty when the type is not a collection.</summary>
    public IReadOnlyList<Type> ElementTypes { get; } = [];

    /// <summary>How many arrays deep the elements are.</summary>
    public int Rank { get; } = 1;

    /// <summary>Every type and mark found in the class: its members, its entries, its extension data and its elements.</summary>
    public IEnumerable<PayloadMember> Members
        => _exact.Values.Concat(_anyCase.Values).SelectMany(members => members).Concat(_undeclared)
            .Concat(_extensionData is { } extensionData ? [extensionData] : [])
            .Concat(ElementTypes.Select(elementType => new PayloadMember(null, elementType))).Distinct();

    /// <summary>The shape of <paramref name="type"/>; a nullable value has that of its underlying type.</summary>
    public static PayloadShape Of(Type type)
    {
        if (Cache.TryGetValue(type, out var shape)) return shape;
        // A resolver keeps every contract it makes, so past the limit each one gets its own.
        if (Volatile.Read(ref s_cached) >= MaxCached) return new PayloadShape(type, new DefaultContractResolver());

        shape = new PayloadShape(type, Resolver);
        if (Cache.TryAdd(type, shape)) Interlocked.Increment(ref s_cached);
        return shape;
    }

    /// <summary>
    /// Every member the name of <paramref name="property"/> can stand for, at least one. A payload does
    /// not say which one wrote it, so a caller reads the value as each of them. A name the type does not
    /// declare has no <see cref="PayloadMember.Type"/>, unless the type is a dictionary.
    /// </summary>
    public IReadOnlyList<PayloadMember> Find(JProperty property)
    {
        var members = _exact.TryGetValue(property.Name, out var found) || _anyCase.TryGetValue(property.Name, out found) ? found : _undeclared;
        // Extension data is written beside the members, under any name. Only a member that is always
        // written is told apart: the extension entry of that name would make the name occur twice.
        if (_extensionData is { } extensionData && !_alwaysWritten.Contains(property.Name)) return [.. members, extensionData];
        // A collection written with its reference or type name is an object that holds the array.
        return property.Name == "$values" && ElementTypes.Count > 0 && property.Value is JArray ? [.. members, _self] : members;
    }

    private SensitiveAttribute? FindConvertedMark()
    {
        if (Mark is null) return SensitiveTypeInspector.MayHoldSensitiveData(_self.Type!) ? Redact : null;

        // The class's own mark will do unless there is another one inside, which can show less.
        return Members.Any(member => (member.Mark is { } own && (own.Mode, own.Reveal) != (Mark.Mode, Mark.Reveal))
            || (member.Type is { } type && SensitiveTypeInspector.MayHoldSensitiveData(type))) ? Redact : Mark;
    }

    private static bool Writes(JsonConverter? converter) => converter is { CanWrite: true };

    private static bool CanBeLeftOut(JsonProperty property, JsonObjectContract contract)
        => property.Ignored || !property.Readable || property.ShouldSerialize is not null || property.GetIsSpecified is not null
            || (property.NullValueHandling ?? contract.ItemNullValueHandling) == NullValueHandling.Ignore
            || (property.DefaultValueHandling ?? DefaultValueHandling.Include).HasFlag(DefaultValueHandling.Ignore);

    // As Newtonsoft chooses it: the last one declared, of any visibility, the most derived class first.
    private static PayloadMember? ExtensionData(Type type)
    {
        const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var member = BaseTypes(type).Reverse().SelectMany(t => t.GetProperties(Declared).Concat<MemberInfo>(t.GetFields(Declared)))
            .LastOrDefault(candidate => candidate.IsDefined(typeof(JsonExtensionDataAttribute), inherit: false));
        return member is null ? null : new PayloadMember(SensitiveMark(member), null);
    }

    private static PayloadMember Member(JsonProperty property)
    {
        var mark = property.AttributeProvider?.GetAttributes(typeof(SensitiveAttribute), inherit: true).OfType<SensitiveAttribute>().FirstOrDefault();
        if (mark is null && PropertyName(property) is { } name && name != property.UnderlyingName)
        {
            mark = property.DeclaringType?.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } declared
                ? SensitiveMark(declared) : null;
        }

        return new PayloadMember(mark, property.PropertyType, Writes(property.Converter) || Writes(property.ItemConverter));
    }

    // The property a member is written for: Name for the fields "<Name>k__BackingField", "_name" and "m_name",
    // and for "Namespace.IInterface.Name", which implements it explicitly.
    private static string? PropertyName(JsonProperty property) => property.UnderlyingName switch
    {
        ['<', .. var field] when field.IndexOf(">k__BackingField", StringComparison.Ordinal) is > 0 and var end => field[..end],
        ['_', .. var field] => field,
        ['m', '_', .. var field] => field,
        { } name => name[(name.LastIndexOf('.') + 1)..],
        null => null,
    };

    private static SensitiveAttribute? SensitiveMark(MemberInfo member) => member.GetCustomAttribute<SensitiveAttribute>(inherit: true);

    private static JsonContract? Contract(Type type, IContractResolver resolver)
    {
        try
        {
            return resolver.ResolveContract(type);
        }
#pragma warning disable CA1031 // A type the resolver cannot describe is read by its CLR properties alone.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    // The value type when a collection's elements are pairs, whatever contract the type has.
    private static Type? PairValueType(Type elementType)
        => elementType.IsGenericType && elementType.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)
            ? elementType.GetGenericArguments()[1]
            : null;

    // Every declaration, so a property hidden by a new one counts beside it; an overridden one does not.
    // An interface does not list what it inherits, and a class implements what an interface marks.
    // Indexers are among them: they are never called, but a mark on one counts for the name it has.
    private static IEnumerable<PropertyInfo> ClrProperties(Type type)
        => (type.IsInterface ? Declared(type.GetInterfaces().Prepend(type))
                : Declared(BaseTypes(type)).Concat(Declared(type.GetInterfaces()).Where(property => SensitiveMark(property) is not null)))
            .DistinctBy(property => (property.Name, property.GetAccessors()[0].GetBaseDefinition()));

    private static IEnumerable<PropertyInfo> Declared(IEnumerable<Type> types)
        => types.SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));

    private static IEnumerable<Type> BaseTypes(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType) yield return current;
    }
}

/// <summary>
/// A member's own mark and its declared type; no type when the class does not declare it. A converted
/// member is written by a converter of its own, not as its type describes.
/// </summary>
internal readonly record struct PayloadMember(SensitiveAttribute? Mark, Type? Type, bool IsConverted = false);
