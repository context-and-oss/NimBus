#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Extensions.Identity;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Constants;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Hubs;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AgentApiKeys;
using NimBus.WebApp.Services.DashboardTokens;
using NimBus.WebApp.Services.Heartbeat;
using StoreHeartbeat = NimBus.MessageStore.States.Heartbeat;
using StoreHeartbeatSettings = NimBus.MessageStore.States.HeartbeatSettings;

namespace NimBus.WebApp.Tests;

/// <summary>
/// End-to-end and concurrency regression tests for <see cref="GridEventsHub"/> role-based
/// admission, per-endpoint / site-wide broadcast scoping across all broadcasters, and
/// open-connection role-change reconciliation.
/// </summary>
[TestClass]
public sealed class GridEventsHubRoleAuthorizationTests
{
    private const string EndpointA = "OrderEndpoint";
    private const string EndpointB = "BillingEndpoint";
    private const string NoRoleUser = "norole@example.com";
    private const string PiiOnlyUser = "piionly@example.com";
    private const string ReaderAUser = "readera@example.com";
    private const string ReaderBUser = "readerb@example.com";
    private const string MultiEndpointReaderUser = "readerab@example.com";
    private const string SiteReaderUser = "sitereader@example.com";
    private const string SiteOwnerUser = "siteowner@example.com";
    private const string CodeAssignedOid = "oid-code-assigned-a";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    // ── Entry authorization (401 / 403 / 200) ────────────────────────────────

    [TestMethod]
    public async Task Authenticated_user_with_no_role_receives_403_and_cannot_connect()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        // Direct negotiate POST must return explicit HTTP 403 (not 500 or 302).
        using var httpClient = harness.CreateHttpClient(NoRoleUser);
        using var negotiateResponse = await httpClient.PostAsync(
            AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1",
            new StringContent(string.Empty));
        Assert.AreEqual(HttpStatusCode.Forbidden, negotiateResponse.StatusCode,
            "Authenticated user with no NimBus role must receive HTTP 403 on hub negotiate.");

