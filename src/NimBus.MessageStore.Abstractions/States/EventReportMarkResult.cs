namespace NimBus.MessageStore.States;

/// <summary>What a conditional mark did (Spec 051 §9).</summary>
public enum EventReportMarkOutcome
{
    /// <summary>The event was unmarked and is now marked under the caller's ticket.</summary>
    Marked,

    /// <summary>The event was already marked under the caller's ticket; nothing changed.</summary>
    AlreadyMarked,

    /// <summary>
    /// The event is marked under another ticket, or reported without a ticket; nothing changed.
    /// </summary>
    MarkedUnderOtherTicket,
}

/// <summary>The result of a conditional mark (Spec 051 §9).</summary>
/// <param name="Outcome">What the mark did.</param>
/// <param name="TicketId">The ticket the event's marker carries after the call; null for a marker without a ticket.</param>
public sealed record EventReportMarkResult(EventReportMarkOutcome Outcome, string? TicketId);
