using NimBus.Core;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.Mcp.Tools;

namespace NimBus.WebApp.Mcp.Operations;

/// <summary>
/// Counts one endpoint's stored messages per whole UTC hour: requests that arrived, successes
/// and, when asked for, failed attempts and deferrals. Built on the store's per-minute count
/// (<see cref="IAlertSignalStore.CountMessagesPerMinute"/>), one read per series, folded into
/// hours here. Unavailable when the deployment's store has no such read.
/// </summary>
/// <remarks>
/// Arrivals are stored <see cref="MessageType.EventRequest"/> messages, so they include replays:
/// a message parked behind a blocked session is delivered again when the session is released,
/// under a new message id, and is stored again.
/// </remarks>
public sealed class OperatorMessageVolume
{
    /// <summary>The longest window one call counts, in hours.</summary>
    public const int MaxWindowHours = 48;

    /// <summary>The longest look-back for the newest arrival, in days.</summary>
    public const int MaxLookBackDays = 30;

    /// <summary>The series every answer carries.</summary>
    public const string Arrivals = "arrivals";

    /// <summary>The series every answer carries beside <see cref="Arrivals"/>.</summary>
    public const string Handled = "handled";

    /// <summary>The optional series of failed attempts.</summary>
    public const string Failed = "failed";

    /// <summary>The optional series of deferrals.</summary>
    public const string Deferred = "deferred";

    /// <summary>The series a caller can add, in the order they are returned.</summary>
    public static readonly IReadOnlyList<string> OptionalSeries = [Failed, Deferred];

    private readonly IAlertSignalStore? _signals;
    private readonly IPlatform _platform;
    private readonly TimeProvider _time;

    /// <summary>Creates the reader for one request.</summary>
    public OperatorMessageVolume(IEnumerable<IAlertSignalStore> signals, IPlatform platform, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals.LastOrDefault();
        _platform = platform;
        _time = time;
    }

    /// <summary>Whether the deployment's store can count messages over time.</summary>
    public bool IsAvailable => _signals is not null;

    /// <summary>
    /// Counts <paramref name="endpointId"/>'s messages in [<paramref name="from"/>, <paramref name="to"/>).
    /// The caller must hold Reader on the endpoint. Throws <c>[FeatureUnavailable]</c> without
    /// the store read and <c>[InvalidArgument]</c> for a window, series or look-back outside the limits.
    /// </summary>
    /// <param name="environment">The NimBus environment name, returned as is.</param>
    /// <param name="endpointId">The endpoint, in the catalog's spelling.</param>
    /// <param name="from">The window's start, inclusive: a whole hour.</param>
    /// <param name="to">The window's end, exclusive: a whole hour, no later than the end of the hour in progress.</param>
    /// <param name="eventTypeId">Count only this event type, or null for the endpoint's total.</param>
    /// <param name="include">The optional series to add; names are matched without regard to case.</param>
    /// <param name="lookBackDays">Days before <paramref name="from"/> to search for the newest arrival when the window has none.</param>
    public async Task<MessageVolumeResult> ReadAsync(
        string? environment, string endpointId, DateTime? from, DateTime? to, string? eventTypeId, IReadOnlyList<string>? include, int? lookBackDays)
    {
        if (_signals is null)
            throw Unavailable();

        var now = _time.GetUtcNow();
        var hourInProgress = FloorToHour(now.UtcDateTime);
        var (fromUtc, toUtc) = Window(from, to, hourInProgress);
        var optional = Series(include);
        var days = lookBackDays ?? 0;
        if (days is < 0 or > MaxLookBackDays)
            throw OperatorToolErrors.InvalidArgument($"lookBackDays must be 0 to {MaxLookBackDays}.");

        var eventType = string.IsNullOrWhiteSpace(eventTypeId) ? null : eventTypeId.Trim();
        IReadOnlyCollection<string>? eventTypes = eventType is null ? null : [eventType];

        var arrivals = await _signals.CountMessagesPerMinute(endpointId, MessageType.EventRequest, fromUtc, toUtc, eventTypes, null).ConfigureAwait(false);
        var handled = await _signals.CountMessagesPerMinute(endpointId, MessageType.ResolutionResponse, fromUtc, toUtc, eventTypes, null).ConfigureAwait(false);
        var failed = optional.Contains(Failed)
            ? await _signals.CountMessagesPerMinute(endpointId, MessageType.ErrorResponse, fromUtc, toUtc, eventTypes, null).ConfigureAwait(false)
            : null;
        var deferred = optional.Contains(Deferred)
            ? await _signals.CountMessagesPerMinute(endpointId, MessageType.DeferralResponse, fromUtc, toUtc, eventTypes, null).ConfigureAwait(false)
            : null;

        var lastArrival = Newest(arrivals);
        var searchedFrom = fromUtc;
        for (var day = 1; lastArrival is null && day <= days; day++)
        {
            // A day at a time, newest first: an empty day costs next to nothing, and the first
            // day with an arrival ends the search.
            searchedFrom = fromUtc.AddDays(-day);
            lastArrival = Newest(await _signals.CountMessagesPerMinute(
                endpointId, MessageType.EventRequest, searchedFrom, searchedFrom.AddDays(1), eventTypes, null).ConfigureAwait(false));
        }

        return new MessageVolumeResult(
            environment,
            now,
            endpointId,
            eventType,
            eventType is null ? null : Consumes(endpointId, eventType),
            fromUtc,
            toUtc,
            [Arrivals, Handled, .. optional],
            Hours(arrivals, handled, failed, deferred),
            true,
            toUtc > hourInProgress ? hourInProgress : null,
            lastArrival,
            searchedFrom,
            true);
    }

