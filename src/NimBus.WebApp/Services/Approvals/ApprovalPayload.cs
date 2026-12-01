using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>The kind of value a correctable field takes.</summary>
public enum ApprovalValueKind
{
    /// <summary>A JSON string: text, a date, a GUID or anything else that is not a number or a boolean.</summary>
    Text,

    /// <summary>A JSON number.</summary>
    Number,

    /// <summary>A JSON boolean.</summary>
    Boolean,
}

/// <summary>
/// Reads the values an approval request names from a stored payload, and writes the values a
/// person entered into it (Spec 051 §3.5, §3.6). A path is a plain dotted path to one value, as
/// the correction settings store it. Only the entered paths change: every other token of the
/// payload is kept as it was stored.
/// </summary>
public static class ApprovalPayload
{
    // An untouched field is sent back as it was stored: dates stay the strings they were, and
    // numbers are read as decimals, which keep their digits and trailing zeros where a double
    // would round them.
    private static readonly JsonSerializerSettings Settings = new()
    {
        DateParseHandling = DateParseHandling.None,
        FloatParseHandling = FloatParseHandling.Decimal,
    };

    // For a payload with a number no decimal holds, such as 1e40.
    private static readonly JsonSerializerSettings DoubleSettings = new() { DateParseHandling = DateParseHandling.None };

    /// <summary>The kind of value <paramref name="valueType"/> takes in JSON.</summary>
    /// <param name="valueType">The field's CLR type, or null when it is not known.</param>
    public static ApprovalValueKind KindOf(Type? valueType)
    {
        var type = valueType is null ? null : Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (type is null)
            return ApprovalValueKind.Text;
        if (type == typeof(bool))
            return ApprovalValueKind.Boolean;
        return Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32
            or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal
            && !type.IsEnum
            ? ApprovalValueKind.Number
            : ApprovalValueKind.Text;
    }

    /// <summary>The payload as a JSON object, or null when it is missing or not one.</summary>
    /// <param name="payload">The stored payload.</param>
    public static JObject? Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        foreach (var settings in new[] { Settings, DoubleSettings })
        {
            try
            {
                return JsonConvert.DeserializeObject<JToken>(payload, settings) as JObject;
            }
            catch (JsonException)
            {
                // Not JSON, or a number the first settings cannot hold.
            }
        }

        return null;
    }

    /// <summary>
    /// The value at <paramref name="path"/> as text, or null when the payload holds none there, it
    /// is null, or it is an object or an array.
    /// </summary>
    /// <param name="payload">The parsed payload.</param>
    /// <param name="path">A dotted path such as <c>$.Address.Street</c>.</param>
    public static string? ReadValue(JObject? payload, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        JToken? current = payload;
        foreach (var segment in Segments(path))
        {
            if (current is not JObject parent)
                return null;
            current = Property(parent, segment)?.Value;
        }

        return current is JValue { Value: not null } value
            ? value.Value switch
            {
                bool flag => flag ? "true" : "false",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                var other => other.ToString(),
            }
            : null;
    }

    /// <summary>
    /// The JSON value <paramref name="text"/> stands for in a field of <paramref name="valueType"/>;
    /// false, with why, when the field cannot take it.
    /// </summary>
    /// <param name="text">What the person typed, trimmed and not empty.</param>
    /// <param name="valueType">The field's CLR type, or null when it is not known.</param>
    /// <param name="value">The JSON value to write.</param>
    /// <param name="problem">Why the text does not fit, for example "is not a number".</param>
    public static bool TryConvert(string text, Type? valueType, out JValue value, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        problem = null;
        var type = valueType is null ? null : Nullable.GetUnderlyingType(valueType) ?? valueType;
        switch (KindOf(type))
        {
            case ApprovalValueKind.Boolean:
                if (bool.TryParse(text, out var flag))
                {
                    value = new JValue(flag);
                    return true;
                }

                value = JValue.CreateNull();
                problem = "must be true or false";
                return false;

            case ApprovalValueKind.Number:
                if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
                    value = new JValue(whole);
                else if (decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fraction))
                    value = new JValue(fraction);
                else
                {
                    value = JValue.CreateNull();
                    problem = "is not a number (use a point as the decimal separator)";
                    return false;
                }

                break;

            default:
                // An enum without a converter is a number in the payload; its name is read too.
                value = type is { IsEnum: true } && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var member)
                    ? new JValue(member)
                    : new JValue(text);
                break;
        }

        if (type is null || type == typeof(string))
            return true;

        // The handler reads the value from JSON into the field's type; a value it cannot read
        // would fail there. Read from text, as the handler does: a token converts more leniently.
        try
        {
            JsonConvert.DeserializeObject(value.ToString(Formatting.None), type, Settings);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            problem = $"is not a valid {Describe(type)}";
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="values"/> into a copy of <paramref name="payload"/>; false, with the
    /// path, when a value's parent object is missing from the payload.
    /// </summary>
    /// <param name="payload">The parsed stored payload.</param>
    /// <param name="values">Each path and the JSON value to put there.</param>
    /// <param name="patched">The payload with the values.</param>
    /// <param name="missingParentOf">The first path whose parent is not an object in the payload.</param>
    public static bool TryApply(JObject payload, IEnumerable<(string Path, JValue Value)> values, out JObject patched, out string? missingParentOf)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(values);
        patched = (JObject)payload.DeepClone();
        missingParentOf = null;
        foreach (var (path, value) in values)
        {
            var segments = Segments(path);
            var parent = patched;
            foreach (var segment in segments.Take(segments.Length - 1))
            {
                if (Property(parent, segment)?.Value is not JObject child)
                {
                    missingParentOf = path;
                    return false;
                }

                parent = child;
            }

            // The stored spelling wins, so a payload never gets the same property twice.
            var name = Property(parent, segments[^1])?.Name ?? segments[^1];
            parent[name] = value;
        }

        return true;
    }

    /// <summary>The payload as the text that is sent.</summary>
    /// <param name="payload">The patched payload.</param>
    public static string Serialize(JObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return payload.ToString(Formatting.None);
    }

    private static string[] Segments(string path)
        => path.StartsWith("$.", StringComparison.Ordinal) ? path[2..].Split('.') : path.Split('.');

    private static JProperty? Property(JObject parent, string name)
        => parent.Property(name, StringComparison.Ordinal) ?? parent.Property(name, StringComparison.OrdinalIgnoreCase);

    private static string Describe(Type type)
    {
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly))
            return "date";
        if (type == typeof(Guid))
            return "GUID";
        if (type.IsEnum)
            return $"value of {type.Name}";
        return KindOf(type) == ApprovalValueKind.Number ? "number for this field" : type.Name;
    }
}
