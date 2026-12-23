#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// SQL Server payload search (GetEventsByFilter with <c>Payload</c>) must treat
/// the user's term as a literal substring — LIKE metacharacters (<c>% _ [ \</c>)
/// in the term must not act as wildcards (GH#92) — must follow the database's
/// collation for casing, and must read stored content of any shape. Skipped automatically when
/// <c>NIMBUS_SQL_TEST_CONNECTION</c> is unset.
/// </summary>
[TestClass]
public sealed class SqlServerPayloadSearchTests
{
    [ClassInitialize]
    public static Task ClassInit(TestContext context)
        => SqlServerStoreTestHarness.InitializeAsync(typeof(SqlServerPayloadSearchTests));

    [TestInitialize]
    public Task ResetSchema()
        => SqlServerStoreTestHarness.ResetAsync(typeof(SqlServerPayloadSearchTests));

    private static INimBusMessageStore CreateStore()
        => SqlServerStoreTestHarness.CreateStore(typeof(SqlServerPayloadSearchTests));

    private static async Task<string> SeedAsync(
        INimBusMessageStore store, string endpointId, string eventId, string payloadText)
    {
        var evt = new UnresolvedEvent
        {
            EventId = eventId,
            SessionId = "s1",
            EndpointId = endpointId,
            EnqueuedTimeUtc = DateTime.UtcNow.AddSeconds(-1),
            UpdatedAt = DateTime.UtcNow,
            CorrelationId = "corr-1",
            EndpointRole = EndpointRole.Subscriber,
            MessageType = MessageType.EventRequest,
            EventTypeId = "PayloadTest",
            To = endpointId,
            From = "publisher",
            MessageContent = new MessageContent
            {
                EventContent = new EventContent { EventTypeId = "PayloadTest", EventJson = payloadText },
            },
        };
        await store.UploadFailedMessage(eventId, "s1", endpointId, evt);
        return eventId;
    }

    private static async Task<string[]> SearchAsync(INimBusMessageStore store, string endpointId, string term)
    {
        var resp = await store.GetEventsByFilter(
            new EventFilter { EndPointId = endpointId, Payload = term }, null!, 50);
        return resp.Events.Select(e => e.EventId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private static async Task SetContentAsync(string eventId, string? contentJson)
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        var schema = SqlServerStoreTestHarness.GetSchema(typeof(SqlServerPayloadSearchTests));
        var updated = await conn.ExecuteAsync(
            $"UPDATE [{schema}].[UnresolvedEvents] SET MessageContentJson = @contentJson WHERE EventId = @eventId",
            new { contentJson, eventId });
        Assert.AreEqual(1, updated);
    }

    private static string Scope(string value) => $"{value}-{Guid.NewGuid():N}"[..24];

    [TestMethod]
    public async Task Payload_percent_matches_literal_only()
    {
        var store = CreateStore();
        var endpointId = Scope("ep-pct");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "discount 100% applied");
        await SeedAsync(store, endpointId, Scope("e-plain"), "100 units shipped");

        var matches = await SearchAsync(store, endpointId, "100%");

        CollectionAssert.AreEqual(new[] { literal }, matches,
            "Term '100%' must match only the payload containing a literal '100%', not any payload containing '100'.");
    }

    [TestMethod]
    public async Task Payload_underscore_matches_literal_only()
    {
        var store = CreateStore();
        var endpointId = Scope("ep-us");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "key a_b value");
        await SeedAsync(store, endpointId, Scope("e-other"), "key axb value");

        var matches = await SearchAsync(store, endpointId, "a_b");

