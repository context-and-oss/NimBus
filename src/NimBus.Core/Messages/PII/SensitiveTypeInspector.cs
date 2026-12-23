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

        return Cache.GetOrAdd(type, Inspect);
    }

    private static bool Inspect(Type root)
    {
        var types = new TypeQueue();
        Add(root);

        while (types.TryTake(out var type))
        {
            if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
            {
                return true;
            }

            // Indexers as well, which a payload does not hold but a type can be marked at.
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
                {
                    return true;
                }

                Add(property.PropertyType);
            }

            // The members and entries a payload of the type can hold.
            var shape = PayloadShape.Of(type);
            foreach (var member in shape.Members)
            {
                if (member.Mark != null)
                {
                    return true;
                }

                Add(member.Type);
            }

            Add(shape.ElementType);
        }

        return false;

        void Add(Type? type)
        {
            type = type == null ? null : Nullable.GetUnderlyingType(type) ?? type;
            if (type != null && type != typeof(string) && !type.IsPrimitive && !type.IsEnum)
            {
                types.Add(type);
            }
        }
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
