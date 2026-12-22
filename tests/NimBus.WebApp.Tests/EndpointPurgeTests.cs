#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.MessageStore;
using NimBus.ServiceBus.Provisioning;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// <c>POST /api/v1/endpoint/{endpointName}/purge</c> discards the endpoint subscription's backlog
/// by recreating the subscription. It must come back exactly as provisioning declares it:
/// rebuilt from <see cref="TopologyDescriptor.EndpointSubscription"/>, not from a hand-kept copy
/// of its rules that can drift from what <c>nb topology apply</c> creates.
/// </summary>
[TestClass]
public sealed class EndpointPurgeTests
{
    [TestMethod]
    public async Task Purge_recreates_the_endpoint_subscription_from_the_topology_descriptor()
    {
        var serviceBus = new FakeServiceBusManagement();
        var rebuilder = new OrderRecordingRebuilder(serviceBus);
        var sut = CreateSut(serviceBus, rebuilder, "ep-1");

        await sut.PostEndpointPurgeAsync("ep-1");

        CollectionAssert.AreEqual(new[] { ("ep-1", "ep-1") }, serviceBus.DeletedSubscriptions);
        Assert.HasCount(1, rebuilder.Rebuilt);
        var (topic, rebuilt, deletedFirst) = rebuilder.Rebuilt[0];
        // Rebuilding first would leave the old subscription and its backlog in place, and the
        // delete would then remove the endpoint's subscription altogether.
        Assert.IsTrue(deletedFirst, "The subscription must be deleted before it is rebuilt.");
        var expected = TopologyDescriptor.EndpointSubscription("ep-1");
        Assert.AreEqual("ep-1", topic);
        Assert.AreEqual(expected.Name, rebuilt.Name);
        Assert.AreEqual(expected.RequiresSession, rebuilt.RequiresSession);
        Assert.AreEqual(expected.ForwardTo, rebuilt.ForwardTo);
        Assert.AreEqual(expected.KeepDefaultRule, rebuilt.KeepDefaultRule);
        CollectionAssert.AreEqual(expected.Rules.ToList(), rebuilt.Rules.ToList());
    }

    [TestMethod]
    public async Task Purge_fails_loudly_when_the_subscription_cannot_be_rebuilt()
    {
        var serviceBus = new FakeServiceBusManagement();
        var audit = new RecordingAuditLogService();
        var sut = CreateSut(serviceBus, new FakeTopologyRebuilder { Fail = true }, "ep-1", audit);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => sut.PostEndpointPurgeAsync("ep-1"));

