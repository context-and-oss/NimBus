using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Serialization;

namespace NimBus.Core.Messages.PII;

/// <summary>
/// Answers "can payloads of this event type ever carry sensitive data?" by
/// walking the CLR type for <see cref="SensitiveAttribute"/> markers — the
/// same class/property/nested-object/collection-element/dictionary-value walk
/// <see cref="EventJsonMasker"/> performs when masking, so the two always
/// agree on what counts as sensitive.
/// </summary>
public static class SensitiveTypeInspector
{
    private const int MaxTypes = 1000;

    private static readonly ConcurrentDictionary<Type, bool> Cache = new ConcurrentDictionary<Type, bool>();
    private static readonly DefaultContractResolver ContractResolver = new DefaultContractResolver();

    public static bool ContainsSensitiveData(Type type)
    {
        if (type == null)
        {
            return false;
        }

        return Cache.GetOrAdd(type, t =>
        {
            try { return Inspect(t, new HashSet<Type>()); }
            catch (TypeLoadException) { return true; } // A generic type that grows as it nests can pass the runtime's size limit.
        });
    }

    private static bool Inspect(Type type, HashSet<Type> seen)
    {
        if (type == null || type == typeof(string) || !seen.Add(type))
        {
            return false;
        }

        // The limit ends a generic type that grows as it nests. What is not inspected counts as sensitive.
        if (seen.Count > MaxTypes || type.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
        {
            return true;
        }

        if (InspectDictionaryValues(type, seen))
        {
            return true;
        }

        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
            {
                return true;
            }

            var propType = p.PropertyType;
            if (propType != typeof(string) && propType.IsClass && Inspect(propType, seen))
            {
                return true;
            }

            var element = GetEnumerableElementType(propType);
            if (element != null && element != typeof(object) && Inspect(element, seen))
            {
                return true;
            }

            if (InspectDictionaryValues(propType, seen))
            {
                return true;
            }
        }

        return false;
    }

    private static bool InspectDictionaryValues(Type type, HashSet<Type> seen)
        => GetDictionaryValueType(type) is { } valueType && Inspect(valueType, seen);

    /// <summary>
    /// The element type of an enumerable <paramref name="type"/> (<see cref="object"/> for a
    /// non-generic enumerable), or <c>null</c> when it is not an enumerable or is a string.
    /// Shared with <see cref="EventJsonMasker"/>.
    /// </summary>
    internal static Type? GetEnumerableElementType(Type type)
    {
        if (type == null || type == typeof(string))
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.GetElementType();
        }

        foreach (var iface in new[] { type }.Concat(type.GetInterfaces()))
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return iface.GetGenericArguments()[0];
            }
        }

        if (typeof(IEnumerable).IsAssignableFrom(type))
        {
            return typeof(object);
        }

        return null;
    }

    /// <summary>
    /// The type of the values when Newtonsoft itself writes <paramref name="type"/> as a dictionary, without
    /// <see cref="Nullable{T}"/>; <c>null</c> for any other type and for one with a converter. Shared with <see cref="EventJsonMasker"/>.
    /// </summary>
    internal static Type? GetDictionaryValueType(Type type)
    {
        if (!typeof(IEnumerable).IsAssignableFrom(type))
        {
            return null;
        }

        try
        {
            var valueType = ContractResolver.ResolveContract(type) is JsonDictionaryContract { Converter: null } contract ? contract.DictionaryValueType : null;
            return valueType == null ? null : Nullable.GetUnderlyingType(valueType) ?? valueType;
        }
        catch
        {
            return null;
        }
    }
}
