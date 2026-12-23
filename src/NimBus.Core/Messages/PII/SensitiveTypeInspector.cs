using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace NimBus.Core.Messages.PII;

/// <summary>
/// Answers "can payloads of this event type ever carry sensitive data?" by
/// walking the CLR type for <see cref="SensitiveAttribute"/> markers: the
/// class, its members, nested objects, collection elements and dictionary
/// values, as <see cref="EventJsonMasker"/> follows them when masking. It
/// answers from the declared types, so an unmarked member typed as
/// <see cref="object"/> or a JSON token does not count.
/// </summary>
public static class SensitiveTypeInspector
{
    private static readonly ConcurrentDictionary<Type, bool> Cache = new ConcurrentDictionary<Type, bool>();

    public static bool ContainsSensitiveData(Type type)
    {
        if (type == null)
        {
            return false;
        }

        return Cache.GetOrAdd(type, t => Inspect(t, new HashSet<Type>()));
    }

    private static bool Inspect(Type type, HashSet<Type> seen)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string) || type.IsPrimitive || type.IsEnum || !seen.Add(type))
        {
            return false;
        }

        if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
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
            if (Inspect(propType, seen))
            {
                return true;
            }
        }

        // The properties above, plus what a payload holds beside them: fields, serialized non-public and
        // inherited interface members, dictionary values and collection elements.
        var shape = PayloadShape.Of(type);
        return shape.Members.Any(member => member.Mark != null || (member.Type != null && Inspect(member.Type, seen)))
            || (shape.ElementType != null && Inspect(shape.ElementType, seen));
    }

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
}
