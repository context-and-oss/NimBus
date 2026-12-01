using System.Net;
using Microsoft.Azure.Cosmos;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore;

internal sealed partial class CosmosDbMessageTrackingStore
{
    public async Task SetEventReport(string endpointId, string eventId, bool isReported, string? reportedBy, string? ticketId)
    {
        if (string.IsNullOrEmpty(endpointId)) throw new ArgumentNullException(nameof(endpointId));
        if (string.IsNullOrEmpty(eventId)) throw new ArgumentNullException(nameof(eventId));

        var report = new EventReport
        {
            Id = $"{endpointId}_{eventId}",
            EndpointId = endpointId,
            EventId = eventId,
            IsReported = isReported,
            ReportedBy = reportedBy,
            ReportedAtUtc = DateTime.UtcNow,
            // Only retain a ticket reference while the event is reported; clearing
            // the marker drops the ticket too.
            TicketId = isReported ? ticketId : null,
        };

        var container = await _getEventReportsContainer();
        await container.UpsertItemAsync(report, new PartitionKey(report.EndpointId));
    }

    /// <summary>Attempts before a conditional mark that keeps losing races gives up.</summary>
    private const int MarkAttempts = 5;

    public async Task<EventReportMarkResult> MarkEventReportedIfUnmarked(string endpointId, string eventId, string? reportedBy, string? ticketId)
    {
        if (string.IsNullOrEmpty(endpointId)) throw new ArgumentNullException(nameof(endpointId));
        if (string.IsNullOrEmpty(eventId)) throw new ArgumentNullException(nameof(eventId));

        var id = $"{endpointId}_{eventId}";
        var partitionKey = new PartitionKey(endpointId);
        var container = await _getEventReportsContainer();
        for (var attempt = 0; attempt < MarkAttempts; attempt++)
        {
            ItemResponse<EventReport>? current;
            try
            {
                current = await container.ReadItemAsync<EventReport>(id, partitionKey);
            }
            catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                current = null;
            }

            if (current?.Resource is { IsReported: true } stored)
            {
                var outcome = string.Equals(stored.TicketId, ticketId, StringComparison.Ordinal)
                    ? EventReportMarkOutcome.AlreadyMarked
                    : EventReportMarkOutcome.MarkedUnderOtherTicket;
                return new EventReportMarkResult(outcome, stored.TicketId);
            }

            var marked = new EventReport
            {
                Id = id,
                EndpointId = endpointId,
                EventId = eventId,
                IsReported = true,
                ReportedBy = reportedBy,
                ReportedAtUtc = DateTime.UtcNow,
                TicketId = ticketId,
            };

            try
            {
                // Create fails with 409 when another writer created the marker first; replace
                // fails with 412 when the cleared marker changed since it was read.
                if (current is null)
                    await container.CreateItemAsync(marked, partitionKey);
                else
                    await container.ReplaceItemAsync(marked, id, partitionKey, new ItemRequestOptions { IfMatchEtag = current.ETag });
                return new EventReportMarkResult(EventReportMarkOutcome.Marked, ticketId);
            }
            catch (CosmosException e) when (e.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            {
                // Lost a race: read the marker again and decide on what is there now.
            }
        }

        throw new InvalidOperationException(
            $"The reported marker of event '{eventId}' on endpoint '{endpointId}' kept changing; it was not marked after {MarkAttempts} attempts.");
    }

    public async Task<IReadOnlyList<EventReport>> FindEventReports(string endpointId, string? ticketId, int limit)
    {
        if (string.IsNullOrEmpty(endpointId) || limit <= 0)
            return [];

        var results = await ReadReportedAsync(endpointId, ticketId);
        return results
            .OrderByDescending(r => r.ReportedAtUtc)
            .ThenBy(r => r.EventId, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    public async Task<EventReportPage> FindEventReportsPage(string endpointId, string? ticketId, int limit, string? continuationToken)
    {
        // Refuse a malformed token before reading anything.
        EventReportPaging.Decode(continuationToken);
        if (string.IsNullOrEmpty(endpointId) || limit <= 0)
            return new EventReportPage();

        // The keyset is applied in memory, as the order is: Cosmos compares DateTime strings
        // lexically, and the read covers one partition either way.
        return EventReportPaging.Page(await ReadReportedAsync(endpointId, ticketId), limit, continuationToken);
    }

    private async Task<List<EventReport>> ReadReportedAsync(string endpointId, string? ticketId)
    {
        // Single partition (EndpointId). Ordered in memory: a partition holds one endpoint's
        // markers, and ORDER BY would need a composite index the emulator ignores.
        var text = $"SELECT * FROM c WHERE c.{nameof(EventReport.EndpointId)} = @endpointId AND c.{nameof(EventReport.IsReported)} = true";
        var query = new QueryDefinition(ticketId is null ? text : text + $" AND c.{nameof(EventReport.TicketId)} = @ticketId")
            .WithParameter("@endpointId", endpointId);
        if (ticketId is not null)
            query = query.WithParameter("@ticketId", ticketId);

        var container = await _getEventReportsContainer();
        var results = new List<EventReport>();
        var iterator = container.GetItemQueryIterator<EventReport>(query, null, new QueryRequestOptions { PartitionKey = new PartitionKey(endpointId) });
        while (iterator.HasMoreResults)
        {
            foreach (var report in await iterator.ReadNextAsync())
            {
                if (report.ReportedAtUtc is { Kind: DateTimeKind.Unspecified } at)
                    report.ReportedAtUtc = DateTime.SpecifyKind(at, DateTimeKind.Utc);
                results.Add(report);
            }
        }

        return results;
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

        // Single-partition batched read (EndpointId is the partition key).
        var query = new QueryDefinition(
                $"SELECT * FROM c WHERE c.{nameof(EventReport.EndpointId)} = @endpointId " +
                $"AND ARRAY_CONTAINS(@eventIds, c.{nameof(EventReport.EventId)})")
            .WithParameter("@endpointId", endpointId)
            .WithParameter("@eventIds", ids);

        var container = await _getEventReportsContainer();
        var iterator = container.GetItemQueryIterator<EventReport>(query);
        while (iterator.HasMoreResults)
        {
            foreach (var report in await iterator.ReadNextAsync())
            {
                if (!string.IsNullOrEmpty(report.EventId))
                    result[report.EventId] = report;
            }
        }

        return result;
    }
}
