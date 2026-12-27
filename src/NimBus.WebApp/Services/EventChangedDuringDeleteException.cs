using System;

namespace NimBus.WebApp.Services;

/// <summary>
/// Thrown when an admin delete inspects an unresolved event row and the row changes (for example
/// transitions from Pending to Failed or Pending+Handoff) before the conditional archive runs.
/// </summary>
internal sealed class EventChangedDuringDeleteException : InvalidOperationException
{
    public EventChangedDuringDeleteException(string eventId)
        : base($"Event '{eventId}' changed while deleting and was kept. Refresh and try again.")
    {
        EventId = eventId;
    }

    /// <summary>The event that changed during delete.</summary>
    public string EventId { get; }
}
