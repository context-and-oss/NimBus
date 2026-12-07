#pragma warning disable CA1707, CA2007
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.SqlServer;

namespace NimBus.MessageStore.SqlServer.Tests;

[TestClass]
public sealed class SqlServerSchemaInitializerTests
{
    [TestMethod]
    public async Task VerifyOnly_on_empty_database_fails_fast_with_missing_artifacts()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.VerifyOnly);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => initializer.StartAsync(CancellationToken.None));

        StringAssert.Contains(ex.Message, "Missing artifacts", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, $"schema '{schema}'", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, $"[{schema}].[DbUpJournal]", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, $"[{schema}].[Messages]", StringComparison.Ordinal);
        StringAssert.Contains(ex.Message, $"[{schema}].[UnresolvedEvents]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task AutoApply_can_run_twice_on_same_connection_as_no_op()
    {
        var schema = NewSchemaName();
        var first = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);
        var second = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);
        var verify = CreateInitializer(schema, SchemaProvisioningMode.VerifyOnly);

        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        await verify.StartAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task AutoApply_on_a_database_that_ran_the_applied_terminal_ids_script_as_0036_changes_nothing()
    {
        // Builds between two releases named this script 0036_, a number it shared with the
        // metrics index. DbUp journals by name, so a database from such a build sees the
        // renumbered script as new and runs it once more: its column guard has to make that
        // run a no-op.
        const string resourcePrefix = "NimBus.MessageStore.SqlServer.Schema.";
        var schema = NewSchemaName();
        await CreateInitializer(schema, SchemaProvisioningMode.AutoApply).StartAsync(CancellationToken.None);

        await using (var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE [{schema}].[DbUpJournal] SET ScriptName = @Former WHERE ScriptName = @Current";
            cmd.Parameters.AddWithValue("@Former", resourcePrefix + "0036_UnresolvedEventsAppliedTerminalIds.sql");
            cmd.Parameters.AddWithValue("@Current", resourcePrefix + "0037_UnresolvedEventsAppliedTerminalIds.sql");
            Assert.AreEqual(1, await cmd.ExecuteNonQueryAsync(), "The script should be journaled under its current name.");
        }

        await CreateInitializer(schema, SchemaProvisioningMode.AutoApply).StartAsync(CancellationToken.None);
        await CreateInitializer(schema, SchemaProvisioningMode.VerifyOnly).StartAsync(CancellationToken.None);

        Assert.IsTrue(
            await ColumnExists(schema, "UnresolvedEvents", "AppliedTerminalMessageIds", nullable: true),
            "UnresolvedEvents.AppliedTerminalMessageIds should still be there, nullable.");
    }

    [TestMethod]
    public async Task AutoApply_creates_date_leading_search_sort_indexes()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        Assert.IsTrue(
            await IndexExists(schema, "Messages", "IX_Messages_EnqueuedTimeUtc"),
            "IX_Messages_EnqueuedTimeUtc should exist after provisioning.");
        Assert.IsTrue(
            await IndexExists(schema, "UnresolvedEvents", "IX_UnresolvedEvents_UpdatedAtUtc"),
            "IX_UnresolvedEvents_UpdatedAtUtc should exist after provisioning.");
        Assert.IsTrue(
            await IndexExists(schema, "MessageAudits", "IX_MessageAudits_CreatedAtUtc"),
            "IX_MessageAudits_CreatedAtUtc should exist after provisioning.");
    }

    [TestMethod]
    public async Task AutoApply_creates_the_endpoint_message_type_index_the_alert_signal_reads_seek()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        // Keys in seek order, then the included columns that make the alert signal reads covering.
        Assert.AreEqual(
            "EndpointId,MessageType,EnqueuedTimeUtc DESC|EventTypeId,MessageId,EventId",
            await IndexShape(schema, "Messages", "IX_Messages_EndpointId_MessageType_EnqueuedTimeUtc"));
    }

    [TestMethod]
    public async Task AutoApply_creates_the_covering_metrics_index_on_EnqueuedTimeUtc()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        // Bus-wide metrics queries seek EnqueuedTimeUtc + MessageType and cover all aggregate columns without key lookups.
        Assert.AreEqual(
            "EnqueuedTimeUtc,MessageType|EndpointId,EventTypeId,FromAddress,QueueTimeMs,ProcessingTimeMs",
            await IndexShape(schema, "Messages", "IX_Messages_EnqueuedTimeUtc_Metrics"));
    }

    [TestMethod]
    public async Task AutoApply_includes_UpdatedAtUtc_in_the_endpoint_status_index_the_endpoint_counts_seek()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        // DownloadEndpointStateCount reads MIN(UpdatedAtUtc) per status; the included column spares
        // a key lookup per open row. 0033 must keep the keys and the open-rows filter from 0003.
        Assert.AreEqual(
            "EndpointId,Status|UpdatedAtUtc",
            await IndexShape(schema, "UnresolvedEvents", "IX_UnresolvedEvents_EndpointId_Status"));
        Assert.AreEqual(
            "([Deleted]=(0))",
            await IndexFilter(schema, "UnresolvedEvents", "IX_UnresolvedEvents_EndpointId_Status"));
    }

    [TestMethod]
    public async Task AutoApply_adds_nullable_CloudEvent_columns_to_tracking_and_audit_tables()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        foreach (var table in new[] { "Messages", "UnresolvedEvents", "MessageAudits" })
        {
            foreach (var column in new[] { "CloudEventId", "CloudEventSource", "CloudEventType", "CloudEventSubject" })
            {
                Assert.IsTrue(await NullableColumnExists(schema, table, column),
                    $"[{schema}].[{table}].[{column}] should exist and remain nullable for legacy native-message rows.");
            }
        }
    }

    [TestMethod]
    public async Task AutoApply_adds_nullable_handoff_columns_to_messages_and_unresolved_events()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        foreach (var table in new[] { "Messages", "UnresolvedEvents" })
        {
            foreach (var column in new[] { "PendingSubStatus", "HandoffReason", "ExternalJobId", "ExpectedBy" })
            {
                Assert.IsTrue(await NullableColumnExists(schema, table, column),
                    $"[{schema}].[{table}].[{column}] should exist and remain nullable for non-handoff rows.");
            }
        }
    }

    [TestMethod]
    public async Task AutoApply_recreates_the_platform_heartbeat_objects_dropped_by_0010()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        foreach (var column in new[] { "IsHeartbeatEnabled", "EndpointHeartbeatStatus" })
        {
            Assert.IsTrue(await NullableColumnExists(schema, "EndpointMetadata", column),
                $"[{schema}].[EndpointMetadata].[{column}] should be re-added by 0018 after 0010 dropped it.");
        }

        Assert.IsTrue(await NullableColumnExists(schema, "Heartbeats", "SdkVersion"),
            "Heartbeats.SdkVersion should exist and stay nullable for pre-heartbeat SDKs.");
        Assert.IsTrue(
            await IndexExists(schema, "Heartbeats", "IX_Heartbeats_EndpointId_ReceivedTimeUtc"),
            "IX_Heartbeats_EndpointId_ReceivedTimeUtc should exist after provisioning.");
        Assert.AreEqual(1, await RowCount(schema, "HeartbeatSettings"),
            "0018 seeds exactly one HeartbeatSettings row.");
        Assert.AreEqual(1, await RowCount(schema, "ServiceHealth"),
            "0018 seeds the Resolver service-health row.");
    }

    [TestMethod]
    public async Task AutoApply_creates_heartbeat_history_objects()
    {
        var schema = NewSchemaName();
        var initializer = CreateInitializer(schema, SchemaProvisioningMode.AutoApply);

        await initializer.StartAsync(CancellationToken.None);

        Assert.IsTrue(await ColumnExists(schema, "Heartbeats", "IntervalSeconds", nullable: false));
        Assert.IsTrue(await ColumnExists(schema, "HeartbeatSettings", "LastHeartbeatFoldAtUtc", nullable: true));
        Assert.IsTrue(await TableExists(schema, "HeartbeatUptimeDays"));
        Assert.IsTrue(await TableExists(schema, "HeartbeatGaps"));
        Assert.IsTrue(await IndexExists(schema, "HeartbeatUptimeDays", "IX_HeartbeatUptimeDays_DayUtc"));
        Assert.IsTrue(await IndexExists(schema, "HeartbeatGaps", "IX_HeartbeatGaps_ToUtc"));
    }

    private static async Task<int> RowCount(string schema, string table)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        // Schema and table names are test-owned constants, never user input.
        cmd.CommandText = $"SELECT COUNT(1) FROM [{schema}].[{table}]";
        var result = await cmd.ExecuteScalarAsync();
        return result is int count ? count : 0;
    }

    private static async Task<bool> IndexExists(string schema, string table, string indexName)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT COUNT(1)
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE s.name = @Schema AND t.name = @Table AND i.name = @Index";
        cmd.Parameters.AddWithValue("@Schema", schema);
        cmd.Parameters.AddWithValue("@Table", table);
        cmd.Parameters.AddWithValue("@Index", indexName);
        var result = await cmd.ExecuteScalarAsync();
        return result is int count && count > 0;
    }

    // "key1,key2 DESC|include1,include2", or "" when the index doesn't exist.
    private static async Task<string> IndexShape(string schema, string table, string indexName)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT
    ISNULL(STRING_AGG(CASE WHEN ic.is_included_column = 0
                           THEN c.name + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END END, ',')
           WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id), '')
    + '|' +
    ISNULL(STRING_AGG(CASE WHEN ic.is_included_column = 1 THEN c.name END, ',')
           WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, ic.index_column_id), '')
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
INNER JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE s.name = @Schema AND t.name = @Table AND i.name = @Index
HAVING COUNT(*) > 0";
        cmd.Parameters.AddWithValue("@Schema", schema);
        cmd.Parameters.AddWithValue("@Table", table);
        cmd.Parameters.AddWithValue("@Index", indexName);
        var result = await cmd.ExecuteScalarAsync();
        return result as string ?? string.Empty;
    }

    // The filter_definition of a filtered index, or "" when the index doesn't exist or isn't filtered.
    private static async Task<string> IndexFilter(string schema, string table, string indexName)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT i.filter_definition
