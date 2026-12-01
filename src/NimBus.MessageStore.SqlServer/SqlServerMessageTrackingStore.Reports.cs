using System.Data;
using Dapper;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.SqlServer;

internal sealed partial class SqlServerMessageTrackingStore
{
    public async Task SetEventReport(string endpointId, string eventId, bool isReported, string? reportedBy, string? ticketId)
    {
        if (string.IsNullOrEmpty(endpointId)) throw new ArgumentNullException(nameof(endpointId));
        if (string.IsNullOrEmpty(eventId)) throw new ArgumentNullException(nameof(eventId));

        // HOLDLOCK (serializable range lock) closes the classic MERGE upsert
        // race: without it two concurrent first writes for the same key can both
        // miss the MATCHED branch and collide on the primary key.
        var sql = $@"
MERGE {T("EventReports")} WITH (HOLDLOCK) AS target
USING (SELECT @EndpointId AS EndpointId, @EventId AS EventId) AS src
ON target.EndpointId = src.EndpointId AND target.EventId = src.EventId
WHEN MATCHED THEN
    UPDATE SET IsReported = @IsReported, ReportedBy = @ReportedBy, ReportedAtUtc = @ReportedAtUtc, TicketId = @TicketId
WHEN NOT MATCHED THEN
    INSERT (EndpointId, EventId, IsReported, ReportedBy, ReportedAtUtc, TicketId)
    VALUES (@EndpointId, @EventId, @IsReported, @ReportedBy, @ReportedAtUtc, @TicketId);";

        await using var conn = await OpenAsync();
        await conn.ExecuteAsync(sql, new
        {
            EndpointId = endpointId,
            EventId = eventId,
            IsReported = isReported,
            ReportedBy = reportedBy,
            ReportedAtUtc = DateTime.UtcNow,
            // Clearing the marker drops the ticket reference too.
            TicketId = isReported ? ticketId : null,
        }, commandTimeout: _context.CommandTimeout);
    }

    public async Task<EventReportMarkResult> MarkEventReportedIfUnmarked(string endpointId, string eventId, string? reportedBy, string? ticketId)
    {
        if (string.IsNullOrEmpty(endpointId)) throw new ArgumentNullException(nameof(endpointId));
        if (string.IsNullOrEmpty(eventId)) throw new ArgumentNullException(nameof(eventId));

        // One MERGE under HOLDLOCK writes only an absent or cleared marker, so of concurrent
        // callers exactly one marks. The row read after it says what the marker carries now.
        var sql = $@"
DECLARE @Written INT;
MERGE {T("EventReports")} WITH (HOLDLOCK) AS target
USING (SELECT @EndpointId AS EndpointId, @EventId AS EventId) AS src
ON target.EndpointId = src.EndpointId AND target.EventId = src.EventId
WHEN MATCHED AND target.IsReported = 0 THEN
    UPDATE SET IsReported = 1, ReportedBy = @ReportedBy, ReportedAtUtc = @ReportedAtUtc, TicketId = @TicketId
WHEN NOT MATCHED THEN
    INSERT (EndpointId, EventId, IsReported, ReportedBy, ReportedAtUtc, TicketId)
    VALUES (@EndpointId, @EventId, 1, @ReportedBy, @ReportedAtUtc, @TicketId);
SET @Written = @@ROWCOUNT;
SELECT @Written AS Written, TicketId
FROM {T("EventReports")}
WHERE EndpointId = @EndpointId AND EventId = @EventId;";

        await using var conn = await OpenAsync();
        var rows = await conn.QueryAsync<MarkRow>(sql, new
        {
            EndpointId = endpointId,
            EventId = eventId,
            ReportedBy = reportedBy,
            ReportedAtUtc = DateTime.UtcNow,
            TicketId = ticketId,
        }, commandTimeout: _context.CommandTimeout);
        var row = rows.Single();

        if (row.Written == 1)
            return new EventReportMarkResult(EventReportMarkOutcome.Marked, ticketId);
        return new EventReportMarkResult(
            string.Equals(row.TicketId, ticketId, StringComparison.Ordinal)
                ? EventReportMarkOutcome.AlreadyMarked
                : EventReportMarkOutcome.MarkedUnderOtherTicket,
            row.TicketId);
    }

    private sealed class MarkRow
    {
        public int Written { get; set; }

        public string? TicketId { get; set; }
    }

