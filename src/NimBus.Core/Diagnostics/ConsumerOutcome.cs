namespace NimBus.Core.Diagnostics;

/// <summary>
/// Values for the <see cref="MessagingAttributes.NimBusOutcome"/> attribute that the consumer
/// instrumentation (<see cref="NimBusConsumerInstrumentation"/>) puts on
/// <see cref="NimBusMeters.MessagesProcessed"/>, <see cref="NimBusMeters.ProcessDuration"/> and
/// the <c>NimBus.Process</c> span: how the handler settled the delivery. A handler records the
/// value on <see cref="Messages.IMessageContext.SettledOutcome"/>; no other value is emitted.
/// </summary>
public static class ConsumerOutcome
{
    /// <summary>The delivery was handled, or answered without a failure, and completed.</summary>
    public const string Completed = "completed";

    /// <summary>
    /// The handler failed and the failure was settled (an ErrorResponse with the session
    /// blocked, a failed retry or resubmission, a discarded failure), or an exception escaped
    /// the handler.
    /// </summary>
    public const string Failed = "failed";

    /// <summary>The message was dead-lettered.</summary>
    public const string DeadLettered = "dead_lettered";

    /// <summary>The message was abandoned (or left unsettled) for broker redelivery after a failure.</summary>
    public const string Abandoned = "abandoned";

    /// <summary>
    /// The message was parked for later: behind a blocked session or messages awaiting replay,
    /// or (with a failure recorded) rescheduled by the Resolver after a store failure.
    /// </summary>
    public const string Deferred = "deferred";

    /// <summary>The inbox found the message already processed; it was answered as a duplicate.</summary>
    public const string Duplicate = "duplicate";

    /// <summary>Returns <see langword="true"/> when <paramref name="outcome"/> is one of the defined values.</summary>
    /// <param name="outcome">The value to check.</param>
    /// <returns>Whether the value may be emitted.</returns>
    public static bool IsDefined(string? outcome) =>
        outcome is Completed or Failed or DeadLettered or Abandoned or Deferred or Duplicate;
}
