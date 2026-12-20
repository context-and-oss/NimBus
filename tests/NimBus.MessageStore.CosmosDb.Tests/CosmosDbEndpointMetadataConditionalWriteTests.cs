#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.CosmosDb.Tests;

[TestClass]
public sealed class CosmosDbEndpointMetadataConditionalWriteTests
{
    private const string EndpointId = "ep-meta-1";
    private const string MetadataContainer = "Metadata";

    [TestMethod]
    public async Task TrySetEndpointMetadata_creates_on_null_revision_and_returns_false_on_conflict()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(MetadataContainer);
        var client = new CosmosDbClient(adapter);

        var created = await client.TrySetEndpointMetadata(
            new EndpointMetadata { EndpointId = EndpointId, EndpointOwner = "Alice", Revision = "ignored" },
            expectedRevision: null);

        Assert.IsTrue(created);
        Assert.AreEqual(1, container.CreatedItems.Count);
        Assert.AreEqual(0, container.ReplacedIds.Count);
        var wireJson = JObject.Parse(JsonConvert.SerializeObject(container.CreatedItems.Single()));
        Assert.IsNull(wireJson["_etag"], "Revision must never be serialized into Cosmos documents.");

        container.ScriptedCreateFailures.Enqueue(RecordingCosmosContainerAdapter.Conflict());
        var conflict = await client.TrySetEndpointMetadata(
            new EndpointMetadata { EndpointId = EndpointId, EndpointOwner = "Bob" },
            expectedRevision: null);

