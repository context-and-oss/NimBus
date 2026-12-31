using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Linq;
using Microsoft.Extensions.Logging;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using System.Linq.Expressions;
using System.Net;

namespace NimBus.MessageStore;

internal sealed partial class CosmosDbMessageTrackingStore
{
    private static BlockedMessageEvent ToBlockedMessageEvent(BlockedEventProjection projection) => new()
    {
        Status = projection.Status,
        EventId = projection.EventId,
        OriginatingId = BlockedEventRules.ResolveOriginatingId(projection.OriginatingMessageId, projection.LastMessageId)
    };

    public async Task<SearchResponse> GetEventsByFilter(EventFilter filter, string continuationToken,
        int maxSearchItemsCount)
    {
        var endpointId = filter.EndPointId!;
        var container = await _getEndpointContainer(endpointId);
        var pageSize = PaginationLimits.Resolve(maxSearchItemsCount);
        var position = FilterPagePosition(continuationToken, endpointId);
        var requestOptions = new QueryRequestOptions { MaxItemCount = pageSize };
        var queryable = container.GetItemLinqQueryable<EventDbo>(true, position.Token, requestOptions);
        var query = ApplyEventFilter(queryable.Where(x => true), filter);

        if (filter.ResolutionStatus != null && filter.ResolutionStatus.Count != 0)
            query = query
                .Where(x => filter.ResolutionStatus.Contains(x.Status));

        var result = ProjectForSearch(query.OrderByDescending(e => e.Event.UpdatedAt))
            .ToFeedIterator();
        result = CosmosExceptionTranslation.Wrap(result, _logger);
        var events = new List<UnresolvedEvent>();
        var pageToken = position.Token;
        var token = "";
        var skip = position.Skip;
        while (result.HasMoreResults)
        {
            var eventDbo = await result.ReadNextAsync();
            token = eventDbo.ContinuationToken;
            var index = 0;
            foreach (var queryResult in eventDbo)
            {
                if (index >= skip && WithinDateBounds(filter, queryResult.Event))
                {
                    // MaxItemCount is only a hint: on Linux the SDK takes the query plan from the
                    // gateway, and the Cosmos emulator then answers this ORDER BY query with every
                    // row in one page. Stop at pageSize and resume inside this Cosmos page. A
                    // page within MaxItemCount keeps Cosmos's own token, which (unlike a row
                    // offset) still resumes correctly when the caller deletes the rows it was given.
                    if (events.Count == pageSize)
                        return new SearchResponse { Events = events, ContinuationToken = PositionInPage(endpointId, pageToken, index) };

                    events.Add(ToSearchResult(queryResult));
                }

                index++;
            }

            skip = 0;
            pageToken = token;

            // A page holding only rows just outside the date bounds leaves nothing to show yet.
            if (events.Count > 0)
            {
                return new SearchResponse { Events = events, ContinuationToken = token };
            }
        }

        return new SearchResponse { Events = events, ContinuationToken = token };
    }

    // Where a GetEventsByFilter page resumes: a raw Cosmos continuation token, or a position inside
    // a Cosmos page that held more rows than were requested (see PositionInPage).
    private static FailedEventPageCursor.SourcePosition FilterPagePosition(string? continuationToken, string endpointId)
    {
        if (string.IsNullOrEmpty(continuationToken))
            return new FailedEventPageCursor.SourcePosition(null, 0, false);

        var cursor = FailedEventPageCursor.Decode(continuationToken);
        return cursor.Sources.Count == 0
            ? new FailedEventPageCursor.SourcePosition(continuationToken, 0, false)
            : cursor.PositionOf(endpointId);
    }

    private static string PositionInPage(string endpointId, string? pageToken, int skip)
    {
        var cursor = new FailedEventPageCursor();
        cursor.Sources[endpointId] = new FailedEventPageCursor.SourcePosition(pageToken, skip, false);
        return cursor.Encode();
    }

