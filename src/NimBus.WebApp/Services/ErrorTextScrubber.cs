using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence.Evidence;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Shared;
using NimBus.WebApp.Services.Operations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NimBus.WebApp.Services;

/// <summary>The event a piece of error or log text is about.</summary>
/// <param name="EndpointId">The endpoint the event is recorded under.</param>
/// <param name="EventId">The event.</param>
/// <param name="EventTypeId">Its type, or null when the row does not carry one.</param>
public readonly record struct ErrorTextSubject(string? EndpointId, string? EventId, string? EventTypeId);

/// <summary>
/// Scrubs error text, stack traces and log lines for callers without PiiReader, with the rules of
/// the failure evidence: every value the event's payload marks <see cref="SensitiveAttribute"/> is
/// replaced, then credential-shaped values are redacted.
/// </summary>
/// <remarks>
/// The values come from the event's stored messages, not from the row that carries the text: list
/// reads leave the payload out, a failed hand-off's error has none, and the payload on a row can be
/// from a later attempt than its error. Fails closed: text whose values can't be read is replaced by
/// <see cref="UnverifiedMarker"/>.
/// </remarks>
internal sealed partial class ErrorTextScrubber
{
    /// <summary>Shown in place of text that could not be checked for sensitive values.</summary>
    internal const string UnverifiedMarker = "[REDACTED:unverified-text]";

    /// <summary>Most events whose messages are read to scrub one set of rows; text of the ones after it is withheld.</summary>
    internal const int MaxEventReads = 500;

    private const int ReadConcurrency = 8;

    // Ends a search that backtracks without end, such as one for a value with many backslashes. It counts time,
    // not work, and a pattern's first use on a busy host is slow. Declared before the patterns that use it.
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(1);

    // For all texts of one call: searches that each end just within their own limit add up too. Measure before
    // lowering it: a full page (500 stack traces) took 4 s on a busy host.
    private static readonly TimeSpan CallTimeLimit = TimeSpan.FromSeconds(10);

    // Their content is a handler's result or a settlement, not the event's payload.
    private static readonly HashSet<MessageType> NotTheEventPayload =
        [MessageType.ResolutionResponse, MessageType.HandoffCompletedRequest, MessageType.HandoffFailedRequest];

    // Tells a cut-off JSON body from a "[Category] message" or a "{placeholder} text".
    private static readonly Regex QuotedKey = new("\"\\s*:",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeLimit);

