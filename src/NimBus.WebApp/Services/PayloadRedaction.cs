using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NimBus.Core;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence.Evidence;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Services;

/// <summary>
/// Field-level payload masking for non-PiiReader responses, and scrubbing of the error text,
/// stack traces, hand-off reasons and log lines that may quote a masked value. Only values annotated
/// <see cref="SensitiveAttribute"/> on the event class are masked; every other field
/// stays readable so operators can still triage a failure without PII access.
/// Applied server-side at DTO-mapping time so raw sensitive values never cross the
/// wire — the message store keeps the real payload; this is a response boundary
/// transform only.
/// </summary>
/// <remarks>
/// Fails closed: <see cref="IEventJsonMasker.Mask"/> returns a marker string rather
/// than the original payload when the event type cannot be resolved to a CLR type
/// (dynamically-typed events) or the JSON does not parse, so an unrecognised shape
/// is never emitted unmasked.
/// </remarks>
public class PayloadRedaction
{
    private readonly IEventJsonMasker _masker;
    private readonly ErrorTextScrubber _scrubber;

    /// <summary>Creates the redaction.</summary>
    /// <param name="masker">Masks payloads and names their sensitive values.</param>
    /// <param name="platform">Spares event types without sensitive members the store read.</param>
    /// <param name="credentials">The failure evidence's redactor, with the keys an administrator added.</param>
    /// <param name="logger">Logs a text that is withheld because the search in it took too long.</param>
    /// <param name="clock">Measures the time the texts of one call take.</param>
    public PayloadRedaction(IEventJsonMasker masker, IPlatform? platform = null, IntelligenceDataRedactor? credentials = null,
        ILogger<PayloadRedaction>? logger = null, TimeProvider? clock = null)
    {
        _masker = masker ?? NullEventJsonMasker.Instance;
        _scrubber = new ErrorTextScrubber(_masker, platform, credentials, logger, clock);
    }

    // For one call: its texts share one time budget.
    private PayloadRedaction(PayloadRedaction shared)
    {
        _masker = shared._masker;
        _scrubber = shared._scrubber.ForCall();
    }

    /// <summary>Scrubs the events' error text and hand-off reasons and masks their payloads.</summary>
    public async Task RedactAsync(IReadOnlyCollection<Event> events, IMessageTrackingStore store)
    {
        var values = await _scrubber.ReadSensitiveValuesAsync(store, SubjectsToRead(events)).ConfigureAwait(false);
        var call = new PayloadRedaction(this);
        foreach (var e in events)
        {
            call.Scrub(e, values.GetValueOrDefault(Subject(e)));
            var content = e.MessageContent?.EventContent;
            if (content != null && !string.IsNullOrEmpty(content.EventJson))
                content.EventJson = _masker.Mask(content.EventTypeId, content.EventJson);
        }

        // After every error text, which would otherwise be withheld when the reasons use up the time.
        foreach (var e in events)
            e.HandoffReason = call._scrubber.ScrubText(e.HandoffReason, values.GetValueOrDefault(Subject(e)));
    }

    /// <summary>Scrubs the messages' error text and hand-off reasons and masks their payloads.</summary>
    public async Task RedactAsync(IReadOnlyCollection<Message> messages, IMessageTrackingStore store)
    {
        var values = await _scrubber.ReadSensitiveValuesAsync(store, SubjectsToRead(messages)).ConfigureAwait(false);
        Redact(messages, values);
    }

    /// <summary>As <see cref="RedactAsync(IReadOnlyCollection{Message}, IMessageTrackingStore)"/>, for one event whose messages are already read.</summary>
    public void Redact(IReadOnlyCollection<Message> messages, IReadOnlyList<MessageEntity> history)
    {
        var values = SubjectsToRead(messages).Distinct()
            .ToDictionary(subject => subject, subject => _scrubber.SensitiveValues(subject, history));
        Redact(messages, values);
    }

