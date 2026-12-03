#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Cosmos.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.MessageStore.CosmosDb.Tests;

/// <summary>
/// Pins the Cosmos DB <c>ApplyEventFilter</c> deleted-row predicate (P7b): archived non-terminal
/// rows (<c>deleted = true</c>) are excluded, while <c>Completed</c> and <c>Skipped</c> rows
/// (which carry <c>deleted = true</c> by design) remain visible and the LINQ expression translates
/// cleanly to Cosmos SQL.
/// </summary>
[TestClass]
public sealed class EventFilterQueryTests
{
    private const string EmulatorKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    [TestMethod]
    public void ApplyEventFilter_excludes_archived_failed_rows_and_keeps_completed_and_skipped()
    {
        var rows = new[]
        {
            Row("active-failed-null", "Failed", deleted: null),
            Row("active-failed-false", "Failed", deleted: false),
            Row("archived-failed", "Failed", deleted: true),
            Row("removed-pending", "Pending", deleted: true),
            Row("completed", "Completed", deleted: true),
            Row("skipped", "Skipped", deleted: true),
        };

        var result = CosmosDbMessageTrackingStore
            .ApplyEventFilter(rows.AsQueryable(), new EventFilter { EndPointId = "Billing" })
            .Select(r => r.Id)
            .ToList();

        CollectionAssert.AreEquivalent(
            new[] { "active-failed-null", "active-failed-false", "completed", "skipped" },
            result);
    }

    [TestMethod]
    public void ApplyEventFilter_translates_cleanly_to_cosmos_sql()
    {
        using var client = new CosmosClient("https://localhost:8081", EmulatorKey);
        var container = client.GetDatabase("MessageDatabase").GetContainer("Billing");
        var queryable = container.GetItemLinqQueryable<CosmosDbMessageTrackingStore.EventDbo>();

        var query = CosmosDbMessageTrackingStore.ApplyEventFilter(
            queryable,
            new EventFilter
            {
                EndPointId = "Billing",
                ResolutionStatus = new List<string> { nameof(ResolutionStatus.Failed) },
            });

        var sql = query.ToQueryDefinition().QueryText;

        StringAssert.Contains(sql, "\"Completed\"", StringComparison.Ordinal);
        StringAssert.Contains(sql, "\"Skipped\"", StringComparison.Ordinal);
        StringAssert.Contains(sql, "IS_DEFINED", StringComparison.Ordinal);
        StringAssert.Contains(sql, "[\"deleted\"]", StringComparison.Ordinal);
    }

    private static CosmosDbMessageTrackingStore.EventDbo Row(string id, string status, bool? deleted) => new()
    {
        Id = id,
        Status = status,
        SessionId = "s1",
        Deleted = deleted,
        Event = new UnresolvedEvent
        {
            EventId = id,
            SessionId = "s1",
            EndpointId = "Billing",
            UpdatedAt = DateTime.UtcNow,
        },
    };
}
