using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace NimBus.Core.Messages.PII;

/// <summary>
/// Masks <see cref="SensitiveAttribute"/>-annotated leaves in a serialized event payload,
/// leaving every other field readable. The event type id is resolved to its CLR type via
/// <see cref="IPlatform.EventTypes"/>; a type that cannot be resolved fails closed.
/// </summary>
public class EventJsonMasker : IEventJsonMasker, IEventJsonRedactor
{
    public const string UnknownTypeMarker = "[REDACTED:unknown-type]";
    public const string InvalidJsonMarker = "[REDACTED:invalid-json]";
    public const string DefaultRedactToken = "***";

    // Sidecar property added to the root of any JSON the masker has actually masked at least
    // one sensitive leaf in. ContainsRedactPlaceholder reads this to detect masked-and-resubmitted
    // payloads regardless of which MaskMode was used (Redact / PartialReveal / Hash).
    public const string PiiMaskedMarker = "$piiMasked";

    private const int MaxTypesPerObject = 8;

    private readonly IPlatform _platform;
    private readonly string _hashSalt;
    private readonly DefaultContractResolver _contractResolver = new DefaultContractResolver();
    private readonly Lazy<Dictionary<string, Type>> _typeCache;

    public EventJsonMasker(IPlatform platform) : this(platform, hashSalt: string.Empty) { }

