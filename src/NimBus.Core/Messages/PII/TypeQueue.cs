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
internal sealed class TypeQueue(int maxTypes = TypeQueue.MaxTypes)
{
    /// <summary>The last stop, for a type that grows in several directions at once.</summary>
    public const int MaxTypes = 5_000;

    // A path ends when a generic type definition has come back on it this many times, each time with
    // deeper arguments. By then every definition on the way round has been visited, and with it every
    // mark: only the arguments still change. A chain of different definitions is never cut.
    private const int MaxReturns = 6;

    private readonly HashSet<Type> _seen = [];
    private readonly Dictionary<Type, int> _depths = [];
    private readonly Queue<Step> _pending = new();
    private Step? _taken;
    private int _added;

    /// <summary>Whether the last stop was reached, so that types were left out that nothing is known of.</summary>
    public bool IsCutShort { get; private set; }

    /// <summary>Starts a new walk at <paramref name="root"/>, past the types an earlier one visited.</summary>
    public void Start(Type root)
    {
        _pending.Clear();
        _taken = null;
        _added = 0;
        IsCutShort = false;
        Add(root);
    }

    /// <summary>Adds a type the last one taken leads to, unless it was added before or is past a bound.</summary>
    public void Add(Type type)
    {
        if (_seen.Contains(type)) return;

        var step = new Step(type, NestingDepth(type), _taken);
        if (step.Returns() >= MaxReturns) return;
        if (_added >= maxTypes)
        {
            IsCutShort = true;
            return;
        }

        _seen.Add(type);
        _added++;
        _pending.Enqueue(step);
    }

    /// <summary>Takes the next type; false when none is left.</summary>
    public bool TryTake([NotNullWhen(true)] out Type? type)
    {
        var any = _pending.TryDequeue(out _taken);
        type = _taken?.Type;
        return any;
    }

    // Remembered, since a type argument used twice at every level would be measured twice as often at each.
    private int NestingDepth(Type type)
    {
        if (!type.HasElementType && !type.IsGenericType) return 0;
        if (_depths.TryGetValue(type, out var depth)) return depth;

        depth = 1 + (type.HasElementType ? NestingDepth(type.GetElementType()!) : type.GetGenericArguments().Max(NestingDepth));
        _depths.Add(type, depth);
        return depth;
    }

    private sealed record Step(Type Type, int Depth, Step? From)
    {
        public int Returns()
        {
            if (!Type.IsGenericType) return 0;

            var definition = Type.GetGenericTypeDefinition();
            var returns = 0;
            var depth = Depth;
            for (var step = From; step is not null; step = step.From)
            {
                if (step.Depth >= depth || !step.Type.IsGenericType || step.Type.GetGenericTypeDefinition() != definition) continue;
                returns++;
                depth = step.Depth;
            }

            return returns;
        }
    }
}
