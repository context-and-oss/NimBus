using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Serialization;
using NimBus.Core.Messages.PII;

namespace NimBus.WebApp.Services;

internal static class PayloadSearchPolicy
{
    /// <summary>The problem's code when a payload search is refused; the endpoint page recognizes the refusal by it.</summary>
    internal const string RefusalCode = "PayloadSearchRequiresPiiReader";

    /// <summary>The problem's detail when a payload search is refused.</summary>
    internal const string RefusalDetail =
        "Searching message content requires PiiReader. A site Owner can grant it on the Access Control page. Clear the payload filter to continue with your other filters.";

    /// <summary>True for a PiiReader, and for anyone when <paramref name="term"/> is blank.</summary>
    internal static async Task<bool> IsAllowedAsync(IEndpointAuthorizationService authorization, string? term)
        => string.IsNullOrWhiteSpace(term) || await authorization.CanReadPiiAsync().ConfigureAwait(false);

    /// <summary>
    /// Whether <paramref name="type"/> provably has no sensitive member; false when its shape can't
    /// be classified. A sensitive member that is no longer serialized counts: older payloads can hold it.
    /// </summary>
    internal static bool IsNonSensitive(Type? type) => type != null && Classified.GetOrAdd(type, Classify);

    // A type's answer never changes. A search asks for every event type its endpoint receives.
    private static readonly ConcurrentDictionary<Type, bool> Classified = new();

    // A generic type can expand without end: INode<T> with a member of type INode<INode<T>>. So a walk that
    // gets this deep or finds this many types is given up, and the type can't be classified. Depth is the
    // shortest path from the event class. No real contract comes near: System.Data.DataSet, wider than any
    // contract should be, reaches 109 types at most 11 deep.
    private const int MaxDepth = 32;
    private const int MaxTypes = 5000;

    private static bool Classify(Type type)
    {
        try
        {
            var resolver = new DefaultContractResolver();
            return EveryTypePasses(type, ReachedByProperties) && EveryTypePasses(type, t => ReachedByContract(t, resolver));
        }
#pragma warning disable CA1031 // A contract that can't be resolved, whatever the reason, can't be classified.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    // Walks the types level by level, not by recursion: a stack overflow would end the process.
    // reachedFrom gives the types a type leads to, or null when that type itself doesn't pass.
    private static bool EveryTypePasses(Type root, Func<Type, IEnumerable<Type?>?> reachedFrom)
    {
        var visited = new HashSet<Type> { root };
        var level = new List<Type> { root };
        for (var depth = 0; level.Count > 0; depth++)
        {
            if (depth > MaxDepth) return false;
            var next = new List<Type>();
            foreach (var type in level)
            {
                if (reachedFrom(type) is not { } reached) return false;
                foreach (var member in reached)
                {
                    if (member == null) return false;
                    if (!visited.Add(member)) continue;
                    if (visited.Count > MaxTypes) return false;
                    next.Add(member);
                }
            }

            level = next;
        }

        return true;
    }

    // The JSON contract leaves out properties that the masker finds by reflection and masks: one that hides
    // a base property, an indexer, any property of a type serialized by its fields, as a collection or as a
    // string. So the public instance properties are looked at too, as EventJsonMasker looks them up.
    private static IEnumerable<Type?>? ReachedByProperties(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        return type.IsDefined(typeof(SensitiveAttribute), inherit: true)
            || properties.Any(p => p.GetCustomAttribute<SensitiveAttribute>(inherit: true) != null)
                ? null
                : properties.Select(p => p.PropertyType).Concat(ElementTypes(type));
    }

    // An array is asked for its element type: one with more than one dimension is no IEnumerable<T>.
    private static IEnumerable<Type> ElementTypes(Type type) => type.IsArray
        ? [type.GetElementType()!]
        : type.GetInterfaces().Prepend(type)
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(i => i.GetGenericArguments()[0]);

    private static IEnumerable<Type?>? ReachedByContract(Type type, DefaultContractResolver resolver)
    {
        if (type == typeof(object) || type.IsDefined(typeof(SensitiveAttribute), inherit: true)) return null;

        var contract = resolver.ResolveContract(type);
        // Custom serialization and open JSON shapes cannot be classified from their CLR members.
        if (contract.Converter != null) return null;
        if (contract is JsonPrimitiveContract || contract is JsonStringContract) return [];
        if (contract is JsonArrayContract array)
            return array.ItemConverter == null ? [array.CollectionItemType] : null;
        if (contract is JsonDictionaryContract dictionary)
            return dictionary.ItemConverter == null && dictionary.DictionaryKeyType == typeof(string)
                ? [dictionary.DictionaryValueType] : null;
        if (contract is not JsonObjectContract obj || type.IsAbstract || type.IsInterface
            || obj.ExtensionDataGetter != null || obj.ExtensionDataSetter != null || obj.ItemConverter != null)
            return null;

        return obj.Properties.All(p => p.Converter == null && p.ItemConverter == null
            && !(p.AttributeProvider?.GetAttributes(typeof(SensitiveAttribute), inherit: true).Any() ?? false))
            ? obj.Properties.Select(p => p.PropertyType) : null;
    }
}
