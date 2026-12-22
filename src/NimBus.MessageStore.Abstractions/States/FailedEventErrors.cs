using System;
using System.Collections.Generic;

namespace NimBus.MessageStore.States;

/// <summary>
/// Result of <see cref="Abstractions.IMessageTrackingStore.GetFailedEventErrors"/>: the newest
/// unresolved failures, with only what grouping them by error needs.
/// </summary>
public sealed class FailedEventErrors
{
    /// <summary>The failures, newest first.</summary>
    public IReadOnlyList<UnresolvedEvent> Events { get; set; } = Array.Empty<UnresolvedEvent>();

    /// <summary>
    /// True when there were more failures than the caller asked for. Like the continuation token of
    /// <see cref="Abstractions.IMessageTrackingStore.GetFailedEventsAcrossEndpoints"/>, it can also
    /// be true when a provider stopped before it knew that the remaining rows do not match.
    /// </summary>
    public bool Truncated { get; set; }
}