        Assert.IsFalse(conflict);
    }

    [TestMethod]
    public async Task TrySetEndpointMetadata_replaces_with_IfMatchEtag_and_returns_false_on_412_or_404()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(MetadataContainer);
        var client = new CosmosDbClient(adapter);

        var ok = await client.TrySetEndpointMetadata(
            new EndpointMetadata { EndpointId = EndpointId, EndpointOwner = "Alice" },
            expectedRevision: "\"etag-1\"");

        Assert.IsTrue(ok);
        Assert.AreEqual(EndpointId, container.ReplacedIds.Single());
        Assert.AreEqual("\"etag-1\"", container.CapturedRequestOptions.Single()!.IfMatchEtag);

        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        Assert.IsFalse(await client.TrySetEndpointMetadata(
            new EndpointMetadata { EndpointId = EndpointId, EndpointOwner = "Bob" },
            expectedRevision: "\"etag-1\""));

        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.NotFound());
        Assert.IsFalse(await client.TrySetEndpointMetadata(
            new EndpointMetadata { EndpointId = EndpointId, EndpointOwner = "Bob" },
            expectedRevision: "\"etag-1\""));
    }

    [TestMethod]
    public async Task EnableHeartbeatOnEndpoint_falls_back_to_create_and_retries_patch_on_409()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(MetadataContainer);
        container.ScriptedPatchFailures.Enqueue(RecordingCosmosContainerAdapter.NotFound());
        container.ScriptedCreateFailures.Enqueue(RecordingCosmosContainerAdapter.Conflict());
        container.ScriptedPatchFailures.Enqueue(null);
        var client = new CosmosDbClient(adapter);

        await client.EnableHeartbeatOnEndpoint(EndpointId, enable: true);

        Assert.AreEqual(0, container.CreatedItems.Count);
        Assert.AreEqual(1, container.CapturedPatches.Count, "A 409 on the create fallback must loop back to PatchItemAsync.");
    }

    [TestMethod]
    public async Task SetHeartbeat_rereads_and_retries_on_412()
    {
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(MetadataContainer);
        container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, EndpointOwner = "Alice", _etag = "\"e1\"" }), "\"e1\""));
        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, EndpointOwner = "Bob", _etag = "\"e2\"" }), "\"e2\""));
        var client = new CosmosDbClient(adapter);

        var ok = await client.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-1",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId);

        Assert.IsTrue(ok);
        Assert.AreEqual(2, container.ReadCount);
        Assert.AreEqual("\"e1\"", container.CapturedRequestOptions[0]!.IfMatchEtag);
        Assert.AreEqual("\"e2\"", container.CapturedRequestOptions[1]!.IfMatchEtag);
        Assert.AreEqual("Bob", ((EndpointMetadata)container.UpsertedItems.Single()!).EndpointOwner);
    }

    [TestMethod]
    public async Task SetHeartbeat_waits_longer_before_each_new_try_and_reports_a_transient_failure_after_ten()
    {
        var container = new RecordingCosmosContainerAdapter();
        for (var i = 0; i < 10; i++)
        {
            container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, _etag = $"\"e{i}\"" }), $"\"e{i}\""));
            container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        }

        var waits = new List<TimeSpan>();
        var logger = new CapturingLogger();
        var store = StoreOver(container, waits, logger);

        // Transient, so a caller that retries storage failures retries this one: the Resolver
        // redelivers the heartbeat answer instead of dead-lettering it.
        var ex = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(() => store.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-2",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId));

        AssertNoCosmosDetail(ex, logger);
        var entry = logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, EndpointId)), "The entry names the endpoint.");
        Assert.IsTrue(entry.Values.Any(v => Equals(v.Value, 412)), "The entry carries the HTTP status code.");
        Assert.AreEqual(10, container.ReadCount);
        Assert.AreEqual(9, waits.Count, "One wait before each new try, and none after the last.");
        for (var i = 0; i < waits.Count; i++)
        {
            // 2-4 ms, 4-8 ms, ... 512-1024 ms: the random part is what takes two writers out of step.
            var shortest = TimeSpan.FromMilliseconds(2 * Math.Pow(2, i));
            Assert.IsTrue(waits[i] >= shortest && waits[i] <= shortest * 2, $"Wait {i + 1} was {waits[i]}.");
        }
    }

    [TestMethod]
    public async Task SetHeartbeat_does_not_reread_until_the_wait_is_over()
    {
        var container = new RecordingCosmosContainerAdapter();
        container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, EndpointOwner = "Alice", _etag = "\"e1\"" }), "\"e1\""));
        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, EndpointOwner = "Bob", _etag = "\"e2\"" }), "\"e2\""));
        var waitIsOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = StoreOver(container, _ => waitIsOver.Task);

        var write = store.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-1",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId);

        Assert.IsFalse(write.IsCompleted);
        Assert.AreEqual(1, container.ReadCount, "The document is read again only after the wait.");

        waitIsOver.SetResult();

        Assert.IsTrue(await write);
        Assert.AreEqual(2, container.ReadCount);
        Assert.AreEqual("\"e2\"", container.CapturedRequestOptions[^1]!.IfMatchEtag);
    }

    [TestMethod]
    public async Task SetHeartbeat_adds_the_heartbeat_to_a_document_another_writer_created_first()
    {
        var container = new RecordingCosmosContainerAdapter();
        container.EnqueueReadFailure(RecordingCosmosContainerAdapter.NotFound());
        container.ScriptedCreateFailures.Enqueue(RecordingCosmosContainerAdapter.Conflict());
        container.ScriptedReads.Enqueue((JObject.FromObject(new
        {
            id = EndpointId,
            EndpointOwner = "Winner",
            IsHeartbeatEnabled = false,
            _etag = "\"e1\"",
            Heartbeats = new[]
            {
                new Heartbeat { MessageId = "hb-other", StartTime = DateTime.UtcNow.AddMinutes(-1), EndpointHeartbeatStatus = HeartbeatStatus.On },
            },
        }), "\"e1\""));
        var waits = new List<TimeSpan>();
        var store = StoreOver(container, waits);

        var ok = await store.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-1",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId);

        Assert.IsTrue(ok);
        Assert.AreEqual(1, waits.Count);
        Assert.AreEqual(0, container.CreatedItems.Count);
        Assert.AreEqual("\"e1\"", container.CapturedRequestOptions.Single()!.IfMatchEtag);
        var written = (EndpointMetadata)container.UpsertedItems.Single()!;
        Assert.AreEqual("Winner", written.EndpointOwner);
        Assert.AreEqual(false, written.IsHeartbeatEnabled);
        CollectionAssert.AreEquivalent(new[] { "hb-other", "hb-1" }, written.Heartbeats!.Select(h => h.MessageId).ToList());
    }

    [TestMethod]
    public async Task SweepTimedOutHeartbeats_waits_before_it_rereads_after_a_412()
    {
        var container = new RecordingCosmosContainerAdapter();
        container.ScriptedQueryResults.Enqueue(new[] { Probe("\"e0\"", HeartbeatStatus.Pending) });
        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        container.ScriptedReads.Enqueue((Probe("\"e1\"", HeartbeatStatus.Pending), "\"e1\""));
        var waits = new List<TimeSpan>();
        var store = StoreOver(container, waits);

        var swept = await store.SweepTimedOutHeartbeats(SweepCutoff);

        CollectionAssert.AreEqual(new[] { EndpointId }, swept);
        Assert.AreEqual("\"e0\"", container.CapturedRequestOptions[0]!.IfMatchEtag);
        Assert.AreEqual("\"e1\"", container.CapturedRequestOptions[1]!.IfMatchEtag);
        Assert.AreEqual(1, waits.Count);
        Assert.IsTrue(waits[0] >= TimeSpan.FromMilliseconds(2) && waits[0] <= TimeSpan.FromMilliseconds(4), $"The wait was {waits[0]}.");
        var written = (EndpointMetadata)container.UpsertedItems.Single()!;
        Assert.AreEqual(HeartbeatStatus.Off, written.Heartbeats!.Single().EndpointHeartbeatStatus);
    }

    [TestMethod]
    public async Task SweepTimedOutHeartbeats_leaves_a_probe_that_was_answered_while_it_waited()
    {
        var container = new RecordingCosmosContainerAdapter();
        container.ScriptedQueryResults.Enqueue(new[] { Probe("\"e0\"", HeartbeatStatus.Pending) });
        container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        container.ScriptedReads.Enqueue((Probe("\"e1\"", HeartbeatStatus.On), "\"e1\""));
        var store = StoreOver(container, new List<TimeSpan>());

        var swept = await store.SweepTimedOutHeartbeats(SweepCutoff);

        Assert.AreEqual(0, swept.Count);
        Assert.AreEqual(0, container.UpsertedItems.Count, "The answer that arrived first stands.");
        Assert.AreEqual(1, container.CapturedRequestOptions.Count);
    }

    [TestMethod]
    public async Task SweepTimedOutHeartbeats_reports_a_transient_failure_when_it_loses_ten_tries()
    {
        var container = new RecordingCosmosContainerAdapter();
        container.ScriptedQueryResults.Enqueue(new[] { Probe("\"e0\"", HeartbeatStatus.Pending) });
        for (var i = 1; i <= 10; i++)
        {
            container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
            if (i < 10)
            {
                container.ScriptedReads.Enqueue((Probe($"\"e{i}\"", HeartbeatStatus.Pending), $"\"e{i}\""));
            }
        }

        var waits = new List<TimeSpan>();
        var logger = new CapturingLogger();
        var store = StoreOver(container, waits, logger);

        var ex = await Assert.ThrowsExactlyAsync<StorageProviderTransientException>(() => store.SweepTimedOutHeartbeats(SweepCutoff));

        AssertNoCosmosDetail(ex, logger);
        Assert.AreEqual(1, logger.Entries.Count(e => e.Level == LogLevel.Warning));
        Assert.AreEqual(10, container.CapturedRequestOptions.Count);
        Assert.AreEqual(9, waits.Count);
    }

    private static readonly DateTime SweepCutoff = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The metadata document with one probe that was sent ten minutes before <see cref="SweepCutoff"/>.</summary>
    private static JObject Probe(string etag, HeartbeatStatus status) => JObject.FromObject(new
    {
        id = EndpointId,
        _etag = etag,
        Heartbeats = new[]
        {
            new Heartbeat { MessageId = "hb-old", StartTime = SweepCutoff.AddMinutes(-10), EndpointHeartbeatStatus = status },
        },
    });

    /// <summary>
    /// A Cosmos exception's message can carry account, host and database details, so neither the
    /// exception that leaves the store nor a log entry may hold it.
    /// </summary>
    private static void AssertNoCosmosDetail(StorageProviderTransientException exception, CapturingLogger logger)
    {
        // The text of RecordingCosmosContainerAdapter.PreconditionFailed().
        const string cosmosText = "etag mismatch";
        Assert.IsNull(exception.InnerException);
        Assert.IsFalse(exception.ToString().Contains(cosmosText, StringComparison.Ordinal));
        foreach (var entry in logger.Entries)
        {
            Assert.IsNull(entry.Exception, "The Cosmos exception must not be attached to a log entry.");
            Assert.IsFalse(entry.Message.Contains(cosmosText, StringComparison.Ordinal));
        }
    }

    /// <summary>The store over one container, recording the waits it asks for instead of sleeping.</summary>
    private static CosmosDbEndpointMetadataStore StoreOver(RecordingCosmosContainerAdapter container, List<TimeSpan> waits, ILogger? logger = null) =>
        StoreOver(
            container,
            delay =>
            {
                waits.Add(delay);
                return Task.CompletedTask;
            },
            logger);

    private static CosmosDbEndpointMetadataStore StoreOver(RecordingCosmosContainerAdapter container, Func<TimeSpan, Task> wait, ILogger? logger = null) =>
        new(
            () => Task.FromResult<ICosmosContainerAdapter>(container),
            () => Task.FromResult<ICosmosContainerAdapter>(container),
            logger,
            wait);

    private sealed record CapturedEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyList<KeyValuePair<string, object?>> Values);

    private sealed class CapturingLogger : ILogger
    {
        public List<CapturedEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(new CapturedEntry(
                logLevel,
                formatter(state, exception),
                exception,
                state as IReadOnlyList<KeyValuePair<string, object?>> ?? Array.Empty<KeyValuePair<string, object?>>()));
    }

    [TestMethod]
    public async Task SetHeartbeat_outlasts_a_writer_that_wins_five_races_in_a_row()
    {
        // The failure seen on the live store: another writer whose read-then-replace cycle is as
        // long as the heartbeat's replaces the document just before each heartbeat replace, five
        // times running, and is then done.
        const int lostRaces = 5;
        var container = new RecordingCosmosContainerAdapter();
        for (var i = 0; i <= lostRaces; i++)
        {
            container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, EndpointOwner = $"Owner-{i}", _etag = $"\"e{i}\"" }), $"\"e{i}\""));
            if (i < lostRaces)
            {
                container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
            }
        }

        var waits = new List<TimeSpan>();
        var store = StoreOver(container, waits);

        var ok = await store.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-1",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId);

        Assert.IsTrue(ok);
        Assert.AreEqual(lostRaces, waits.Count, "It waits after each lost race, which is what lets the other writer finish.");
        Assert.AreEqual(lostRaces + 1, container.ReadCount);
        Assert.AreEqual($"\"e{lostRaces}\"", container.CapturedRequestOptions[^1]!.IfMatchEtag);
        var written = (EndpointMetadata)container.UpsertedItems.Single()!;
        Assert.AreEqual($"Owner-{lostRaces}", written.EndpointOwner, "The heartbeat is applied to the other writer's last version, not over it.");
        Assert.IsTrue(written.Heartbeats!.Any(h => h.MessageId == "hb-1"));
    }
}
