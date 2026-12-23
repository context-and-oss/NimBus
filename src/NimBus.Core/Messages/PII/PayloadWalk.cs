using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace NimBus.Core.Messages.PII;

/// <summary>
/// Follows a payload beside its event type to the values a <see cref="SensitiveAttribute"/> covers.
/// Masking, redaction, collection and the placeholder scan all start from what it finds, so they
/// reach the same values. A value that can be read in more than one way is found when any reading
/// marks it, with the mark that shows the least of it.
/// </summary>
internal sealed class PayloadWalk
{
    // By reference: two tokens with the same value are two places in the payload.
    private readonly Dictionary<JToken, SensitiveAttribute> _found = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(int Position, Type Type, SensitiveAttribute? Inherited)> _read = [];
    private readonly Dictionary<JToken, int> _positions = new(ReferenceEqualityComparer.Instance);

    private PayloadWalk() { }

    /// <summary>The sensitive values in <paramref name="root"/>, none of them null, an object or an array, each with its mark.</summary>
    public static IReadOnlyDictionary<JToken, SensitiveAttribute> FindSensitive(JObject root, Type eventType)
    {
        var walk = new PayloadWalk();
        walk.Visit(root, eventType, inherited: null);
        return walk._found;
    }

    // inherited is the mark of a collection class around the value: it applies where no other mark does.
    private void Visit(JToken token, Type type, SensitiveAttribute? inherited)
    {
        var shape = PayloadShape.Of(type);
        var mark = shape.Mark ?? inherited;
        if (shape.IsUndescribed)
        {
            Cover(token, mark ?? UndescribedMark);
            return;
        }

        switch (token)
        {
            case JObject obj:
                foreach (var property in obj.Properties())
                {
                    if (IsMaskedMarker(property)) continue;

                    var members = shape.Find(property);
                    foreach (var member in members)
                    {
                        // A member's own mark wins over its class's, and either covers all of the member's value.
                        if ((member.Mark ?? shape.Mark) is { } own) Cover(property.Value, own);
                        // In a marked collection class the marks inside an entry count as well.
                        if (member.Mark is not null || (shape.Mark is not null && shape.ElementType is null)) continue;

                        if (member.Type is null) Cover(property.Value, mark ?? UndescribedMark);
                        else if (members.Count == 1 || IsFirstReading(property.Value, member.Type, mark)) Visit(property.Value, member.Type, mark);
                    }
                }

                break;

            // An array of arrays keeps the type until one has elements of another type, as in a
            // two-dimensional array.
            case JArray array:
                foreach (var item in array) Visit(item, shape.ElementType ?? type, mark);
                break;

            default:
                Cover(token, mark);
                break;
        }
    }

    // Two readings of every level would double the work with each one, so none is repeated.
    private bool IsFirstReading(JToken token, Type type, SensitiveAttribute? inherited)
    {
        if (token is not JContainer) return true;
        if (!_positions.TryGetValue(token, out var position)) _positions.Add(token, position = _positions.Count);
        return _read.Add((position, type, inherited));
    }

    private void Cover(JToken token, SensitiveAttribute? mark)
    {
        if (mark is null || token.Type == JTokenType.Null) return;

        if (token is JObject or JArray)
        {
            foreach (var child in token.Children()) Cover(child is JProperty property ? property.Value : child, mark);
        }
        else if (!_found.TryGetValue(token, out var other) || Shown(token, mark) < Shown(token, other))
        {
            _found[token] = mark;
        }
    }

    // How much a mark shows of a value: nothing, a hash to compare it by, or its last characters.
    private static int Shown(JToken token, SensitiveAttribute mark) => mark.Mode switch
    {
        MaskMode.Hash => 1,
        MaskMode.PartialReveal when mark.Reveal > 0 && EventJsonMasker.RawText(token).Length > mark.Reveal => 1 + mark.Reveal,
        _ => 0,
    };

    // What applies to an unmarked value its declared type says nothing about, such as an object, a JSON
    // token or a name the class does not declare: no mark, so the value stays as it is.
    private static SensitiveAttribute? UndescribedMark => null;

    // The sidecar the masker writes, not a member or a dictionary key of the same name.
    private static bool IsMaskedMarker(JProperty property)
        => property.Name == EventJsonMasker.PiiMaskedMarker && property.Value.Type == JTokenType.Boolean && property.Parent?.Parent is null;
}
