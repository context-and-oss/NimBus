using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Serialization;
using NimBus.Core.Endpoints;
using NimBus.Core.Messages.PII;

namespace NimBus.WebApp.Services;

internal static class PayloadSearchPolicy
{
    /// <summary>
    /// The ids of the event types <paramref name="endpoint"/> receives when every one of them is
    /// non-sensitive by <see cref="IsNonSensitive(Type?)"/>; null when one is not, or it receives none.
    /// </summary>
    internal static string[]? GetNonSensitiveReceivedTypes(IEndpoint endpoint)
    {
        var events = endpoint.EventTypesConsumed.ToArray();
        if (events.Length == 0) return null;
        if (!events.All(e => IsNonSensitive(e.GetEventClassType())))
            return null;

        return events.Select(e => e.Id).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Whether <paramref name="type"/> provably has no sensitive member; false when its shape can't
    /// be classified. A sensitive member that is no longer serialized counts: older payloads can hold it.
    /// </summary>
    internal static bool IsNonSensitive(Type? type) => IsNonSensitive(type, new DefaultContractResolver(), new HashSet<Type>());

    private static bool IsNonSensitive(Type? type, DefaultContractResolver resolver, HashSet<Type> visited)
    {
        if (type == null || type == typeof(object) || type.IsDefined(typeof(SensitiveAttribute), inherit: true))
            return false;
        if (!visited.Add(type)) return true;

        var contract = resolver.ResolveContract(type);
        // Custom serialization and open JSON shapes cannot be classified from their CLR members.
        if (contract.Converter != null) return false;
        if (contract is JsonPrimitiveContract || contract is JsonStringContract) return true;
        if (contract is JsonArrayContract array)
            return array.ItemConverter == null && IsNonSensitive(array.CollectionItemType, resolver, visited);
        if (contract is JsonDictionaryContract dictionary)
            return dictionary.ItemConverter == null && dictionary.DictionaryKeyType == typeof(string)
                && IsNonSensitive(dictionary.DictionaryValueType, resolver, visited);
        if (contract is not JsonObjectContract obj || type.IsAbstract || type.IsInterface
            || obj.ExtensionDataGetter != null || obj.ExtensionDataSetter != null || obj.ItemConverter != null)
            return false;

        return obj.Properties.All(p =>
            p.Converter == null && p.ItemConverter == null
            && !(p.AttributeProvider?.GetAttributes(typeof(SensitiveAttribute), inherit: true).Any() ?? false)
            && IsNonSensitive(p.PropertyType, resolver, visited));
    }
}