    public EventJsonMasker(IPlatform platform, string hashSalt)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _hashSalt = hashSalt ?? string.Empty;
        _typeCache = new Lazy<Dictionary<string, Type>>(BuildTypeCache, LazyThreadSafetyMode.ExecutionAndPublication);
        ValidateAttributes();
    }

    public string Mask(string eventTypeId, string eventJson)
    {
        if (string.IsNullOrEmpty(eventJson))
        {
            return eventJson;
        }

        var clrType = ResolveType(eventTypeId);
        if (clrType == null)
        {
            return UnknownTypeMarker;
        }

        try
        {
            var root = JObject.Parse(eventJson);
            bool maskedAny = false;
            MaskObject(root, clrType, SensitiveTypeInspector.GetDictionaryValueType(clrType), inheritedSensitive: null, ref maskedAny);
            if (maskedAny)
            {
                root[PiiMaskedMarker] = true;
            }
            return root.ToString(Formatting.None);
        }
        catch (Exception)
        {
            // Whatever stops the parser or the walk, a payload that is not read to its end is withheld.
            return InvalidJsonMarker;
        }
    }

    /// <inheritdoc />
    public string Redact(string eventTypeId, string eventJson)
    {
        if (string.IsNullOrEmpty(eventJson))
        {
            return eventJson;
        }

        var clrType = ResolveType(eventTypeId);
        if (clrType == null)
        {
            return UnknownTypeMarker;
        }

        try
        {
            var root = JObject.Parse(eventJson);
            var redactedAny = false;
            RedactObject(root, clrType, SensitiveTypeInspector.GetDictionaryValueType(clrType), inheritedSensitive: null, ref redactedAny);
            if (redactedAny)
            {
                root[PiiMaskedMarker] = true;
            }

            return root.ToString(Formatting.None);
        }
        catch (Exception)
        {
            // Withheld, as in Mask.
            return InvalidJsonMarker;
        }
    }

    public bool ContainsRedactPlaceholder(string eventTypeId, string eventJson)
    {
        if (string.IsNullOrEmpty(eventJson)) return false;

        JObject root;
        try { root = JObject.Parse(eventJson); }
        catch (JsonException) { return false; }
        catch (Exception) { return true; } // Not read to its end, so nothing shows that no mask is left in it.

        // Primary detection: the sidecar marker. Catches all three MaskMode values.
        var marker = root[PiiMaskedMarker];
        if (marker?.Type == JTokenType.Boolean && (bool)marker)
        {
            return true;
        }

        // Defense in depth: even if a client stripped the marker, the Redact token "***"
        // left in any [Sensitive] leaf is still detectable. PartialReveal/Hash with stripped
        // marker can slip through here — the resubmit gate caller is expected to fail-closed
        // on unresolvable types as a separate guard.
        var clrType = ResolveType(eventTypeId);
        if (clrType == null) return false;
        try { return ScanForRedactToken(root, clrType, SensitiveTypeInspector.GetDictionaryValueType(clrType), inheritedSensitive: null); }
        catch (Exception) { return true; } // As above.
    }

    public string StripMaskedMarker(string eventJson)
    {
        if (string.IsNullOrEmpty(eventJson)) return eventJson;
        try
        {
            var root = JObject.Parse(eventJson);
            var prop = root.Property(PiiMaskedMarker, StringComparison.Ordinal);
            if (prop == null) return eventJson;
            prop.Remove();
            return root.ToString(Formatting.None);
        }
        catch (Exception)
        {
            return eventJson;
        }
    }

    public bool TryCollectSensitiveValues(string eventTypeId, string eventJson, [NotNullWhen(true)] out IReadOnlyCollection<string>? values)
    {
        if (string.IsNullOrEmpty(eventJson))
        {
            values = Array.Empty<string>();
            return true;
        }

        var clrType = ResolveType(eventTypeId);
        if (clrType == null)
        {
            values = null;
            return false;
        }

        try
        {
            var root = JObject.Parse(eventJson);
            var collected = new List<string>();
            CollectSensitiveValues(root, clrType, SensitiveTypeInspector.GetDictionaryValueType(clrType), inheritedSensitive: null, collected);
            values = collected;
            return true;
        }
        catch (Exception)
        {
            // Not read to its end, so there may be more values.
            values = null;
            return false;
        }
    }

    private void CollectSensitiveValues(JObject obj, Type clrType, Type? entryType, SensitiveAttribute? inheritedSensitive, List<string> collected)
    {
        if (obj == null || clrType == null) return;

        var classAttr = inheritedSensitive ?? clrType.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        JsonObjectContract? contract = null;
        try { contract = _contractResolver.ResolveContract(clrType) as JsonObjectContract; }
        catch { contract = null; }

        foreach (var jProp in obj.Properties())
        {
            if (IsMarker(jProp, entryType)) continue;

            var (clrProp, propAttr) = FindProperty(clrType, contract, jProp);
            var effective = propAttr ?? classAttr;

            if (effective != null)
            {
                CollectLeafValues(jProp.Value, collected);
            }
            else
            {
                foreach (var (nested, type, entries) in NestedObjects(jProp, contract, clrProp?.PropertyType, entryType))
                {
                    CollectSensitiveValues(nested, type, entries, inheritedSensitive: null, collected);
                }
            }
        }
    }

    private static void CollectLeafValues(JToken token, List<string> collected)
    {
        if (token == null || token.Type == JTokenType.Null) return;

        if (token is JObject obj)
        {
            foreach (var child in obj.Properties())
            {
                CollectLeafValues(child.Value, collected);
            }
            return;
        }

        if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                CollectLeafValues(item, collected);
            }
            return;
        }

        var raw = token.Type == JTokenType.String ? (string?)token : token.ToString(Formatting.None);
        if (!string.IsNullOrEmpty(raw))
        {
            collected.Add(raw);
        }
    }

    private bool ScanForRedactToken(JObject obj, Type clrType, Type? entryType, SensitiveAttribute? inheritedSensitive)
    {
        if (obj == null || clrType == null) return false;
        var classAttr = inheritedSensitive ?? clrType.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        JsonObjectContract? contract = null;
        try { contract = _contractResolver.ResolveContract(clrType) as JsonObjectContract; }
        catch { contract = null; }

        foreach (var jProp in obj.Properties())
        {
            var (clrProp, propAttr) = FindProperty(clrType, contract, jProp);
            var effective = propAttr ?? classAttr;

            if (effective != null && TokenContainsRedact(jProp.Value))
            {
                return true;
            }

            foreach (var (nested, type, entries) in NestedObjects(jProp, contract, clrProp?.PropertyType, entryType))
            {
                if (ScanForRedactToken(nested, type, entries, effective)) return true;
            }
        }
        return false;
    }

    private static bool TokenContainsRedact(JToken token)
    {
        if (token == null) return false;
        if (token.Type == JTokenType.String && (string?)token == DefaultRedactToken) return true;
        if (token is JObject o)
        {
            foreach (var c in o.Properties())
            {
                if (TokenContainsRedact(c.Value)) return true;
            }
        }
        if (token is JArray a)
        {
            foreach (var c in a)
            {
                if (TokenContainsRedact(c)) return true;
            }
        }
        return false;
    }

    private Dictionary<string, Type> BuildTypeCache()
    {
        return _platform.EventTypes
            .Where(et => et != null && !string.IsNullOrEmpty(et.Id) && et.GetEventClassType() != null)
            .GroupBy(et => et.Id)
            .ToDictionary(g => g.Key, g => g.First().GetEventClassType());
    }

    private Type? ResolveType(string eventTypeId)
    {
        if (string.IsNullOrEmpty(eventTypeId))
        {
            return null;
        }

        _typeCache.Value.TryGetValue(eventTypeId, out var type);
        return type;
    }

    private void ValidateAttributes()
    {
        var seen = new HashSet<Type>();
        foreach (var et in _platform.EventTypes)
        {
            var t = et?.GetEventClassType();
            if (t == null) continue;
            ValidateType(t, seen);
        }
    }

    private static void ValidateType(Type t, HashSet<Type> seen)
    {
        if (t == null || !seen.Add(t)) return;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var attr = p.GetCustomAttribute<SensitiveAttribute>(inherit: true);
            if (attr != null && attr.Mode == MaskMode.PartialReveal && attr.Reveal <= 0)
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"[Sensitive] on {t.FullName}.{p.Name} uses PartialReveal but Reveal={attr.Reveal}. " +
                    $"PartialReveal requires Reveal > 0; otherwise use MaskMode.Redact explicitly."));
            }

            var propType = p.PropertyType;
            if (propType == typeof(string)) continue;
            if (propType.IsClass)
            {
                ValidateType(propType, seen);
            }
            var element = SensitiveTypeInspector.GetEnumerableElementType(propType);
            if (element != null && element != typeof(object))
            {
                ValidateType(element, seen);
            }
        }
    }

    // In a dictionary, an object or a list under that name is an entry.
    private static bool IsMarker(JProperty jProp, Type? entryType)
        => jProp.Name == PiiMaskedMarker && (entryType == null || jProp.Value is not JContainer);

    private static (PropertyInfo? Property, SensitiveAttribute? Mark) FindProperty(Type clrType, JsonObjectContract? contract, JProperty jProp)
    {
        var jsonProp = contract?.Properties.GetClosestMatchProperty(jProp.Name);
        var found = jsonProp?.UnderlyingName == null ? default : FindProperty(clrType, jsonProp.UnderlyingName);
        return found.Property == null ? FindProperty(clrType, jProp.Name) : found;
    }

    private static (PropertyInfo? Property, SensitiveAttribute? Mark) FindProperty(Type clrType, string name)
    {
        try
        {
            var property = clrType.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            return (property, property?.GetCustomAttribute<SensitiveAttribute>(inherit: true));
        }
        catch (AmbiguousMatchException)
        {
            // Several indexers, a property hidden by one of another type, or names that differ in casing only.
            // Marks that differ mask the whole value.
            var candidates = clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.GetIndexParameters().Length == 0)
                .ToList();
            var marks = candidates.Select(p => p.GetCustomAttribute<SensitiveAttribute>(inherit: true)).OfType<SensitiveAttribute>().Distinct().ToList();
            return (candidates.OrderByDescending(p => p.Name == name)
                    .ThenBy(p => candidates.Count(other => other.DeclaringType!.IsSubclassOf(p.DeclaringType!)))
                    .FirstOrDefault(),
                marks.Count > 1 ? new SensitiveAttribute() : marks.FirstOrDefault());
        }
    }

    /// <summary>
    /// The objects in a member's value, each with the type it is read as and, when that is a dictionary, the
    /// type of its entries; what a converter on the member wrote has no entries. An entry of a dictionary class
    /// whose key is also the name of one of that class's own properties is read as both types.
    /// </summary>
    private static IEnumerable<(JObject Value, Type Type, Type? EntryType)> NestedObjects(JProperty jProp, JsonObjectContract? contract, Type? memberType, Type? entryType)
    {
        var value = jProp.Value;
        var converted = contract?.Properties.GetClosestMatchProperty(jProp.Name)?.Converter != null;
        foreach (var (type, isConverted) in new[] { (memberType, converted), (entryType, false) })
        {
            var objectType = value is JArray && type != null ? SensitiveTypeInspector.GetEnumerableElementType(type) : type;
            if (objectType == null) continue;
            var reading = Tuple.Create(objectType, isConverted ? null : SensitiveTypeInspector.GetDictionaryValueType(objectType));

            foreach (var item in value is JArray array ? array.OfType<JObject>() : new[] { value }.OfType<JObject>())
            {
                // Once per type, or the work would double with each level of such entries.
                var readAs = item.Annotations<Tuple<Type, Type?>>().ToList();
                if (readAs.Contains(reading)) continue;
                if (readAs.Count == MaxTypesPerObject) throw new InvalidOperationException("An object in the payload can be read as too many types.");
                item.AddAnnotation(reading);
                yield return (item, reading.Item1, reading.Item2);
            }
        }
    }

    private void MaskObject(JObject obj, Type clrType, Type? entryType, SensitiveAttribute? inheritedSensitive, ref bool maskedAny)
    {
        if (obj == null || clrType == null)
        {
            return;
        }

        var classAttr = inheritedSensitive ?? clrType.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        JsonObjectContract? contract = null;
        try
        {
            contract = _contractResolver.ResolveContract(clrType) as JsonObjectContract;
        }
        catch
        {
            contract = null;
        }

        foreach (var jProp in obj.Properties().ToList())
        {
            // Don't recurse into our own sidecar marker if it's already present (idempotent re-mask).
            if (IsMarker(jProp, entryType)) continue;

            var (clrProp, propAttr) = FindProperty(clrType, contract, jProp);
            var effective = propAttr ?? classAttr;

            if (effective != null)
            {
                ApplyMaskRecursive(jProp, effective, ref maskedAny);
            }

            // The marks in an entry count too when its key names a marked property of the dictionary class.
            if (effective == null || propAttr != null)
            {
                foreach (var (nested, type, entries) in NestedObjects(jProp, contract, effective == null ? clrProp?.PropertyType : null, entryType))
                {
                    MaskObject(nested, type, entries, inheritedSensitive: null, ref maskedAny);
                }
            }
        }
    }

    private void RedactObject(JObject obj, Type clrType, Type? entryType, SensitiveAttribute? inheritedSensitive, ref bool redactedAny)
    {
        if (obj == null || clrType == null)
        {
            return;
        }

        var classAttr = inheritedSensitive ?? clrType.GetCustomAttribute<SensitiveAttribute>(inherit: true);
        JsonObjectContract? contract = null;
        try
        {
            contract = _contractResolver.ResolveContract(clrType) as JsonObjectContract;
        }
        catch
        {
            contract = null;
        }

        foreach (var jProp in obj.Properties().ToList())
        {
            if (IsMarker(jProp, entryType))
            {
                continue;
            }

            var (clrProp, propAttr) = FindProperty(clrType, contract, jProp);
            var effective = propAttr ?? classAttr;
            if (effective != null)
            {
                jProp.Value = RedactToken(jProp.Value, ref redactedAny);
            }
            else
            {
                foreach (var (nested, type, entries) in NestedObjects(jProp, contract, clrProp?.PropertyType, entryType))
                {
                    RedactObject(nested, type, entries, inheritedSensitive: null, ref redactedAny);
                }
            }
        }
    }

    [return: NotNullIfNotNull(nameof(token))]
    private static JToken? RedactToken(JToken? token, ref bool redactedAny)
    {
        if (token == null || token.Type == JTokenType.Null)
        {
            return token;
        }

        if (token is JObject obj)
        {
            foreach (var child in obj.Properties().ToList())
            {
                child.Value = RedactToken(child.Value, ref redactedAny);
            }

            return obj;
        }

        if (token is JArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                array[i] = RedactToken(array[i], ref redactedAny);
            }

            return array;
        }

        redactedAny = true;
        return new JValue(DefaultRedactToken);
    }

    private void ApplyMaskRecursive(JProperty jProp, SensitiveAttribute attr, ref bool maskedAny)
    {
        jProp.Value = MaskToken(jProp.Value, attr, ref maskedAny);
    }

    [return: NotNullIfNotNull(nameof(token))]
    private JToken? MaskToken(JToken? token, SensitiveAttribute attr, ref bool maskedAny)
    {
        if (token == null || token.Type == JTokenType.Null)
        {
            return token;
        }

        if (token is JObject obj)
        {
            foreach (var child in obj.Properties().ToList())
            {
                child.Value = MaskToken(child.Value, attr, ref maskedAny);
            }
            return obj;
        }

        if (token is JArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                arr[i] = MaskToken(arr[i], attr, ref maskedAny);
            }
            return arr;
        }

        // Masked already, as part of an entry that is read as two types: only a Redact mark replaces the first.
        if (attr.Mode != MaskMode.Redact && token.Annotation<SensitiveAttribute>() != null) return token;

        // Leaf value with a non-null sensitive attribute — mark and mask.
        maskedAny = true;
        var raw = token.Type == JTokenType.String ? (string?)token : token.ToString(Formatting.None);
        var mask = new JValue(MaskString(raw, attr));
        mask.AddAnnotation(attr);
        token.AddAnnotation(attr); // A token that equals its mask stays in place.
        return mask;
    }

    [return: NotNullIfNotNull(nameof(value))]
    private string? MaskString(string? value, SensitiveAttribute attr)
    {
        if (value == null)
        {
            return null;
        }

        switch (attr.Mode)
        {
            case MaskMode.PartialReveal:
                if (attr.Reveal > 0 && value.Length > attr.Reveal)
                {
                    return string.Concat(new string('*', value.Length - attr.Reveal), value.AsSpan(value.Length - attr.Reveal));
                }
                return DefaultRedactToken;

            case MaskMode.Hash:
                return HashWithSalt(value);

            case MaskMode.Redact:
            default:
                return DefaultRedactToken;
        }
    }

    /// <summary>
    /// Produces a deterministic pseudonymous token for log correlation: same input + same salt
    /// yields the same output. NOT a MAC — the salt is not assumed secret, so this hash must
    /// not be used to authenticate values. Suitable only for pseudonymization / correlation.
    /// </summary>
    private string HashWithSalt(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(_hashSalt + value);
        var hash = SHA256.HashData(bytes);
        var sb = new StringBuilder(hash.Length * 2);
        for (int i = 0; i < hash.Length; i++)
        {
            sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
