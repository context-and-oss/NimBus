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
    {
        var places = new SensitivePlaces(text);
        // A longer value first: most places of the ones inside it are then covered already.
        foreach (var value in values.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length))
        {
            places.CoverAll(value);
        }

        return places.Replace();
    }
}

/// <summary>
/// The places in a text that hold a sensitive value. They are all places in the text as it was, so
/// replacing one value never hides or uncovers another. One flag for each character, however many places
/// there are.
/// </summary>
internal sealed class SensitivePlaces(string text)
{
    private readonly bool[] _covered = new bool[text.Length];

    internal void Cover(int start, int length) => _covered.AsSpan(start, length).Fill(true);

    /// <summary>Covers every place <paramref name="value"/> starts, also inside another.</summary>
    internal void CoverAll(string value)
    {
        // Where the covered characters around start end, and up to where this value covered them.
        var coveredTo = 0;
        for (var start = 0; start <= text.Length - value.Length; start++)
        {
            start = SkipCovered(start, value.Length, text.Length, ref coveredTo);
            start = start > text.Length - value.Length ? -1 : text.IndexOf(value, start, StringComparison.Ordinal);
            if (start < 0) return;

            var from = Math.Max(start, Math.Min(coveredTo, start + value.Length));
            Cover(from, start + value.Length - from);
        }
    }

    /// <summary>
    /// The first place from <paramref name="start"/> where <paramref name="length"/> characters are not
    /// all covered yet, or reach past <paramref name="end"/>. <paramref name="coveredTo"/> is kept
    /// between calls with a rising start, so that the text is read once.
    /// </summary>
    internal int SkipCovered(int start, int length, int end, ref int coveredTo)
    {
        coveredTo = Math.Max(coveredTo, start);
        var open = _covered.AsSpan(coveredTo).IndexOf(false);
        coveredTo = open < 0 ? text.Length : coveredTo + open;
        return Math.Max(start, Math.Min(coveredTo, end) - length + 1);
    }

    /// <summary>The text with one mask for each stretch of covered characters.</summary>
    internal string Replace()
    {
        var result = new StringBuilder(text.Length);
        for (var start = 0; start < text.Length;)
        {
            var covered = _covered[start];
            var length = _covered.AsSpan(start).IndexOf(!covered);
            if (length < 0) length = text.Length - start;
            if (covered) result.Append(EventJsonMasker.DefaultRedactToken);
            else result.Append(text, start, length);
            start += length;
        }

        return result.ToString();
    }
}
