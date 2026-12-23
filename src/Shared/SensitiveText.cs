// Linked into NimBus.WebApp and NimBus.Extensions.IntegrationIntelligence as an internal type, so error
// text, approval texts and failure evidence replace sensitive values alike without adding public API or
// InternalsVisibleTo between separately versioned packages.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NimBus.Core.Messages.PII;

namespace NimBus.Text;

/// <summary>Replaces sensitive values in a text by the mask.</summary>
internal static class SensitiveText
{
    /// <summary><paramref name="text"/> with every occurrence of <paramref name="values"/> replaced; blank values are skipped.</summary>
    internal static string Replace(string text, IEnumerable<string> values)
        => Replace(text, values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).SelectMany(value => Occurrences(text, value)));

    /// <summary>
    /// <paramref name="text"/> with each of <paramref name="matches"/> replaced. They are all places in
    /// the text as it was, so replacing one value never hides or uncovers another. Matches that overlap or
    /// touch become one mask, which also keeps a mask already in the text as it is.
    /// </summary>
    internal static string Replace(string text, IEnumerable<(int Start, int Length)> matches)
    {
        var result = new StringBuilder(text.Length);
        var end = -1;
        foreach (var (start, length) in matches.OrderBy(match => match.Start))
        {
            if (start > end)
            {
                result.Append(text, Math.Max(end, 0), start - Math.Max(end, 0)).Append(EventJsonMasker.DefaultRedactToken);
            }

            end = Math.Max(end, start + length);
        }

        return end < 0 ? text : result.Append(text, end, text.Length - end).ToString();
    }

    /// <summary>Every place <paramref name="value"/> starts in <paramref name="text"/>, also inside another.</summary>
    internal static IEnumerable<(int Start, int Length)> Occurrences(string text, string value)
    {
        for (var start = text.IndexOf(value, StringComparison.Ordinal); start >= 0; start = text.IndexOf(value, start + 1, StringComparison.Ordinal))
        {
            yield return (start, value.Length);
        }
    }
}
