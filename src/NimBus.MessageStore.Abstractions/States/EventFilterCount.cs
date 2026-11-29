namespace NimBus.MessageStore.States;

/// <summary>
/// Result of <see cref="Abstractions.IMessageTrackingStore.CountEventsByFilter"/>: how many stored
/// events match an <see cref="EventFilter"/>, and how many of those were last updated before a
/// given instant.
/// </summary>
public class EventFilterCount
{
    /// <summary>
    /// Number of stored events matching the filter: the number of rows a full drain of
    /// <see cref="Abstractions.IMessageTrackingStore.GetEventsByFilter"/> returns across all pages.
    /// </summary>
    public int Total { get; set; }

    /// <summary>
    /// Number of the <see cref="Total"/> events whose <see cref="UnresolvedEvent.UpdatedAt"/> is
    /// strictly earlier than the requested instant.
    /// </summary>
    public int UpdatedBefore { get; set; }
}
