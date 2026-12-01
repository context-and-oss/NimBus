using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.Abstractions;

/// <summary>
/// The order and the continuation token every provider uses to page reported events
/// (Spec 051 §8). Reports are ordered newest report first, ties broken by event id (ordinal);
/// a report without a time sorts as <see cref="DateTime.MinValue"/>. The token is a keyset: the
/// last row's time and event id, so a page never repeats or skips a report that keeps its marker.
/// </summary>
public static class EventReportPaging
{
    private const string Version = "v1";

    /// <summary>A position in the report order: everything after it comes on the next page.</summary>
    /// <param name="Ticks">The last row's report time in UTC ticks.</param>
    /// <param name="EventId">The last row's event id.</param>
    public readonly record struct Position(long Ticks, string EventId);

    /// <summary>The time a report sorts by.</summary>
    public static DateTime SortTime(EventReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.ReportedAtUtc ?? DateTime.MinValue;
    }

    /// <summary>The token that continues after <paramref name="last"/>.</summary>
    public static string Encode(EventReport last)
    {
        ArgumentNullException.ThrowIfNull(last);
        return string.Create(CultureInfo.InvariantCulture, $"{Version}|{SortTime(last).Ticks}|{last.EventId}");
    }

    /// <summary>
    /// The position <paramref name="continuationToken"/> names, or null for the first page.
    /// </summary>
    /// <exception cref="ArgumentException">The token was not issued by <see cref="Encode"/>.</exception>
    public static Position? Decode(string? continuationToken)
    {
        if (continuationToken is null)
            return null;

        var parts = continuationToken.Split('|', 3);
        if (parts.Length != 3
            || parts[0] != Version
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTime.MaxValue.Ticks
            || parts[2].Length == 0)
        {
            throw new ArgumentException("The continuation token is not a report page token.", nameof(continuationToken));
        }

        return new Position(ticks, parts[2]);
    }

    /// <summary>Whether <paramref name="report"/> comes after <paramref name="position"/> in the report order.</summary>
    public static bool IsAfter(EventReport report, Position position)
    {
        var ticks = SortTime(report).Ticks;
        return ticks < position.Ticks
            || (ticks == position.Ticks && string.CompareOrdinal(report.EventId, position.EventId) > 0);
    }

    /// <summary>
    /// Orders <paramref name="reports"/>, skips to <paramref name="continuationToken"/> and takes
    /// one page. For providers that filter in memory; the caller has already applied the endpoint,
    /// marker and ticket filters.
    /// </summary>
    /// <exception cref="ArgumentException">The token was not issued by <see cref="Encode"/>.</exception>
    public static EventReportPage Page(IEnumerable<EventReport> reports, int limit, string? continuationToken)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var position = Decode(continuationToken);
        if (limit <= 0)
            return new EventReportPage();

        var ordered = reports
            .OrderByDescending(SortTime)
            .ThenBy(r => r.EventId, StringComparer.Ordinal)
            .AsEnumerable();
        if (position is { } after)
            ordered = ordered.Where(r => IsAfter(r, after));

        return Trim(ordered.Take(limit + 1).ToList(), limit);
    }

    /// <summary>
    /// Builds a page from up to <paramref name="limit"/> + 1 ordered rows: the extra row only says
    /// that another page follows.
    /// </summary>
    public static EventReportPage Trim(IReadOnlyList<EventReport> orderedRows, int limit)
    {
        ArgumentNullException.ThrowIfNull(orderedRows);
        if (orderedRows.Count <= limit)
            return new EventReportPage { Reports = orderedRows };

        var page = orderedRows.Take(limit).ToList();
        return new EventReportPage { Reports = page, ContinuationToken = Encode(page[^1]) };
    }
}
