using System;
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

    /// <summary>A path that does not resolve against the class, or passes a custom converter or a JSON token.</summary>
    Unknown,
}

/// <summary>
/// Resolves a dotted payload path (<c>$.a.b</c>) against an event class, with the same name
/// resolution and the same inheritance of <see cref="SensitiveAttribute"/> that
/// <see cref="EventJsonMasker"/> uses, so a path it calls a value is one the masker leaves alone.
/// A path it cannot resolve is <see cref="EventPathKind.Unknown"/>: a caller that must not touch a
/// sensitive value treats it as refused.
/// </summary>
public static partial class EventPathInspector
{
    private static readonly DefaultContractResolver Resolver = new();

    /// <summary>Tells what <paramref name="path"/> names in <paramref name="eventType"/>.</summary>
    public static EventPathKind Inspect(Type eventType, string? path)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        if (string.IsNullOrEmpty(path) || !DottedPath().IsMatch(path))
        {
            return EventPathKind.Unknown;
        }

        var segments = path[2..].Split('.');
        var type = eventType;
        for (var i = 0; i < segments.Length; i++)
        {
            if (Contract(type) is not JsonObjectContract contract)
            {
                return EventPathKind.Unknown;
            }

            var jsonProperty = contract.Properties.GetClosestMatchProperty(segments[i]);
            var property = Property(type, jsonProperty?.UnderlyingName) ?? Property(type, segments[i]);
            if (property is null)
            {
                return EventPathKind.Unknown;
            }

            if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) is not null
                || property.GetCustomAttribute<SensitiveAttribute>(inherit: true) is not null)
            {
                return EventPathKind.Sensitive;
            }

            if (jsonProperty?.Converter is not null || jsonProperty?.ItemConverter is not null)
            {
                return EventPathKind.Unknown;
            }

            type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        }

        if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) is not null)
        {
            return EventPathKind.Sensitive;
        }

        return Contract(type) switch
        {
            null => EventPathKind.Unknown,
            { Converter: not null } => EventPathKind.Unknown,
            JsonLinqContract => EventPathKind.Unknown,
            JsonPrimitiveContract => EventPathKind.Value,
            JsonObjectContract or JsonArrayContract or JsonDictionaryContract => EventPathKind.NotAValue,
            _ => EventPathKind.Unknown,
        };
    }

    private static JsonContract? Contract(Type type)
    {
        if (typeof(JToken).IsAssignableFrom(type) || type == typeof(object))
        {
            return null;
        }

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

    private static PropertyInfo? Property(Type type, string? name)
        => string.IsNullOrEmpty(name)
            ? null
            : type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

    [GeneratedRegex(@"^\$(\.[A-Za-z_][A-Za-z0-9_]*)+$")]
    private static partial Regex DottedPath();
}
