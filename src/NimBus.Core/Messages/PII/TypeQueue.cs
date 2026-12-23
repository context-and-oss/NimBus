using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace NimBus.Core.Messages.PII;

/// <summary>
/// The types a walk over a type's members has yet to visit, nearest first and each one once. It always
/// ends: a generic type can lead to ever deeper ones, as <c>Node&lt;T&gt;</c> with a
/// <c>Node&lt;Node&lt;T&gt;&gt;</c> does, and none of those is the same type twice.
/// </summary>
internal sealed class TypeQueue
{
    // A path ends after its generic nesting has reached a new depth this many times. One declared type
    // counts once, however deep it is, so no hand-written model comes near it.
    private const int MaxDeepenings = 6;

    // For a type that grows in several directions at once.
    private const int MaxTypes = 5000;

    private readonly HashSet<Type> _seen = [];
    private readonly Queue<(Type Type, int Deepest, int Deepenings)> _pending = new();
    private int _deepest;
    private int _deepenings;
    private int _added;

    /// <summary>Starts a new walk at <paramref name="root"/>, past the types an earlier one visited.</summary>
    public void Start(Type root)
    {
        _pending.Clear();
        _deepest = _deepenings = _added = 0;
        Add(root);
    }

    /// <summary>Adds a type the last one taken leads to, unless it was added before or is past the bound.</summary>
    public void Add(Type type)
    {
        if (_added >= MaxTypes || _seen.Contains(type)) return;

        var depth = NestingDepth(type);
        var deepenings = depth > _deepest ? _deepenings + 1 : _deepenings;
        if (deepenings > MaxDeepenings) return;

        _seen.Add(type);
        _added++;
        _pending.Enqueue((type, Math.Max(depth, _deepest), deepenings));
    }

    /// <summary>Takes the next type; false when none is left.</summary>
    public bool TryTake([NotNullWhen(true)] out Type? type)
    {
        var any = _pending.TryDequeue(out var next);
        (type, _deepest, _deepenings) = next;
        return any;
    }

    private static int NestingDepth(Type type)
        => type.HasElementType ? 1 + NestingDepth(type.GetElementType()!)
            : type.IsGenericType ? 1 + type.GetGenericArguments().Max(NestingDepth)
            : 0;
}