        CollectionAssert.AreEqual(new[] { literal }, matches,
            "Term 'a_b' must match only a literal underscore, not any single character.");
    }

    [TestMethod]
    public async Task Payload_bracket_matches_literal()
    {
        var store = CreateStore();
        var endpointId = Scope("ep-br");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "items[0] selected");

        var matches = await SearchAsync(store, endpointId, "[0]");

        CollectionAssert.AreEqual(new[] { literal }, matches,
            "Term '[0]' must match a literal bracket sequence (no character-class semantics, no error).");
    }

    [TestMethod]
    public async Task Payload_backslash_matches_literal()
    {
        var store = CreateStore();
        var endpointId = Scope("ep-bs");
        // The payload itself holds an escaped quote; the other one holds the same word in plain quotes.
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "{\"note\":\"the \\\"name\\\" field\"}");
        await SeedAsync(store, endpointId, Scope("e-plain"), "{\"name\":\"x\"}");

        var matches = await SearchAsync(store, endpointId, "\\\"name\\\"");

        CollectionAssert.AreEqual(new[] { literal }, matches,
            "A term containing backslashes must match the literal backslash sequence in the payload, not the escaping of the stored column.");
    }

    [TestMethod]
    public async Task Payload_quoted_term_matches_as_typed()
    {
        var store = CreateStore();
        var endpointId = Scope("ep-qt");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "{\"name\":\"x\"}");
        await SeedAsync(store, endpointId, Scope("e-other"), "{\"name\":\"y\"}");

        var matches = await SearchAsync(store, endpointId, "\"name\":\"x\"");

        CollectionAssert.AreEqual(new[] { literal }, matches);
    }

    [TestMethod]
    public async Task Payload_term_follows_the_casing_of_the_database_collation()
    {
        await using var conn = new SqlConnection(SqlServerStoreTestHarness.GetConnectionString());
        var ignoresCasing = await conn.ExecuteScalarAsync<bool>("SELECT CAST(CASE WHEN N'northWIND' = N'Northwind' THEN 1 ELSE 0 END AS BIT)");
        var store = CreateStore();
        var endpointId = Scope("ep-ci");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "{\"customer\":\"Northwind\"}");

        var matches = await SearchAsync(store, endpointId, "northWIND");

        CollectionAssert.AreEqual(ignoresCasing ? new[] { literal } : [], matches);
    }

    [TestMethod]
    [DataRow("{", DisplayName = "malformed")]
    [DataRow("", DisplayName = "empty")]
    [DataRow("needle", DisplayName = "plain text")]
    [DataRow(null, DisplayName = "SQL NULL")]
    [DataRow("{\"ErrorContent\":{\"ErrorText\":\"needle\"}}", DisplayName = "no EventContent")]
    [DataRow("{\"EventContent\":null}", DisplayName = "EventContent null")]
    [DataRow("{\"EventContent\":{\"EventTypeId\":\"needle\"}}", DisplayName = "no EventJson")]
    [DataRow("{\"EventContent\":{\"EventTypeId\":\"needle\",\"EventJson\":null}}", DisplayName = "EventJson null")]
    [DataRow("{\"EventContent\":{\"EventJson\":{\"name\":\"needle\"}}}", DisplayName = "EventJson an object")]
    public async Task Stored_content_without_a_payload_text_does_not_match_or_fail_the_search(string? contentJson)
    {
        var store = CreateStore();
        var endpointId = Scope("ep-sh");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "{\"name\":\"needle\"}");
        var other = await SeedAsync(store, endpointId, Scope("e-oth"), "{}");
        await SetContentAsync(other, contentJson);
        var filter = new EventFilter { EndPointId = endpointId, Payload = "needle" };

        CollectionAssert.AreEqual(new[] { literal }, await SearchAsync(store, endpointId, "needle"));
        Assert.AreEqual(1, (await store.CountEventsByFilter(filter, DateTime.UtcNow.AddMinutes(1))).Total);
        var failed = await store.GetFailedEventsAcrossEndpoints(filter, new[] { endpointId }, null, 50);
        CollectionAssert.AreEqual(new[] { literal }, failed.Events.Select(e => e.EventId).ToArray());
    }

    [TestMethod]
    public async Task Payload_plain_term_matches_mid_string()
    {
        var store = CreateStore();
        var endpointId = Scope("ep-mid");
        var literal = await SeedAsync(store, endpointId, Scope("e-lit"), "the needle-7f3 sits mid-payload");

        var matches = await SearchAsync(store, endpointId, "needle-7f3");

        CollectionAssert.AreEqual(new[] { literal }, matches,
            "A plain term must still match anywhere in the payload (contains, not prefix, semantics).");
    }
}
