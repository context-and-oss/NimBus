using Microsoft.Extensions.Logging;
using System;
using System.Collections;
using System.Collections.Generic;

namespace NimBus.Core.Messages;

/// <summary>
/// Builds a structured <see cref="ILogger.BeginScope{TState}"/> carrying NimBus message
/// correlation properties so framework logs, pipeline behaviors, and user event handler
/// logs share consistent dimensions (including <c>NimBus.EventId</c> queried by the
/// management WebApp).
/// </summary>
/// <remarks>
/// Event payload bodies (<c>EventJson</c>) are intentionally excluded so <c>[Sensitive]</c>
/// payload fields never leak into log sinks. All properties are read via non-throwing
/// accessors so malformed wire messages never fail while establishing a log scope.
/// </remarks>
public static class MessageLogScope
{
    /// <summary>Scope key for the event identifier (<c>NimBus.EventId</c>).</summary>
    public const string EventIdKey = "NimBus.EventId";

    /// <summary>Scope key for the transport message identifier (<c>NimBus.MessageId</c>).</summary>
    public const string MessageIdKey = "NimBus.MessageId";

    /// <summary>Scope key for the session identifier (<c>NimBus.SessionId</c>).</summary>
    public const string SessionIdKey = "NimBus.SessionId";

    /// <summary>Scope key for the correlation identifier (<c>NimBus.CorrelationId</c>).</summary>
    public const string CorrelationIdKey = "NimBus.CorrelationId";

    /// <summary>Scope key for the event type identifier (<c>NimBus.EventTypeId</c>).</summary>
    public const string EventTypeIdKey = "NimBus.EventTypeId";

    /// <summary>Scope key for the sending endpoint identifier (<c>NimBus.From</c>).</summary>
    public const string FromKey = "NimBus.From";

    /// <summary>Scope key for the receiving endpoint identifier (<c>NimBus.To</c>).</summary>
    public const string ToKey = "NimBus.To";

    /// <summary>Scope key for the NimBus message type (<c>NimBus.MessageType</c>).</summary>
    public const string MessageTypeKey = "NimBus.MessageType";

    /// <summary>Scope key indicating whether the message is deferred (<c>NimBus.IsDeferred</c>).</summary>
    public const string IsDeferredKey = "NimBus.IsDeferred";

    /// <summary>
    /// Opens a structured logging scope populated with the non-null correlation properties of
    /// <paramref name="messageContext"/>.
    /// </summary>
    /// <param name="logger">The logger on which to begin the scope.</param>
    /// <param name="messageContext">The inbound message context, or <see langword="null"/>.</param>
    /// <returns>The scope handle to dispose when handling completes, or <see langword="null"/>.</returns>
    public static IDisposable? BeginMessageScope(this ILogger? logger, IMessageContext? messageContext)
    {
        if (logger is null || messageContext is null)
        {
            return null;
        }

        var entries = new List<KeyValuePair<string, object?>>(9);

        AddIfPresent(entries, EventIdKey, messageContext.GetEventIdOrDefault());
        AddIfPresent(entries, MessageIdKey, messageContext.GetMessageIdOrDefault());
        AddIfPresent(entries, SessionIdKey, messageContext.GetSessionIdOrDefault());
        AddIfPresent(entries, CorrelationIdKey, messageContext.GetCorrelationIdOrDefault());
        AddIfPresent(entries, EventTypeIdKey, messageContext.GetEventTypeIdOrDefault());
        AddIfPresent(entries, FromKey, messageContext.GetFromOrDefault());
        AddIfPresent(entries, ToKey, messageContext.GetEndpointIdOrDefault());

        if (messageContext.GetMessageTypeOrDefault() is { } messageType)
        {
            entries.Add(new KeyValuePair<string, object?>(MessageTypeKey, messageType.ToString()));
        }

        entries.Add(new KeyValuePair<string, object?>(IsDeferredKey, messageContext.GetIsDeferredOrDefault()));

        return logger.BeginScope(new ScopeState(entries));
    }

    private static void AddIfPresent(List<KeyValuePair<string, object?>> entries, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            entries.Add(new KeyValuePair<string, object?>(key, value));
        }
    }

    private sealed class ScopeState : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly List<KeyValuePair<string, object?>> _entries;
        private string? _cachedString;

        public ScopeState(List<KeyValuePair<string, object?>> entries)
        {
            _entries = entries;
        }

        public int Count => _entries.Count;

        public KeyValuePair<string, object?> this[int index] => _entries[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _entries.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString()
        {
            if (_cachedString is not null)
            {
                return _cachedString;
            }

            var parts = new string[_entries.Count];
            for (var i = 0; i < _entries.Count; i++)
            {
                parts[i] = $"{_entries[i].Key}:{_entries[i].Value}";
            }

            _cachedString = string.Join(", ", parts);
            return _cachedString;
        }
    }
}
