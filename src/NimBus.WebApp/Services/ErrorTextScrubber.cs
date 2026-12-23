using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence.Evidence;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Text;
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
internal sealed class ErrorTextScrubber
{
    /// <summary>Shown in place of text that could not be checked for sensitive values.</summary>
    internal const string UnverifiedMarker = "[REDACTED:unverified-text]";

    /// <summary>Most events whose messages are read to scrub one set of rows; text of the ones after it is withheld.</summary>
    internal const int MaxEventReads = 500;

    private const int ReadConcurrency = 8;

    // Their content is a handler's result or a settlement, not the event's payload.
    private static readonly HashSet<MessageType> NotTheEventPayload =
        [MessageType.ResolutionResponse, MessageType.HandoffCompletedRequest, MessageType.HandoffFailedRequest];

    // Tells a cut-off JSON body from a "[Category] message" or a "{placeholder} text".
    private static readonly Regex QuotedKey = new("\"\\s*:",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // A key with its closing quote and colon, at any depth of JSON in a JSON string, and whether its value is
    // already redacted. Any other value counts, a sentence too: words can be a pass phrase.
    private static readonly Regex KeyedValue = new("[\"']([^\"']*)[\"']\\s*:(\\s*\\\\*\"\\[redacted\\])?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // System.Text.Json writes the quotes in a string as \u0022 and \u0027.
    private static readonly Regex EscapedCharacter = new(@"\\+u([0-9a-fA-F]{4})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // Bounds the work on text full of braces that are not JSON; a credential key after it withholds the text.
    private const int MaxUnreadableBodies = 20;

    // System.Text.Json writes the plus of an offset as \u002B.
    private static readonly Regex EscapedPlus = new(@"\\+u002[bB]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex TimestampPattern = new(@"\d{4}-\d\d-\d\dT\d\d:\d\d(?::\d\d(?:\.\d+)?)?(?:Z|(?:[+-]|\\+u002[bB])\d\d:\d\d)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly Regex NumberPattern = new(@"(?<![\d.])-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private readonly IntelligenceDataRedactor _credentials;
    private readonly IEventJsonMasker _masker;
    private readonly Lazy<HashSet<string>> _nonSensitiveTypes;

    public ErrorTextScrubber(IEventJsonMasker masker, IPlatform? platform, IntelligenceDataRedactor? credentials = null)
    {
        _masker = masker;
        _credentials = credentials ?? new IntelligenceDataRedactor();
        _nonSensitiveTypes = new Lazy<HashSet<string>>(() => (platform?.EventTypes ?? [])
            .Where(type => !string.IsNullOrEmpty(type?.Id))
            .GroupBy(type => type.Id, StringComparer.Ordinal)
            .Where(types => types.All(type => PayloadSearchPolicy.IsNonSensitive(type.GetEventClassType())))
            .Select(types => types.Key)
            .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// The sensitive values of each subject, null where they could not be read. Reads each event's
    /// messages once, in the order given, and none for a type that has no sensitive members. A
    /// cancelled caller stops waiting, and no further batch of reads is started for it.
    /// </summary>
    public async Task<IReadOnlyDictionary<ErrorTextSubject, IReadOnlyCollection<string>?>> ReadSensitiveValuesAsync(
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
                : IsNonSensitive(subject) ? [] : null);
    }

    /// <summary>The sensitive values of <paramref name="subject"/> in its already-read messages; null when they can't be read.</summary>
    public IReadOnlyCollection<string>? SensitiveValues(ErrorTextSubject subject, IReadOnlyList<MessageEntity> history)
    {
        if (IsNonSensitive(subject)) return [];
        if (string.IsNullOrEmpty(subject.EndpointId)) return null;

        // Every attempt counts, not only the last: a resubmission can carry an edited payload. Another
        // endpoint's messages don't, even under the same event id: they'd vouch for text they don't cover.
        var found = false;
        var values = new HashSet<string>(StringComparer.Ordinal);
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
        }

        return found ? values : null;
    }

    /// <summary>Scrubs an error message or a log line. Blank text is returned as it is.</summary>
    public string? ScrubText(string? text, IReadOnlyCollection<string>? values)
        // Null from the redactor means embedded stack frames: keep them, scrubbed as a trace.
        => Scrub(text, values, replaced => IntelligenceDataRedactor.ScrubText(replaced, int.MaxValue)
            ?? IntelligenceDataRedactor.ScrubStackTrace(replaced, int.MaxValue));

    /// <summary>Scrubs a stack trace, keeping its frames. Blank text is returned as it is.</summary>
    public string? ScrubStackTrace(string? trace, IReadOnlyCollection<string>? values)
        => Scrub(trace, values, replaced => IntelligenceDataRedactor.ScrubStackTrace(replaced, int.MaxValue));

    private string? Scrub(string? text, IReadOnlyCollection<string>? values, Func<string, string?> redactCredentials)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        if (values is null) return UnverifiedMarker;
        try
        {
            var sensitive = new ValuesToHide(values);
            return ScrubBodies(sensitive.Replace(text), sensitive) is { } scrubbed ? redactCredentials(sensitive.Replace(scrubbed)) : UnverifiedMarker;
        }
        catch (RegexMatchTimeoutException)
        {
            return UnverifiedMarker;
        }
    }

    // JSON in the text can hold credentials by key. Each object is redacted on its own, whatever stands
    // around it, and kept as written when there is nothing to redact. Null when a credential's value is
    // still there, or when the text is itself JSON that can't be read.
    private string? ScrubBodies(string text, ValuesToHide values)
    {
        var scrubbed = new StringBuilder();
        var decoded = new StringBuilder();
        var outside = new StringBuilder();
        var copied = 0;
        var unreadable = 0;
        var start = text.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0 && unreadable < MaxUnreadableBodies)
        {
            var end = EndOfObject(text, start);
            if (end > 0 && _credentials.ScrubJson(text[start..end]) is { } json)
            {
                // Decoded, it can also show a sensitive value that was escaped in the text.
                var redacted = json != JToken.Parse(text[start..end]).ToString(Formatting.None) || values.Replace(json) != json;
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
        => KeyedValue.Matches(EscapedCharacter.Replace(text, match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString()))
            .Where(match => !match.Groups[2].Success)
            .Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).Any(IsCredentialKey);

    // The redactor knows the credential keys, an administrator's too, so it is asked about each one.
    private bool IsCredentialKey(string key)
        => _credentials.ScrubJson($"{{\"{Regex.Replace(key.TrimEnd('\\'), @"\\+", @"\", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))}\":0}}")?.EndsWith(":\"[redacted]\"}", StringComparison.Ordinal) == true;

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

    /// <summary>The sensitive values to take out of one text, and the time that is given for it.</summary>
    private sealed class ValuesToHide
    {
        // Many values in a long text full of escapes can take minutes; the text is then withheld.
        private const int MaxMilliseconds = 5_000;

        private readonly long _deadline = System.Environment.TickCount64 + MaxMilliseconds;
        private readonly List<string> _texts;
        private List<int> _ends = [];
        private List<int> _next = [];
        private readonly HashSet<DateTimeOffset> _timestamps;
        private readonly HashSet<double> _numbers;
        private readonly HashSet<decimal> _whole;
        private readonly HashSet<double> _rounded;

        public ValuesToHide(IReadOnlyCollection<string> values)
        {
            _timestamps = values.Select(Timestamp).OfType<DateTimeOffset>().ToHashSet();
            var numbers = values.Where(value => Number(value) is not null).ToList();
            _numbers = numbers.Select(Number).OfType<double>().ToHashSet();
            _whole = numbers.Select(WholeNumber).OfType<decimal>().ToHashSet();
            _rounded = numbers.Where(value => WholeNumber(value) is null).Select(Number).OfType<double>().ToHashSet();
            // A longer value first: most places of the ones inside it are then covered already.
            _texts = values.Where(value => Timestamp(value) is null).Concat(numbers.Select(WithoutTrailingZeros))
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToList();
        }

        /// <summary>
        /// The text without the values. 12.50 and 12.5, or 0.00001 and 1E-05, are one value, and the masker
        /// reports a timestamp as a quoted JSON literal in its own spelling, so those two are compared by
        /// value. A number is also looked for as it is spelled, wherever it starts.
        /// </summary>
        /// <exception cref="RegexMatchTimeoutException">It takes too long.</exception>
        public string Replace(string text)
        {
            var places = new SensitivePlaces(text);
            var escapes = text.Contains('\\', StringComparison.Ordinal);
            foreach (var value in _texts)
            {
                ThrowIfLate();
                if (escapes) CoverSpellings(text, value, places);
                else places.CoverAll(value);
            }

            if (_timestamps.Count > 0) CoverMatches(TimestampPattern, match => Timestamp(match) is { } found && _timestamps.Contains(found));
            if (_numbers.Count > 0) CoverMatches(NumberPattern, IsSensitiveNumber);
            return places.Replace();

            void CoverMatches(Regex pattern, Func<string, bool> isSensitive)
            {
                foreach (var match in pattern.Matches(text).Where(match => isSensitive(match.Value))) places.Cover(match.Index, match.Length);
            }
        }

        // Two whole numbers are compared exactly: a double can't tell 9007199254740993 from 9007199254740992.
        // With a fraction or an exponent on either side they are compared as doubles, since reading the
        // payload has already rounded such a value to one.
        private bool IsSensitiveNumber(string text)
            => Number(text) is { } number
                && (WholeNumber(text) is { } exact ? _whole.Contains(exact) || _rounded.Contains(number) : _numbers.Contains(number));

        // Text often quotes a payload as JSON, and an envelope holds it as JSON in a JSON string, so escaped
        // spellings are matched too.
        private void CoverSpellings(string text, string value, SensitivePlaces places)
        {
            var coveredTo = 0;
            var backslash = -1;
            for (var start = 0; start < text.Length; start++)
            {
                ThrowIfLate();
                // Without a backslash the value is as long as it is written, so a covered place can be skipped.
                if (backslash < start) backslash = IndexOrEnd(text, text.IndexOf('\\', start));
                start = places.SkipCovered(start, value.Length, backslash, ref coveredTo);
                if (start >= text.Length) return;

                start = IndexOrEnd(text, text.AsSpan(start).IndexOfAny(value[0], '\\') is >= 0 and var next ? start + next : -1);
                if (start >= text.Length) return;

                var end = EndOfSpelling(text, start, value);
                if (end > start) places.Cover(start, end - start);
                // What starts further on in the same backslashes ends no later.
                if (text[start] == '\\') start = EndOfBackslashes(text, start) - 1;
            }
        }

        // Where the longest spelling of value from start ends, or -1. A character is there as it is, or escaped
        // as \n, \/, \' or \u000A with as many backslashes as the nesting gave it. A backslash in the value is any
        // number of them, so after one there can be several places to go on from; they are kept in order.
        private int EndOfSpelling(string text, int start, string value)
        {
            _ends.Clear();
            _ends.Add(start);
            foreach (var character in value)
            {
                ThrowIfLate();
                _next.Clear();
                var read = -1;
                foreach (var at in _ends)
                {
                    // The first place in a stretch of backslashes leads wherever the later ones do.
                    if (at < read || at >= text.Length) continue;
                    if (text[at] != '\\')
                    {
                        if (text[at] == character) _next.Add(at + 1);
                        continue;
                    }

                    read = EndOfBackslashes(text, at);
                    if (character == '\\') _next.AddRange(Enumerable.Range(at + 1, read - at));
                    if (read < text.Length && text[read] == ShortEscape(character)) _next.Add(read + 1);
                    else if (read + 4 < text.Length && text[read] == 'u' && ushort.TryParse(text.AsSpan(read + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) && code == character)
                        _next.Add(read + 5);
                }

                if (_next.Count == 0) return -1;
                (_ends, _next) = (_next, _ends);
                if (_ends.Count > 1) SortDistinct(_ends);
            }

            return _ends[^1];
        }

        private static void SortDistinct(List<int> places)
        {
            places.Sort();
            var kept = 1;
            for (var i = 1; i < places.Count; i++)
            {
                if (places[i] != places[kept - 1]) places[kept++] = places[i];
            }

            places.RemoveRange(kept, places.Count - kept);
        }

        private static int EndOfBackslashes(string text, int start)
            => IndexOrEnd(text, text.AsSpan(start).IndexOfAnyExcept('\\') is >= 0 and var length ? start + length : -1);

        private static int IndexOrEnd(string text, int index) => index < 0 ? text.Length : index;

        private static char ShortEscape(char character) => character switch
        {
            '\n' => 'n', '\r' => 'r', '\t' => 't', '\b' => 'b', '\f' => 'f', '"' or '/' or '\'' => character, _ => '\\',
        };

        private void ThrowIfLate()
        {
            if (System.Environment.TickCount64 > _deadline) throw new RegexMatchTimeoutException();
        }
    }

    private static string WithoutTrailingZeros(string number)
        => number.Contains('.', StringComparison.Ordinal) && !number.Contains('e', StringComparison.OrdinalIgnoreCase) ? number.TrimEnd('0').TrimEnd('.') : number;

    private static double? Number(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    // Null for one of more than 28 digits too, which a decimal may not hold.
    private static decimal? WholeNumber(string text)
        => decimal.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static DateTimeOffset? Timestamp(string text)
        => text.Trim('"') is var bare && TimestampPattern.Match(bare).Length == bare.Length
            && DateTimeOffset.TryParse(EscapedPlus.Replace(bare, "+"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;

    private static string? FirstNonBlank(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
