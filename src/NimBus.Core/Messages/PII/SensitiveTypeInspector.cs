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

        return Cache.GetOrAdd(type, static t => Inspect(t, TypeQueue.MaxTypes));
    }

    /// <summary>
    /// As <see cref="ContainsSensitiveData"/>, but gives up sooner: true also for a type that leads to
    /// more than a few hundred others without a mark among them.
    /// </summary>
    internal static bool MayHoldSensitiveData(Type type) => Inspect(type, maxTypes: 300);

    private static bool Inspect(Type root, int maxTypes)
    {
        var types = new TypeQueue(maxTypes);
        Add(root);

        while (types.TryTake(out var type))
        {
            if (type.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
            {
                return true;
            }

            foreach (var member in PayloadShape.Of(type).Members)
            {
                if (member.Mark != null)
                {
                    return true;
                }

                Add(member.Type);
            }
        }

        // With types left out there is no telling, and what is taken for sensitive is only checked more.
        return types.IsCutShort;

        void Add(Type? type)
        {
            type = type == null ? null : Nullable.GetUnderlyingType(type) ?? type;
            // A type of the runtime itself has no mark and leads to one only through its type arguments.
            if (type != null && !type.IsEnum && (type.IsArray || type.IsGenericType || type.Assembly != typeof(object).Assembly))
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
        => type == null ? null : GetEnumerableElementTypes(type).FirstOrDefault();

    /// <summary>Every element type of <paramref name="type"/>: a class can be an enumerable of several.</summary>
    internal static IReadOnlyList<Type> GetEnumerableElementTypes(Type type)
    {
        if (type == typeof(string)) return [];
        if (type.IsArray) return [type.GetElementType()!];

        var elementTypes = type.GetInterfaces().Prepend(type)
            .Where(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(candidate => candidate.GetGenericArguments()[0]).Distinct().ToList();
        return elementTypes.Count == 0 && typeof(IEnumerable).IsAssignableFrom(type) ? [typeof(object)] : elementTypes;
    }
}
