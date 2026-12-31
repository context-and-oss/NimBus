#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;
using Newtonsoft.Json;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// <c>GetBlockedSessionCount</c> words its condition so that an index can leave out completed
/// events. Which events count is worked out here a second time, in C#, and compared for every
/// combination of status, sub-status, session and deletion. Skipped automatically when
/// <c>NIMBUS_SQL_TEST_CONNECTION</c> is unset.
/// </summary>
[TestClass]
public sealed class SqlServerBlockedSessionCountTests
{
    private static readonly string?[] SubStatuses = [null, "", "Handoff", "Other"];
    private static readonly string?[] Sessions = ["session", "", null];

    private sealed record Row(string EndpointId, string EventId, string Status, string? SubStatus, string? SessionId, bool Deleted)
    {
        public bool Blocks => !Deleted
            && !string.IsNullOrEmpty(SessionId)
            && (Status is "Failed" or "DeadLettered" || (Status == "Pending" && SubStatus == "Handoff"));
    }

    [ClassInitialize]
    public static Task ClassInit(TestContext context)
        => SqlServerStoreTestHarness.InitializeAsync(typeof(SqlServerBlockedSessionCountTests));

    [TestInitialize]
    public Task ResetSchema()
        => SqlServerStoreTestHarness.ResetAsync(typeof(SqlServerBlockedSessionCountTests));

    [TestMethod]
    public async Task GetBlockedSessionCount_is_right_for_every_combination()
    {
        // One row on an endpoint of its own for each: on a shared endpoint a row counted by mistake
        // and a row left out by mistake cancel each other out.
        var rows = (from status in Enum.GetNames<ResolutionStatus>()
                    from subStatus in SubStatuses
                    from session in Sessions
                    from deleted in new[] { false, true }
                    select (status, subStatus, session, deleted))
            .Select((c, i) => new Row($"endpoint-{i}", "event", c.status, c.subStatus, c.session, c.deleted))
            .ToList();
        await InsertAsync(rows);
        var store = CreateStore();

        var wrong = new List<string>();
        foreach (var row in rows)
        {
            var actual = await store.GetBlockedSessionCount(row.EndpointId);
            if (actual != (row.Blocks ? 1 : 0)) wrong.Add($"{JsonConvert.SerializeObject(row)} gave {actual}");
        }

        Assert.AreEqual(0, wrong.Count, string.Join(Environment.NewLine, wrong));
    }

    [TestMethod]
    public async Task GetBlockedSessionCount_counts_a_session_once()
    {
        await InsertAsync(
        [
            new Row("endpoint", "event-1", "Failed", null, "session", false),
            new Row("endpoint", "event-2", "Failed", null, "session", false),
            new Row("endpoint", "event-3", "DeadLettered", null, "session", false),
            new Row("endpoint", "event-4", "Pending", "Handoff", "session", false),
        ]);

        Assert.AreEqual(1, await CreateStore().GetBlockedSessionCount("endpoint"));
    }

    private static IMonitorMetricsStore CreateStore()
        => (IMonitorMetricsStore)SqlServerStoreTestHarness.CreateStore(typeof(SqlServerBlockedSessionCountTests));

    private static async Task InsertAsync(IReadOnlyCollection<Row> rows)
    {
        var schema = SqlServerStoreTestHarness.GetSchema(typeof(SqlServerBlockedSessionCountTests));
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        var inserted = await conn.ExecuteAsync($@"
INSERT INTO [{schema}].[UnresolvedEvents] (EndpointId, EventId, Status, PendingSubStatus, SessionId, Deleted, UpdatedAtUtc, EnqueuedTimeUtc)
SELECT EndpointId, EventId, Status, SubStatus, SessionId, Deleted, SYSUTCDATETIME(), SYSUTCDATETIME()
FROM OPENJSON(@Rows) WITH (EndpointId NVARCHAR(200), EventId NVARCHAR(200), Status NVARCHAR(50), SubStatus NVARCHAR(50), SessionId NVARCHAR(200), Deleted BIT)",
            new { Rows = JsonConvert.SerializeObject(rows) });
        Assert.AreEqual(rows.Count, inserted);
    }
}