FROM sys.indexes i
INNER JOIN sys.tables t ON i.object_id = t.object_id
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE s.name = @Schema AND t.name = @Table AND i.name = @Index AND i.has_filter = 1";
        cmd.Parameters.AddWithValue("@Schema", schema);
        cmd.Parameters.AddWithValue("@Table", table);
        cmd.Parameters.AddWithValue("@Index", indexName);
        var result = await cmd.ExecuteScalarAsync();
        return result as string ?? string.Empty;
    }

    private static async Task<bool> NullableColumnExists(string schema, string table, string column)
        => await ColumnExists(schema, table, column, nullable: true);

    private static async Task<bool> ColumnExists(string schema, string table, string column, bool nullable)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT COUNT(1)
FROM sys.columns c
INNER JOIN sys.tables t ON c.object_id = t.object_id
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE s.name = @Schema AND t.name = @Table AND c.name = @Column AND c.is_nullable = @Nullable";
        cmd.Parameters.AddWithValue("@Schema", schema);
        cmd.Parameters.AddWithValue("@Table", table);
        cmd.Parameters.AddWithValue("@Column", column);
        cmd.Parameters.AddWithValue("@Nullable", nullable);
        var result = await cmd.ExecuteScalarAsync();
        return result is int count && count > 0;
    }

    private static async Task<bool> TableExists(string schema, string table)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT COUNT(1)
FROM sys.tables t
INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
WHERE s.name = @Schema AND t.name = @Table";
        cmd.Parameters.AddWithValue("@Schema", schema);
        cmd.Parameters.AddWithValue("@Table", table);
        var result = await cmd.ExecuteScalarAsync();
        return result is int count && count > 0;
    }

    private static SqlServerSchemaInitializer CreateInitializer(string schema, SchemaProvisioningMode mode)
        => new(
            Options.Create(new SqlServerMessageStoreOptions
            {
                ConnectionString = SqlServerStoreTestHarness.GetConnectionString(),
                Schema = schema,
                ProvisioningMode = mode,
            }),
            NullLogger<SqlServerSchemaInitializer>.Instance);

    private static string NewSchemaName()
        => $"nimbus_test_{Guid.NewGuid():N}"[..24];
}