    public async Task<EventFilterCount> CountEventsByFilter(EventFilter filter, DateTime updatedBeforeUtc)
    {
        var container = await _getEndpointContainer(filter.EndPointId!);

        // The same predicates as GetEventsByFilter. Cosmos compares the dates as strings, which
        // are chronological across seconds but not within one (see CosmosDateBounds), so each
        // exact bound is narrowed to whole seconds: rows in a bound's own second are read
        // (projected to their two dates) and compared exactly; every other row is counted on
        // the server.
        IQueryable<EventDbo> Matching()
        {
            var query = ApplyEventFilter(container.GetItemLinqQueryable<EventDbo>(), filter);
            if (filter.ResolutionStatus != null && filter.ResolutionStatus.Count != 0)
                query = query.Where(x => filter.ResolutionStatus.Contains(x.Status));
            if (filter.UpdatedAtFrom != null)
                query = SecondsFrom(query, x => x.Event.UpdatedAt, filter.UpdatedAtFrom.Value);
            if (filter.UpdatedAtTo != null)
                query = SecondsUpTo(query, x => x.Event.UpdatedAt, filter.UpdatedAtTo.Value);
            if (filter.EnqueuedAtFrom != null)
                query = SecondsFrom(query, x => x.Event.EnqueuedTimeUtc, filter.EnqueuedAtFrom.Value);
            if (filter.EnqueuedAtTo != null)
                query = SecondsUpTo(query, x => x.Event.EnqueuedTimeUtc, filter.EnqueuedAtTo.Value);
            return query;
        }

        var edgeSeconds = new List<(Expression<Func<EventDbo, DateTime>> Field, DateTime Bound)> { (x => x.Event.UpdatedAt, updatedBeforeUtc) };
        if (filter.UpdatedAtFrom != null) edgeSeconds.Add((x => x.Event.UpdatedAt, filter.UpdatedAtFrom.Value));
        if (filter.UpdatedAtTo != null) edgeSeconds.Add((x => x.Event.UpdatedAt, filter.UpdatedAtTo.Value));
        if (filter.EnqueuedAtFrom != null) edgeSeconds.Add((x => x.Event.EnqueuedTimeUtc, filter.EnqueuedAtFrom.Value));
        if (filter.EnqueuedAtTo != null) edgeSeconds.Add((x => x.Event.EnqueuedTimeUtc, filter.EnqueuedAtTo.Value));

        var total = await CountAsync(Matching());
        // No second precedes the first one, so a cutoff in it has nothing before it (and S - 1s
        // below would not be representable).
        var beforeCutoffSecond = WholeSecondUtc(updatedBeforeUtc) == DateTime.MinValue
            ? 0
            : await CountAsync(SecondsBefore(Matching(), x => x.Event.UpdatedAt, updatedBeforeUtc));

        // A row can sit in several edge seconds, so the rows read are deduplicated by id.
        var edgeRows = new Dictionary<string, EventDbo>(StringComparer.Ordinal);
        foreach (var (field, bound) in edgeSeconds)
        {
            var iterator = CosmosExceptionTranslation.Wrap(
                InSecond(Matching(), field, bound)
                    .Select(x => new EventDbo
                    {
                        Id = x.Id,
                        SessionId = x.SessionId,
                        Event = new UnresolvedEvent { UpdatedAt = x.Event.UpdatedAt, EnqueuedTimeUtc = x.Event.EnqueuedTimeUtc },
                    })
                    .ToFeedIterator(),
                _logger);
            while (iterator.HasMoreResults)
            {
                foreach (var row in await iterator.ReadNextAsync())
                    edgeRows[row.Id + "\u0000" + row.SessionId] = row;
            }
        }

        // The server counts every edge row as inside the bounds, and as before the cutoff when its
        // second is; the exact comparison replaces both guesses.
        var cutoffSecond = WholeSecondUtc(updatedBeforeUtc);
        foreach (var row in edgeRows.Values)
        {
            var within = WithinDateBounds(filter, row.Event);
            if (!within)
                total--;
            if (row.Event.UpdatedAt.Ticks < cutoffSecond.Ticks)
                beforeCutoffSecond--;
            if (within && row.Event.UpdatedAt < updatedBeforeUtc)
                beforeCutoffSecond++;
        }

        return new EventFilterCount { Total = total, UpdatedBefore = beforeCutoffSecond };
    }

    private async Task<int> CountAsync(IQueryable<EventDbo> query) =>
        (await CosmosExceptionTranslation.TranslateTransientAsync(() => query.CountAsync(), CancellationToken.None, _logger)).Resource;

    // Whole-second string predicates, exact on Cosmos: a value's seconds field differs from the
    // whole-second bound's except in the bound's own second, and only there does string order
    // stop being chronological. With S the whole second holding `bound` ("…:00Z"):
    //   value <= S - 1s       ⇔ the value lies in a second before S
    //   S - 1s < value <= S   ⇔ the value lies in second S
    //   value > S - 1s        ⇔ the value lies in second S or later
    private static IQueryable<EventDbo> SecondsBefore(IQueryable<EventDbo> query, Expression<Func<EventDbo, DateTime>> field, DateTime bound) =>
        query.Where(Compare(field, ExpressionType.LessThanOrEqual, WholeSecondUtc(bound).AddSeconds(-1)));

    // Every value lies in the first second or later, so a bound in it filters nothing.
    private static IQueryable<EventDbo> SecondsFrom(IQueryable<EventDbo> query, Expression<Func<EventDbo, DateTime>> field, DateTime bound) =>
        WholeSecondUtc(bound) == DateTime.MinValue
            ? query
            : query.Where(Compare(field, ExpressionType.GreaterThan, WholeSecondUtc(bound).AddSeconds(-1)));

    private static IQueryable<EventDbo> SecondsUpTo(IQueryable<EventDbo> query, Expression<Func<EventDbo, DateTime>> field, DateTime bound) =>
        query.Where(Compare(field, ExpressionType.LessThanOrEqual, WholeSecondUtc(bound)));

    private static IQueryable<EventDbo> InSecond(IQueryable<EventDbo> query, Expression<Func<EventDbo, DateTime>> field, DateTime bound) =>
        SecondsUpTo(SecondsFrom(query, field, bound), field, bound);

    private static Expression<Func<EventDbo, bool>> Compare(Expression<Func<EventDbo, DateTime>> field, ExpressionType comparison, DateTime value) =>
        Expression.Lambda<Func<EventDbo, bool>>(
            Expression.MakeBinary(comparison, field.Body, Expression.Constant(value)),
            field.Parameters);