        Assert.IsFalse(audit.Types.Contains(MessageAuditType.PurgeMessages));
    }

    [TestMethod]
    [DataRow("prod", "Environment=prod")]
    [DataRow("production", "Environment=production")]
    [DataRow("Production", "Environment=Production")]
    [DataRow("prd", "Environment=prd")]
    [DataRow(" PRD ", "Environment=PRD")]
    [DataRow("live", "Environment=live")]
    [DataRow("stag", "Environment=stag")]
    [DataRow("staging", "Environment=staging")]
    [DataRow("stg", "Environment=stg")]
    [DataRow("prod-eu", "Environment=prod-eu")]
    [DataRow("test", "Environment=test")]
    [DataRow("qa", "Environment=qa")]
    [DataRow("local", "Environment=local")]
    [DataRow("sbdev", "Environment=sbdev")]
    [DataRow("custom", "Environment=custom")]
    [DataRow("", "Environment=(missing)")]
    [DataRow("   ", "Environment=(missing)")]
    public async Task Endpoint_owner_is_blocked_from_purging_outside_development_environments(
        string environment, string expectedAuditData)
    {
        var serviceBus = new FakeServiceBusManagement();
        var rebuilder = new OrderRecordingRebuilder(serviceBus);
        var audit = new RecordingAuditLogService();
        var store = await SeedStoreAsync("ep-1");
        var sut = CreateSut(serviceBus, rebuilder, "ep-1", audit, environment: environment, isSiteOwner: false, store: store);

        var result = await sut.PostEndpointPurgeAsync("ep-1");

        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        Assert.IsNotNull(await store.GetEvent("ep-1", "evt-1"), "Blocked purge must leave stored tracking records intact.");
        Assert.IsEmpty(serviceBus.DeletedSubscriptions, "Purge must not delete the subscription when blocked by the environment guard.");
        Assert.IsEmpty(rebuilder.Rebuilt);
        Assert.HasCount(1, audit.Entries);
        Assert.AreEqual(MessageAuditType.PurgeMessages, audit.Entries[0].Type);
        Assert.IsTrue(audit.Entries[0].AccessDenied);
        Assert.AreEqual("ep-1", audit.Entries[0].EndpointId);
        Assert.AreEqual(expectedAuditData, audit.Entries[0].Data);
    }

    [TestMethod]
    public async Task Endpoint_owner_is_blocked_without_throwing_when_environment_is_missing()
    {
        var serviceBus = new FakeServiceBusManagement();
        var rebuilder = new OrderRecordingRebuilder(serviceBus);
        var audit = new RecordingAuditLogService();
        var store = await SeedStoreAsync("ep-1");
        var sut = CreateSut(serviceBus, rebuilder, "ep-1", audit, environment: null, isSiteOwner: false, store: store);

        var result = await sut.PostEndpointPurgeAsync("ep-1");

        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        Assert.IsNotNull(await store.GetEvent("ep-1", "evt-1"), "Blocked purge must leave stored tracking records intact.");
        Assert.IsEmpty(serviceBus.DeletedSubscriptions, "Purge must fail closed when Environment is not configured.");
        Assert.IsEmpty(rebuilder.Rebuilt);
        Assert.HasCount(1, audit.Entries);
        Assert.AreEqual(MessageAuditType.PurgeMessages, audit.Entries[0].Type);
        Assert.IsTrue(audit.Entries[0].AccessDenied);
        Assert.AreEqual("ep-1", audit.Entries[0].EndpointId);
        Assert.AreEqual("Environment=(missing)", audit.Entries[0].Data);
    }

    [TestMethod]
    [DataRow("dev")]
    [DataRow("DEV")]
    [DataRow(" dev ")]
    [DataRow("development")]
    [DataRow("Development")]
    [DataRow("  Development  ")]
    public async Task Endpoint_owner_can_purge_in_development_environments(string environment)
    {
        var serviceBus = new FakeServiceBusManagement();
        var rebuilder = new OrderRecordingRebuilder(serviceBus);
        var audit = new RecordingAuditLogService();
        var store = await SeedStoreAsync("ep-1");
        var sut = CreateSut(serviceBus, rebuilder, "ep-1", audit, environment: environment, isSiteOwner: false, store: store);

        var result = await sut.PostEndpointPurgeAsync("ep-1");

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.IsNull(await store.GetEvent("ep-1", "evt-1"), "Allowed purge must delete stored tracking records.");
        CollectionAssert.AreEqual(new[] { ("ep-1", "ep-1") }, serviceBus.DeletedSubscriptions);
        Assert.HasCount(1, rebuilder.Rebuilt);
        Assert.HasCount(1, audit.Entries);
        Assert.AreEqual(MessageAuditType.PurgeMessages, audit.Entries[0].Type);
        Assert.IsFalse(audit.Entries[0].AccessDenied);
    }

    [TestMethod]
    [DataRow("production")]
    [DataRow("prd")]
    [DataRow("live")]
    [DataRow("staging")]
    [DataRow(null)]
    public async Task Site_owner_can_purge_in_protected_and_missing_environments(string? environment)
    {
        var serviceBus = new FakeServiceBusManagement();
        var rebuilder = new OrderRecordingRebuilder(serviceBus);
        var audit = new RecordingAuditLogService();
        var store = await SeedStoreAsync("ep-1");
        var sut = CreateSut(serviceBus, rebuilder, "ep-1", audit, environment: environment, isSiteOwner: true, store: store);

        var result = await sut.PostEndpointPurgeAsync("ep-1");

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.IsNull(await store.GetEvent("ep-1", "evt-1"));
        CollectionAssert.AreEqual(new[] { ("ep-1", "ep-1") }, serviceBus.DeletedSubscriptions);
        Assert.HasCount(1, rebuilder.Rebuilt);
        Assert.HasCount(1, audit.Entries);
        Assert.AreEqual(MessageAuditType.PurgeMessages, audit.Entries[0].Type);
        Assert.IsFalse(audit.Entries[0].AccessDenied);
    }

    private static async Task<InMemoryMessageStore> SeedStoreAsync(string endpointId)
    {
        var store = new InMemoryMessageStore();
        await store.UploadPendingMessage("evt-1", "sess-1", endpointId, new UnresolvedEvent
        {
            EventId = "evt-1",
            SessionId = "sess-1",
            EndpointId = endpointId,
        });
        return store;
    }

    private static EndpointImplementation CreateSut(
        FakeServiceBusManagement serviceBus,
        ITopologyRebuilder rebuilder,
        string endpointId,
        RecordingAuditLogService? audit = null,
        string? environment = "dev",
        bool isSiteOwner = true,
        InMemoryMessageStore? store = null)
    {
        var settings = new Dictionary<string, string?>();
        if (environment is not null)
        {
            settings["Environment"] = environment;
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        store ??= new InMemoryMessageStore();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(rebuilder).BuildServiceProvider(),
        };

        return new EndpointImplementation(
            new HttpContextAccessor { HttpContext = httpContext },
            new FakePlatform(endpointId),
            configuration,
            store,
            store,
            store,
            serviceBus,
            new OwnerAuthorizationService(isSiteOwner),
            NullLogger<EndpointImplementation>.Instance,
            audit ?? new RecordingAuditLogService(),
            new StoreResultCache(new MemoryCache(new MemoryCacheOptions())),
            PayloadRedactionTests.NewRedaction());
    }

    /// <summary>Records each rebuild and whether the subscription had already been deleted.</summary>
    private sealed class OrderRecordingRebuilder(FakeServiceBusManagement serviceBus) : ITopologyRebuilder
    {
        public List<(string Topic, ExpectedSubscription Expected, bool DeletedFirst)> Rebuilt { get; } = new();

        public Task EnsureSubscriptionAsync(
            string topicName, ExpectedSubscription expected, CancellationToken cancellationToken = default)
        {
            Rebuilt.Add((topicName, expected, serviceBus.DeletedSubscriptions.Contains((topicName, expected.Name))));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAuditLogService : IAuditLogService
    {
        public List<MessageAuditType> Types { get; } = new();
        public List<(MessageAuditType Type, bool AccessDenied, string? EndpointId, string? Data)> Entries { get; } = new();

        public Task LogAuditAsync(
            MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null,
            string? auditorNameOverride = null, CancellationToken cancellationToken = default)
        {
            Types.Add(type);
            Entries.Add((type, accessDenied, endpointId, data));
            return Task.CompletedTask;
        }
    }

    private sealed class OwnerAuthorizationService(bool isSiteOwner) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) =>
            Task.FromResult(endpointId is not null || isSiteOwner);

        public Task<bool> CanReadPiiAsync() => Task.FromResult(true);

        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess
            {
                SiteRole = isSiteOwner ? AccessRole.Owner : AccessRole.None,
                IsPiiReader = true,
            });

        public string GetCurrentUserName() => "test-user";
    }

    private sealed class FakePlatform : IPlatform
    {
        private readonly List<IEndpoint> _endpoints;
        public FakePlatform(params string[] ids) => _endpoints = ids.Select(id => (IEndpoint)new FakeEndpoint(id)).ToList();
        public IEnumerable<IEndpoint> Endpoints => _endpoints;
        public IEnumerable<IEventType> EventTypes => Enumerable.Empty<IEventType>();
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
    }

    private sealed class FakeEndpoint : IEndpoint
    {
        public FakeEndpoint(string id) => Id = id;
        public string Id { get; }
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => Enumerable.Empty<IEventType>();
        public IEnumerable<IEventType> EventTypesConsumed => Enumerable.Empty<IEventType>();
        public IEnumerable<IRoleAssignment> RoleAssignments => Enumerable.Empty<IRoleAssignment>();
    }
}
