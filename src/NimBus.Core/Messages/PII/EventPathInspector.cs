using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace NimBus.Core.Messages.PII;

/// <summary>What a dotted payload path names in an event class (Spec 051 §4).</summary>
public enum EventPathKind
{
    /// <summary>One value that is not sensitive: a string, number, boolean, date, GUID or enum.</summary>
    Value,

    /// <summary>A value marked <see cref="SensitiveAttribute"/>, or one under a sensitive property or class.</summary>
    Sensitive,

    /// <summary>An object, a collection or a dictionary rather than one value.</summary>
    NotAValue,

    /// <summary>
    /// A path that names nothing the payload carries: no serialized property of that name, an ignored
    /// property, a custom converter, or a JSON token.
    /// </summary>
    Unknown,
}

/// <summary>
/// Resolves a dotted payload path (<c>$.a.b</c>) against an event class through its JSON contract:
/// each segment must be the name a property is serialized under (any case), so a path names a value
/// the payload carries. A property inherits <see cref="SensitiveAttribute"/> from its class or an
/// ancestor property, as in <see cref="EventJsonMasker"/>, so a path it calls a value is one the
/// masker leaves alone. A path it cannot resolve is <see cref="EventPathKind.Unknown"/>: a caller
/// that must not touch a sensitive value treats it as refused.
/// </summary>
public static partial class EventPathInspector
{
    private static readonly DefaultContractResolver Resolver = new();

    /// <summary>Tells what <paramref name="path"/> names in <paramref name="eventType"/>.</summary>
    public static EventPathKind Inspect(Type eventType, string? path) => Inspect(eventType, path, out _);

    /// <summary>
    /// Tells what <paramref name="path"/> names in <paramref name="eventType"/>, and for a
    /// <see cref="EventPathKind.Value"/> gives the path in the payload's own spelling.
    /// </summary>
    /// <param name="eventType">The event class.</param>
    /// <param name="path">A dotted path such as <c>$.Address.Street</c>.</param>
    /// <param name="canonicalPath">For a value, the path with each segment as serialized; otherwise null.</param>
    public static EventPathKind Inspect(Type eventType, string? path, out string? canonicalPath)
        => Inspect(eventType, path, out canonicalPath, out _);

    /// <summary>
    /// Tells what <paramref name="path"/> names in <paramref name="eventType"/>, and for a
    /// <see cref="EventPathKind.Value"/> gives the path in the payload's own spelling and the type
    /// the value is read into, so a corrected value can be written as the JSON that type takes
    /// (Spec 051 §3.6).
    /// </summary>
    /// <param name="eventType">The event class.</param>
    /// <param name="path">A dotted path such as <c>$.Address.Street</c>.</param>
    /// <param name="canonicalPath">For a value, the path with each segment as serialized; otherwise null.</param>
    /// <param name="valueType">For a value, its CLR type without <see cref="Nullable{T}"/>; otherwise null.</param>
    public static EventPathKind Inspect(Type eventType, string? path, out string? canonicalPath, out Type? valueType)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        canonicalPath = null;
        valueType = null;
        if (string.IsNullOrEmpty(path) || !DottedPath().IsMatch(path))
            return EventPathKind.Unknown;

        var spelled = new List<string>();
        var type = eventType;
        foreach (var segment in path[2..].Split('.'))
        {
            if (Contract(type) is not JsonObjectContract contract)
                return EventPathKind.Unknown;

            // Only the name the property is serialized under: a CLR name that differs names nothing.
            var property = contract.Properties.GetClosestMatchProperty(segment);
            if (property is null || property.Ignored || property.PropertyType is null
                || !string.Equals(property.PropertyName, segment, StringComparison.OrdinalIgnoreCase))
            {
                return EventPathKind.Unknown;
            }

            if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) is not null
                || property.AttributeProvider?.GetAttributes(typeof(SensitiveAttribute), inherit: true).Count > 0)
            {
                return EventPathKind.Sensitive;
            }

            if (property.Converter is not null || property.ItemConverter is not null)
                return EventPathKind.Unknown;

            spelled.Add(property.PropertyName!);
            type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        }

        if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) is not null)
            return EventPathKind.Sensitive;

        var kind = Contract(type) switch
        {
            null => EventPathKind.Unknown,
            { Converter: not null } => EventPathKind.Unknown,
            JsonLinqContract => EventPathKind.Unknown,
            JsonPrimitiveContract => EventPathKind.Value,
            JsonObjectContract or JsonArrayContract or JsonDictionaryContract => EventPathKind.NotAValue,
            _ => EventPathKind.Unknown,
        };
        if (kind == EventPathKind.Value)
        {
            canonicalPath = "$." + string.Join('.', spelled);
            valueType = type;
        }

        return kind;
    }

    private static JsonContract? Contract(Type type)
    {
        if (typeof(JToken).IsAssignableFrom(type) || type == typeof(object))
            return null;

        try
        {
            return Resolver.ResolveContract(type);
        }
#pragma warning disable CA1031 // A type the resolver cannot describe is an unknown path, not an error.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    [GeneratedRegex(@"^\$(\.[A-Za-z_][A-Za-z0-9_]*)+$")]
    private static partial Regex DottedPath();
}
