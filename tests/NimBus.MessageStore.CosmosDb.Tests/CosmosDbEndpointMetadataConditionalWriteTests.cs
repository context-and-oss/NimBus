#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
    public async Task SetHeartbeat_retries_on_412_and_throws_after_five_attempts()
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

        // 5 consecutive 412s must throw the last CosmosException.
        var exhaustingAdapter = new RecordingCosmosClientAdapter();
        var exhaustingContainer = exhaustingAdapter.Container(MetadataContainer);
        for (var i = 0; i < 5; i++)
        {
            exhaustingContainer.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, _etag = $"\"e{i}\"" }), $"\"e{i}\""));
            exhaustingContainer.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
        }

        var exhaustingClient = new CosmosDbClient(exhaustingAdapter);
        var ex = await Assert.ThrowsExactlyAsync<CosmosException>(() => exhaustingClient.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-2",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId));
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, ex.StatusCode);
        Assert.AreEqual(5, exhaustingContainer.ReadCount);
    }

    [TestMethod]
    public async Task SetHeartbeat_outlasts_a_writer_that_wins_five_races_in_a_row()
    {
        // The failure seen on the live store: another writer whose read-then-replace cycle is as
        // long as the heartbeat's replaces the document just before each heartbeat replace, five
        // times running, and is then done.
        const int lostRaces = 5;
        var adapter = new RecordingCosmosClientAdapter();
        var container = adapter.Container(MetadataContainer);
        for (var i = 0; i <= lostRaces; i++)
        {
            container.ScriptedReads.Enqueue((JObject.FromObject(new { id = EndpointId, EndpointOwner = $"Owner-{i}", _etag = $"\"e{i}\"" }), $"\"e{i}\""));
            if (i < lostRaces)
            {
                container.ScriptedUpsertFailures.Enqueue(RecordingCosmosContainerAdapter.PreconditionFailed());
            }
        }

        var client = new CosmosDbClient(adapter);

        var ok = await client.SetHeartbeat(new Heartbeat
        {
            MessageId = "hb-1",
            StartTime = DateTime.UtcNow,
            EndpointHeartbeatStatus = HeartbeatStatus.On,
        }, EndpointId);

        Assert.IsTrue(ok);
        Assert.AreEqual(lostRaces + 1, container.ReadCount);
        Assert.AreEqual($"\"e{lostRaces}\"", container.CapturedRequestOptions[^1]!.IfMatchEtag);
        var written = (EndpointMetadata)container.UpsertedItems.Single()!;
        Assert.AreEqual($"Owner-{lostRaces}", written.EndpointOwner, "The heartbeat is applied to the other writer's last version, not over it.");
        Assert.IsTrue(written.Heartbeats!.Any(h => h.MessageId == "hb-1"));
    }
}
