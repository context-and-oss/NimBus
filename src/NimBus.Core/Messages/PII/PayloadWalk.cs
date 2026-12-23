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
    // Reading a value in two ways, again at every level below it, doubles the work with each level, and
    // the types with it. A payload whose event type is that ambiguous is given up on.
    private const int MaxTypes = 1_000;
    private const int MinReadings = 10_000;
    private const int ReadingsPerCharacter = 16;

    // By reference: two tokens with the same value are two places in the payload.
    private readonly Dictionary<JToken, SensitiveAttribute> _found = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(int Position, Type Type, SensitiveAttribute? Inherited, bool Converted)> _read = [];
    private readonly Dictionary<JToken, int> _positions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Type, PayloadShape> _shapes = [];
    private long _readingsLeft;

    private PayloadWalk(int length) => _readingsLeft = MinReadings + ((long)ReadingsPerCharacter * length);

    /// <summary>
    /// The sensitive values in <paramref name="root"/>, none of them null, an object or an array, each
    /// with its mark. Null when that takes more work than a payload of <paramref name="length"/>
    /// characters is given; the caller must then treat all of the payload as sensitive.
    /// </summary>
    public static IReadOnlyDictionary<JToken, SensitiveAttribute>? FindSensitive(JObject root, Type eventType, int length)
    {
        var walk = new PayloadWalk(length);
        walk.Visit(root, eventType, inherited: null, converted: false);
        return walk._readingsLeft > 0 ? walk._found : null;
    }

    // inherited is the mark of a collection class around the value: it applies where no other mark does.
    // converted says that a converter of the member wrote the value, so its type does not describe it.
    private void Visit(JToken token, Type type, SensitiveAttribute? inherited, bool converted)
    {
        if (Shape(type) is not { } shape || --_readingsLeft <= 0) return;

        var mark = shape.Mark ?? inherited;
        if (shape.IsUndescribed)
        {
            Cover(token, mark ?? UndescribedMark);
            return;
        }

        if (converted || shape.IsConverted)
        {
            Cover(token, shape.ConvertedMark ?? inherited);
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
                        if (member.Mark is not null || (shape.Mark is not null && shape.ElementTypes.Count == 0)) continue;

                        if (member.Type is null) Cover(property.Value, mark ?? UndescribedMark);
                        else Read(property.Value, member.Type, mark, member.IsConverted, only: members.Count == 1);
                    }
                }

                break;

            // An array of arrays keeps the type until one has elements of another type.
            case JArray array when shape.ElementTypes.Count == 0:
                foreach (var item in array) Visit(item, type, mark, converted: false);
                break;

            case JArray array:
                foreach (var elementType in shape.ElementTypes)
                    VisitItems(array, shape.Rank, elementType, mark, only: shape.ElementTypes.Count == 1);
                break;

            default:
                Cover(token, mark);
                break;
        }
    }

    private void VisitItems(JArray array, int rank, Type elementType, SensitiveAttribute? inherited, bool only)
    {
        foreach (var item in array)
        {
            if (rank > 1 && item is JArray row) VisitItems(row, rank - 1, elementType, inherited, only);
            else Read(item, elementType, inherited, converted: false, only);
        }
    }

    // One of several readings is not repeated for the same place.
    private void Read(JToken token, Type type, SensitiveAttribute? inherited, bool converted, bool only)
    {
        if (!only && token is JContainer)
        {
            if (!_positions.TryGetValue(token, out var position)) _positions.Add(token, position = _positions.Count);
            if (!_read.Add((position, type, inherited, converted))) return;
        }

        Visit(token, type, inherited, converted);
    }

    private PayloadShape? Shape(Type type)
    {
        if (_readingsLeft <= 0) return null;
        if (_shapes.TryGetValue(type, out var shape)) return shape;
        if (_shapes.Count >= MaxTypes)
        {
            _readingsLeft = 0;
            return null;
        }

        shape = PayloadShape.Of(type);
        _shapes.Add(type, shape);
        return shape;
    }

    private void Cover(JToken token, SensitiveAttribute? mark)
    {
        if (mark is null || token.Type == JTokenType.Null || --_readingsLeft <= 0) return;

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