    // A key with its closing quote and colon, at any depth of JSON in a JSON string, and whether its value is
    // already redacted. Any other value counts, a sentence too: words can be a pass phrase.
    private static readonly Regex KeyedValue = new("[\"']([^\"']*)[\"']\\s*:(\\s*\\\\*\"\\[redacted\\])?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeLimit);

    // System.Text.Json writes the quotes in a string as \u0022 and \u0027.
    private static readonly Regex EscapedCharacter = new(@"\\+u([0-9a-fA-F]{4})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeLimit);

    // Bounds the work on text full of braces that are not JSON; a credential key after it withholds the text.
    private const int MaxUnreadableBodies = 20;

    // System.Text.Json writes the plus of an offset as \u002B.
    private static readonly Regex EscapedPlus = new(@"\\+u002[bB]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeLimit);

    private static readonly Regex TimestampPattern = new(@"\d{4}-\d\d-\d\dT\d\d:\d\d(?::\d\d(?:\.\d+)?)?(?:Z|(?:[+-]|\\+u002[bB])\d\d:\d\d)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeLimit);

    private static readonly Regex NumberPattern = new(@"(?<![\d.])-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeLimit);

    private readonly TimeProvider _clock;
    private readonly IntelligenceDataRedactor _credentials;
    private readonly ILogger _logger;
    private readonly IEventJsonMasker _masker;
    private readonly Lazy<HashSet<string>> _nonSensitiveTypes;
    private TimeSpan _spent;
    private long _started;

    public ErrorTextScrubber(IEventJsonMasker masker, IPlatform? platform, IntelligenceDataRedactor? credentials = null, ILogger? logger = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _masker = masker;
        _credentials = credentials ?? new IntelligenceDataRedactor();
        _nonSensitiveTypes = new Lazy<HashSet<string>>(() => (platform?.EventTypes ?? [])
            .Where(type => !string.IsNullOrEmpty(type?.Id))
            .GroupBy(type => type.Id, StringComparer.Ordinal)
            .Where(types => types.All(type => PayloadSearchPolicy.IsNonSensitive(type.GetEventClassType())))
            .Select(types => types.Key)
            .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>A scrubber for the texts of one call, which share one time budget. Not for use by two threads at once.</summary>
    public ErrorTextScrubber ForCall() => (ErrorTextScrubber)MemberwiseClone();

    /// <summary>
    /// The sensitive values of each subject, null where they could not be read. Reads each event's
    /// messages once, in the order given, and none for a type that has no sensitive members. A
    /// cancelled caller stops waiting, and no further batch of reads is started for it.
    /// </summary>
    public async Task<IReadOnlyDictionary<ErrorTextSubject, ScrubValues?>> ReadSensitiveValuesAsync(
        IMessageTrackingStore store, IEnumerable<ErrorTextSubject> subjects, CancellationToken cancellationToken = default)
    {
        var wanted = subjects.Distinct().ToList();
        var eventIds = wanted
            .Where(subject => !IsNonSensitive(subject) && !string.IsNullOrEmpty(subject.EventId) && !string.IsNullOrEmpty(subject.EndpointId))
            .Select(subject => subject.EventId!)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxEventReads)
            .ToList();
        var histories = new Dictionary<string, IReadOnlyList<MessageEntity>?>(StringComparer.Ordinal);
        foreach (var batch in eventIds.Chunk(ReadConcurrency))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await Task.WhenAll(batch.Select(id => ReadHistoryAsync(store, id))).WaitAsync(cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < batch.Length; i++)
                histories[batch[i]] = read[i];
        }

        return wanted.ToDictionary(subject => subject,
            subject => subject.EventId is { } id && histories.GetValueOrDefault(id) is { } history
                ? SensitiveValues(subject, history)
                : IsNonSensitive(subject) ? new ScrubValues([], []) : (ScrubValues?)null);
    }

    /// <summary>The sensitive values of <paramref name="subject"/> in its already-read messages; null when they can't be read.</summary>
    public ScrubValues? SensitiveValues(ErrorTextSubject subject, IReadOnlyList<MessageEntity> history)
    {
        if (IsNonSensitive(subject)) return new([], []);
        if (string.IsNullOrEmpty(subject.EndpointId)) return null;

        // Every attempt counts, not only the last: a resubmission can carry an edited payload. Another
        // endpoint's messages don't, even under the same event id: they'd vouch for text they don't cover.
        var found = false;
        var values = new HashSet<string>(StringComparer.Ordinal);
        var dates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in history)
        {
            var content = message.MessageContent?.EventContent;
            if (string.IsNullOrWhiteSpace(content?.EventJson) || NotTheEventPayload.Contains(message.MessageType)
                || !OperatorCommandCoordinator.IsRecordedUnder(message, subject.EndpointId))
                continue;
            var type = FirstNonBlank(message.EventTypeId, content.EventTypeId, subject.EventTypeId);
            if (!_masker.TryCollectSensitiveValues(type ?? string.Empty, content.EventJson, out var collected))
                return null;
            found = true;
            values.UnionWith(collected);
            dates.UnionWith(WrittenDateScrubber.Collect(content.EventJson, collected));
        }

        return found ? new(values, [.. dates.OrderByDescending(v => v.Length)]) : null;
    }

    internal readonly record struct ScrubValues(IReadOnlyCollection<string> Values, IReadOnlyList<string> Dates);
    public static ScrubValues Union(ScrubValues primary, IEnumerable<ScrubValues?> others)
    {
        var all = others.OfType<ScrubValues>().Append(primary).ToList();
        return new(all.SelectMany(v => v.Values).Distinct(StringComparer.Ordinal).ToList(), [.. all.SelectMany(v => v.Dates).Distinct(StringComparer.Ordinal).OrderByDescending(v => v.Length)]);
    }
    public string? ScrubText(string? text, ScrubValues? values) => ScrubText(text, values?.Values, values?.Dates);
    public string? ScrubStackTrace(string? trace, ScrubValues? values) => ScrubStackTrace(trace, values?.Values, values?.Dates);

    /// <summary>Scrubs an error message or a log line. Blank text is returned as it is.</summary>
    public string? ScrubText(string? text, IReadOnlyCollection<string>? values, IReadOnlyList<string>? dates = null)
        // Null from the redactor means embedded stack frames: keep them, scrubbed as a trace.
        => Scrub(text, values, dates, replaced => IntelligenceDataRedactor.ScrubText(replaced, int.MaxValue)
            ?? IntelligenceDataRedactor.ScrubStackTrace(replaced, int.MaxValue));

    /// <summary>Scrubs a stack trace, keeping its frames. Blank text is returned as it is.</summary>
    public string? ScrubStackTrace(string? trace, IReadOnlyCollection<string>? values, IReadOnlyList<string>? dates = null)
        => Scrub(trace, values, dates, replaced => IntelligenceDataRedactor.ScrubStackTrace(replaced, int.MaxValue));

    private string? Scrub(string? text, IReadOnlyCollection<string>? values, IReadOnlyList<string>? dates, Func<string, string?> redactCredentials)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        if (values is null || _spent >= CallTimeLimit) return UnverifiedMarker;
        _started = _clock.GetTimestamp();
        string? result = UnverifiedMarker;
        var searchTimedOut = false;
        try
        {
            if (ScrubBodies(Replace(text, values), values) is { } scrubbed)
                result = WrittenDateScrubber.Scrub(redactCredentials(Replace(scrubbed, values)), dates, ThrowIfTimeIsUp);
        }
        catch (TimeoutException exception) // From a search, or from ThrowIfTimeIsUp: not every search was done.
        {
            searchTimedOut = exception is RegexMatchTimeoutException;
        }

        // Before the warnings, which can take time too. They leave the exception out: it holds the text and the
        // pattern, which can hold a value.
        _spent += _clock.GetElapsedTime(_started);
        if (searchTimedOut) LogTimeLimitReached(_logger, TimeLimit.TotalSeconds);
        if (_spent >= CallTimeLimit) LogCallTimeLimitReached(_logger, CallTimeLimit.TotalSeconds);
        return result;
    }

    // Called before each value, body and key and between the stages of a text, so that whatever the text and its
    // values are, at most three searches start after the call's time is used up.
    private void ThrowIfTimeIsUp()
    {
        if (_spent + _clock.GetElapsedTime(_started) >= CallTimeLimit) throw new TimeoutException();
    }

    // JSON in the text can hold credentials by key. Each object is redacted on its own, whatever stands
    // around it, and kept as written when there is nothing to redact. Null when a credential's value is
    // still there, or when the text is itself JSON that can't be read.
    private string? ScrubBodies(string text, IReadOnlyCollection<string> values)
    {
        var scrubbed = new StringBuilder();
        var decoded = new StringBuilder();
        var outside = new StringBuilder();
        var copied = 0;
        var unreadable = 0;
        var start = text.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0 && unreadable < MaxUnreadableBodies)
        {
            ThrowIfTimeIsUp();
            var end = EndOfObject(text, start);
            if (end > 0 && _credentials.ScrubJson(text[start..end]) is { } json)
            {
                // Decoded, it can also show a sensitive value that was escaped in the text.
                var redacted = json != JToken.Parse(text[start..end]).ToString(Formatting.None) || Replace(json, values) != json;
                scrubbed.Append(text, copied, start - copied).Append(redacted ? json : text[start..end]);
                decoded.Append(text, copied, start - copied).Append(json);
                outside.Append(text, copied, start - copied);
                copied = end;
            }
            else
            {
                unreadable++;
                end = start + 1;
            }

            start = text.IndexOf('{', end);
        }

        scrubbed.Append(text, copied, text.Length - copied);
        decoded.Append(text, copied, text.Length - copied);
        outside.Append(text, copied, text.Length - copied);
        if (text.AsSpan().TrimStart() is ['{' or '[', ..] && QuotedKey.IsMatch(outside.ToString()))
            return null;

        // Decoded, an object can show a key that is escaped as written; as written, one that decoding drops
        // because the object has the key twice.
        var result = scrubbed.ToString();
        return HasCredential(result) || HasCredential(decoded.ToString()) ? null : result;
    }

    // Whether a credential key is followed by anything but a redacted value.
    private bool HasCredential(string text)
    {
        ThrowIfTimeIsUp();
        return InTime(KeyedValue.Matches(EscapedCharacter.Replace(text, match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString())))
            .Where(match => !match.Groups[2].Success)
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Any(IsCredentialKey);
    }

    private IEnumerable<T> InTime<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            ThrowIfTimeIsUp();
            yield return item;
        }
    }

