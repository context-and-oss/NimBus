#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.Management.ServiceBus;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.Heartbeat;
using NimBus.WebApp.Tests.Mcp;
using McpAccessSettings = NimBus.MessageStore.States.McpAccessSettings;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Verifies optimistic-concurrency behavior across REST ownership writes, MCP ownership writes,
/// subscription-status probes, enable/disable actions, and heartbeat toggling.
/// </summary>
[TestClass]
public sealed class EndpointMetadataConcurrencyTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string SetupScopes = "nimbus.observe nimbus.setup";

    [TestMethod]
    public async Task Rest_ownership_write_retries_when_heartbeat_flag_changes_between_read_and_write()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
            IsHeartbeatEnabled = false,
        });
        store.OnBeforeFirstTrySet = async () => await store.EnableHeartbeatOnEndpoint(Endpoint, enable: true);

        var audit = new RecordingAudit();
        var sut = CreateRestController(store, audit);

        var result = await sut.PostMetadataEndpointAsync(Body(Endpoint, "Alice"), Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Alice", stored!.EndpointOwner);
        Assert.AreEqual(true, stored.IsHeartbeatEnabled);
        Assert.AreEqual(1, audit.Required.Count, "Retries after a non-ownership conflict must not write a second audit row.");
        Assert.AreEqual(0, store.SetEndpointMetadataCalls, "Production callers must not call unconditional SetEndpointMetadata.");
        Assert.AreEqual(2, store.TrySetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Rest_ownership_write_retries_when_subscription_status_changes_between_read_and_write()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
            SubscriptionStatus = true,
        });
        store.OnBeforeFirstTrySet = async () =>
        {
            var saved = await EndpointMetadataWriter.TrySetSubscriptionStatusAsync(store, Endpoint, false);
            Assert.IsTrue(saved);
        };

        var audit = new RecordingAudit();
        var sut = CreateRestController(store, audit);

        var result = await sut.PostMetadataEndpointAsync(Body(Endpoint, "Alice"), Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Alice", stored!.EndpointOwner);
        Assert.AreEqual(false, stored.SubscriptionStatus);
        Assert.AreEqual(1, audit.Required.Count);
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Mcp_ownership_write_retries_when_heartbeat_flag_changes_between_read_and_write()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
            IsHeartbeatEnabled = false,
        });
        var initialVersion = EndpointOwnershipEditor.Version(await store.GetEndpointMetadata(Endpoint));
        store.OnBeforeFirstTrySet = async () => await store.EnableHeartbeatOnEndpoint(Endpoint, enable: true);

        await using var host = await StartMcpHostAsync(store);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_set_endpoint_ownership", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = initialVersion,
            ["owner"] = "Alice",
            ["reason"] = "Set owner during concurrent heartbeat toggle",
        });

        Assert.IsFalse(result.IsError == true, ErrorText(result));
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Alice", stored!.EndpointOwner);
        Assert.AreEqual(true, stored.IsHeartbeatEnabled);

        var audits = host.Get<McpTestHost.RecordingAuditLog>().Rows
            .Where(r => r.Type == MessageAuditType.UpdateEndpointMetadata && r.Required)
            .ToList();
        Assert.HasCount(1, audits, "Retries after a non-ownership conflict must not write a second audit row.");
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Rest_ownership_write_returns_409_when_ownership_changes_between_read_and_write()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
        });
        store.OnBeforeFirstTrySet = async () =>
        {
            var latest = await store.GetEndpointMetadata(Endpoint);
            latest!.EndpointOwner = "Concurrent owner";
            Assert.IsTrue(await store.TrySetEndpointMetadata(latest, latest.Revision));
        };

        var audit = new RecordingAudit();
        var sut = CreateRestController(store, audit);

        var result = await sut.PostMetadataEndpointAsync(Body(Endpoint, "Alice"), Endpoint);

        var conflict = result as ConflictObjectResult;
        Assert.IsNotNull(conflict, $"Expected 409 Conflict, got {result.GetType().Name}");
        Assert.AreEqual("The endpoint's ownership was changed while saving. Reload and try again.", conflict.Value);

        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Concurrent owner", stored!.EndpointOwner, "Injected ownership must remain stored.");
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Mcp_ownership_write_returns_StaleEndpoint_when_ownership_changes_between_read_and_write()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
        });
        var initialVersion = EndpointOwnershipEditor.Version(await store.GetEndpointMetadata(Endpoint));
        store.OnBeforeFirstTrySet = async () =>
        {
            var latest = await store.GetEndpointMetadata(Endpoint);
            latest!.EndpointOwner = "Concurrent owner";
            Assert.IsTrue(await store.TrySetEndpointMetadata(latest, latest.Revision));
        };

        await using var host = await StartMcpHostAsync(store);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_set_endpoint_ownership", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = initialVersion,
            ["owner"] = "Alice",
            ["reason"] = "Concurrent ownership edit test",
        });

        Assert.IsTrue(result.IsError == true);
        StringAssert.Contains(ErrorText(result), "[StaleEndpoint]", StringComparison.Ordinal);

        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Concurrent owner", stored!.EndpointOwner, "Injected ownership must remain stored.");
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Subscription_status_probe_keeps_injected_ownership_change_and_stores_status()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
            SubscriptionStatus = null,
        });
        store.OnBeforeFirstTrySet = async () =>
        {
            var latest = await store.GetEndpointMetadata(Endpoint);
            latest!.EndpointOwner = "Owner updated during probe";
            Assert.IsTrue(await store.TrySetEndpointMetadata(latest, latest.Revision));
        };

        var sb = InterfaceFake<IServiceBusManagement>.Create()
            .On(nameof(IServiceBusManagement.GetSubscriptionState), _ => Task.FromResult(SubscriptionState.Active))
            .Instance;
        var sut = CreateRestController(store, new RecordingAudit(), sb);

        var result = await sut.PostApiMetadatashortAsync([Endpoint]);

        var ok = result.Result as OkObjectResult;
        Assert.IsNotNull(ok, $"Expected 200 OK, got {result.Result?.GetType().Name}");
        var item = ((IEnumerable<MetadataShort>)ok.Value!).Single();
        Assert.AreEqual("active", item.SubscriptionStatus);

        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Owner updated during probe", stored!.EndpointOwner);
        Assert.AreEqual(true, stored.SubscriptionStatus);
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Enable_disable_action_keeps_injected_ownership_change_and_stores_status()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
            SubscriptionStatus = false,
        });
        store.OnBeforeFirstTrySet = async () =>
        {
            var latest = await store.GetEndpointMetadata(Endpoint);
            latest!.EndpointOwner = "Owner updated during enable";
            Assert.IsTrue(await store.TrySetEndpointMetadata(latest, latest.Revision));
        };

        var sb = InterfaceFake<IServiceBusManagement>.Create()
            .On(nameof(IServiceBusManagement.EnableSubscription), _ => Task.CompletedTask)
            .On(nameof(IServiceBusManagement.IsSubscriptionActive), _ => Task.FromResult(true))
            .Instance;
        var sut = CreateRestController(store, new RecordingAudit(), sb);

        var result = await sut.PostEndpointSubscriptionstatusAsync("enable", Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Owner updated during enable", stored!.EndpointOwner);
        Assert.AreEqual(true, stored.SubscriptionStatus);
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    [TestMethod]
    public async Task Ownership_write_racing_HeartbeatService_SetEndpointEnabledAsync_keeps_both_changes()
    {
        var store = new InterceptingMetadataStore();
        await store.SeedAsync(new EndpointMetadata
        {
            EndpointId = Endpoint,
            EndpointOwner = "Initial",
            IsHeartbeatEnabled = false,
        });

        var platform = new FakePlatform(Endpoint);
        var heartbeatService = new HeartbeatService(
            platform,
            store,
            store,
            InterfaceFake<IHeartbeatMessageSender>.Create().Instance,
            NullLogger<HeartbeatService>.Instance);

        store.OnBeforeFirstTrySet = () => heartbeatService.SetEndpointEnabledAsync(Endpoint, true);

        var audit = new RecordingAudit();
        var sut = CreateRestController(store, audit);

        var result = await sut.PostMetadataEndpointAsync(Body(Endpoint, "Alice"), Endpoint);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.AreEqual("Alice", stored!.EndpointOwner);
        Assert.AreEqual(true, stored.IsHeartbeatEnabled);
        Assert.AreEqual(1, audit.Required.Count);
        Assert.AreEqual(0, store.SetEndpointMetadataCalls);
    }

    private static async Task<McpTestHost> StartMcpHostAsync(InterceptingMetadataStore store)
    {
        var policy = new McpAccessSettings { Revision = Guid.NewGuid().ToString("N") };
        policy.Capabilities.SetupEndpoints = true;
        Assert.IsTrue(await store.TrySetMcpAccessSettings(policy, expectedRevision: null));

        var access = new McpTestHost.StubAccess { Owners = [Endpoint] };
        return await McpTestHost.StartEntraAsync(services =>
        {
            services.AddSingleton(access);
            McpTestHost.UseStore(services, store);
        });
    }

    private static EndpointImplementation CreateRestController(
        InterceptingMetadataStore store,
        RecordingAudit audit,
        IServiceBusManagement? serviceBusManagement = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Alice")], "Test")),
        };
        var auth = InterfaceFake<IEndpointAuthorizationService>.Create()
            .On(nameof(IEndpointAuthorizationService.HasRoleAsync), _ => Task.FromResult(true))
            .Instance;
        return new EndpointImplementation(
            new HttpContextAccessor { HttpContext = httpContext },
            new FakePlatform(Endpoint),
            new ConfigurationBuilder().Build(),
            store,
            store,
            store,
            serviceBusManagement ?? InterfaceFake<IServiceBusManagement>.Create().Instance,
            auth,
            NullLogger<EndpointImplementation>.Instance,
            audit,
            InterfaceFake<IStoreResultCache>.Create()
                .On(nameof(IStoreResultCache.Remove), _ => null)
                .Instance,
            new PayloadRedaction(NimBus.Core.Messages.PII.NullEventJsonMasker.Instance));
    }

    private static Metadata Body(string id, string owner) => new()
    {
        Id = id,
        EndpointOwner = owner,
        EndpointOwnerTeam = "Team",
        EndpointOwnerEmail = "owner@example.com",
        TechnicalContacts = [],
    };

    private static string ErrorText(CallToolResult result)
        => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private sealed class InterceptingMetadataStore : InMemoryMessageStore
    {
        private bool _injected;

        public Func<Task>? OnBeforeFirstTrySet { get; set; }
        public int SetEndpointMetadataCalls { get; private set; }
        public int TrySetEndpointMetadataCalls { get; private set; }

        public Task SeedAsync(EndpointMetadata metadata) => base.SetEndpointMetadata(metadata);

        public override Task<bool> SetEndpointMetadata(EndpointMetadata endpointMetadata)
        {
            SetEndpointMetadataCalls++;
            return base.SetEndpointMetadata(endpointMetadata);
        }

        public override async Task<bool> TrySetEndpointMetadata(EndpointMetadata endpointMetadata, string? expectedRevision)
        {
            TrySetEndpointMetadataCalls++;
            if (!_injected && OnBeforeFirstTrySet is not null)
            {
                _injected = true;
                await OnBeforeFirstTrySet();
            }

            return await base.TrySetEndpointMetadata(endpointMetadata, expectedRevision);
        }
    }

    private sealed class RecordingAudit : IAuditLogService
    {
        public List<(MessageAuditType Type, string? EndpointId, string Data)> Required { get; } = [];

        public Task LogAuditAsync(
            MessageAuditType type,
            HttpContext context,
            bool accessDenied = false,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(
            MessageAuditType type,
            HttpContext context,
            string? data = null,
            string? eventId = null,
            string? endpointId = null,
            string? eventTypeId = null,
            CancellationToken cancellationToken = default)
        {
            Required.Add((type, endpointId, data ?? string.Empty));
            return Task.CompletedTask;
        }
    }

    private sealed class FakePlatform(params string[] endpointIds) : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints { get; } = endpointIds.Select(id => (IEndpoint)new FakeEndpoint(id)).ToList();
        public IEnumerable<IEventType> EventTypes => [];
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => [];
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => [];
    }

    private sealed class FakeEndpoint(string id) : IEndpoint
    {
        public string Id { get; } = id;
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => [];
        public IEnumerable<IEventType> EventTypesConsumed => [];
        public IEnumerable<IRoleAssignment> RoleAssignments => [];
    }
}
