using System.Collections.Frozen;
using NimBus.MessageStore;

namespace NimBus.WebApp.Services;

/// <summary>
/// The audit types whose <see cref="MessageAuditEntity.Data"/> can hold message content: a
/// hand-off's result, note or error text, a composed or edited payload, and the text of an event
/// search. A read returns their data only to a caller who is PiiReader as well.
/// </summary>
internal static class AuditDataPolicy
{
    // The alert rule types are not here: they hold the text a rule matches error text with, and
    // follow the rule for that text, not this one.
    private static readonly FrozenSet<MessageAuditType> MessageContentTypes = FrozenSet.Create(
        MessageAuditType.CompleteHandoff,
        MessageAuditType.FailHandoff,
        MessageAuditType.ResubmitWithChanges,
        MessageAuditType.Compose,
        MessageAuditType.SearchEvents);

    /// <summary>Whether the data of a row of this type can hold message content.</summary>
    public static bool CanHoldMessageContent(MessageAuditType type) => MessageContentTypes.Contains(type);
}
