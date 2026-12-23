using System;
using System.Diagnostics.CodeAnalysis;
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

        return ReplaceSensitive(root, clrType, (leaf, mark) => MaskString(RawText(leaf), mark));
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

        return ReplaceSensitive(root, clrType, (_, _) => DefaultRedactToken);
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
        return PayloadWalk.FindSensitive(root, clrType).Keys
            .Any(leaf => leaf.Type == JTokenType.String && (string?)leaf == DefaultRedactToken);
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

        values = PayloadWalk.FindSensitive(root, clrType).Keys.Select(RawText).Where(value => value.Length > 0).ToList();
        return true;
    }

    private static string ReplaceSensitive(JObject root, Type eventType, Func<JToken, SensitiveAttribute, string> mask)
    {
        var sensitive = PayloadWalk.FindSensitive(root, eventType);
        foreach (var (leaf, mark) in sensitive)
        {
            // Set in place: replacing a token searches its array for it.
            if (leaf is JValue value) value.Value = mask(leaf, mark);
            else leaf.Replace(new JValue(mask(leaf, mark)));
        }

        if (sensitive.Count > 0)
        {
            root[PiiMaskedMarker] = true;
        }

        return root.ToString(Formatting.None);
    }

    /// <summary>The value as a mask or a text shows it: a string without its quotes, anything else as JSON.</summary>
    internal static string RawText(JToken leaf)
        => (leaf.Type == JTokenType.String ? (string?)leaf : leaf.ToString(Formatting.None)) ?? string.Empty;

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
        var types = new TypeQueue();
        foreach (var et in _platform.EventTypes)
        {
            var t = et?.GetEventClassType();
            if (t == null) continue;
            types.Start(t);
            while (types.TryTake(out var type)) ValidateType(type, types);
        }
    }

    private static void ValidateType(Type t, TypeQueue types)
    {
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
                types.Add(propType);
            }
            var element = SensitiveTypeInspector.GetEnumerableElementType(propType);
            if (element != null && element != typeof(object))
            {
                types.Add(element);
            }
        }
    }

    private string MaskString(string value, SensitiveAttribute attr)
    {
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