    /// <summary>The error a tool answers with when the store has no count read.</summary>
    public static ModelContextProtocol.McpException Unavailable()
        => OperatorToolErrors.FeatureUnavailable("This deployment's message store cannot count messages over time.");

    private static (DateTime From, DateTime To) Window(DateTime? from, DateTime? to, DateTime hourInProgress)
    {
        if (from is null)
            throw OperatorToolErrors.InvalidArgument("from is required: the window's start, a whole hour in UTC.");
        if (to is null)
            throw OperatorToolErrors.InvalidArgument("to is required: the window's end, a whole hour in UTC.");

        var fromUtc = OperatorProjection.Utc(from.Value);
        var toUtc = OperatorProjection.Utc(to.Value);
        if (!IsWholeHour(fromUtc) || !IsWholeHour(toUtc))
            throw OperatorToolErrors.InvalidArgument("from and to must be whole hours in UTC, such as 2026-01-15T06:00:00Z. Times are not rounded.");
        if (toUtc <= fromUtc)
            throw OperatorToolErrors.InvalidArgument("to must be after from.");
        if (toUtc - fromUtc > TimeSpan.FromHours(MaxWindowHours))
            throw OperatorToolErrors.InvalidArgument($"The window is at most {MaxWindowHours} hours. Read a longer range in several calls.");

        var latest = hourInProgress.AddHours(1);
        if (toUtc > latest)
            throw OperatorToolErrors.InvalidArgument($"to must not be later than the end of the hour in progress ({latest:yyyy-MM-ddTHH:mm:ssZ}). Times are UTC.");

        return (fromUtc, toUtc);
    }

    private static List<string> Series(IReadOnlyList<string>? include)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in include ?? [])
        {
            var series = OptionalSeries.FirstOrDefault(s => string.Equals(s, name?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw OperatorToolErrors.InvalidArgument($"Unknown series '{name}' in include. Use any of: {string.Join(", ", OptionalSeries)}.");
            asked.Add(series);
        }

        return OptionalSeries.Where(asked.Contains).ToList();
    }

    // Whether the catalog declares that the endpoint consumes the event type, in that spelling.
    private bool Consumes(string endpointId, string eventTypeId)
        => _platform.Endpoints
            .FirstOrDefault(endpoint => string.Equals(endpoint.Id, endpointId, StringComparison.OrdinalIgnoreCase))
            ?.EventTypesConsumed.Any(eventType => string.Equals(eventType.Id, eventTypeId, StringComparison.Ordinal)) == true;

    // The start of the newest minute with a message; null when there is none.
    private static DateTime? Newest(IReadOnlyList<MinuteCount> minutes)
    {
        DateTime? newest = null;
        foreach (var minute in minutes)
        {
            var at = OperatorProjection.Utc(minute.MinuteUtc);
            if (minute.Count > 0 && (newest is null || at > newest))
                newest = at;
        }

        return newest;
    }

    // One entry per hour with a non-zero count in a requested series, oldest first.
    private static List<MessageVolumeHour> Hours(
        IReadOnlyList<MinuteCount> arrivals, IReadOnlyList<MinuteCount> handled, IReadOnlyList<MinuteCount>? failed, IReadOnlyList<MinuteCount>? deferred)
    {
        var hours = new SortedDictionary<DateTime, long[]>();
        Fold(hours, arrivals, 0);
        Fold(hours, handled, 1);
        Fold(hours, failed, 2);
        Fold(hours, deferred, 3);

        return hours
            .Select(hour => new MessageVolumeHour(
                hour.Key,
                hour.Value[0],
                hour.Value[1],
                failed is null ? null : hour.Value[2],
                deferred is null ? null : hour.Value[3]))
            .ToList();
    }

    private static void Fold(SortedDictionary<DateTime, long[]> hours, IReadOnlyList<MinuteCount>? minutes, int series)
    {
        foreach (var minute in minutes ?? [])
        {
            if (minute.Count <= 0)
                continue;

            var hour = FloorToHour(OperatorProjection.Utc(minute.MinuteUtc));
            if (!hours.TryGetValue(hour, out var counts))
                hours[hour] = counts = new long[4];
            counts[series] += minute.Count;
        }
    }

    private static bool IsWholeHour(DateTime value) => value.Ticks % TimeSpan.TicksPerHour == 0;

    private static DateTime FloorToHour(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}
