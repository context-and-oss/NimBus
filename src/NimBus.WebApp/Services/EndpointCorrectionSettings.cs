using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NimBus.Core.Messages.PII;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services;

/// <summary>
/// Validates and normalises an endpoint's correction settings (Spec 051 §4): the payload paths an
/// approval request may name as wrong, and the evidence source bound to each. A path names one
/// value that is not sensitive, resolved against the event's class as the payload masker resolves
/// it; a path this WebApp cannot resolve is refused, so a sensitive value is never made correctable
/// by mistake. An evidence source is a field of the record a record binding of the same event type
/// identifies.
/// </summary>
public static partial class EndpointCorrectionSettings
{
    /// <summary>Most correctable fields one endpoint may list.</summary>
    public const int MaximumSettings = 100;

    /// <summary>Longest event type id, path or field name.</summary>
    public const int MaximumLength = EndpointRecordBindings.MaximumLength;

    /// <summary>
    /// Null when <paramref name="settings"/> are valid; otherwise why not, naming the row (1-based).
    /// The WebApp's <c>correction-settings.ts</c> gives the same messages for the checks it can make.
    /// </summary>
    /// <param name="settings">The settings as sent, untrimmed.</param>
    /// <param name="bindings">The endpoint's record bindings, normalised, from the same write.</param>
    /// <param name="resolveEventType">The event class of an event type id, or null when it is not known here.</param>
    /// <param name="stored">
    /// The settings stored before this write. A row already stored whose event type this WebApp no
    /// longer knows is kept as it is, so it does not block an unrelated change.
    /// </param>
    public static string? Validate(
        IEnumerable<(string? EventTypeId, string? PayloadPath, string? EvidenceRecordPath, string? EvidenceField)>? settings,
        IReadOnlyCollection<RecordBinding> bindings,
        Func<string, Type?> resolveEventType,
        IReadOnlyCollection<CorrectionSetting>? stored = null)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(resolveEventType);

        var list = settings?.ToList() ?? [];
        if (list.Count > MaximumSettings)
            return $"At most {MaximumSettings} correctable fields.";

        var seen = new Dictionary<(string, string), int>();
        for (var index = 0; index < list.Count; index++)
        {
            var row = $"Correctable field {index + 1}";
            var type = list[index].EventTypeId?.Trim() ?? string.Empty;
            var path = list[index].PayloadPath?.Trim() ?? string.Empty;
            var recordPath = list[index].EvidenceRecordPath?.Trim() ?? string.Empty;
            var field = list[index].EvidenceField?.Trim() ?? string.Empty;

            if (type.Length == 0 && path.Length == 0)
                return $"{row} is empty: fill in the event type and the payload path, or delete it.";
            if (type.Length == 0)
                return $"{row}: the event type is empty.";
            if (path.Length == 0)
                return $"{row}: the payload path is empty.";
            foreach (var (name, value) in new[] { ("the event type", type), ("the payload path", path), ("the evidence record", recordPath), ("the evidence field", field) })
            {
                if (value.Length > MaximumLength)
                    return $"{row}: {name} is longer than {MaximumLength} characters.";
            }

            if (type.AsSpan().ContainsAnyInRange('\0', '\u001f'))
                return $"{row}: the event type contains control characters.";
            if (!PathPattern().IsMatch(path))
                return $"{row}: the payload path '{path}' must be a dotted path such as $.CountryCode, without wildcards, indexes or filters.";
            var eventClass = resolveEventType(type);
            var spelled = path;
            if (eventClass is null)
            {
                if (!IsStored(stored, type, path))
                    return $"{row}: the event type {type} is not known to this NimBus, so its fields cannot be checked.";
            }
            else
            {
                var problem = EventPathInspector.Inspect(eventClass, path, out var canonical) switch
                {
                    EventPathKind.Value => null,
                    EventPathKind.Sensitive => $"{row}: {path} is sensitive in {type} and cannot be corrected through an approval request.",
                    EventPathKind.NotAValue => $"{row}: {path} is an object or a list in {type}; name one value inside it.",
                    _ => $"{row}: {path} is not a field the payload of {type} carries.",
                };
                if (problem is not null)
                    return problem;
                spelled = canonical!;
            }

            // Two spellings of one value are one field.
            if (seen.TryGetValue((type.ToUpperInvariant(), spelled.ToUpperInvariant()), out var first))
                return $"{row}: the path {path} is already correctable for {type} in correctable field {first}.";
            seen[(type.ToUpperInvariant(), spelled.ToUpperInvariant())] = index + 1;

            if ((recordPath.Length == 0) != (field.Length == 0))
                return $"{row}: an evidence source needs both the bound record and its field, or neither.";
            if (recordPath.Length > 0)
            {
                if (!bindings.Any(b => string.Equals(b.EventTypeId, type, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(b.PayloadPath, recordPath, StringComparison.OrdinalIgnoreCase)))
                    return $"{row}: the evidence record {recordPath} is not a record binding of {type}.";
                if (!FieldPattern().IsMatch(field))
                    return $"{row}: the evidence field '{field}' must be a name of letters, digits, '.', '_' or '-'.";
            }
        }

        return null;
    }

    /// <summary>
    /// The settings trimmed, as stored: each path in the payload's own spelling when the event type
    /// is known here, and an evidence source absent on both sides as null.
    /// </summary>
    /// <param name="settings">Validated settings.</param>
    /// <param name="bindings">The endpoint's normalised record bindings, whose path spelling the evidence record takes.</param>
    /// <param name="resolveEventType">The event class of an event type id, or null when it is not known here.</param>
    public static List<CorrectionSetting> Normalize(
        IEnumerable<(string? EventTypeId, string? PayloadPath, string? EvidenceRecordPath, string? EvidenceField)>? settings,
        IReadOnlyCollection<RecordBinding> bindings,
        Func<string, Type?> resolveEventType)
        => settings?.Select(s =>
        {
            var type = s.EventTypeId!.Trim();
            var path = s.PayloadPath!.Trim();
            var eventClass = resolveEventType(type);
            if (eventClass is not null && EventPathInspector.Inspect(eventClass, path, out var canonical) == EventPathKind.Value)
                path = canonical!;
            var recordPath = string.IsNullOrWhiteSpace(s.EvidenceRecordPath) ? null : s.EvidenceRecordPath.Trim();
            return new CorrectionSetting
            {
                EventTypeId = type,
                PayloadPath = path,
                EvidenceRecordPath = recordPath is null
                    ? null
                    : bindings.First(b => string.Equals(b.EventTypeId, type, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(b.PayloadPath, recordPath, StringComparison.OrdinalIgnoreCase)).PayloadPath,
                EvidenceField = recordPath is null ? null : s.EvidenceField!.Trim(),
            };
        }).ToList() ?? [];

    private static bool IsStored(IReadOnlyCollection<CorrectionSetting>? stored, string type, string path)
        => stored?.Any(s => string.Equals(s.EventTypeId, type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.PayloadPath, path, StringComparison.OrdinalIgnoreCase)) == true;

    [GeneratedRegex(@"^\$(\.[A-Za-z_][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.\-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPattern();
}
