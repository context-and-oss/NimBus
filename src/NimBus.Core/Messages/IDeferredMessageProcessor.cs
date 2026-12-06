using System.Threading;
using System.Threading.Tasks;

namespace NimBus.Core.Messages;

/// <summary>
/// Interface for processing deferred messages from the non-session subscription.
/// </summary>
public interface IDeferredMessageProcessor
{
    /// <summary>
    /// Processes all deferred messages for the specified session.
    /// Messages are retrieved from the session-enabled deferred subscription
    /// via <c>AcceptSessionAsync(sessionId)</c>, sorted by DeferralSequence,
    /// and re-published to the main topic for normal processing. If the session is
    /// blocked again during the drain, the remaining messages stay parked for the
    /// next unblock.
    /// </summary>
    /// <param name="sessionId">The session ID to process deferred messages for.</param>
    /// <param name="topicName">The topic name to re-publish messages to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task ProcessDeferredMessagesAsync(string sessionId, string topicName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drains the session like <see cref="ProcessDeferredMessagesAsync"/>, for a drain trigger
    /// that has already been retried <paramref name="contendedRetries"/> times because another
    /// receiver held the session (see <see cref="DeferredDrainRetry"/>). The result tells the
    /// caller how to settle the trigger.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="ProcessDeferredMessagesAsync"/> and returns
    /// <see cref="DeferredDrainOutcome.Drained"/>, so a processor that implements only that
    /// method never retries.
    /// </remarks>
    /// <param name="sessionId">The session ID to process deferred messages for.</param>
    /// <param name="topicName">The topic name to re-publish messages to.</param>
    /// <param name="contendedRetries">How many retries the trigger already carries; 0 for a first attempt.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the session was drained, a retry was scheduled, or the retries ran out.</returns>
    async Task<DeferredDrainOutcome> DrainDeferredSessionAsync(
        string sessionId,
        string topicName,
        int contendedRetries,
        CancellationToken cancellationToken = default)
    {
        await ProcessDeferredMessagesAsync(sessionId, topicName, cancellationToken).ConfigureAwait(false);
        return DeferredDrainOutcome.Drained;
    }
}

/// <summary>
/// Result of <see cref="IDeferredMessageProcessor.DrainDeferredSessionAsync"/>.
/// </summary>
public enum DeferredDrainOutcome
{
    /// <summary>The session was accepted and drained; nothing may have been parked.</summary>
    Drained,

    /// <summary>
    /// Another receiver held the session, so a new drain trigger was scheduled
    /// <see cref="DeferredDrainRetry.RetryDelay"/> later. The current trigger can be completed.
    /// </summary>
    RetryScheduled,

    /// <summary>
    /// Another receiver still held the session after <see cref="DeferredDrainRetry.MaxRetries"/>
    /// retries. Nothing was scheduled; the trigger should be dead-lettered with
    /// <see cref="DeferredDrainRetry.SessionBusyReason"/>.
    /// </summary>
    SessionBusy,
}

/// <summary>
/// The retry of a drain trigger whose <c>Deferred</c> session another receiver holds
/// (<c>SessionCannotBeLocked</c>). The retry count travels on the trigger, so the bound holds
/// across replicas and restarts.
/// </summary>
public static class DeferredDrainRetry
{
    /// <summary>Application property on a drain trigger that counts its contended retries.</summary>
    public const string RetryCountPropertyName = "DeferredDrainRetry";

    /// <summary>How many retries a drain gets before the trigger is dead-lettered: 30 × 10 s = 5 minutes.</summary>
    public const int MaxRetries = 30;

    /// <summary>Dead-letter reason of a trigger whose session stayed locked through every retry.</summary>
    public const string SessionBusyReason = "DeferredSessionBusy";

    /// <summary>How long after a contended attempt the retry trigger is enqueued.</summary>
    public static readonly System.TimeSpan RetryDelay = System.TimeSpan.FromSeconds(10);
}