    // The redactor knows the credential keys, an administrator's too, so it is asked about each one.
    private bool IsCredentialKey(string key)
        => _credentials.ScrubJson($"{{\"{Regex.Replace(key.TrimEnd('\\'), @"\\+", @"\", RegexOptions.CultureInvariant, TimeLimit)}\":0}}")?.EndsWith(":\"[redacted]\"}", StringComparison.Ordinal) == true;

    // The index after the brace that closes the object at start, or -1. Braces in strings don't count.
    private static int EndOfObject(string text, int start)
    {
        var depth = 0;
        var quoted = false;
        for (var i = start; i < text.Length; i++)
        {
            if (quoted && text[i] == '\\') i++;
            else if (text[i] == '"') quoted = !quoted;
            else if (!quoted && text[i] == '{') depth++;
            else if (!quoted && text[i] == '}' && --depth == 0) return i + 1;
        }

        return -1;
    }

    private bool IsNonSensitive(ErrorTextSubject subject)
        => subject.EventTypeId is { } type && _nonSensitiveTypes.Value.Contains(type);

    private static async Task<IReadOnlyList<MessageEntity>?> ReadHistoryAsync(IMessageTrackingStore store, string eventId)
    {
        try
        {
            return (await store.GetEventHistory(eventId).ConfigureAwait(false))?.ToList();
        }
#pragma warning disable CA1031 // A failed read withholds the text; it must not fail the page that shows it.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    // Texts first, since they can contain a timestamp or a number, and digits last, since they can be
    // part of one. 12.50 and 12.5, or 0.00001 and 1E-05, are one value, and the masker reports a
    // timestamp as a quoted JSON literal in its own spelling, so those two are compared by value.
    private string Replace(string text, IReadOnlyCollection<string> values)
    {
        var timed = InTime(values);
        text = ReplaceSpellings(text, timed.Where(value => Number(value) is null && Timestamp(value) is null));
        text = ReplaceTimestamps(text, timed);
        text = ReplaceNumbers(text, timed);
        text = ReplaceSpellings(text, timed.Where(value => Number(value) is not null));
        ThrowIfTimeIsUp();
        return text;
    }

    private string ReplaceTimestamps(string text, IEnumerable<string> values)
    {
        var parsed = values.Select(Timestamp).OfType<DateTimeOffset>().ToHashSet();
        return parsed.Count == 0 ? text : TimestampPattern.Replace(text,
            match =>
            {
                ThrowIfTimeIsUp();
                return Timestamp(match.Value) is { } found && parsed.Contains(found) ? EventJsonMasker.DefaultRedactToken : match.Value;
            });
    }

    // Two whole numbers are compared exactly: a double can't tell 9007199254740993 from 9007199254740992.
    // With a fraction or an exponent on either side they are compared as doubles, since reading the
    // payload has already rounded such a value to one.
    private static string ReplaceNumbers(string text, IEnumerable<string> values)
    {
        var all = values.Select(Number).OfType<double>().ToHashSet();
        if (all.Count == 0) return text;
        var whole = values.Select(WholeNumber).OfType<decimal>().ToHashSet();
        var rounded = values.Where(value => WholeNumber(value) is null).Select(Number).OfType<double>().ToHashSet();
        return NumberPattern.Replace(text, match => Number(match.Value) is { } number
            && (WholeNumber(match.Value) is { } exact ? whole.Contains(exact) || rounded.Contains(number) : all.Contains(number))
                ? EventJsonMasker.DefaultRedactToken : match.Value);
    }

    // Longest first, so a value that contains another is replaced whole. Text often quotes a payload as
    // JSON, and an envelope holds it as JSON in a JSON string, so escaped spellings are matched too.
    private string ReplaceSpellings(string text, IEnumerable<string> values)
    {
        foreach (var value in values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length))
        {
            ThrowIfTimeIsUp();
            text = text.Contains('\\', StringComparison.Ordinal)
                ? Regex.Replace(text, string.Concat(value.Select(AnySpelling)), EventJsonMasker.DefaultRedactToken, RegexOptions.CultureInvariant, TimeLimit)
                : text.Replace(value, EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
        }

        return text;
    }

    // The character as it is, or escaped as \n, \/, \' or \u000A, with as many backslashes as the nesting gave it.
    private static string AnySpelling(char character)
    {
        var letter = character switch { '\n' => "n|", '\r' => "r|", '\t' => "t|", '\b' => "b|", '\f' => "f|", '"' => "\"|", '/' => "/|", '\'' => "'|", _ => "" };
        var plain = character == '\\' ? @"\\+" : $@"\u{(int)character:x4}";
        return $@"(?:\\+(?:{letter}u(?i:{(int)character:x4}))|{plain})";
    }

    private static double? Number(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    // Null for one of more than 28 digits too, which a decimal may not hold.
    private static decimal? WholeNumber(string text)
        => decimal.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static DateTimeOffset? Timestamp(string text)
        => text.Trim('"') is var bare && TimestampPattern.Match(bare).Length == bare.Length
            && DateTimeOffset.TryParse(EscapedPlus.Replace(bare, "+"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "A piece of error or log text was withheld: a search in it reached the time limit of {Seconds} s.")]
    private static partial void LogTimeLimitReached(ILogger logger, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The rest of the error and log text of a call was withheld: the searches in it used up the {Seconds} s for one call.")]
    private static partial void LogCallTimeLimitReached(ILogger logger, double seconds);

    private static string? FirstNonBlank(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
