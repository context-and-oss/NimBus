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

    private readonly IPlatform _platform;
    private readonly string _hashSalt;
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

        JObject root;
        try
        {
            root = JObject.Parse(eventJson);
        }
        catch (JsonException)
        {
            return InvalidJsonMarker;
        }

        bool maskedAny = false;
        Walk(root, clrType, (token, mark) => MaskToken(token, mark, ref maskedAny));
        if (maskedAny)
        {
            root[PiiMaskedMarker] = true;
        }
        return root.ToString(Formatting.None);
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

        JObject root;
        try
        {
            root = JObject.Parse(eventJson);
        }
        catch (JsonException)
        {
            return InvalidJsonMarker;
        }

        var redactedAny = false;
        Walk(root, clrType, (token, _) => RedactToken(token, ref redactedAny));
        if (redactedAny)
        {
            root[PiiMaskedMarker] = true;
        }

        return root.ToString(Formatting.None);
    }

    public bool ContainsRedactPlaceholder(string eventTypeId, string eventJson)
    {
        if (string.IsNullOrEmpty(eventJson)) return false;

        JObject root;
        try { root = JObject.Parse(eventJson); }
        catch (JsonException) { return false; }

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
        var found = false;
        Walk(root, clrType, (token, _) =>
        {
            found = found || TokenContainsRedact(token);
            return token;
        });
        return found;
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
        catch (JsonException)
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

        JObject root;
        try
        {
            root = JObject.Parse(eventJson);
        }
        catch (JsonException)
        {
            values = null;
            return false;
        }

        var collected = new List<string>();
        Walk(root, clrType, (token, _) =>
        {
            CollectLeafValues(token, collected);
            return token;
        });
        values = collected;
        return true;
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

    /// <summary>
    /// Follows a payload beside its event type and calls <paramref name="apply"/> once for each value a
    /// mark covers, putting what it returns in the value's place. Masking, redaction, collection and the
    /// placeholder scan all run through here, so they reach the same values.
    /// </summary>
    private static void Walk(JObject root, Type eventType, Func<JToken, SensitiveAttribute, JToken> apply)
        => Visit(root, eventType, inherited: null, apply);

    private static JToken Visit(JToken token, Type type, SensitiveAttribute? inherited, Func<JToken, SensitiveAttribute, JToken> apply)
    {
        var shape = PayloadShape.Of(type);
        var mark = shape.Mark ?? inherited;
        if (shape.IsUndescribed)
            return Apply(token, mark ?? UndescribedMark, apply);

        switch (token)
        {
            case JObject obj:
                foreach (var property in obj.Properties())
                {
                    if (IsMaskedMarker(property)) continue;

                    // A member's own mark wins over its class's, and covers all of the member's value.
                    var member = shape.Find(property.Name);
                    var value = (member.Mark ?? mark) is { } effective ? apply(property.Value, effective)
                        : member.Type is null ? Apply(property.Value, UndescribedMark, apply)
                        : Visit(property.Value, member.Type, inherited: null, apply);
                    if (!ReferenceEquals(value, property.Value)) property.Value = value;
                }

                return obj;

            // An array of arrays keeps the type until one has elements of another type, as in a
            // two-dimensional array. The elements' own marks win over the collection's.
            case JArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var item = Visit(array[i], shape.ElementType ?? type, mark, apply);
                    if (!ReferenceEquals(item, array[i])) array[i] = item;
                }

                return array;

            default:
                return Apply(token, mark, apply);
        }
    }

    private static JToken Apply(JToken token, SensitiveAttribute? mark, Func<JToken, SensitiveAttribute, JToken> apply)
        => mark is null ? token : apply(token, mark);

    // What applies to an unmarked value its declared type says nothing about, such as an object, a JSON
    // token or a name the class does not declare: no mark, so the value stays as it is.
    private static SensitiveAttribute? UndescribedMark => null;

    // The sidecar this class writes, not a member or a dictionary key of the same name.
    private static bool IsMaskedMarker(JProperty property)
        => property.Name == PiiMaskedMarker && property.Value.Type == JTokenType.Boolean && property.Parent?.Parent is null;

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

        // Leaf value with a non-null sensitive attribute — mark and mask.
        maskedAny = true;
        var raw = token.Type == JTokenType.String ? (string?)token : token.ToString(Formatting.None);
        return new JValue(MaskString(raw, attr));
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