    public async Task<IReadOnlyList<EventReport>> FindEventReports(string endpointId, string? ticketId, int limit)
    {
        if (string.IsNullOrEmpty(endpointId) || limit <= 0)
            return [];

        var sql = $@"
SELECT TOP (@Limit) EndpointId, EventId, IsReported, ReportedBy, ReportedAtUtc, TicketId
FROM {T("EventReports")}
WHERE EndpointId = @EndpointId AND IsReported = 1 AND (@TicketId IS NULL OR TicketId = @TicketId)
ORDER BY ReportedAtUtc DESC, {OrdinalEventId}";

        await using var conn = await OpenAsync();
        var rows = await conn.QueryAsync<EventReport>(sql,
            new { EndpointId = endpointId, TicketId = ticketId, Limit = limit },
            commandTimeout: _context.CommandTimeout);
        return rows.Select(AsUtc).ToList();
    }

    public async Task<EventReportPage> FindEventReportsPage(string endpointId, string? ticketId, int limit, string? continuationToken)
    {
        // Refuse a malformed token before reading anything.
        var after = EventReportPaging.Decode(continuationToken);
        if (string.IsNullOrEmpty(endpointId) || limit <= 0)
            return new EventReportPage();

        // The keyset of EventReportPaging: newest first, a missing time as DateTime.MinValue, ties
        // by event id compared ordinally. One row more than the page says whether another follows.
        var parameters = new DynamicParameters();
        parameters.Add("EndpointId", endpointId);
        parameters.Add("TicketId", ticketId);
        parameters.Add("Take", limit + 1);
        parameters.Add("Min", DateTime.MinValue, DbType.DateTime2);
        var keyset = string.Empty;
        if (after is { } position)
        {
            keyset = $" AND (COALESCE(ReportedAtUtc, @Min) < @AfterAt OR (COALESCE(ReportedAtUtc, @Min) = @AfterAt AND {OrdinalEventId} > @AfterEventId))";
            // Bind as DateTime2: Dapper's default DbType.DateTime rounds to 1/300 s.
            parameters.Add("AfterAt", new DateTime(position.Ticks, DateTimeKind.Unspecified), DbType.DateTime2);
            parameters.Add("AfterEventId", position.EventId);
        }

        var sql = $@"
SELECT TOP (@Take) EndpointId, EventId, IsReported, ReportedBy, ReportedAtUtc, TicketId
FROM {T("EventReports")}
WHERE EndpointId = @EndpointId AND IsReported = 1 AND (@TicketId IS NULL OR TicketId = @TicketId){keyset}
ORDER BY COALESCE(ReportedAtUtc, @Min) DESC, {OrdinalEventId}";

        await using var conn = await OpenAsync();
        var rows = await conn.QueryAsync<EventReport>(sql, parameters, commandTimeout: _context.CommandTimeout);
        return EventReportPaging.Trim(rows.Select(AsUtc).ToList(), limit);
    }

    /// <summary>The event id under a binary collation, so ties sort as the other providers' ordinal order.</summary>
    private const string OrdinalEventId = "EventId COLLATE Latin1_General_BIN2";

    private static EventReport AsUtc(EventReport report)
    {
        // datetime2 reads back as DateTimeKind.Unspecified; the column holds UTC.
        if (report.ReportedAtUtc is { } at) report.ReportedAtUtc = DateTime.SpecifyKind(at, DateTimeKind.Utc);
        return report;
    }

    public async Task<IReadOnlyDictionary<string, EventReport>> GetEventReports(string endpointId, IReadOnlyCollection<string> eventIds)
    {
        var ids = (eventIds ?? Array.Empty<string>())
            .Where(e => !string.IsNullOrEmpty(e))
            .Distinct()
            .ToList();

        var result = new Dictionary<string, EventReport>();
        if (string.IsNullOrEmpty(endpointId) || ids.Count == 0)
            return result;

        var sql = $@"
SELECT EndpointId, EventId, IsReported, ReportedBy, ReportedAtUtc, TicketId
FROM {T("EventReports")}
WHERE EndpointId = @EndpointId AND EventId IN @EventIds";

        await using var conn = await OpenAsync();
        var rows = await conn.QueryAsync<EventReport>(sql,
            new { EndpointId = endpointId, EventIds = ids },
            commandTimeout: _context.CommandTimeout);
        foreach (var r in rows)
        {
            if (!string.IsNullOrEmpty(r.EventId))
                result[r.EventId] = r;
        }

        return result;
    }
}
