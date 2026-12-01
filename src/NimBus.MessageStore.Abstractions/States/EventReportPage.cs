using System.Collections.Generic;

namespace NimBus.MessageStore.States;

/// <summary>One page of reported events (Spec 051 §8).</summary>
public sealed class EventReportPage
{
    /// <summary>The reports on this page, newest report first.</summary>
    public IReadOnlyList<EventReport> Reports { get; init; } = [];

    /// <summary>Pass back for the next page; null when this is the last page.</summary>
    public string? ContinuationToken { get; init; }
}