    private static DateTime WholeSecondUtc(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    // Endpoint containers queried concurrently by the cross-endpoint failure queries.
    private const int FailedSearchParallelism = 8;

    // Rows the histogram reads across all containers before it reports Truncated.
    internal const int FailedHistogramRowCap = 50_000;

    public Task<SearchResponse> GetFailedEventsAcrossEndpoints(
        EventFilter filter,
        IReadOnlyCollection<string> endpointIds,
        string? continuationToken,
        int maxItemCount) =>
        ReadFailedEventPageAsync(filter, endpointIds, continuationToken, maxItemCount, ProjectForSearch);

    public async Task<FailedEventErrors> GetFailedEventErrors(
        EventFilter filter,
        IReadOnlyCollection<string> endpointIds,
        int maxCount)
    {
        if (maxCount <= 0) return new FailedEventErrors();

        // Every endpoint has its own container, and any of them may hold all of the newest
        // failures. Reading a page at a time keeps at most one page per endpoint in memory. The
        // size stays the same from page to page, because the token holds a position in a page.
        var failures = new List<UnresolvedEvent>();
        var pageSize = Math.Min(maxCount, PaginationLimits.MaxPageSize);
        string? continuationToken = null;
        while (failures.Count < maxCount)
        {
            var page = await ReadFailedEventPageAsync(filter, endpointIds, continuationToken, pageSize, ProjectForErrors);
            failures.AddRange(page.Events);
            continuationToken = page.ContinuationToken;
            if (string.IsNullOrEmpty(continuationToken)) break;
        }

        return new FailedEventErrors
        {
            Events = failures.Take(maxCount).ToList(),
            Truncated = failures.Count > maxCount || !string.IsNullOrEmpty(continuationToken),
        };
    }

    private async Task<SearchResponse> ReadFailedEventPageAsync(
        EventFilter filter,
        IReadOnlyCollection<string> endpointIds,
        string? continuationToken,
        int maxItemCount,
        Func<IQueryable<EventDbo>, IQueryable<EventDbo>> project)
    {
        var statuses = FailedEventQuery.ResolveStatuses(filter.ResolutionStatus);
        if (endpointIds.Count == 0 || statuses.Count == 0)
            return new SearchResponse { Events = new List<UnresolvedEvent>(), ContinuationToken = null! };

        var pageSize = PaginationLimits.Resolve(maxItemCount);
        var cursor = FailedEventPageCursor.Decode(continuationToken);

        var buffers = await ForEachEndpointAsync(endpointIds, (endpointId, container) =>
            ReadFailedEventStreamAsync(endpointId, container, filter, statuses, cursor.PositionOf(endpointId), pageSize, project),
            endpointId => new SourceBuffer<EventDbo>(endpointId, Array.Empty<BufferedRow<EventDbo>>(), true, null));

        var (page, consumed, hasMore) = FailedEventPageCursor.Merge(buffers, pageSize);
        string? nextToken = null;
        if (hasMore)
        {
            var next = new FailedEventPageCursor();
            foreach (var buffer in buffers)
                next.Sources[buffer.EndpointId] = buffer.PositionAfter(consumed[buffer.EndpointId]);
            nextToken = next.Encode();
        }

        return new SearchResponse
        {
            Events = page.Select(ToSearchResult).ToList(),
            ContinuationToken = nextToken!,
        };
    }

    // Reads at least `need` rows of one endpoint's failure stream from its saved position (or
    // every remaining row when fewer exist), remembering which Cosmos page each row came from.
    private async Task<SourceBuffer<EventDbo>> ReadFailedEventStreamAsync(
        string endpointId,
        ICosmosContainerAdapter container,
        EventFilter filter,
        List<string> statuses,
        FailedEventPageCursor.SourcePosition position,
        int need,
        Func<IQueryable<EventDbo>, IQueryable<EventDbo>> project)
    {
        if (position.Done)
            return new SourceBuffer<EventDbo>(endpointId, Array.Empty<BufferedRow<EventDbo>>(), true, null);

        var requestOptions = new QueryRequestOptions { MaxItemCount = need + 1 };
        var queryable = container.GetItemLinqQueryable<EventDbo>(false, position.Token, requestOptions);
        var iterator = CosmosExceptionTranslation.Wrap(
            project(FailedEventsQuery(queryable, filter, statuses).OrderByDescending(x => x.Event.UpdatedAt))
                .ToFeedIterator(),
            _logger);

        var rows = new List<BufferedRow<EventDbo>>();
        var pageToken = position.Token;
        var skip = position.Skip;
        while (iterator.HasMoreResults && rows.Count < need)
        {
            var response = await iterator.ReadNextAsync();
            var index = 0;
            foreach (var dbo in response)
            {
                // The index counts every row of the Cosmos page, kept or not, so resume
                // positions stay exact when rows just outside the date bounds are dropped.
                if (index >= skip && WithinDateBounds(filter, dbo.Event))
                    rows.Add(new BufferedRow<EventDbo>(dbo.Event.UpdatedAt, dbo.Id, pageToken, index, dbo));
                index++;
            }

            skip = 0;
            pageToken = response.ContinuationToken;
        }

        var exhausted = !iterator.HasMoreResults || string.IsNullOrEmpty(pageToken);
        return new SourceBuffer<EventDbo>(endpointId, rows, exhausted, pageToken);
    }

    public async Task<FailedEventHistogram> GetFailedEventHistogram(
        EventFilter filter,
        IReadOnlyCollection<string> endpointIds,
        DateTime fromUtc,
        DateTime toUtc,
        TimeSpan bucketSize)
    {
        if (bucketSize <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(bucketSize), "Bucket size must be positive.");

        var statuses = FailedEventQuery.ResolveStatuses(filter.ResolutionStatus);
        if (endpointIds.Count == 0 || statuses.Count == 0 || toUtc <= fromUtc)
            return new FailedEventHistogram();

        // Failure backlogs are small, so the histogram reads a few fields per matching row and
        // buckets in memory. That honours every search filter without a second hand-written
        // query dialect; the cap bounds the read when a backlog is not small after all.
        var windowFrom = CosmosDateBounds.WidenFrom(fromUtc);
        var windowTo = CosmosDateBounds.WidenTo(toUtc);
        var perEndpoint = await ForEachEndpointAsync(endpointIds, async (endpointId, container) =>
        {
            var query = FailedEventsQuery(container.GetItemLinqQueryable<EventDbo>(), filter, statuses)
                .Where(x => x.Event.UpdatedAt >= windowFrom && x.Event.UpdatedAt <= windowTo)
                .Select(x => new EventDbo
                {
                    Status = x.Status,
                    Event = new UnresolvedEvent { UpdatedAt = x.Event.UpdatedAt, EnqueuedTimeUtc = x.Event.EnqueuedTimeUtc },
                })
                .Take(FailedHistogramRowCap + 1);

            var iterator = CosmosExceptionTranslation.Wrap(query.ToFeedIterator(), _logger);
            var rows = new List<(string EndpointId, EventDbo Row)>();
            while (iterator.HasMoreResults)
            {
                foreach (var row in await iterator.ReadNextAsync())
                    rows.Add((endpointId, row));
            }

            return rows;
        },
        _ => new List<(string EndpointId, EventDbo Row)>());

        // Rows just outside the window or the filter's date bounds are read too. They count
        // toward the cap, so Truncated never understates, but are not bucketed.
        var read = perEndpoint.SelectMany(p => p).ToList();
        var observations = read
            .Where(r => r.Row.Event.UpdatedAt >= fromUtc && r.Row.Event.UpdatedAt < toUtc && WithinDateBounds(filter, r.Row.Event))
            .Select(r => (r.Row.Event.UpdatedAt, r.EndpointId, r.Row.Status))
            .Take(FailedHistogramRowCap);
        return new FailedEventHistogram
        {
            Rows = FailedEventQuery.Bucket(observations, fromUtc, bucketSize),
            Truncated = read.Count > FailedHistogramRowCap,
        };
    }

    private static IQueryable<EventDbo> FailedEventsQuery(IQueryable<EventDbo> source, EventFilter filter, List<string> statuses) =>
        ApplyEventFilter(source, filter)
            .Where(x => statuses.Contains(x.Status))
            .Where(x => !x.Deleted.HasValue || !x.Deleted.Value);

    // Runs one query per endpoint container, a few at a time. An endpoint whose container is
    // gone contributes nothing rather than failing the whole search.
    private async Task<List<T>> ForEachEndpointAsync<T>(
        IReadOnlyCollection<string> endpointIds,
        Func<string, ICosmosContainerAdapter, Task<T>> query,
        Func<string, T> whenMissing)
    {
        using var gate = new SemaphoreSlim(FailedSearchParallelism);
        var tasks = endpointIds
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .Select(async endpointId =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var container = await _getEndpointContainer(endpointId).ConfigureAwait(false);
                    return await query(endpointId, container).ConfigureAwait(false);
                }
                catch (EndpointNotFoundException)
                {
                    return whenMissing(endpointId);
                }
                finally
                {
                    gate.Release();
                }
            });
        return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
    }

    // Shared by every event search so the filters cannot drift apart. The caller applies the
    // status predicate, which differs per search, and WithinDateBounds to the rows read.
    internal static IQueryable<EventDbo> ApplyEventFilter(IQueryable<EventDbo> query, EventFilter filter)
    {
        // Completed and Skipped rows carry deleted=true by design (see CreateCompletedDbo) so
        // endpoint active-state counts ignore them while they remain searchable for 30 days.
        // A deleted row in any other status was archived or removed and must be excluded.
        query = query.Where(x =>
            x.Status == CompletedStatus
            || x.Status == SkippedStatus
            || !x.Deleted.HasValue
            || !x.Deleted.Value);

        // Datetimes, widened to whole seconds: Cosmos compares them as strings (see CosmosDateBounds).
        if (filter.UpdatedAtFrom != null)
        {
            var updatedFrom = CosmosDateBounds.WidenFrom(filter.UpdatedAtFrom.Value);
            query = query
                .Where(x => x.Event.UpdatedAt >= updatedFrom);
        }

        if (filter.UpdatedAtTo != null)
        {
            var updatedTo = CosmosDateBounds.WidenTo(filter.UpdatedAtTo.Value);
            query = query
                .Where(x => x.Event.UpdatedAt <= updatedTo);
        }

        if (filter.EnqueuedAtFrom != null)
        {
            var enqueuedFrom = CosmosDateBounds.WidenFrom(filter.EnqueuedAtFrom.Value);
            query = query
                .Where(x => x.Event.EnqueuedTimeUtc >= enqueuedFrom);
        }

        if (filter.EnqueuedAtTo != null)
        {
            var enqueuedTo = CosmosDateBounds.WidenTo(filter.EnqueuedAtTo.Value);
            query = query
                .Where(x => x.Event.EnqueuedTimeUtc <= enqueuedTo);
        }

        // Strings
        if (filter.EventTypeId != null && filter.EventTypeId.Count != 0)
            query = query
                .Where(x => filter.EventTypeId.Contains(x.EventType!));


        // ID-like fields use case-insensitive PREFIX matching. The Cosmos LINQ
        // provider translates StartsWith with OrdinalIgnoreCase (and only that
        // comparison) to index-served STARTSWITH(x, y, true); Contains would be
        // a full-scan CONTAINS. Free-text To/From/Payload keep Contains.
        // The endpoint id is the exception: an exact match (STRINGEQUALS(x, y, true)), so the
        // failed search across "Billing" and "BillingV2" filtered to "Billing" skips "BillingV2".
        if (filter.EndPointId != null)
            query = query
                .Where(x => x.Event.EndpointId.Equals(filter.EndPointId, StringComparison.OrdinalIgnoreCase));

        if (filter.EventId != null)
            query = query
                .Where(x => x.Id.StartsWith(filter.EventId, StringComparison.OrdinalIgnoreCase));

        if (filter.SessionId != null)
            query = query
                .Where(x => x.SessionId.StartsWith(filter.SessionId, StringComparison.OrdinalIgnoreCase));

        if (filter.LastMessageId != null)
            query = query
                .Where(x => x.Event.LastMessageId!.StartsWith(filter.LastMessageId, StringComparison.OrdinalIgnoreCase));

        if (filter.To != null)
            query = query
                .Where(x => x.Event.To!.Contains(filter.To));

        if (filter.From != null)
            query = query
                .Where(x => x.Event.From!.Contains(filter.From));

        // MessageType is persisted as a string (StringEnumConverter) and no enum
        // name is a substring of another, so Contains(ToString()) is equality here —
        // use plain equality (as SearchMessages does) so the range index can serve
        // it instead of a full-scan CONTAINS over a computed ToString().
        if (filter.MessageType != null)
            query = query
                .Where(x => x.Event.MessageType == filter.MessageType);

        if (filter.Payload != null)
            query = query
                .Where(x => x.Event.MessageContent.EventContent!.EventJson!.Contains(filter.Payload));

        // Case-insensitive CONTAINS(x, y, true); unindexed, so callers narrow by status first.
        if (filter.ErrorText != null)
            query = query
                .Where(x => x.Event.MessageContent.ErrorContent!.ErrorText!.Contains(filter.ErrorText, StringComparison.OrdinalIgnoreCase));

        return query;
    }

    // The exact date bounds that ApplyEventFilter queries widened.
    private static bool WithinDateBounds(EventFilter filter, UnresolvedEvent e) =>
        (filter.UpdatedAtFrom == null || e.UpdatedAt >= filter.UpdatedAtFrom) &&
        (filter.UpdatedAtTo == null || e.UpdatedAt <= filter.UpdatedAtTo) &&
        (filter.EnqueuedAtFrom == null || e.EnqueuedTimeUtc >= filter.EnqueuedAtFrom) &&
        (filter.EnqueuedAtTo == null || e.EnqueuedTimeUtc <= filter.EnqueuedAtTo);

    // Server-side projection: every UnresolvedEvent property EXCEPT the heavy
    // EventJson payload (search results never surface it; the detail view
    // fetches it on demand via GetLatestEventRequestMessage). ErrorContent is
    // projected whole (the error-grouped search view reads ErrorText).
    // Drift guard: MessageTrackingStoreConformanceTests reflects over
    // UnresolvedEvent's properties and fails when a new property is missing
    // from search results — extend this member-init when adding properties.
    private static IQueryable<EventDbo> ProjectForSearch(IQueryable<EventDbo> query) =>
        query.Select(x => new EventDbo
        {
            Id = x.Id,
            Status = x.Status,
            EventType = x.EventType,
            SessionId = x.SessionId,
            Deleted = x.Deleted,
            Event = new UnresolvedEvent
            {
                UpdatedAt = x.Event.UpdatedAt,
                EnqueuedTimeUtc = x.Event.EnqueuedTimeUtc,
                EventId = x.Event.EventId,
                SessionId = x.Event.SessionId,
                CorrelationId = x.Event.CorrelationId,
                ResolutionStatus = x.Event.ResolutionStatus,
                EndpointRole = x.Event.EndpointRole,
                EndpointId = x.Event.EndpointId,
                RetryCount = x.Event.RetryCount,
                RetryLimit = x.Event.RetryLimit,
                MessageType = x.Event.MessageType,
                DeadLetterReason = x.Event.DeadLetterReason,
                DeadLetterErrorDescription = x.Event.DeadLetterErrorDescription,
                LastMessageId = x.Event.LastMessageId,
                OriginatingMessageId = x.Event.OriginatingMessageId,
                ParentMessageId = x.Event.ParentMessageId,
                Reason = x.Event.Reason,
                OriginatingFrom = x.Event.OriginatingFrom,
                EventTypeId = x.Event.EventTypeId,
                To = x.Event.To,
                From = x.Event.From,
                MessageContent = new MessageContent
                {
                    // EventJson deliberately omitted — the sole purpose of
                    // this projection.
                    EventContent = new EventContent
                    {
                        EventTypeId = x.Event.MessageContent.EventContent!.EventTypeId,
                    },
                    ErrorContent = x.Event.MessageContent.ErrorContent,
                },
                QueueTimeMs = x.Event.QueueTimeMs,
                ProcessingTimeMs = x.Event.ProcessingTimeMs,
                PendingSubStatus = x.Event.PendingSubStatus,
                HandoffReason = x.Event.HandoffReason,
                ExternalJobId = x.Event.ExternalJobId,
                ExpectedBy = x.Event.ExpectedBy,
                CloudEventId = x.Event.CloudEventId,
                CloudEventSource = x.Event.CloudEventSource,
                CloudEventType = x.Event.CloudEventType,
                CloudEventSubject = x.Event.CloudEventSubject,
            },
        });

    // What GetFailedEventErrors promises, plus what reading a page needs: the id for the merge, the
    // status (the authority over Event.ResolutionStatus) and the enqueued time for the date bounds.
    private static IQueryable<EventDbo> ProjectForErrors(IQueryable<EventDbo> query) =>
        query.Select(x => new EventDbo
        {
            Id = x.Id,
            Status = x.Status,
            Event = new UnresolvedEvent
            {
                UpdatedAt = x.Event.UpdatedAt,
                EnqueuedTimeUtc = x.Event.EnqueuedTimeUtc,
                EventId = x.Event.EventId,
                SessionId = x.Event.SessionId,
                EndpointId = x.Event.EndpointId,
                EventTypeId = x.Event.EventTypeId,
                LastMessageId = x.Event.LastMessageId,
                Reason = x.Event.Reason,
                DeadLetterReason = x.Event.DeadLetterReason,
                DeadLetterErrorDescription = x.Event.DeadLetterErrorDescription,
                MessageContent = new MessageContent
                {
                    ErrorContent = new ErrorContent { ErrorText = x.Event.MessageContent.ErrorContent!.ErrorText },
                },
            },
        });

    // Search results never surface the full request payload — the detail view fetches it on
    // demand via GetLatestEventRequestMessage — so drop the heavy EventJson blob, which
    // otherwise dominates the response on a 100-row page. ErrorContent and all metadata are
    // kept (the error-grouped search view reads ErrorText).
    private static UnresolvedEvent ToSearchResult(EventDbo dbo)
    {
        var ev = HydrateResolutionStatus(dbo);
        if (ev?.MessageContent?.EventContent != null)
        {
            ev.MessageContent.EventContent.EventJson = null;
        }

        return ev!;
    }

    public async Task<BlockedMessageEventPage> GetBlockedEventsOnSession(string endpointId,
        string sessionId, int skip, int take)
    {
        var safeSkip = skip < 0 ? 0 : skip;
        var safeTake = PaginationLimits.Resolve(take);

        var container = await _getEndpointContainer(endpointId);

        // Only four fields feed BlockedMessageEvent — project them server-side
        // instead of reading whole EventDbo documents (large EventJson payloads).
        // The page query and the total count are independent — drain them
        // concurrently so the blocked-events dialog costs one round-trip's latency.
        async Task<List<BlockedMessageEvent>> DrainPageAsync()
        {
            var pageQuery = new QueryDefinition(
                "SELECT c.status, c.event.EventId AS eventId, c.event.OriginatingMessageId AS originatingMessageId, c.event.LastMessageId AS lastMessageId FROM c WHERE c.sessionId = @sessionId AND c.status IN (@pendingStatus, @deferredStatus) AND (NOT IS_DEFINED(c.deleted) or c.deleted != true) ORDER BY c.event.UpdatedAt DESC OFFSET @skip LIMIT @take")
                .WithParameter("@sessionId", sessionId)
                .WithParameter("@pendingStatus", PendingStatus)
                .WithParameter("@deferredStatus", DeferredStatus)
                .WithParameter("@skip", safeSkip)
                .WithParameter("@take", safeTake);
            var pageIterator = container.GetItemQueryIterator<BlockedEventProjection>(pageQuery);
            var items = new List<BlockedMessageEvent>();
            while (pageIterator.HasMoreResults)
            {
                var page = await pageIterator.ReadNextAsync();
                foreach (var queryResult in page)
                {
                    items.Add(ToBlockedMessageEvent(queryResult));
                }
            }

            return items;
        }

        async Task<int> DrainCountAsync()
        {
            var countQuery = new QueryDefinition(
                "SELECT VALUE COUNT(1) FROM c WHERE c.sessionId = @sessionId AND c.status IN (@pendingStatus, @deferredStatus) AND (NOT IS_DEFINED(c.deleted) or c.deleted != true)")
                .WithParameter("@sessionId", sessionId)
                .WithParameter("@pendingStatus", PendingStatus)
                .WithParameter("@deferredStatus", DeferredStatus);
            var countIterator = container.GetItemQueryIterator<int>(countQuery);
            var total = 0;
            while (countIterator.HasMoreResults)
            {
                var countResponse = await countIterator.ReadNextAsync();
                foreach (var c in countResponse) total += c;
            }

            return total;
        }

        var itemsTask = DrainPageAsync();
        var totalTask = DrainCountAsync();
        await Task.WhenAll(itemsTask, totalTask);

        return new BlockedMessageEventPage
        {
            Items = await itemsTask,
            Total = await totalTask,
        };
    }

    public async Task<IEnumerable<UnresolvedEvent>?> GetPendingEventsOnSession(string endpointId)
    {
        var container = await _getEndpointContainer(endpointId);
        var blockedMessageEvents = new List<UnresolvedEvent>();
        try
        {
            // Bound page size so a session with many pending events streams in
            // pages rather than one oversized response. (Full caller-driven
            // pagination would need an INimBusMessageStore signature change across
            // all providers — tracked separately.)
            FeedIterator<EventDbo> queryResult = container
                .GetItemLinqQueryable<EventDbo>(true, null, new QueryRequestOptions { MaxItemCount = 200 })
                .Where(e => e.Status.Equals(PendingStatus, StringComparison.OrdinalIgnoreCase))
                .Where(e => !e.Deleted.HasValue || !e.Deleted.Value)
                .OrderByDescending(e => e.Event.UpdatedAt).ToFeedIterator();
            queryResult = CosmosExceptionTranslation.Wrap(queryResult, _logger);
            while (queryResult.HasMoreResults)
            {
                var eventDbo = await queryResult.ReadNextAsync();
                foreach (var pendingEvent in eventDbo)
                {
                    blockedMessageEvents.Add(HydrateResolutionStatus(pendingEvent));
                }
            }
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            LogCosmosPendingEvents(_logger, endpointId);
            return null;
        }
        catch (Exception e)
        {
            LogCosmosPendingEventsError(_logger, e, endpointId);
            throw;
        }

        return blockedMessageEvents;
    }

    public async Task<IEnumerable<BlockedMessageEvent>> GetInvalidEventsOnSession(string endpointId)
    {
        var container = await _getEndpointContainer(endpointId);
        // Parameterized for query-plan caching; projected because only four fields
        // feed BlockedMessageEvent (full documents carry the EventJson payload).
        var queryDefinition = new QueryDefinition(
            "SELECT c.status, c.event.EventId AS eventId, c.event.OriginatingMessageId AS originatingMessageId, c.event.LastMessageId AS lastMessageId FROM c WHERE c.event.EndpointRole = @publisherRole AND (NOT IS_DEFINED(c.deleted) or c.deleted != true)")
            .WithParameter("@publisherRole", PublisherRole);
        var result = container.GetItemQueryIterator<BlockedEventProjection>(queryDefinition);
        var invalidMessageEvents = new List<BlockedMessageEvent>();

        while (result.HasMoreResults)
        {
            var page = await result.ReadNextAsync();
            foreach (var queryResult in page)
            {
                invalidMessageEvents.Add(ToBlockedMessageEvent(queryResult));
            }
        }

        return invalidMessageEvents;
    }

    public async Task<string> GetEndpointErrorList(string endpointId)
    {
        var container = await _getEndpointContainer(endpointId);
        // Only the id is used by the caller — project it server-side instead of
        // reading whole EventDbo documents (large EventJson / stack traces), which
        // cut RU and payload by 10-50x. Accumulate then join once (no O(n^2) concat).
        var queryDefinition = new QueryDefinition(
            "SELECT c.id FROM c WHERE c.status IN (@failedStatus, @deferredStatus) AND (NOT IS_DEFINED(c.deleted) or c.deleted != true)")
            .WithParameter("@failedStatus", EndpointErrorListFormat.FailedStatus)
            .WithParameter("@deferredStatus", EndpointErrorListFormat.DeferredStatus);

        var result = container.GetItemQueryIterator<IdProjection>(queryDefinition);
        var ids = new List<string>();
        while (result.HasMoreResults)
        {
            var message = await result.ReadNextAsync();
            foreach (var queryResult in message)
            {
                ids.Add(queryResult.Id);
            }
        }

        return EndpointErrorListFormat.Format(ids);
    }

    /// <summary>
    /// Projection for <see cref="SearchMessages"/>: every <see cref="MessageEntity"/>
    /// property EXCEPT the heavy <c>EventContent.EventJson</c> payload (the list
    /// and palette views never read it; detail views fetch it on demand via
    /// <see cref="GetMessage"/> / <see cref="GetLatestEventRequestMessage"/>).
    /// <c>ErrorContent</c> is projected whole. <c>From</c>/<c>To</c> need bracket
    /// notation (reserved keywords). Drift guard: a unit test reflects over
    /// <see cref="MessageEntity"/>'s properties and fails when a new property is
    /// missing from this string — extend it when adding properties.
    /// </summary>
    internal const string MessageSearchProjection =
        "SELECT c.id, c.eventId, c.endpointId, " +
        "{" +
        "\"EventId\": c.message.EventId, " +
        "\"MessageId\": c.message.MessageId, " +
        "\"EventTypeId\": c.message.EventTypeId, " +
        "\"OriginatingMessageId\": c.message.OriginatingMessageId, " +
        "\"ParentMessageId\": c.message.ParentMessageId, " +
        "\"From\": c.message[\"From\"], " +
        "\"To\": c.message[\"To\"], " +
        "\"OriginatingFrom\": c.message.OriginatingFrom, " +
        "\"SessionId\": c.message.SessionId, " +
        "\"CorrelationId\": c.message.CorrelationId, " +
        "\"EnqueuedTimeUtc\": c.message.EnqueuedTimeUtc, " +
        "\"MessageContent\": {" +
        "\"EventContent\": {\"EventTypeId\": c.message.MessageContent.EventContent.EventTypeId}, " +
        "\"ErrorContent\": c.message.MessageContent.ErrorContent" +
        "}, " +
        "\"MessageType\": c.message.MessageType, " +
        "\"EndpointRole\": c.message.EndpointRole, " +
        "\"EndpointId\": c.message.EndpointId, " +
        "\"RetryCount\": c.message.RetryCount, " +
        "\"RetryLimit\": c.message.RetryLimit, " +
        "\"DeadLetterReason\": c.message.DeadLetterReason, " +
        "\"DeadLetterErrorDescription\": c.message.DeadLetterErrorDescription, " +
        "\"OriginalSessionId\": c.message.OriginalSessionId, " +
        "\"DeferralSequence\": c.message.DeferralSequence, " +
        "\"QueueTimeMs\": c.message.QueueTimeMs, " +
        "\"ProcessingTimeMs\": c.message.ProcessingTimeMs, " +
        "\"PendingSubStatus\": c.message.PendingSubStatus, " +
        "\"HandoffReason\": c.message.HandoffReason, " +
        "\"ExternalJobId\": c.message.ExternalJobId, " +
        "\"ExpectedBy\": c.message.ExpectedBy, " +
        "\"CloudEventId\": c.message.CloudEventId, " +
        "\"CloudEventSource\": c.message.CloudEventSource, " +
        "\"CloudEventType\": c.message.CloudEventType, " +
        "\"CloudEventSubject\": c.message.CloudEventSubject" +
        "} AS message FROM c";

    public async Task<MessageSearchResult> SearchMessages(MessageFilter filter, string? continuationToken, int maxItemCount)
    {
        var container = await _getMessagesContainer();
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object>();
        var paramIndex = 0;

        string NextParam() => $"@p{paramIndex++}";

        // ID-like fields use case-insensitive PREFIX matching: STARTSWITH with
        // ignoreCase can be served from the range index, whereas CONTAINS (and
        // any LOWER() wrapper) forces a full scan of the container. Free-text
        // fields (From/To below) keep CONTAINS.
        if (!string.IsNullOrEmpty(filter.EndpointId))
        {
            var p = NextParam();
            conditions.Add($"STARTSWITH(c.endpointId, {p}, true)");
            parameters[p] = filter.EndpointId;
        }

        if (!string.IsNullOrEmpty(filter.EventId))
        {
            var p = NextParam();
            conditions.Add($"STARTSWITH(c.eventId, {p}, true)");
            parameters[p] = filter.EventId;
        }

        if (!string.IsNullOrEmpty(filter.MessageId))
        {
            var p = NextParam();
            conditions.Add($"STARTSWITH(c.id, {p}, true)");
            parameters[p] = filter.MessageId;
        }

        if (!string.IsNullOrEmpty(filter.SessionId))
        {
            var p = NextParam();
            conditions.Add($"STARTSWITH(c.message.SessionId, {p}, true)");
            parameters[p] = filter.SessionId;
        }

        if (filter.EventTypeId != null && filter.EventTypeId.Count != 0)
        {
            var p = NextParam();
            conditions.Add($"ARRAY_CONTAINS({p}, c.message.EventTypeId)");
            parameters[p] = filter.EventTypeId;
        }

        if (!string.IsNullOrEmpty(filter.From))
        {
            var p = NextParam();
            // "From" is a reserved keyword in Cosmos DB SQL — must use bracket notation
            conditions.Add($"CONTAINS(c.message[\"From\"], {p}, true)");
            parameters[p] = filter.From;
        }

        if (!string.IsNullOrEmpty(filter.To))
        {
            var p = NextParam();
            conditions.Add($"CONTAINS(c.message[\"To\"], {p}, true)");
            parameters[p] = filter.To;
        }

        if (filter.MessageType != null)
        {
            var p = NextParam();
            conditions.Add($"c.message.MessageType = {p}");
            parameters[p] = filter.MessageType.ToString()!;
        }

        // Widened to whole seconds: Cosmos compares datetimes as strings (see CosmosDateBounds).
        if (filter.EnqueuedAtFrom != null)
        {
            var p = NextParam();
            conditions.Add($"c.message.EnqueuedTimeUtc >= {p}");
            parameters[p] = CosmosDateBounds.WidenFrom(filter.EnqueuedAtFrom.Value);
        }

        if (filter.EnqueuedAtTo != null)
        {
            var p = NextParam();
            conditions.Add($"c.message.EnqueuedTimeUtc <= {p}");
            parameters[p] = CosmosDateBounds.WidenTo(filter.EnqueuedAtTo.Value);
        }

        var sql = MessageSearchProjection;
        if (conditions.Count != 0)
            sql += " WHERE " + string.Join(" AND ", conditions);
        sql += " ORDER BY c.message.EnqueuedTimeUtc DESC";

        var queryDef = new QueryDefinition(sql);
        foreach (var kvp in parameters)
            queryDef = queryDef.WithParameter(kvp.Key, kvp.Value);

        var requestOptions = new QueryRequestOptions { MaxItemCount = PaginationLimits.Resolve(maxItemCount) };
        var result = container.GetItemQueryIterator<MessageDocument>(
            queryDef,
            string.IsNullOrEmpty(continuationToken) ? null : continuationToken,
            requestOptions);

        var messages = new List<MessageEntity>();
        string? token = null;

        // One page per call, applying the exact date bounds; a page holding only rows just
        // outside them would come back empty, so read on past it.
        while (result.HasMoreResults)
        {
            var feed = await result.ReadNextAsync();
            token = feed.ContinuationToken;
            foreach (var doc in feed)
            {
                if ((filter.EnqueuedAtFrom != null && doc.Message.EnqueuedTimeUtc < filter.EnqueuedAtFrom) ||
                    (filter.EnqueuedAtTo != null && doc.Message.EnqueuedTimeUtc > filter.EnqueuedAtTo))
                    continue;

                messages.Add(doc.Message);
            }

            if (messages.Count > 0 || feed.Count == 0)
                break;
        }

        return new MessageSearchResult { Messages = messages, ContinuationToken = token };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "COSMOS PENDING-EVENTS: Endpoint container not found for '{EndpointId}'")]
    private static partial void LogCosmosPendingEvents(ILogger logger, string endpointId);

    [LoggerMessage(Level = LogLevel.Error, Message = "COSMOS PENDING-EVENTS-ERROR: Failed to get pending events for endpoint '{EndpointId}'")]
    private static partial void LogCosmosPendingEventsError(ILogger logger, Exception exception, string endpointId);
}