        // HubConnection.StartAsync must specifically surface HTTP 403.
        await using var connection = harness.BuildHubConnection(NoRoleUser);
        var received = new ConcurrentQueue<string>();
        connection.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => received.Enqueue($"ep:{p.EndpointId}"));
        connection.On<string>(EventSignalNames.HeartbeatUpdate, id => received.Enqueue($"hb:{id}"));
        connection.On<string>(EventSignalNames.ServiceHealthUpdate, id => received.Enqueue($"svc:{id}"));

        var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => connection.StartAsync());
        Assert.AreEqual(HttpStatusCode.Forbidden, ex.StatusCode,
            $"Expected HTTP 403 on StartAsync for no-role user; got {ex.StatusCode} ({ex.Message}).");
        Assert.AreEqual(0, harness.Registry.ConnectedCount, "Rejected connection must not be registered.");

        await harness.Broadcaster.RequestAsync(EndpointA);
        await harness.StorageHook.PostStoragehookHeartbeatAsync(EndpointA);
        await harness.StorageHook.PostStoragehookServicehealthAsync(NimBus.Core.Messages.Constants.ResolverId);
        Assert.IsTrue(received.IsEmpty, "Rejected user must receive zero broadcasts.");
    }

    [TestMethod]
    public async Task PiiReader_only_principal_receives_403_and_cannot_connect()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        using var httpClient = harness.CreateHttpClient(PiiOnlyUser);
        using var response = await httpClient.PostAsync(
            AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1",
            new StringContent(string.Empty));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode,
            "PiiReader alone must not grant admission to GridEventsHub.");
    }

    // ── Broadcast scoping across storage hooks, broadcaster, and HeartbeatService ──

    [TestMethod]
    public async Task Endpoint_reader_A_receives_only_A_while_reader_B_forces_B_broadcast()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        await using var connA = harness.BuildHubConnection(ReaderAUser);
        await using var connB = harness.BuildHubConnection(ReaderBUser);
        var receivedA = new ConcurrentQueue<string>();
        var receivedB = new ConcurrentQueue<string>();

        var gotAEndpoint = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotBEndpoint = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotAHeartbeat = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotBHeartbeat = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        connA.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p =>
        {
            receivedA.Enqueue($"ep:{p.EndpointId}");
            gotAEndpoint.TrySetResult(p.EndpointId);
        });
        connA.On<string>(EventSignalNames.HeartbeatUpdate, id =>
        {
            receivedA.Enqueue($"hb:{id}");
            gotAHeartbeat.TrySetResult(id);
        });
        connA.On<string>(EventSignalNames.ServiceHealthUpdate, id => receivedA.Enqueue($"svc:{id}"));

        connB.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p =>
        {
            receivedB.Enqueue($"ep:{p.EndpointId}");
            gotBEndpoint.TrySetResult(p.EndpointId);
        });
        connB.On<string>(EventSignalNames.HeartbeatUpdate, id =>
        {
            receivedB.Enqueue($"hb:{id}");
            gotBHeartbeat.TrySetResult(id);
        });
        connB.On<string>(EventSignalNames.ServiceHealthUpdate, id => receivedB.Enqueue($"svc:{id}"));

        await connA.StartAsync();
        await connB.StartAsync();
        await harness.WaitForConnectedCountAsync(2);

        // Trigger B first (reader B is connected, so EndpointUpdateBroadcaster actually recounts & broadcasts B!)
        await harness.Broadcaster.RequestAsync(EndpointB);
        await harness.StorageHook.PostStoragehookHeartbeatAsync(EndpointB);
        await harness.StorageHook.PostStoragehookServicehealthAsync(NimBus.Core.Messages.Constants.ResolverId);

        Assert.AreEqual(EndpointB, await gotBEndpoint.Task.WaitAsync(Guard));
        Assert.AreEqual(EndpointB, await gotBHeartbeat.Task.WaitAsync(Guard));

        // Now trigger A so we have a deterministic barrier proving prior server sends drained.
        await harness.Broadcaster.RequestAsync(EndpointA);
        await harness.StorageHook.PostStoragehookHeartbeatAsync(EndpointA);

        Assert.AreEqual(EndpointA, await gotAEndpoint.Task.WaitAsync(Guard));
        Assert.AreEqual(EndpointA, await gotAHeartbeat.Task.WaitAsync(Guard));

        CollectionAssert.AreEquivalent(
            new[] { $"ep:{EndpointA}", $"hb:{EndpointA}" },
            receivedA.ToArray(),
            "Reader A must receive only endpoint A updates and never endpoint B or service health.");
        CollectionAssert.AreEquivalent(
            new[] { $"ep:{EndpointB}", $"hb:{EndpointB}" },
            receivedB.ToArray(),
            "Reader B must receive only endpoint B updates and never endpoint A or service health.");
    }

    [TestMethod]
    public async Task Site_reader_receives_all_endpoint_updates_heartbeats_and_service_health()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        await using var conn = harness.BuildHubConnection(SiteReaderUser);
        var received = new ConcurrentQueue<string>();
        var gotServiceHealth = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        conn.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => received.Enqueue($"ep:{p.EndpointId}"));
        conn.On<string>(EventSignalNames.HeartbeatUpdate, id => received.Enqueue($"hb:{id}"));
        conn.On<string>(EventSignalNames.ServiceHealthUpdate, id =>
        {
            received.Enqueue($"svc:{id}");
            gotServiceHealth.TrySetResult(id);
        });

        await conn.StartAsync();
        await harness.WaitForConnectedCountAsync(1);

        await harness.Broadcaster.RequestAsync(EndpointA);
        await harness.Broadcaster.RequestAsync(EndpointB);
        await harness.StorageHook.PostStoragehookHeartbeatAsync(EndpointA);
        await harness.StorageHook.PostStoragehookHeartbeatAsync(EndpointB);
        await harness.StorageHook.PostStoragehookServicehealthAsync(NimBus.Core.Messages.Constants.ResolverId);

        Assert.AreEqual(NimBus.Core.Messages.Constants.ResolverId, await gotServiceHealth.Task.WaitAsync(Guard));

        // Wait until all 5 expected events have arrived on the connection.
        await WaitUntilAsync(() => received.Count >= 5, "all 5 site-reader updates");

        CollectionAssert.AreEquivalent(
            new[]
            {
                $"ep:{EndpointA}",
                $"ep:{EndpointB}",
                $"hb:{EndpointA}",
                $"hb:{EndpointB}",
                $"svc:{NimBus.Core.Messages.Constants.ResolverId}",
            },
            received.ToArray());
    }

    [TestMethod]
    public async Task HeartbeatService_scopes_all_zero_arg_broadcasts_and_deduplicates_multi_endpoint_readers()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        await using var connA = harness.BuildHubConnection(ReaderAUser);
        await using var connB = harness.BuildHubConnection(ReaderBUser);
        await using var connAB = harness.BuildHubConnection(MultiEndpointReaderUser);
        await using var connSite = harness.BuildHubConnection(SiteReaderUser);

        var hbA = 0;
        var hbB = 0;
        var hbAB = 0;
        var hbSite = 0;
        var svcA = 0;
        var svcB = 0;
        var svcAB = 0;
        var svcSite = 0;

        connA.On(EventSignalNames.HeartbeatUpdate, () => Interlocked.Increment(ref hbA));
        connB.On(EventSignalNames.HeartbeatUpdate, () => Interlocked.Increment(ref hbB));
        connAB.On(EventSignalNames.HeartbeatUpdate, () => Interlocked.Increment(ref hbAB));
        connSite.On(EventSignalNames.HeartbeatUpdate, () => Interlocked.Increment(ref hbSite));

        connA.On(EventSignalNames.ServiceHealthUpdate, () => Interlocked.Increment(ref svcA));
        connB.On(EventSignalNames.ServiceHealthUpdate, () => Interlocked.Increment(ref svcB));
        connAB.On(EventSignalNames.ServiceHealthUpdate, () => Interlocked.Increment(ref svcAB));
        connSite.On(EventSignalNames.ServiceHealthUpdate, () => Interlocked.Increment(ref svcSite));

        await connA.StartAsync();
        await connB.StartAsync();
        await connAB.StartAsync();
        await connSite.StartAsync();
        await harness.WaitForConnectedCountAsync(4);

        var sweptServiceHealthStore = new SweepingServiceHealthStore(harness.Store);
        var heartbeatService = harness.CreateHeartbeatService(sweptServiceHealthStore);

        // 1. SetSettingsAsync -> site readers ONLY.
        await heartbeatService.SetSettingsAsync(new StoreHeartbeatSettings { Enabled = true, IntervalSeconds = 60, TimeoutSeconds = 10 });
        await WaitUntilAsync(() => Volatile.Read(ref hbSite) == 1, "site settings heartbeat update");

        // 2. SetEndpointEnabledAsync(EndpointB) -> B, AB, Site ONLY (NOT A).
        await heartbeatService.SetEndpointEnabledAsync(EndpointB, true);
        await WaitUntilAsync(() => Volatile.Read(ref hbB) == 1 && Volatile.Read(ref hbAB) == 1 && Volatile.Read(ref hbSite) == 2,
            "endpoint B enable update");

        // 3. ProbeResolverAsync -> servicehealthupdate to Site ONLY.
        Assert.IsTrue(await heartbeatService.ProbeResolverAsync());
        await WaitUntilAsync(() => Volatile.Read(ref svcSite) == 1, "resolver probe service health update");

        // 4. SendHeartbeatsAsync(force: true) probes both A and B ->
        //    A gets +1, B gets +1, AB gets +1 (DEDUPLICATED, NOT +2!), Site gets +1.
        Assert.AreEqual(2, await heartbeatService.SendHeartbeatsAsync(force: true));
        await WaitUntilAsync(() =>
            Volatile.Read(ref hbA) == 1
            && Volatile.Read(ref hbB) == 2
            && Volatile.Read(ref hbAB) == 2
            && Volatile.Read(ref hbSite) == 3,
            "batch send heartbeats update");

        // 5. SweepTimeoutsAsync sweeps both A and B plus an expired Resolver probe ->
        //    heartbeatupdate: A +1, B +1, AB +1 (deduplicated!), Site +1;
        //    servicehealthupdate: Site +1 ONLY (bringing svcSite to exactly 2).
        var stale = DateTime.UtcNow.AddMinutes(-10);
        await harness.Store.SetHeartbeat(new StoreHeartbeat
        {
            MessageId = "stale-a",
            StartTime = stale,
            ReceivedTime = stale,
            EndTime = stale,
            EndpointHeartbeatStatus = HeartbeatStatus.Pending,
        }, EndpointA);
        await harness.Store.SetHeartbeat(new StoreHeartbeat
        {
            MessageId = "stale-b",
            StartTime = stale,
            ReceivedTime = stale,
            EndTime = stale,
            EndpointHeartbeatStatus = HeartbeatStatus.Pending,
        }, EndpointB);
        sweptServiceHealthStore.NextSweptServices = [NimBus.Core.Messages.Constants.ResolverId];
        await harness.Store.SetHeartbeatSettings(new StoreHeartbeatSettings { Enabled = true, IntervalSeconds = 60, TimeoutSeconds = 5 });

        var swept = await heartbeatService.SweepTimeoutsAsync();
        Assert.AreEqual(3, swept, "Sweep must settle both expired endpoints and the expired Resolver probe.");
        await WaitUntilAsync(() =>
            Volatile.Read(ref hbA) == 2
            && Volatile.Read(ref hbB) == 3
            && Volatile.Read(ref hbAB) == 3
            && Volatile.Read(ref hbSite) == 4
            && Volatile.Read(ref svcSite) == 2,
            "sweep heartbeat and service-health updates");

        // Deterministic barrier: send one endpoint update to each endpoint reader and await it
        // to prove all prior frames on every connection have been delivered.
        var barrierA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrierAB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connA.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => barrierA.TrySetResult(p.EndpointId));
        connB.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => barrierB.TrySetResult(p.EndpointId));
        connAB.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => barrierAB.TrySetResult(p.EndpointId));
        await harness.Broadcaster.RequestAsync(EndpointA);
        await harness.Broadcaster.RequestAsync(EndpointB);
        Assert.AreEqual(EndpointA, await barrierA.Task.WaitAsync(Guard));
        Assert.AreEqual(EndpointB, await barrierB.Task.WaitAsync(Guard));
        await barrierAB.Task.WaitAsync(Guard);

        Assert.AreEqual(2, Volatile.Read(ref hbA), "Reader A should receive only the Send and Sweep for A (not SetSettings or B enable).");
        Assert.AreEqual(3, Volatile.Read(ref hbB), "Reader B should receive B enable, Send, and Sweep.");
        Assert.AreEqual(3, Volatile.Read(ref hbAB), "Multi-endpoint reader AB must receive deduplicated single notifications on batch Send and Sweep.");
        Assert.AreEqual(4, Volatile.Read(ref hbSite), "Site reader should receive SetSettings, B enable, Send, and Sweep.");
        Assert.AreEqual(0, Volatile.Read(ref svcA), "Endpoint A reader must never receive servicehealthupdate.");
        Assert.AreEqual(0, Volatile.Read(ref svcB), "Endpoint B reader must never receive servicehealthupdate.");
        Assert.AreEqual(0, Volatile.Read(ref svcAB), "Multi-endpoint reader must never receive servicehealthupdate.");
        Assert.AreEqual(2, Volatile.Read(ref svcSite), "Site reader must receive exactly the ProbeResolver and SweepTimeouts servicehealthupdate notifications.");
    }

    // ── Open-connection role changes ─────────────────────────────────────────

    [TestMethod]
    public async Task Site_reader_downgraded_to_endpoint_A_reader_while_connected_loses_B_and_service_health()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        await using var conn = harness.BuildHubConnection(SiteReaderUser);
        await using var connB = harness.BuildHubConnection(ReaderBUser);
        var received = new ConcurrentQueue<string>();
        var bReceivedAfterDowngrade = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aReceivedAfterDowngrade = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        conn.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p =>
        {
            received.Enqueue($"ep:{p.EndpointId}");
            if (p.EndpointId == EndpointA)
                aReceivedAfterDowngrade.TrySetResult(p.EndpointId);
        });
        conn.On<string>(EventSignalNames.ServiceHealthUpdate, id => received.Enqueue($"svc:{id}"));
        connB.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p =>
        {
            if (p.EndpointId == EndpointB)
                bReceivedAfterDowngrade.TrySetResult(p.EndpointId);
        });

        await conn.StartAsync();
        await connB.StartAsync();
        await harness.WaitForConnectedCountAsync(2);

        // Downgrade SiteReaderUser via the real AccessControlImplementation: grant Endpoint A Reader,
        // then revoke Site Reader.
        var acController = harness.CreateAccessControlController(SiteOwnerUser);
        await acController.PostEndpointAccessControlRoleAsync(
            new RoleEntry { Entry = SiteReaderUser, Role = RoleEntryRole.Reader },
            EndpointA);
        await acController.DeleteAccessControlRoleAsync(
            new RoleEntry { Entry = SiteReaderUser, Role = RoleEntryRole.Reader });

        Assert.AreEqual(HubConnectionState.Connected, conn.State,
            "Downgraded user still holds endpoint A Reader and should stay connected.");

        // Broadcast B (Reader B forces actual delivery) + service health, then A as barrier.
        await harness.Broadcaster.RequestAsync(EndpointB);
        await harness.StorageHook.PostStoragehookServicehealthAsync(NimBus.Core.Messages.Constants.ResolverId);
        Assert.AreEqual(EndpointB, await bReceivedAfterDowngrade.Task.WaitAsync(Guard));

        await harness.Broadcaster.RequestAsync(EndpointA);
        Assert.AreEqual(EndpointA, await aReceivedAfterDowngrade.Task.WaitAsync(Guard));

        CollectionAssert.AreEqual(
            new[] { $"ep:{EndpointA}" },
            received.ToArray(),
            "Downgraded site reader must receive only endpoint A and no longer receive endpoint B or service health.");
    }

    [TestMethod]
    public async Task Endpoint_reader_losing_final_grant_while_connected_is_aborted_and_receives_nothing()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        await using var connA = harness.BuildHubConnection(ReaderAUser);
        await using var connSite = harness.BuildHubConnection(SiteReaderUser);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedAfterRevoke = new ConcurrentQueue<string>();
        var siteReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        connA.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        connA.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => receivedAfterRevoke.Enqueue(p.EndpointId));
        connSite.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p => siteReceived.TrySetResult(p.EndpointId));

        await connA.StartAsync();
        await connSite.StartAsync();
        await harness.WaitForConnectedCountAsync(2);

        // Revoke ReaderAUser's only grant via AccessControlImplementation.
        var acController = harness.CreateAccessControlController(SiteOwnerUser);
        await acController.DeleteEndpointAccessControlRoleAsync(
            new RoleEntry { Entry = ReaderAUser, Role = RoleEntryRole.Reader },
            EndpointA);

        Assert.AreEqual(1, harness.Registry.ConnectedCount,
            "Fully revoked connection must be immediately removed from the registry.");

        await closed.Task.WaitAsync(Guard);

        // Subsequent broadcast for A reaches site reader, NEVER the revoked client.
        await harness.Broadcaster.RequestAsync(EndpointA);
        Assert.AreEqual(EndpointA, await siteReceived.Task.WaitAsync(Guard));
        Assert.IsTrue(receivedAfterRevoke.IsEmpty, "Fully revoked connection must receive zero broadcasts.");

        // Fresh negotiate attempt after revocation returns HTTP 403.
        using var client = harness.CreateHttpClient(ReaderAUser);
        using var response = await client.PostAsync(
            AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1",
            new StringContent(string.Empty));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task Endpoint_reader_granted_new_endpoint_while_connected_starts_receiving_its_updates()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        await using var connA = harness.BuildHubConnection(ReaderAUser);
        var receivedB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connA.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p =>
        {
            if (p.EndpointId == EndpointB)
                receivedB.TrySetResult(p.EndpointId);
        });

        await connA.StartAsync();
        await harness.WaitForConnectedCountAsync(1);

        // Grant Endpoint B Reader while connected.
        var acController = harness.CreateAccessControlController(SiteOwnerUser);
        await acController.PostEndpointAccessControlRoleAsync(
            new RoleEntry { Entry = ReaderAUser, Role = RoleEntryRole.Reader },
            EndpointB);

        await harness.Broadcaster.RequestAsync(EndpointB);
        Assert.AreEqual(EndpointB, await receivedB.Task.WaitAsync(Guard));
    }

    // ── Deterministic concurrency & freshness tests ──────────────────────────

    [TestMethod]
    public async Task Paused_registration_during_concurrent_revocation_reloads_fresh_snapshot_and_rejects()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        var innerSnapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var barrier = new GatedSnapshotProvider(innerSnapshots);
        var resolver = new EndpointAccessResolver(
            new StorageHookWebhookKeyTests.FakePlatform(EndpointA),
            new ConfigurationBuilder().Build(),
            NullLogger<EndpointAccessResolver>.Instance);
        using var registry = new GridEventsHubConnectionRegistry(
            barrier,
            resolver,
            NullLogger<GridEventsHubConnectionRegistry>.Instance);

        // Pause the first GetFreshSnapshotAsync call inside RegisterConnectionAsync.
        barrier.ArmFreshSnapshotGate();
        var identity = HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser));
        var registerTask = registry.RegisterConnectionAsync("conn-race", identity, () => { });

        await barrier.FreshSnapshotEntered.Task.WaitAsync(Guard);

        // While registration is paused holding pre-revocation snapshot S1, revoke access in store
        // and run ReconcileAsync to completion.
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList());
        innerSnapshots.Invalidate();
        await registry.ReconcileAsync();

        // Release paused registration (which returns stale S1); it must detect the epoch change,
        // reload fresh S2, and refuse registration.
        barrier.ReleaseFreshSnapshot();
        var registered = await registerTask.WaitAsync(Guard);

        Assert.IsFalse(registered, "Registration paused across a revocation must never commit stale permissions.");
        Assert.AreEqual(0, registry.ConnectedCount);
        Assert.AreEqual(0, registry.GetConnectionIdsForEndpoint(EndpointA).Count);
        innerSnapshots.Dispose();
    }

    [TestMethod]
    public async Task Admission_after_idle_period_bypasses_warm_cache_and_rejects_peer_revoked_user()
    {
        await using var harness = await RoleHubTestHarness.CreateAsync();

        // Warm the 45-second ACL cache while no hub clients are connected (idle registry).
        var snapshotProvider = harness.Host.Services.GetRequiredService<IAccessControlSnapshotProvider>();
        var warmed = await snapshotProvider.GetSnapshotAsync();
        Assert.IsTrue(warmed.Endpoints.ContainsKey(EndpointA));
        Assert.AreEqual(0, harness.Registry.ConnectedCount);

        // Simulate a peer instance revoking ReaderAUser directly in the store WITHOUT invalidating
        // this instance's cache.
        await harness.Store.SetEndpointAccessControl(EndpointA, new AccessControlList());

        // Both negotiate and direct registration must reload a fresh snapshot and refuse admission.
        using var client = harness.CreateHttpClient(ReaderAUser);
        using var response = await client.PostAsync(
            AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1",
            new StringContent(string.Empty));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode,
            "Hub admission after inactivity must bypass the warm 45s cache and reject peer-revoked users.");

        var registered = await harness.Registry.RegisterConnectionAsync(
            "conn-idle-revoked",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () => { });
        Assert.IsFalse(registered);
    }

    [TestMethod]
    public async Task Absolute_identity_lifetime_expires_open_connection_even_when_claim_grant_remains()
    {
        var store = new InMemoryMessageStore();
        using var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var resolver = new EndpointAccessResolver(
            new StorageHookWebhookKeyTests.FakePlatform(EndpointA),
            new ConfigurationBuilder().Build(),
            NullLogger<EndpointAccessResolver>.Instance);
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero));
        var maxLifetime = TimeSpan.FromMinutes(30);
        using var registry = new GridEventsHubConnectionRegistry(
            snapshots,
            resolver,
            NullLogger<GridEventsHubConnectionRegistry>.Instance,
            fakeTime,
            maxLifetime);

        var aborted = false;
        var identity = HubPrincipalIdentity.FromPrincipal(CreateCompatAdminPrincipal("admin@example.com"));
        Assert.IsTrue(await registry.RegisterConnectionAsync("conn-claim-admin", identity, () => aborted = true));
        Assert.AreEqual(1, registry.GetSiteReaderConnectionIds().Count);

        // Before the absolute identity lifetime elapses, the connection stays active.
        fakeTime.Advance(TimeSpan.FromMinutes(29));
        await registry.ReconcileAsync();
        Assert.IsFalse(aborted);
        Assert.AreEqual(1, registry.GetSiteReaderConnectionIds().Count);

        // Once the absolute lifetime elapses, recipient selection excludes it immediately and
        // reconciliation removes and aborts it even though the claim-based grant is still valid.
        fakeTime.Advance(TimeSpan.FromMinutes(2));
        Assert.AreEqual(0, registry.GetSiteReaderConnectionIds().Count,
            "Expired connection must be excluded from broadcasts immediately once its identity lifetime elapses.");
        Assert.IsFalse(registry.HasSubscribersForEndpoint(EndpointA));

        await registry.ReconcileAsync();
        Assert.IsTrue(aborted, "Reconciliation must abort connections exceeding the absolute identity lifetime.");
        Assert.AreEqual(0, registry.ConnectedCount);
    }

    [TestMethod]
    public async Task Access_control_mutation_writes_audit_without_blocking_on_stalled_reconciliation_and_bounds_timeout()
    {
        var store = new InMemoryMessageStore();
        await store.SetSiteAccessControl(new AccessControlList { Owners = [SiteOwnerUser] });
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        using var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var platform = new StorageHookWebhookKeyTests.FakePlatform(EndpointA);
        var httpContext = new DefaultHttpContext { User = CreatePrincipal(SiteOwnerUser) };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var authz = new EndpointAuthorizationService(
            accessor,
            platform,
            NullLogger<EndpointAuthorizationService>.Instance,
            new ConfigurationBuilder().Build(),
            snapshots);

        var stalledRegistry = new StallingConnectionRegistry();
        var signallingAudit = new SignallingAuditLogService();
        var controller = new AccessControlImplementation(
            store,
            authz,
            snapshots,
            signallingAudit,
            platform,
            accessor,
            stalledRegistry,
            NullLogger<AccessControlImplementation>.Instance,
            reconciliationTimeout: TimeSpan.FromMilliseconds(200));

        var mutationTask = controller.DeleteEndpointAccessControlRoleAsync(
            new RoleEntry { Entry = ReaderAUser, Role = RoleEntryRole.Reader },
            EndpointA);

        // Wait for reconciliation to begin, then verify audit completed while reconciliation is still pending.
        await stalledRegistry.ReconcileStarted.Task.WaitAsync(Guard);
        await signallingAudit.AuditCompleted.Task.WaitAsync(Guard);
        Assert.IsFalse(stalledRegistry.ReconcileFinished,
            "Audit must complete independently while reconciliation is still pending.");

        // Bounded timeout must allow the API call to complete cleanly even if reconciliation stalls.
        var result = await mutationTask.WaitAsync(Guard);
        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.OkObjectResult>(result.Result);
        Assert.IsTrue(stalledRegistry.ReconcileFinished);
        Assert.IsTrue(stalledRegistry.ObservedTimeout, "Stalled reconciliation must hit its bounded timeout.");
    }

    [TestMethod]
    public async Task Mutation_reconciliation_timeout_fails_closed_for_store_backed_connections_and_retains_compat_admins()
    {
        var store = new PausableAccessControlStore();
        await store.SetSiteAccessControl(new AccessControlList { Owners = [SiteOwnerUser] });
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        var platform = new StorageHookWebhookKeyTests.FakePlatform(EndpointA);
        var config = new ConfigurationBuilder().Build();
        // Snapshot provider timeout (10s) is longer than the mutation's 150ms wait budget.
        using var snapshots = new AccessControlSnapshotProvider(
            store,
            NullLogger<AccessControlSnapshotProvider>.Instance,
            freshReadTimeout: TimeSpan.FromSeconds(10));
        var resolver = new EndpointAccessResolver(platform, config, NullLogger<EndpointAccessResolver>.Instance);
        using var registry = new GridEventsHubConnectionRegistry(
            snapshots,
            resolver,
            NullLogger<GridEventsHubConnectionRegistry>.Instance);

        var storeReaderAborted = false;
        var compatAdminAborted = false;
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-store-reader",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () => storeReaderAborted = true));
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-compat-admin",
            HubPrincipalIdentity.FromPrincipal(CreateCompatAdminPrincipal("admin@example.com")),
            () => compatAdminAborted = true));

        var httpContext = new DefaultHttpContext { User = CreatePrincipal(SiteOwnerUser) };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var authz = new EndpointAuthorizationService(
            accessor,
            platform,
            NullLogger<EndpointAuthorizationService>.Instance,
            config,
            snapshots);
        var controller = new AccessControlImplementation(
            store,
            authz,
            snapshots,
            new NoOpAuditLogService(),
            platform,
            accessor,
            registry,
            NullLogger<AccessControlImplementation>.Instance,
            reconciliationTimeout: TimeSpan.FromMilliseconds(150));

        // Pause subsequent ACL reads right after the mutation writes to the store so reconciliation stalls.
        store.PauseReadsAfterNextWrite = true;

        var response = await controller.DeleteEndpointAccessControlRoleAsync(
            new RoleEntry { Entry = ReaderAUser, Role = RoleEntryRole.Reader },
            EndpointA).WaitAsync(Guard);

        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.OkObjectResult>(response.Result);
        Assert.IsTrue(storeReaderAborted,
            "When mutation reconciliation times out, unverified store-backed grants must fail closed immediately.");
        CollectionAssert.DoesNotContain(
            registry.GetConnectionIdsForEndpoint(EndpointA).ToArray(),
            "conn-store-reader",
            "Revoked store-backed connection must be excluded from recipients when the mutation returns.");
        Assert.IsFalse(compatAdminAborted, "Independently valid compat admin grant must remain connected.");
        CollectionAssert.Contains(registry.GetSiteReaderConnectionIds().ToArray(), "conn-compat-admin");

        // Release stalled reads and verify a subsequent reconciliation cleanly succeeds.
        store.ReleasePausedReads();
        await registry.ReconcileAsync().WaitAsync(Guard);
        CollectionAssert.Contains(registry.GetSiteReaderConnectionIds().ToArray(), "conn-compat-admin");
    }

    [TestMethod]
    public async Task Fresh_snapshot_behind_stalled_ordinary_refresh_returns_empty_within_bounded_timeout()
    {
        var hangingStore = new HangingAccessControlStore();
        using var snapshots = new AccessControlSnapshotProvider(
            hangingStore,
            NullLogger<AccessControlSnapshotProvider>.Instance,
            freshReadTimeout: TimeSpan.FromMilliseconds(150));

        // Start a blocked ordinary cache refresh that acquires _refreshLock first.
        var ordinaryTask = snapshots.GetSnapshotAsync();
        await hangingStore.ReadStarted.Task.WaitAsync(Guard);

        // Fresh snapshot waiting behind the stalled ordinary refresh must still fail closed
        // within the bounded deadline rather than hanging on _refreshLock.
        var fresh = await snapshots.GetFreshSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(fresh.Site);
        Assert.AreEqual(0, fresh.Endpoints.Count);

        // Ordinary refresh itself also completes within its bounded deadline.
        var ordinary = await ordinaryTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsNull(ordinary.Site);
    }

    [TestMethod]
    public async Task Ordinary_snapshot_lock_timeout_and_retry_respect_intervening_invalidation_and_deadline()
    {
        var store = new PausableAccessControlStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        using var snapshots = new AccessControlSnapshotProvider(
            store,
            NullLogger<AccessControlSnapshotProvider>.Instance,
            freshReadTimeout: TimeSpan.FromMilliseconds(150));

        // Warm the cache at generation 0.
        var initial = await snapshots.GetSnapshotAsync();
        Assert.IsTrue(initial.Endpoints.ContainsKey(EndpointA));

        // Start a fresh read that pauses while holding _refreshLock, then invalidate so an
        // ordinary GetSnapshotAsync() queues behind _refreshLock and times out after invalidation.
        store.ArmReadPause();
        var holder = snapshots.GetFreshSnapshotAsync();
        await store.ReadPaused.Task.WaitAsync(Guard);

        // Invalidate once to force ordinary GetSnapshotAsync() onto _refreshLock, then invalidate
        // AGAIN while it is waiting so generation advances past what it observed before locking.
        snapshots.Invalidate();
        var waitingOrdinary = snapshots.GetSnapshotAsync();
        snapshots.Invalidate();

        var timedOutSnapshot = await waitingOrdinary.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(0, timedOutSnapshot.Endpoints.Count,
            "Ordinary lock-timeout fallback must re-read _generation and return Empty after an intervening Invalidate().");

        store.ReleasePausedReads();
        await holder.WaitAsync(Guard);

        // Now verify an ordinary refresh does not start a second store read after its deadline
        // expires even when Invalidate() fires mid-flight.
        store.ResetReadCounts();
        store.ArmReadPause();
        snapshots.Invalidate();
        var timedOutRetry = snapshots.GetSnapshotAsync();
        await store.ReadPaused.Task.WaitAsync(Guard);
        snapshots.Invalidate();

        var retryResult = await timedOutRetry.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(0, retryResult.Endpoints.Count);
        Assert.AreEqual(1, store.SiteReadCount,
            "Ordinary refresh must not issue another store read once its deadline has expired.");

        store.ReleasePausedReads();
    }

    [TestMethod]
    public async Task Snapshot_provider_disposal_during_active_and_queued_reads_completes_cleanly_without_ObjectDisposedException()
    {
        var store = new PausableAccessControlStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });
        store.ArmReadPause();

        var snapshots = new AccessControlSnapshotProvider(
            store,
            NullLogger<AccessControlSnapshotProvider>.Instance,
            freshReadTimeout: TimeSpan.FromSeconds(10));

        // Start one active fresh read holding _refreshLock, and one queued fresh read waiting on _refreshLock.
        var activeRead = snapshots.GetFreshSnapshotAsync();
        await store.ReadPaused.Task.WaitAsync(Guard);
        var queuedRead = snapshots.GetFreshSnapshotAsync();

        // Dispose while both operations are active/queued — must not throw ObjectDisposedException.
        snapshots.Dispose();
        store.ReleasePausedReads();

        var first = await activeRead.WaitAsync(Guard);
        var second = await queuedRead.WaitAsync(Guard);
        Assert.IsNull(first.Site);
        Assert.AreEqual(0, first.Endpoints.Count);
        Assert.IsNull(second.Site);
        Assert.AreEqual(0, second.Endpoints.Count);
    }

    [TestMethod]
    public async Task Reconciliation_isolates_per_entry_resolver_failure_and_still_revokes_other_connections()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser, ReaderBUser] });
        await store.SetEndpointAccessControl(EndpointB, new AccessControlList { Readers = [SiteReaderUser] });

        using var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var innerResolver = new EndpointAccessResolver(
            new StorageHookWebhookKeyTests.FakePlatform(EndpointA, EndpointB),
            new ConfigurationBuilder().Build(),
            NullLogger<EndpointAccessResolver>.Instance);
        var faultingResolver = new FaultingEndpointAccessResolver(innerResolver);
        using var registry = new GridEventsHubConnectionRegistry(
            snapshots,
            faultingResolver,
            NullLogger<GridEventsHubConnectionRegistry>.Instance);

        var faultingAborted = false;
        var revokedAborted = false;
        var healthyAborted = false;

        Assert.IsTrue(await registry.RegisterConnectionAsync("conn-fault", HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)), () => faultingAborted = true));
        Assert.IsTrue(await registry.RegisterConnectionAsync("conn-revoked", HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderBUser)), () => revokedAborted = true));
        Assert.IsTrue(await registry.RegisterConnectionAsync("conn-healthy", HubPrincipalIdentity.FromPrincipal(CreatePrincipal(SiteReaderUser)), () => healthyAborted = true));

        // Revoke ReaderBUser and cause resolver to throw for ReaderAUser only.
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });
        faultingResolver.ThrowForEmail = ReaderAUser;

        await registry.ReconcileAsync();

        Assert.IsTrue(faultingAborted, "A connection whose role resolution throws must fail closed and be aborted.");
        Assert.IsTrue(revokedAborted, "A resolver failure on one connection must never block revoking other connections in the batch.");
        Assert.IsFalse(healthyAborted, "Unaffected authorized connections must stay connected.");
        Assert.AreEqual(1, registry.ConnectedCount);
    }

    [TestMethod]
    public async Task Fresh_snapshot_cancels_and_times_out_promptly_when_store_read_hangs()
    {
        var hangingStore = new HangingAccessControlStore();
        using var snapshots = new AccessControlSnapshotProvider(
            hangingStore,
            NullLogger<AccessControlSnapshotProvider>.Instance,
            freshReadTimeout: TimeSpan.FromMilliseconds(150));

        // 1. Caller cancellation interrupts a hung store read immediately.
        using var cts = new CancellationTokenSource();
        var cancelledTask = snapshots.GetFreshSnapshotAsync(cts.Token);
        await hangingStore.ReadStarted.Task.WaitAsync(Guard);
        cts.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => cancelledTask.WaitAsync(Guard));

        // 2. Without caller cancellation, fresh read times out and fails closed to Empty.
        var timedOut = await snapshots.GetFreshSnapshotAsync().WaitAsync(Guard);
        Assert.IsNull(timedOut.Site);
        Assert.AreEqual(0, timedOut.Endpoints.Count);
    }

    [TestMethod]
    public async Task Hub_OnConnectedAsync_exception_cleans_up_registered_connection_and_disposal_during_in_flight_reconcile_is_safe()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        var innerSnapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var barrier = new GatedSnapshotProvider(innerSnapshots);
        var resolver = new EndpointAccessResolver(
            new StorageHookWebhookKeyTests.FakePlatform(EndpointA),
            new ConfigurationBuilder().Build(),
            NullLogger<EndpointAccessResolver>.Instance);
        var registry = new GridEventsHubConnectionRegistry(
            barrier,
            resolver,
            NullLogger<GridEventsHubConnectionRegistry>.Instance);

        // 1. Exercise GridEventsHub.OnConnectedAsync catch-block cleanup when base.OnConnectedAsync throws.
        var failingHub = new ThrowingBaseGridEventsHub(registry);
        failingHub.SetTestContext(new StubHubCallerContext("conn-throws", CreatePrincipal(ReaderAUser)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => failingHub.OnConnectedAsync());
        Assert.AreEqual(0, registry.ConnectedCount, "Registry entry must be removed when OnConnectedAsync throws.");

        // 2. Dispose registry and snapshot provider while a reconciliation is in flight — must not throw ObjectDisposedException.
        Assert.IsTrue(await registry.RegisterConnectionAsync("conn-dispose", HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)), () => { }));
        barrier.ArmFreshSnapshotGate();
        var inFlight = registry.ReconcileAsync();
        await barrier.FreshSnapshotEntered.Task.WaitAsync(Guard);

        registry.Dispose();
        innerSnapshots.Dispose();
        barrier.ReleaseFreshSnapshot();
        await inFlight.WaitAsync(Guard);
    }

    [TestMethod]
    public async Task Older_reconciliation_completing_after_newer_revocation_never_restores_revoked_access()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        var innerSnapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var barrier = new GatedSnapshotProvider(innerSnapshots);
        var resolver = new EndpointAccessResolver(
            new StorageHookWebhookKeyTests.FakePlatform(EndpointA),
            new ConfigurationBuilder().Build(),
            NullLogger<EndpointAccessResolver>.Instance);
        using var registry = new GridEventsHubConnectionRegistry(
            barrier,
            resolver,
            NullLogger<GridEventsHubConnectionRegistry>.Instance);

        var aborted = false;
        var identity = HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser));
        Assert.IsTrue(await registry.RegisterConnectionAsync("conn-1", identity, () => aborted = true));

        // Start older reconciliation R1 and pause its GetFreshSnapshotAsync after it has captured
        // the pre-revocation snapshot S1.
        barrier.ArmFreshSnapshotGate();
        var olderReconcile = registry.ReconcileAsync();
        await barrier.FreshSnapshotEntered.Task.WaitAsync(Guard);

        // Revoke ReaderAUser in store and trigger newer reconciliation R2 while R1 is paused.
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList());
        innerSnapshots.Invalidate();
        var newerReconcile = registry.ReconcileAsync();

        // Release R1 (which yields stale S1). R1 must notice the newer epoch, discard S1,
        // reload fresh S2, and revoke conn-1 instead of restoring S1.
        barrier.ReleaseFreshSnapshot();
        await Task.WhenAll(olderReconcile, newerReconcile).WaitAsync(Guard);

        Assert.IsTrue(aborted, "Connection must be aborted once the newer revocation is applied.");
        Assert.AreEqual(0, registry.ConnectedCount);
        Assert.AreEqual(0, registry.GetConnectionIdsForEndpoint(EndpointA).Count);
        innerSnapshots.Dispose();
    }

    [TestMethod]
    public async Task Peer_instance_revocation_converges_on_periodic_tick_despite_warm_cache_and_fails_closed_on_store_outage()
    {
        var store = new FaultInjectableAccessControlStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        var platform = new FakeRolePlatform(
            new FakeRoleEndpoint(EndpointA, [new FakeRoleAssignment(CodeAssignedOid)]),
            new FakeRoleEndpoint(EndpointB, []));
        var config = new ConfigurationBuilder().Build();
        using var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var resolver = new EndpointAccessResolver(platform, config, NullLogger<EndpointAccessResolver>.Instance);
        using var registry = new GridEventsHubConnectionRegistry(snapshots, resolver, NullLogger<GridEventsHubConnectionRegistry>.Instance);

        var storeReaderAborted = false;
        var compatAdminAborted = false;
        var codeAssignedAborted = false;

        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-store",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () => storeReaderAborted = true));
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-compat",
            HubPrincipalIdentity.FromPrincipal(CreateCompatAdminPrincipal("admin@example.com")),
            () => compatAdminAborted = true));
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-code",
            HubPrincipalIdentity.FromPrincipal(CreateOidPrincipal(CodeAssignedOid)),
            () => codeAssignedAborted = true));

        // Warm cache is still well within its 45s TTL; another instance revokes ReaderAUser
        // directly in the store WITHOUT calling snapshots.Invalidate() on this instance.
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList());

        // Advance the periodic reconciler by one 30s tick once ExecuteAsync has armed its timer.
        var fakeTime = new SignallingTimeProvider();
        using var service = new GridEventsHubReconciliationService(
            registry,
            fakeTime,
            NullLogger<GridEventsHubReconciliationService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await fakeTime.TimerArmed.WaitAsync(Guard);
            fakeTime.Advance(GridEventsHubReconciliationService.ReconciliationInterval);
            await WaitUntilAsync(() => storeReaderAborted, "periodic peer-instance revocation");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.IsTrue(storeReaderAborted, "Periodic reconciliation must bypass the warm 45s cache and revoke peer-revoked store readers.");
        Assert.IsFalse(compatAdminAborted, "Compat admin must remain connected.");
        Assert.IsFalse(codeAssignedAborted, "Code-defined RoleAssignment owner must remain connected.");

        // Re-grant and re-connect a store reader, then simulate a store outage during reconciliation.
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });
        snapshots.Invalidate();
        var storeReader2Aborted = false;
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-store-2",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () => storeReader2Aborted = true));

        store.ThrowOnRead = new InvalidOperationException("Simulated store outage");
        await registry.ReconcileAsync();

        Assert.IsTrue(storeReader2Aborted, "Failed fresh load must fail closed for store-backed grants.");
        Assert.IsFalse(compatAdminAborted, "Compat admin grant must survive a store outage.");
        Assert.IsFalse(codeAssignedAborted, "Code-defined RoleAssignment grant must survive a store outage.");
        Assert.AreEqual(2, registry.ConnectedCount);
    }

    [TestMethod]
    public async Task Failed_access_list_read_refuses_new_connections_and_removes_existing_ones_but_keeps_ordinary_access()
    {
        var store = new FaultInjectableAccessControlStore();
        await using var harness = await RoleHubTestHarness.CreateAsync(store);
        var identity = HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser));
        var existingAborted = false;
        Assert.IsTrue(await harness.Registry.RegisterConnectionAsync("conn-existing", identity, () => existingAborted = true));
        Assert.IsTrue(await OrdinaryReaderAsync());

        store.ThrowOnRead = new InvalidOperationException("Simulated store outage");

        // Admission is refused over HTTP and at registration, so the refused connection is no recipient.
        await using var refused = harness.BuildHubConnection(ReaderAUser);
        var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => refused.StartAsync());
        Assert.AreEqual(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.IsFalse(await harness.Registry.RegisterConnectionAsync("conn-refused", identity, () => { }));
        CollectionAssert.AreEqual(new[] { "conn-existing" }, harness.Registry.GetConnectionIdsForEndpoint(EndpointA).ToArray());
        Assert.IsTrue(await OrdinaryReaderAsync(), "A refused connection leaves ordinary access as it was.");

        await harness.Registry.ReconcileAsync();
        Assert.IsTrue(existingAborted);
        Assert.AreEqual(0, harness.Registry.GetConnectionIdsForEndpoint(EndpointA).Count);
        Assert.IsTrue(await OrdinaryReaderAsync(), "A failed reconciliation leaves ordinary access as it was.");

        Task<bool> OrdinaryReaderAsync() => new EndpointAuthorizationService(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = CreatePrincipal(ReaderAUser) } },
            harness.Host.Services.GetRequiredService<IPlatform>(),
            NullLogger<EndpointAuthorizationService>.Instance,
            harness.Host.Services.GetRequiredService<IConfiguration>(),
            harness.Host.Services.GetRequiredService<IAccessControlSnapshotProvider>()).HasRoleAsync(AccessRole.Reader, EndpointA);
    }

    [TestMethod]
    public async Task Compat_grants_code_defined_grants_mixed_case_and_whitespace_endpoint_semantics_match_authorization()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl("orderendpoint", new AccessControlList { Readers = [ReaderAUser] });
        await store.SetEndpointAccessControl($" {EndpointB} ", new AccessControlList { Readers = [ReaderBUser] });

        var platform = new FakeRolePlatform(
            new FakeRoleEndpoint(EndpointA, [new FakeRoleAssignment(CodeAssignedOid)]),
            new FakeRoleEndpoint(EndpointB, []));
        using var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var resolver = new EndpointAccessResolver(platform, new ConfigurationBuilder().Build(), NullLogger<EndpointAccessResolver>.Instance);
        using var registry = new GridEventsHubConnectionRegistry(snapshots, resolver, NullLogger<GridEventsHubConnectionRegistry>.Instance);

        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-mixed-case",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () => { }));
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-padded-grant",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderBUser)),
            () => { }));
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-compat",
            HubPrincipalIdentity.FromPrincipal(CreateCompatAdminPrincipal("admin@example.com")),
            () => { }));
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-code",
            HubPrincipalIdentity.FromPrincipal(CreateOidPrincipal(CodeAssignedOid)),
            () => { }));

        // Mixed-case "orderendpoint" matches "OrderEndpoint" (StringComparer.OrdinalIgnoreCase).
        var recipientsA = registry.GetConnectionIdsForEndpoint(EndpointA);
        CollectionAssert.Contains(recipientsA.ToArray(), "conn-mixed-case");
        CollectionAssert.Contains(recipientsA.ToArray(), "conn-compat");
        CollectionAssert.Contains(recipientsA.ToArray(), "conn-code");

        // Padded grant " BillingEndpoint " must NOT match canonical "BillingEndpoint" (no Trim widening).
        var recipientsB = registry.GetConnectionIdsForEndpoint(EndpointB);
        CollectionAssert.DoesNotContain(recipientsB.ToArray(), "conn-padded-grant",
            "Endpoint matching must use OrdinalIgnoreCase without trimming, matching EndpointAuthorizationService.");
        CollectionAssert.Contains(recipientsB.ToArray(), "conn-compat");
    }

    [TestMethod]
    public async Task Synchronous_remove_inside_abort_does_not_deadlock_and_failed_initialization_cleans_up()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        using var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var resolver = new EndpointAccessResolver(
            new StorageHookWebhookKeyTests.FakePlatform(EndpointA),
            new ConfigurationBuilder().Build(),
            NullLogger<EndpointAccessResolver>.Instance);
        using var registry = new GridEventsHubConnectionRegistry(snapshots, resolver, NullLogger<GridEventsHubConnectionRegistry>.Instance);

        var removedInAbort = false;
        Assert.IsTrue(await registry.RegisterConnectionAsync(
            "conn-sync-abort",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () =>
            {
                // Simulates synchronous OnDisconnectedAsync -> Remove during Context.Abort().
                registry.Remove("conn-sync-abort");
                removedInAbort = true;
            }));

        await store.SetEndpointAccessControl(EndpointA, new AccessControlList());
        await registry.ReconcileAsync().WaitAsync(Guard);

        Assert.IsTrue(removedInAbort);
        Assert.AreEqual(0, registry.ConnectedCount);

        // Pre-aborted connection token must not leave an entry behind.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });
        Assert.IsFalse(await registry.RegisterConnectionAsync(
            "conn-aborted",
            HubPrincipalIdentity.FromPrincipal(CreatePrincipal(ReaderAUser)),
            () => { },
            cts.Token));
        Assert.AreEqual(0, registry.ConnectedCount);
    }

    // ── Transport (WebSockets) & Auth Mode (Identity, Entra, Dual) ───────────

    [TestMethod]
    public async Task WebSocket_transport_enforces_403_for_no_role_and_delivers_scoped_updates_to_authorized_reader()
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });
        await store.SetEndpointAccessControl(EndpointB, new AccessControlList { Readers = [ReaderBUser] });

        var host = await new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
                web.ConfigureServices(services => ConfigureRoleHubServices(services, store));
                web.Configure(ConfigureRoleHubPipeline);
            })
            .StartAsync();

        try
        {
            var address = host.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();
            var hubUrl = address.TrimEnd('/') + AppEndpoints.GridEventHub;

            // Unauthorized (no-role) WebSocket negotiate fails with HTTP 403.
            await using var rejectedConn = new HubConnectionBuilder()
                .WithUrl(hubUrl, o =>
                {
                    o.Transports = HttpTransportType.WebSockets;
                    o.Headers[RoleHeaderAuthHandler.UserHeader] = NoRoleUser;
                })
                .Build();
            var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => rejectedConn.StartAsync());
            Assert.AreEqual(HttpStatusCode.Forbidden, ex.StatusCode);

            // Direct WebSocket upgrade (SkipNegotiation) without a role also fails with 403.
            await using var directRejected = new HubConnectionBuilder()
                .WithUrl(hubUrl, o =>
                {
                    o.Transports = HttpTransportType.WebSockets;
                    o.SkipNegotiation = true;
                    o.Headers[RoleHeaderAuthHandler.UserHeader] = NoRoleUser;
                })
                .Build();
            await Assert.ThrowsExactlyAsync<System.Net.WebSockets.WebSocketException>(() => directRejected.StartAsync());

            // Authorized WebSocket reader A receives A and NOT B.
            await using var connA = new HubConnectionBuilder()
                .WithUrl(hubUrl, o =>
                {
                    o.Transports = HttpTransportType.WebSockets;
                    o.Headers[RoleHeaderAuthHandler.UserHeader] = ReaderAUser;
                })
                .Build();
            var gotA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new ConcurrentQueue<string>();
            connA.On<EndpointStatusCount>(EventSignalNames.EndpointUpdate, p =>
            {
                received.Enqueue(p.EndpointId);
                if (p.EndpointId == EndpointA)
                    gotA.TrySetResult(p.EndpointId);
            });

            await connA.StartAsync();
            var registry = host.Services.GetRequiredService<IGridEventsHubConnectionRegistry>();
            await WaitUntilAsync(() => registry.ConnectedCount == 1, "WebSocket registration");

            var broadcaster = host.Services.GetRequiredService<IEndpointUpdateBroadcaster>();
            await broadcaster.RequestAsync(EndpointB);
            await broadcaster.RequestAsync(EndpointA);

            Assert.AreEqual(EndpointA, await gotA.Task.WaitAsync(Guard));
            CollectionAssert.AreEqual(new[] { EndpointA }, received.ToArray());
        }
        finally
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    [TestMethod]
    [DataRow("Identity")]
    [DataRow("Entra")]
    [DataRow("Dual")]
    public async Task Production_startup_enforces_401_for_anonymous_and_excluded_schemes_and_403_200_for_real_cookies_across_auth_modes(string mode)
    {
        var store = new InMemoryMessageStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser] });

        var host = await StartSignInModeHostAsync(mode, store);

        try
        {
            var server = host.GetTestServer();
            var url = AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1";

            // Mint real, valid credentials for the two excluded schemes using production services.
            string validAgentKey;
            string validDashboardToken;
            using (var scope = host.Services.CreateScope())
            {
                var agentKeyService = scope.ServiceProvider.GetRequiredService<AgentApiKeyService>();
                var agentChange = await agentKeyService.CreateAsync("test-agent", "Test Agent Key", null, "test");
                Assert.AreEqual(AgentApiKeyChangeStatus.Saved, agentChange.Status);
                validAgentKey = agentChange.FullKey!;

                var dashboardTokenService = scope.ServiceProvider.GetRequiredService<DashboardTokenService>();
                var dashChange = await dashboardTokenService.CreateAsync("Test Wall Display", null, "test");
                Assert.AreEqual(DashboardTokenChangeStatus.Saved, dashChange.Status);
                validDashboardToken = dashChange.FullToken!;
            }

            // 1. Anonymous -> 401
            using var anonClient = server.CreateClient();
            using var anonResp = await anonClient.PostAsync(url, new StringContent(string.Empty));
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonResp.StatusCode, $"[{mode}] Anonymous negotiate must return 401.");

            // 2. Valid Agent API key authenticates on /api/v1/agent/catalog (200) but is excluded from GridEventsHub (401)
            using var agentClient = server.CreateClient();
            agentClient.DefaultRequestHeaders.Add(AgentApiKeyDefaults.HeaderName, validAgentKey);
            using var agentCatalogResp = await agentClient.GetAsync("/api/v1/agent/catalog");
            Assert.AreEqual(HttpStatusCode.OK, agentCatalogResp.StatusCode, $"[{mode}] Precondition: valid agent key must authenticate on /api/v1/agent/catalog.");
            using var agentHubResp = await agentClient.PostAsync(url, new StringContent(string.Empty));
            Assert.AreEqual(HttpStatusCode.Unauthorized, agentHubResp.StatusCode, $"[{mode}] Valid agent API key must not authenticate to GridEventsHub.");

            // 3. Valid Dashboard token authenticates on /api/v1/monitor/feed/status (200) but is excluded from GridEventsHub (401)
            using var dashClient = server.CreateClient();
            dashClient.DefaultRequestHeaders.Add(DashboardTokenDefaults.HeaderName, validDashboardToken);
            using var dashFeedResp = await dashClient.GetAsync("/api/v1/monitor/feed/status");
            Assert.AreEqual(HttpStatusCode.OK, dashFeedResp.StatusCode, $"[{mode}] Precondition: valid dashboard token must authenticate on /api/v1/monitor/feed/status.");
            using var dashHubResp = await dashClient.PostAsync(url, new StringContent(string.Empty));
            Assert.AreEqual(HttpStatusCode.Unauthorized, dashHubResp.StatusCode, $"[{mode}] Valid dashboard token must not authenticate to GridEventsHub.");

            // 4. Real protected authentication cookie through the mode's actual cookie scheme.
            // Real cookie for authorized endpoint reader -> 200 with connectionToken
            using var readerClient = server.CreateClient();
            readerClient.DefaultRequestHeaders.Add("Cookie", ProtectCookie(host, mode, ReaderAUser));
            using var readerResp = await readerClient.PostAsync(url, new StringContent(string.Empty));
            Assert.AreEqual(HttpStatusCode.OK, readerResp.StatusCode,
                $"[{mode}] Real cookie with endpoint Reader role must return 200.");
            var body = await readerResp.Content.ReadAsStringAsync();
            StringAssert.Contains(body, "connectionToken", StringComparison.Ordinal);

            // Real cookie for signed-in user with no NimBus role -> 403
            using var noRoleClient = server.CreateClient();
            noRoleClient.DefaultRequestHeaders.Add("Cookie", ProtectCookie(host, mode, NoRoleUser));
            using var noRoleResp = await noRoleClient.PostAsync(url, new StringContent(string.Empty));
            Assert.AreEqual(HttpStatusCode.Forbidden, noRoleResp.StatusCode,
                $"[{mode}] Real cookie with no NimBus role must return 403.");
        }
        finally
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    [TestMethod]
    [DataRow("Identity")]
    [DataRow("Entra")]
    [DataRow("Dual")]
    [DataRow("Local")]
    public async Task Failed_access_list_read_refuses_a_store_dependent_connection_and_keeps_ordinary_access_in_every_sign_in_mode(string mode)
    {
        var store = new FaultInjectableAccessControlStore();
        await store.SetEndpointAccessControl(EndpointA, new AccessControlList { Readers = [ReaderAUser, "dev@localhost"] });

        var host = await StartSignInModeHostAsync(mode, store);
        try
        {
            using var client = host.GetTestServer().CreateClient();
            if (mode is not "Local")
                client.DefaultRequestHeaders.Add("Cookie", ProtectCookie(host, mode, ReaderAUser));

            Assert.AreEqual(HttpStatusCode.OK, await NegotiateAsync());
            var before = await client.GetStringAsync("/api/v1/access-control/me");
            StringAssert.Contains(before, EndpointA, StringComparison.Ordinal);

            store.ThrowOnRead = new InvalidOperationException("Simulated store outage");

            // The local development user holds the administrator claim, which no store read decides.
            Assert.AreEqual(mode is "Local" ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await NegotiateAsync());
            Assert.AreEqual(before, await client.GetStringAsync("/api/v1/access-control/me"));
            var ordinary = await host.Services.GetRequiredService<IAccessControlSnapshotProvider>().GetSnapshotAsync();
            CollectionAssert.Contains(ordinary.Endpoints[EndpointA].Readers, ReaderAUser);

            async Task<HttpStatusCode> NegotiateAsync()
            {
                using var response = await client.PostAsync(
                    AppEndpoints.GridEventHub + "/negotiate?negotiateVersion=1", new StringContent(string.Empty));
                return response.StatusCode;
            }
        }
        finally
        {
            await host.StopAsync();
            host.Dispose();
        }
    }

    // ── Shared test helpers ──────────────────────────────────────────────────

    private static async Task<IHost> StartSignInModeHostAsync(string mode, InMemoryMessageStore store)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true",
            ["ServiceBusNamespace"] = "unit-test",
        };
        if (mode is "Identity" or "Dual")
        {
            settings["NimBusIdentity:ConnectionString"] = "Server=localhost;Database=unused;Integrated Security=true";
        }
        if (mode is "Entra" or "Dual")
        {
            settings["AzureAd:Instance"] = "https://login.microsoftonline.com/";
            settings["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000002";
            settings["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000001";
        }

        if (mode is "Local")
        {
            settings["EnableLocalDevAuthentication"] = "true";
        }

        var metadata = new OpenIdConnectConfiguration
        {
            Issuer = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/v2.0",
            AuthorizationEndpoint = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/oauth2/v2.0/authorize",
            TokenEndpoint = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000002/oauth2/v2.0/token",
        };

        return await new HostBuilder()
            .UseEnvironment(mode is "Local" ? "Development" : "Production")
            .ConfigureAppConfiguration(b => b.AddInMemoryCollection(settings))
            .ConfigureLogging(b => b.SetMinimumLevel(LogLevel.Critical))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices((ctx, services) =>
                {
                    new Startup(ctx.Configuration, ctx.HostingEnvironment).ConfigureServices(services);

                    // Substitute only external infrastructure; keep real Startup auth schemes,
                    // cookie events, OIDC 401 override, claims transformations, and hub policies.
                    foreach (var hosted in services.Where(s => s.ServiceType == typeof(IHostedService)).ToList())
                        services.Remove(hosted);
                    services.PostConfigure<HealthCheckServiceOptions>(o => o.Registrations.Clear());
                    services.AddSingleton<INimBusMessageStore>(store);
                    services.AddSingleton<IMessageTrackingStore>(store);
                    services.AddSingleton<IEndpointMetadataStore>(store);
                    services.AddSingleton<IServiceHealthStore>(store);
                    services.AddSingleton<IDashboardTokenStore>(store);
                    services.AddSingleton<IAccessControlStore>(store);
                    services.AddSingleton<IPlatform>(new FakeRolePlatform(new FakeRoleEndpoint(EndpointA, [])));
                    if (mode is "Entra" or "Dual")
                    {
                        services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
                        {
                            o.Configuration = metadata;
                            o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
                        });
                    }
                });
                web.Configure((ctx, app) =>
                    new Startup(ctx.Configuration, ctx.HostingEnvironment).Configure(app, ctx.HostingEnvironment));
            })
            .StartAsync();
    }

    private static string ProtectCookie(IHost host, string mode, string email)
    {
        // Identity and Dual use IdentityConstants.ApplicationScheme ("NimBus.Identity"),
        // Entra uses CookieAuthenticationDefaults.AuthenticationScheme.
        var cookieScheme = mode == "Entra"
            ? CookieAuthenticationDefaults.AuthenticationScheme
            : IdentityConstants.ApplicationScheme;
        var cookieOpts = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(cookieScheme);
        var cookieName = cookieOpts.Cookie.Name ?? ".AspNetCore.Cookies";

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, email), new Claim(ClaimTypes.Email, email), new Claim(ClaimTypes.Name, email)],
            cookieScheme);
        var props = new AuthenticationProperties();
        if (mode == "Entra")
        {
            // RemoteAuthenticationHandler.HandleAuthenticateAsync requires the cookie's
            // .AuthScheme property to match the OpenIdConnect scheme that issued it.
            props.Items[".AuthScheme"] = OpenIdConnectDefaults.AuthenticationScheme;
        }

        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), props, cookieScheme);
        return $"{cookieName}={cookieOpts.TicketDataFormat.Protect(ticket)}";
    }

    private static void ConfigureRoleHubServices(IServiceCollection services, InMemoryMessageStore store)
    {
        var configuration = new ConfigurationBuilder().Build();
        var platform = new FakeRolePlatform(
            new FakeRoleEndpoint(EndpointA, []),
            new FakeRoleEndpoint(EndpointB, []));

        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddRouting();
        services.AddSignalR();
        services.AddMemoryCache();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new StorageHookWebhookKeyTests.FakeHostEnvironment(Environments.Development));
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton<IPlatform>(platform);
        services.AddSingleton<IMessageTrackingStore>(store);
        services.AddSingleton<IAccessControlStore>(store);
        services.AddSingleton<IStoreResultCache, StoreResultCache>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAccessControlSnapshotProvider, AccessControlSnapshotProvider>();
        services.AddSingleton<IEndpointAccessResolver, EndpointAccessResolver>();
        services.AddSingleton<GridEventsHubConnectionRegistry>();
        services.AddSingleton<IGridEventsHubConnectionRegistry>(sp => sp.GetRequiredService<GridEventsHubConnectionRegistry>());
        services.AddSingleton<IGridEventsHubConnectionTracker>(sp => sp.GetRequiredService<GridEventsHubConnectionRegistry>());
        services.AddSingleton<IEndpointUpdateBroadcaster>(sp => new EndpointUpdateBroadcaster(
            sp.GetRequiredService<IHubContext<GridEventsHub>>(),
            sp.GetRequiredService<IMessageTrackingStore>(),
            sp.GetRequiredService<IStoreResultCache>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<EndpointUpdateBroadcaster>>(),
            TimeSpan.Zero,
            sp.GetRequiredService<IGridEventsHubConnectionTracker>()));
        services.AddScoped<IEndpointAuthorizationService, EndpointAuthorizationService>();
        services.AddTransient<StorageHookImplementation>();
        services.AddAuthentication(RoleHeaderAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, RoleHeaderAuthHandler>(RoleHeaderAuthHandler.SchemeName, _ => { });
        services.AddAuthorization();
        services.AddNimBusGridEventsHubAuthorization();
    }

    private static void ConfigureRoleHubPipeline(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapHub<GridEventsHub>(AppEndpoints.GridEventHub, options =>
            {
                options.CloseOnAuthenticationExpiration = true;
            });
        });
    }

    private static ClaimsPrincipal CreatePrincipal(string email) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, email), new Claim(ClaimTypes.Email, email), new Claim(ClaimTypes.Name, email)],
        RoleHeaderAuthHandler.SchemeName));

    private static ClaimsPrincipal CreateCompatAdminPrincipal(string email) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.Email, email), new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue)],
        RoleHeaderAuthHandler.SchemeName));

    private static ClaimsPrincipal CreateOidPrincipal(string oid) => new(new ClaimsIdentity(
        [new Claim("oid", oid)],
        RoleHeaderAuthHandler.SchemeName));

    private static async Task WaitUntilAsync(Func<bool> predicate, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.IsTrue(predicate(), $"Timed out waiting for {description}.");
    }

    private sealed class RoleHubTestHarness : IAsyncDisposable
    {
        public IHost Host { get; }
        public TestServer Server { get; }
        public InMemoryMessageStore Store { get; }
        public IEndpointUpdateBroadcaster Broadcaster { get; }
        public StorageHookImplementation StorageHook { get; }
        public IGridEventsHubConnectionRegistry Registry { get; }

        private RoleHubTestHarness(IHost host, InMemoryMessageStore store)
        {
            Host = host;
            Server = host.GetTestServer();
            Store = store;
            Broadcaster = host.Services.GetRequiredService<IEndpointUpdateBroadcaster>();
            StorageHook = host.Services.GetRequiredService<StorageHookImplementation>();
            Registry = host.Services.GetRequiredService<IGridEventsHubConnectionRegistry>();
        }

        public static async Task<RoleHubTestHarness> CreateAsync(InMemoryMessageStore? store = null)
        {
            store ??= new InMemoryMessageStore();
            await store.SetSiteAccessControl(new AccessControlList
            {
                Owners = [SiteOwnerUser],
                Readers = [SiteReaderUser],
                PiiReaders = [PiiOnlyUser],
            });
            await store.SetEndpointAccessControl(EndpointA, new AccessControlList
            {
                Readers = [ReaderAUser, MultiEndpointReaderUser],
            });
            await store.SetEndpointAccessControl(EndpointB, new AccessControlList
            {
                Readers = [ReaderBUser, MultiEndpointReaderUser],
            });

            var host = await new HostBuilder()
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services => ConfigureRoleHubServices(services, store));
                    web.Configure(ConfigureRoleHubPipeline);
                })
                .StartAsync();

            return new RoleHubTestHarness(host, store);
        }

        public HttpClient CreateHttpClient(string userEmail)
        {
            var client = Server.CreateClient();
            client.DefaultRequestHeaders.Add(RoleHeaderAuthHandler.UserHeader, userEmail);
            return client;
        }

        public HubConnection BuildHubConnection(string userEmail)
        {
            var url = Server.BaseAddress + AppEndpoints.GridEventHub.TrimStart('/');
            return new HubConnectionBuilder()
                .WithUrl(url, options =>
                {
                    options.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                    options.Transports = HttpTransportType.LongPolling;
                    options.Headers[RoleHeaderAuthHandler.UserHeader] = userEmail;
                })
                .Build();
        }

        public Task WaitForConnectedCountAsync(int expected)
            => WaitUntilAsync(() => Registry.ConnectedCount == expected, $"ConnectedCount == {expected}");

        public HeartbeatService CreateHeartbeatService(IServiceHealthStore? serviceHealthStore = null) => new(
            Host.Services.GetRequiredService<IPlatform>(),
            Store,
            serviceHealthStore ?? Store,
            new NoOpHeartbeatSender(),
            NullLogger<HeartbeatService>.Instance,
            Host.Services.GetRequiredService<IHubContext<GridEventsHub>>(),
            Store,
            Registry);

        public AccessControlImplementation CreateAccessControlController(string actorEmail)
        {
            var httpContext = new DefaultHttpContext { User = CreatePrincipal(actorEmail) };
            var accessor = new HttpContextAccessor { HttpContext = httpContext };
            var platform = Host.Services.GetRequiredService<IPlatform>();
            var snapshots = Host.Services.GetRequiredService<IAccessControlSnapshotProvider>();
            var authz = new EndpointAuthorizationService(
                accessor,
                platform,
                NullLogger<EndpointAuthorizationService>.Instance,
                Host.Services.GetRequiredService<IConfiguration>(),
                snapshots);
            return new AccessControlImplementation(
                Store,
                authz,
                snapshots,
                new NoOpAuditLogService(),
                platform,
                accessor,
                Registry,
                NullLogger<AccessControlImplementation>.Instance);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync();
            Host.Dispose();
        }
    }

    private sealed class RoleHeaderAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestRoleHeader";
        public const string UserHeader = "X-Test-User";

        public RoleHeaderAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var values) || string.IsNullOrWhiteSpace(values))
                return Task.FromResult(AuthenticateResult.NoResult());

            var email = values.ToString();
            var principal = CreatePrincipal(email);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class GatedSnapshotProvider(IAccessControlSnapshotProvider inner) : IAccessControlSnapshotProvider
    {
        private TaskCompletionSource? _getSnapshotGate;
        private TaskCompletionSource? _freshSnapshotGate;
        private int _getSnapshotArmed;
        private int _freshSnapshotArmed;

        public TaskCompletionSource GetSnapshotEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FreshSnapshotEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ArmGetSnapshotGate()
        {
            GetSnapshotEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _getSnapshotGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _getSnapshotArmed, 1);
        }

        public void ReleaseGetSnapshot() => _getSnapshotGate?.TrySetResult();

        public void ArmFreshSnapshotGate()
        {
            FreshSnapshotEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _freshSnapshotGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _freshSnapshotArmed, 1);
        }

        public void ReleaseFreshSnapshot() => _freshSnapshotGate?.TrySetResult();

        public async Task<AccessControlSnapshot> GetSnapshotAsync()
        {
            var snapshot = await inner.GetSnapshotAsync();
            if (Interlocked.Exchange(ref _getSnapshotArmed, 0) == 1)
            {
                GetSnapshotEntered.TrySetResult();
                await _getSnapshotGate!.Task;
            }

            return snapshot;
        }

        public async Task<AccessControlSnapshot> GetFreshSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.GetFreshSnapshotAsync(cancellationToken);
            if (Interlocked.Exchange(ref _freshSnapshotArmed, 0) == 1)
            {
                FreshSnapshotEntered.TrySetResult();
                await _freshSnapshotGate!.Task;
            }

            return snapshot;
        }

        public void Invalidate() => inner.Invalidate();
    }

    private sealed class SignallingTimeProvider : FakeTimeProvider
    {
        private readonly TaskCompletionSource _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TimerArmed => _armed.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _armed.TrySetResult();
            return timer;
        }
    }

    private sealed class FaultInjectableAccessControlStore : InMemoryMessageStore, IAccessControlStore
    {
        public Exception? ThrowOnRead { get; set; }

        Task<AccessControlList?> IAccessControlStore.GetSiteAccessControl()
            => ThrowOnRead is not null ? Task.FromException<AccessControlList?>(ThrowOnRead) : GetSiteAccessControl();

        Task<IReadOnlyList<AccessControlList>> IAccessControlStore.GetEndpointAccessControls()
            => ThrowOnRead is not null ? Task.FromException<IReadOnlyList<AccessControlList>>(ThrowOnRead) : GetEndpointAccessControls();
    }

    private sealed class NoOpHeartbeatSender : IHeartbeatMessageSender
    {
        public Task SendAsync(string topicName, NimBus.Core.Messages.Message message, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoOpAuditLogService : IAuditLogService
    {
        public Task LogAuditAsync(
            MessageAuditType type,
            HttpContext context,
            bool accessDenied = false,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FakeRolePlatform(params IEndpoint[] endpoints) : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints => endpoints;
        public IEnumerable<IEventType> EventTypes => Enumerable.Empty<IEventType>();
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
    }

    private sealed class FakeRoleEndpoint(string id, IEnumerable<IRoleAssignment> roleAssignments) : IEndpoint
    {
        private static readonly IEventType[] Consumed = [new FakeEventType()];

        public string Id => id;
        public string Name => id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => Enumerable.Empty<IEventType>();
        public IEnumerable<IEventType> EventTypesConsumed => Consumed;
        public IEnumerable<IRoleAssignment> RoleAssignments => roleAssignments;
    }

    private sealed class FakeRoleAssignment(string principalId) : IRoleAssignment
    {
        public string PrincipalId => principalId;
        public string Environment => "Test";
    }

    private sealed class SweepingServiceHealthStore(IServiceHealthStore inner) : IServiceHealthStore
    {
        public List<string> NextSweptServices { get; set; } = [];

        public Task<List<ServiceHealth>> GetServiceHealth() => inner.GetServiceHealth();
        public Task<bool> TryClaimServiceProbe(string serviceId, DateTime dueBeforeUtc, string messageId)
            => inner.TryClaimServiceProbe(serviceId, dueBeforeUtc, messageId);
        public Task<bool> SetServiceHealth(ServiceHealth serviceHealth)
            => inner.SetServiceHealth(serviceHealth);
        public Task<List<string>> SweepTimedOutServiceProbes(DateTime cutoffUtc)
        {
            var swept = NextSweptServices;
            NextSweptServices = [];
            return Task.FromResult(swept);
        }
    }

    private sealed class StallingConnectionRegistry : IGridEventsHubConnectionRegistry
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReconcileStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ReconcileFinished { get; private set; }
        public bool ObservedTimeout { get; private set; }

        public bool HasConnectedClients => false;
        public int ConnectedCount => 0;
        public bool HasSubscribersForEndpoint(string endpointId) => false;
        public IReadOnlyList<string> GetConnectionIdsForEndpoint(string endpointId) => Array.Empty<string>();
        public IReadOnlyList<string> GetConnectionIdsForEndpoints(IEnumerable<string> endpointIds) => Array.Empty<string>();
        public IReadOnlyList<string> GetSiteReaderConnectionIds() => Array.Empty<string>();
        public void Remove(string connectionId) { }
        public Task<bool> RegisterConnectionAsync(string connectionId, HubPrincipalIdentity identity, Action abort, CancellationToken connectionAborted = default)
            => Task.FromResult(false);

        public Task ReconcileAsync(CancellationToken cancellationToken = default)
            => _gate.Task.WaitAsync(cancellationToken);

        public async Task ReconcileOrFailClosedAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ReconcileStarted.TrySetResult();
            using var cts = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token);
            try
            {
                await _gate.Task.WaitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                ObservedTimeout = true;
            }
            finally
            {
                ReconcileFinished = true;
            }
        }
    }

    private sealed class PausableAccessControlStore : InMemoryMessageStore, IAccessControlStore
    {
        private TaskCompletionSource? _pauseGate;
        private int _siteReadCount;

        public bool PauseReadsAfterNextWrite { get; set; }
        public int SiteReadCount => Volatile.Read(ref _siteReadCount);
        public TaskCompletionSource ReadPaused { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetReadCounts() => Interlocked.Exchange(ref _siteReadCount, 0);

        public void ArmReadPause()
        {
            ReadPaused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pauseGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void ReleasePausedReads()
        {
            PauseReadsAfterNextWrite = false;
            var gate = Interlocked.Exchange(ref _pauseGate, null);
            gate?.TrySetResult();
        }

        async Task<AccessControlList?> IAccessControlStore.GetSiteAccessControl()
        {
            Interlocked.Increment(ref _siteReadCount);
            var gate = Volatile.Read(ref _pauseGate);
            if (gate is not null)
            {
                ReadPaused.TrySetResult();
                await gate.Task;
            }

            return await GetSiteAccessControl();
        }

        async Task<IReadOnlyList<AccessControlList>> IAccessControlStore.GetEndpointAccessControls()
        {
            var gate = Volatile.Read(ref _pauseGate);
            if (gate is not null)
            {
                ReadPaused.TrySetResult();
                await gate.Task;
            }

            return await GetEndpointAccessControls();
        }

        async Task IAccessControlStore.SetEndpointAccessControl(string endpointId, AccessControlList accessControl)
        {
            await SetEndpointAccessControl(endpointId, accessControl);
            if (PauseReadsAfterNextWrite)
            {
                PauseReadsAfterNextWrite = false;
                ArmReadPause();
            }
        }
    }

    private sealed class SignallingAuditLogService : IAuditLogService
    {
        public TaskCompletionSource AuditCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task LogAuditAsync(
            MessageAuditType type,
            HttpContext context,
            bool accessDenied = false,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
        {
            AuditCompleted.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class FaultingEndpointAccessResolver(IEndpointAccessResolver inner) : IEndpointAccessResolver
    {
        public string? ThrowForEmail { get; set; }

        public CurrentUserAccess Resolve(ClaimsPrincipal? user, AccessControlSnapshot snapshot)
            => inner.Resolve(user, snapshot);

        public CurrentUserAccess Resolve(HubPrincipalIdentity identity, AccessControlSnapshot snapshot)
        {
            if (ThrowForEmail is not null
                && string.Equals(identity.PrimaryEmail, ThrowForEmail, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Simulated resolver fault.");
            }

            return inner.Resolve(identity, snapshot);
        }
    }

    private sealed class HangingAccessControlStore : IAccessControlStore
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AccessControlList?> GetSiteAccessControl()
        {
            ReadStarted.TrySetResult();
            return new TaskCompletionSource<AccessControlList?>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }

        public Task SetSiteAccessControl(AccessControlList accessControl) => Task.CompletedTask;
        public Task<AccessControlList?> GetEndpointAccessControl(string endpointId) => Task.FromResult<AccessControlList?>(null);
        public Task<IReadOnlyList<AccessControlList>> GetEndpointAccessControls()
            => new TaskCompletionSource<IReadOnlyList<AccessControlList>>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        public Task SetEndpointAccessControl(string endpointId, AccessControlList accessControl) => Task.CompletedTask;
    }

    private sealed class ThrowingBaseGridEventsHub(IGridEventsHubConnectionRegistry registry) : GridEventsHub(registry)
    {
        public void SetTestContext(HubCallerContext context) => Context = context;

        protected override Task CompleteConnectionAsync()
            => throw new InvalidOperationException("Simulated post-registration hub failure.");
    }

    private sealed class StubHubCallerContext(string connectionId, ClaimsPrincipal user) : HubCallerContext
    {
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => user.Identity?.Name;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private sealed class FakeEventType : IEventType
    {
        public string Id => "FakeEvent";
        public string Name => "FakeEvent";
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public IEnumerable<IProperty> Properties => Enumerable.Empty<IProperty>();
        public Type GetEventClassType() => typeof(object);
        public IEvent GetEventExample() => null!;
    }
}
