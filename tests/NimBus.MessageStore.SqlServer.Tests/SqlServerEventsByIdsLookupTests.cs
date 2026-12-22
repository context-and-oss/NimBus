#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore.Abstractions;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// <c>GetEventsByIds</c> on SQL Server: which ids match, and that the lookup reads only the
/// requested rows of a large endpoint. Provider-specific because a bare event id is accepted here
/// but not by Cosmos DB. Skipped automatically when <c>NIMBUS_SQL_TEST_CONNECTION</c> is unset.
/// </summary>
[TestClass]
public sealed class SqlServerEventsByIdsLookupTests
{
    [ClassInitialize]
    public static Task ClassInit(TestContext context)
        => SqlServerStoreTestHarness.InitializeAsync(typeof(SqlServerEventsByIdsLookupTests));

    [TestInitialize]
    public Task ResetSchema()
        => SqlServerStoreTestHarness.ResetAsync(typeof(SqlServerEventsByIdsLookupTests));

    [TestMethod]
    public async Task Stored_id_returns_only_the_row_of_that_session()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");
        await SeedAsync(store, "ep", "e1", "s2");
        await SeedAsync(store, "other", "e1", "s1");

        await AssertMatchesAsync(store, ["e1_s1"], "e1|s1");
    }

    [TestMethod]
    public async Task Bare_event_id_returns_the_row_of_every_session()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");
        await SeedAsync(store, "ep", "e1", "s2");
        await SeedAsync(store, "ep", "e2", "s1");

        await AssertMatchesAsync(store, ["e1"], "e1|s1", "e1|s2");
    }

    [TestMethod]
    public async Task Both_id_forms_can_be_mixed_and_a_row_matched_twice_is_returned_once()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");
        await SeedAsync(store, "ep", "e2", "s2");

        await AssertMatchesAsync(store, ["e1", "e1_s1", "e2_s2", "e2_s2", "missing", "missing_s1"], "e1|s1", "e2|s2");
    }

    [TestMethod]
    public async Task Underscores_in_the_event_id_and_the_session_id_do_not_hide_a_match()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "order_17_created", "customer_4");
        await SeedAsync(store, "ep", "_lead", "s_");
        await SeedAsync(store, "ep", "x__y", "_z");
        await SeedAsync(store, "ep", "order", "unrelated");
        await SeedAsync(store, "ep", "order_17", "unrelated");

        await AssertMatchesAsync(store, ["order_17_created_customer_4", "_lead_s_"], "_lead|s_", "order_17_created|customer_4");
        await AssertMatchesAsync(store, ["x__y__z"], "x__y|_z");
        await AssertMatchesAsync(store, ["order_17_created"], "order_17_created|customer_4");
    }

    [TestMethod]
    public async Task Id_that_can_be_read_several_ways_returns_every_match()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "a", "b_c");
        await SeedAsync(store, "ep", "a_b", "c");
        await SeedAsync(store, "ep", "a_b_c", "d");

        await AssertMatchesAsync(store, ["a_b_c"], "a_b_c|d", "a_b|c", "a|b_c");
    }

    [TestMethod]
    public async Task Event_without_a_session_is_found_by_both_id_forms()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", string.Empty);
        await SeedAsync(store, "ep", "e2", "s1");
        await SeedAsync(store, "ep", "e3", string.Empty);
        await ExecuteAsync("UPDATE [{0}].[UnresolvedEvents] SET SessionId = NULL WHERE EventId = 'e1'");

        await AssertMatchesAsync(store, ["e1_"], "e1|");
        await AssertMatchesAsync(store, ["e1"], "e1|");
        await AssertMatchesAsync(store, ["e3_"], "e3|");
    }

    [TestMethod]
    public async Task Deleted_row_is_not_returned()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");
        await ExecuteAsync("UPDATE [{0}].[UnresolvedEvents] SET Deleted = 1");

        await AssertMatchesAsync(store, ["e1_s1", "e1"]);
    }

    [TestMethod]
    public async Task Case_and_trailing_spaces_match_like_the_column_does()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "Order_A", "S1");

        await AssertMatchesAsync(store, ["ORDER_a_s1"], "Order_A|S1");
        await AssertMatchesAsync(store, ["order_a  "], "Order_A|S1");
    }

    [TestMethod]
    public async Task Fullwidth_underscore_matches_like_the_column_does()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "a", "b");

        // Whether the two underscores are equal is up to the collation of the database.
        var isEqual = await store.GetEventById("ep", "a\uFF3Fb") != null;

        await AssertMatchesAsync(store, ["a\uFF3Fb"], isEqual ? ["a|b"] : []);
    }

    [TestMethod]
    public async Task Ids_as_long_as_their_columns_match()
    {
        var store = CreateStore();
        var eventId = new string('e', 200);
        var sessionId = new string('s', 200);
        await SeedAsync(store, "ep", eventId, sessionId);

        await AssertMatchesAsync(store, [$"{eventId}_{sessionId}"], $"{eventId}|{sessionId}");
    }

    [TestMethod]
    [DataRow(500, DisplayName = "Most stored ids whose candidates fit")]
    [DataRow(501, DisplayName = "One id too many for the candidates")]
    [DataRow(2097, DisplayName = "Most ids a request can carry")]
    public async Task Long_id_lists_stay_within_the_parameter_limit(int count)
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");
        await SeedAsync(store, "ep", $"e{count}", "s1");

        await AssertMatchesAsync(store, Enumerable.Range(1, count).Select(i => $"e{i}_s1").ToArray(), "e1|s1", $"e{count}|s1");
    }

    [TestMethod]
    public async Task Ids_with_too_many_underscores_to_split_do_not_hide_a_match()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");

        await AssertMatchesAsync(store, [new string('_', 3000), "e1_s1"], "e1|s1");
        await AssertMatchesAsync(store, [.. "abc".Select(c => c + new string('_', 400)), "e1_s1"], "e1|s1");
    }

    [TestMethod]
    public async Task Empty_id_list_returns_nothing()
    {
        var store = CreateStore();
        await SeedAsync(store, "ep", "e1", "s1");

        await AssertMatchesAsync(store, []);
    }

    [TestMethod]
    public async Task Lookup_reads_the_requested_rows_and_not_the_whole_endpoint()
    {
        const int rowsOnEndpoint = 60_000;
        await ExecuteAsync($@"
            INSERT INTO [{{0}}].[UnresolvedEvents] (EventId, SessionId, EndpointId, Status, UpdatedAtUtc, EnqueuedTimeUtc)
            SELECT CONCAT('e', n), CONCAT('s', n), 'ep', 'Failed', SYSUTCDATETIME(), SYSUTCDATETIME()
            FROM (SELECT TOP ({rowsOnEndpoint}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n
                  FROM sys.all_columns a CROSS JOIN sys.all_columns b) AS numbers;
            UPDATE STATISTICS [{{0}}].[UnresolvedEvents] WITH FULLSCAN;");

        try
        {
            // A seek reads about three pages per candidate, and three more per row found. Reading the
            // endpoint's part of even the narrowest index takes over 900.
            var (missing, missingReads) = await MeasureAsync([.. Enumerable.Range(1, 5).Select(i => $"missing{i}_s{i}")]);
            Assert.AreEqual(0, missing);
            Assert.IsTrue(missingReads is > 0 and < 60, $"Looking up 5 missing ids read {missingReads} pages.");

            var (found, foundReads) = await MeasureAsync([.. Enumerable.Range(1, 50).Select(i => $"e{i * 300}_s{i * 300}")]);
            Assert.AreEqual(50, found);
            Assert.IsTrue(foundReads is > 0 and < 700, $"Looking up 50 ids read {foundReads} pages.");
        }
        finally
        {
            await ResetSchema();
        }
    }

    private static INimBusMessageStore CreateStore()
        => SqlServerStoreTestHarness.CreateStore(typeof(SqlServerEventsByIdsLookupTests));

    private static async Task AssertMatchesAsync(INimBusMessageStore store, string[] ids, params string[] expected)
    {
        List<UnresolvedEvent> events = await store.GetEventsByIds("ep", ids);
        var actual = events.Select(e => $"{e.EventId}|{e.SessionId}").Order(StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(expected.Order(StringComparer.Ordinal).ToArray(), actual,
            $"Ids [{string.Join(", ", ids)}] returned [{string.Join(", ", actual)}].");
    }

    private static Task SeedAsync(INimBusMessageStore store, string endpointId, string eventId, string sessionId)
        => store.UploadFailedMessage(eventId, sessionId, endpointId, new UnresolvedEvent
        {
            EventId = eventId,
            SessionId = sessionId,
            EndpointId = endpointId,
            EnqueuedTimeUtc = DateTime.UtcNow.AddSeconds(-1),
            UpdatedAt = DateTime.UtcNow,
            EndpointRole = EndpointRole.Subscriber,
            MessageType = MessageType.EventRequest,
            EventTypeId = "LookupTest",
            To = endpointId,
            From = "publisher",
        });

    private static async Task ExecuteAsync(string sqlFormat)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        await conn.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, sqlFormat, Schema));
    }

    // Runs the lookup on a connection that reports the pages each statement read.
    private static async Task<(int Rows, long PagesRead)> MeasureAsync(string[] ids)
    {
        var messages = new List<string>();
        var store = new SqlServerMessageTrackingStore(new SqlServerStoreContext
        {
            Open = async () =>
            {
                var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
                await conn.OpenAsync();
                await conn.ExecuteAsync("SET LANGUAGE us_english; SET STATISTICS IO ON");
                conn.InfoMessage += (_, e) => messages.Add(e.Message);
                return conn;
            },
            Table = name => $"[{Schema}].[{name}]",
            CommandTimeout = 30,
        });

        var events = await store.GetEventsByIds("ep", ids);

        var pages = messages.Select(m => Regex.Match(m, @"'UnresolvedEvents'.*?logical reads (\d+)"))
            .Where(m => m.Success)
            .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        return (events.Count, pages);
    }

    private static string Schema => SqlServerStoreTestHarness.GetSchema(typeof(SqlServerEventsByIdsLookupTests));
}
