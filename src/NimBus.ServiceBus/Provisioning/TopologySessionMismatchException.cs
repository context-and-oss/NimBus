namespace NimBus.ServiceBus.Provisioning;

/// <summary>
/// Thrown when provisioning finds an existing subscription whose session setting differs
/// from the topology and has not been authorised to delete and recreate it. Nothing is
/// changed: the session setting cannot change in place, and recreating the subscription
/// discards everything it holds.
/// </summary>
public sealed class TopologySessionMismatchException : InvalidOperationException
{
    /// <summary>Creates the exception with no message.</summary>
    public TopologySessionMismatchException()
    {
    }

    /// <summary>Creates the exception with <paramref name="message"/>.</summary>
    /// <param name="message">Describes every refused subscription and how to authorise it.</param>
    public TopologySessionMismatchException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with <paramref name="message"/> and its cause.</summary>
    /// <param name="message">Describes every refused subscription and how to authorise it.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public TopologySessionMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Builds the message for the given mismatches: each topic and subscription with its
    /// current and required session setting, what a recreate discards, and the flag that
    /// authorises it.
    /// </summary>
    /// <param name="mismatches">The refused subscriptions.</param>
    /// <param name="nothingChanged">True when raised before the apply changed anything.</param>
    internal static TopologySessionMismatchException For(
        IReadOnlyList<(string TopicName, string SubscriptionName, bool CurrentRequiresSession, bool RequiredRequiresSession)> mismatches,
        bool nothingChanged)
    {
        var newLine = System.Environment.NewLine;
        var lines = mismatches.Select(mismatch =>
            $"  - '{mismatch.TopicName}/{mismatch.SubscriptionName}': RequiresSession is {Format(mismatch.CurrentRequiresSession)}, must be {Format(mismatch.RequiredRequiresSession)}.");
        var flags = mismatches.Select(mismatch => $"--recreate-subscription {mismatch.TopicName}/{mismatch.SubscriptionName}");

        return new TopologySessionMismatchException(
            $"Refused to provision the topology: {mismatches.Count} existing subscription(s) have the wrong session setting." +
            (nothingChanged ? " Nothing was changed." : " The subscription(s) were not deleted.") + newLine +
            string.Join(newLine, lines) + newLine +
            "The session setting cannot change in place. Migrating means deleting and recreating the subscription, which discards " +
            "its queued, deferred and dead-lettered messages and its session state. " +
            $"To authorise that, run 'nb topology apply' with: {string.Join(" ", flags)}");
    }

    private static string Format(bool value) => value ? "true" : "false";
}