    /// <summary>
    /// Scrubs the text of one event's log lines and masks their payloads. The endpoint that wrote a
    /// line may have handled another payload than the endpoint it is shown for, so the writer's
    /// values must be readable, and those of the other endpoints on the line are replaced as well.
    /// </summary>
    /// <param name="logs">The lines, each with the endpoint that wrote it when the log says so.</param>
    /// <param name="endpointId">The endpoint the lines are shown for.</param>
    /// <param name="eventId">The event the lines are about.</param>
    /// <param name="store">The store that holds the event's messages.</param>
    public async Task RedactAsync(IReadOnlyCollection<(EventLogEntry Entry, string? WrittenBy)> logs, string endpointId, string eventId, IMessageTrackingStore store)
    {
        string Writer((EventLogEntry Entry, string? WrittenBy) log) =>
            new[] { log.WrittenBy, log.Entry.To }.FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)) ?? endpointId;
        ErrorTextSubject Under(string? endpoint) => new(endpoint, eventId, null);

        var values = await _scrubber.ReadSensitiveValuesAsync(store,
            logs.SelectMany(log => new[] { Writer(log), log.Entry.From, log.Entry.To, endpointId }).Select(Under)).ConfigureAwait(false);
        var call = new PayloadRedaction(this);
        foreach (var log in logs)
        {
            var entry = log.Entry;
            var written = values[Under(Writer(log))];
            entry.Text = call._scrubber.ScrubText(entry.Text, written is null ? null
                : ErrorTextScrubber.Union(written.Value, new[] { entry.From, entry.To, endpointId }.Select(id => values[Under(id)])));
            if (!string.IsNullOrEmpty(entry.Payload))
                entry.Payload = _masker.Mask(entry.EventType, entry.Payload);
        }
    }

    /// <summary>
    /// Each error text scrubbed with the values of the event it belongs to, in the same order. The
    /// first <see cref="ErrorTextScrubber.MaxEventReads"/> events are read, so put the ones that matter most first.
    /// </summary>
    public async Task<IReadOnlyList<string?>> ScrubErrorTextsAsync(
        IReadOnlyList<(ErrorTextSubject Subject, string? Text)> texts, IMessageTrackingStore store, CancellationToken cancellationToken = default)
    {
        var values = await _scrubber.ReadSensitiveValuesAsync(store,
            texts.Where(t => !string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Subject), cancellationToken).ConfigureAwait(false);
        var call = new PayloadRedaction(this);
        return texts.Select(t => call._scrubber.ScrubText(t.Text, values.GetValueOrDefault(t.Subject))).ToList();
    }

    private void Redact(IReadOnlyCollection<Message> messages, IReadOnlyDictionary<ErrorTextSubject, ErrorTextScrubber.ScrubValues?> values)
    {
        var call = new PayloadRedaction(this);
        foreach (var m in messages)
        {
            call.Scrub(m.ErrorContent, values.GetValueOrDefault(Subject(m)));
            if (!string.IsNullOrEmpty(m.EventContent))
                m.EventContent = _masker.Mask(m.EventTypeId, m.EventContent);
        }

        // After every error text, as for the events.
        foreach (var m in messages)
            m.HandoffReason = call._scrubber.ScrubText(m.HandoffReason, values.GetValueOrDefault(Subject(m)));
    }

    private void Scrub(Event e, ErrorTextScrubber.ScrubValues? values)
    {
        e.DeadLetterReason = _scrubber.ScrubText(e.DeadLetterReason, values);
        e.DeadLetterErrorDescription = _scrubber.ScrubText(e.DeadLetterErrorDescription, values);
        e.Reason = _scrubber.ScrubText(e.Reason, values);
        if (e.MessageContent?.ErrorContent is not { } error) return;
        error.ErrorText = _scrubber.ScrubText(error.ErrorText, values);
        error.ErrorType = _scrubber.ScrubText(error.ErrorType, values);
        error.ExceptionSource = _scrubber.ScrubText(error.ExceptionSource, values);
        error.ExceptionStackTrace = _scrubber.ScrubStackTrace(error.ExceptionStackTrace, values);
    }

    private void Scrub(MessageErrorContent? error, ErrorTextScrubber.ScrubValues? values)
    {
        if (error is null) return;
        error.ErrorText = _scrubber.ScrubText(error.ErrorText, values);
        error.ErrorType = _scrubber.ScrubText(error.ErrorType, values);
        error.ExceptionSource = _scrubber.ScrubText(error.ExceptionSource, values);
        error.ExceptionStackTrace = _scrubber.ScrubStackTrace(error.ExceptionStackTrace, values);
    }

    private static ErrorTextSubject Subject(Event e) => new(e.EndpointId, e.EventId, e.EventTypeId);

    private static ErrorTextSubject Subject(Message m) => new(m.EndpointId, m.EventId, m.EventTypeId);

    // Most rows of a list have no such text, and those need no read. Error text comes first, so that past
    // the read limit a hand-off reason is withheld before an error is.
    private static IEnumerable<ErrorTextSubject> SubjectsToRead(IReadOnlyCollection<Event> events) =>
        events.Where(HasErrorText).Concat(events.Where(e => AnyText(e.HandoffReason))).Select(Subject);

    private static IEnumerable<ErrorTextSubject> SubjectsToRead(IReadOnlyCollection<Message> messages) =>
        messages.Where(HasErrorText).Concat(messages.Where(m => AnyText(m.HandoffReason))).Select(Subject);

    private static bool HasErrorText(Event e) =>
        AnyText(e.DeadLetterReason, e.DeadLetterErrorDescription, e.Reason, e.MessageContent?.ErrorContent?.ErrorText,
            e.MessageContent?.ErrorContent?.ErrorType, e.MessageContent?.ErrorContent?.ExceptionSource, e.MessageContent?.ErrorContent?.ExceptionStackTrace);

    private static bool HasErrorText(Message m) =>
        AnyText(m.ErrorContent?.ErrorText, m.ErrorContent?.ErrorType, m.ErrorContent?.ExceptionSource, m.ErrorContent?.ExceptionStackTrace);

    private static bool AnyText(params string?[] texts) => texts.Any(text => !string.IsNullOrWhiteSpace(text));

    public static EndpointSubscription RedactSubscription(EndpointSubscription subscription)
    {
        // Subscription payload filters are operator-authored payload fragments —
        // omit rather than mask them (the field is a filter, not a document, so
        // there is no event type to resolve annotations against).
        subscription.Payload = null;
        return subscription;
    }
}
