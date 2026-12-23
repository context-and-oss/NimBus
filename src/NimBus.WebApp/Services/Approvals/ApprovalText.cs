using System;
using System.Collections.Generic;
using System.Linq;
using NimBus.Core.Messages.PII;
using NimBus.Extensions.IntegrationIntelligence.Evidence;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>
/// Free text and evidence values a caller sends with an approval request are untrusted. They are bounded, kept as plain text and scrubbed like a classification rationale: every
/// value the message's payload marks sensitive is replaced, then credential-shaped values are
/// redacted. A text that holds control characters or a stack trace is refused.
/// </summary>
public static class ApprovalText
{
    /// <summary>Longest summary.</summary>
    public const int MaxSummaryLength = 1000;

    /// <summary>Longest reason for one field.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>Longest evidence value.</summary>
    public const int MaxEvidenceLength = 500;

    /// <summary>Longest reviewer's note.</summary>
    public const int MaxNoteLength = 1000;

    /// <summary>Longest corrected value a person may enter.</summary>
    public const int MaxValueLength = 4000;

    /// <summary>
    /// Null when <paramref name="text"/> is plain text of 1 to <paramref name="maxLength"/>
    /// characters; otherwise why not, starting with <paramref name="name"/>.
    /// </summary>
    /// <param name="name">What the text is, for the message.</param>
    /// <param name="text">The text, trimmed.</param>
    /// <param name="maxLength">The most characters it may have.</param>
    public static string? Check(string name, string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return $"{name} is required, 1-{maxLength} characters.";
        if (text.Length > maxLength)
            return $"{name} is at most {maxLength} characters.";
        if (text.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t'))
            return $"{name} must be plain text without control characters.";
        if (IntelligenceDataRedactor.ScrubText(text, maxLength) is null)
            return $"{name} must not contain a stack trace.";
        return null;
    }

    /// <summary>
    /// <paramref name="text"/> with each of <paramref name="sensitiveValues"/> replaced by the mask
    /// and credential-shaped values redacted, at most <paramref name="maxLength"/> characters.
    /// </summary>
    /// <param name="text">A text that passed <see cref="Check"/>.</param>
    /// <param name="sensitiveValues">The values the message's payload marks sensitive.</param>
    /// <param name="maxLength">The most characters to keep.</param>
    public static string Scrub(string text, IReadOnlyCollection<string> sensitiveValues, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(sensitiveValues);

        var scrubbed = text;
        // A value of only asterisks looks like a mask already; replacing it would grow the masks in the text.
        foreach (var value in sensitiveValues.Where(value => !string.IsNullOrWhiteSpace(value) && value.Trim('*').Length > 0).OrderByDescending(value => value.Length))
            scrubbed = scrubbed.Replace(value, EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
        return IntelligenceDataRedactor.ScrubText(scrubbed, maxLength) ?? string.Empty;
    }

    /// <summary>A reviewer's note as stored: trimmed, without control characters, bounded; null when empty.</summary>
    /// <param name="note">The note as typed.</param>
    public static string? Note(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return null;

        var plain = new string(note.Trim().Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').ToArray());
        return plain.Length <= MaxNoteLength ? plain : plain[..MaxNoteLength];
    }
}
