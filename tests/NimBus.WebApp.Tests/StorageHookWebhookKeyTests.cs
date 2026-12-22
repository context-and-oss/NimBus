#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.Hubs;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Covers the webhook-key gate on the anonymous storage-hook endpoint: the key
/// is accepted from the X-Webhook-Key header (preferred) or the legacy ?key=
/// query parameter, compared in fixed time, and fails closed outside
/// Development when unconfigured.
/// </summary>
[TestClass]
public class StorageHookWebhookKeyTests
{
    private const string ConfiguredKey = "test-webhook-key-123";
    private const string KnownEndpointId = "ep-1";

    [TestMethod]
    public async Task Receive_accepts_key_from_header_and_pushes_update()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[StorageHookImplementation.WebhookKeyHeaderName] = ConfiguredKey;
        var proxy = new RecordingClientProxy();
        var sut = CreateSut(ConfiguredKey, Environments.Production, context, proxy);

        var result = await sut.StoragehookReceiveAsync(KnownEndpointId);

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(1, proxy.SentMethods.Count);
    }

    [TestMethod]
    public async Task Receive_accepts_legacy_key_from_query_string()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?key={ConfiguredKey}");
        var sut = CreateSut(ConfiguredKey, Environments.Production, context, new RecordingClientProxy());

        var result = await sut.StoragehookReceiveAsync(KnownEndpointId);

        Assert.IsInstanceOfType<OkResult>(result);
    }

    [TestMethod]
    public async Task Receive_rejects_wrong_key()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[StorageHookImplementation.WebhookKeyHeaderName] = "wrong-key";
        var sut = CreateSut(ConfiguredKey, Environments.Production, context, new RecordingClientProxy());

        var result = await sut.StoragehookReceiveAsync(KnownEndpointId);

        Assert.IsInstanceOfType<UnauthorizedResult>(result);
    }

    [TestMethod]
    public async Task Receive_rejects_missing_key()
    {
        var sut = CreateSut(ConfiguredKey, Environments.Production, new DefaultHttpContext(), new RecordingClientProxy());

        var result = await sut.StoragehookReceiveAsync(KnownEndpointId);

        Assert.IsInstanceOfType<UnauthorizedResult>(result);
    }

    [TestMethod]
    public async Task Receive_fails_closed_when_key_unconfigured_outside_development()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=anything");
        var sut = CreateSut(configuredKey: null, Environments.Production, context, new RecordingClientProxy());

        var result = await sut.StoragehookReceiveAsync(KnownEndpointId);

        Assert.IsInstanceOfType<UnauthorizedResult>(result);
    }

    [TestMethod]
    public async Task Receive_allows_unconfigured_key_in_development()
    {
        var sut = CreateSut(configuredKey: null, Environments.Development, new DefaultHttpContext(), new RecordingClientProxy());

        var result = await sut.StoragehookReceiveAsync(KnownEndpointId);

        Assert.IsInstanceOfType<OkResult>(result);
    }

    [TestMethod]
    public async Task Receive_with_valid_key_but_unknown_endpoint_returns_bad_request()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[StorageHookImplementation.WebhookKeyHeaderName] = ConfiguredKey;
        var sut = CreateSut(ConfiguredKey, Environments.Production, context, new RecordingClientProxy());

        var result = await sut.StoragehookReceiveAsync("unknown-endpoint");

        Assert.IsInstanceOfType<BadRequestResult>(result);
    }

    [TestMethod]
    public async Task Heartbeat_hook_pushes_update_for_a_known_endpoint()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[StorageHookImplementation.WebhookKeyHeaderName] = ConfiguredKey;
        var proxy = new RecordingClientProxy();
        var sut = CreateSut(ConfiguredKey, Environments.Production, context, proxy);

        var result = await sut.PostStoragehookHeartbeatAsync(KnownEndpointId);

        Assert.IsInstanceOfType<OkResult>(result);
        CollectionAssert.AreEqual(new[] { NimBus.WebApp.Constants.EventSignalNames.HeartbeatUpdate }, proxy.SentMethods);
    }

    [TestMethod]
    public async Task Heartbeat_hook_rejects_missing_key_and_unknown_endpoint()
    {
        var unauthenticated = CreateSut(ConfiguredKey, Environments.Production, new DefaultHttpContext(), new RecordingClientProxy());
        Assert.IsInstanceOfType<UnauthorizedResult>(await unauthenticated.PostStoragehookHeartbeatAsync(KnownEndpointId));

        var context = new DefaultHttpContext();
        context.Request.Headers[StorageHookImplementation.WebhookKeyHeaderName] = ConfiguredKey;
        var authenticated = CreateSut(ConfiguredKey, Environments.Production, context, new RecordingClientProxy());
        Assert.IsInstanceOfType<BadRequestResult>(await authenticated.PostStoragehookHeartbeatAsync("unknown-endpoint"));
    }

    [TestMethod]
    public async Task Servicehealth_hook_accepts_only_the_resolver()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[StorageHookImplementation.WebhookKeyHeaderName] = ConfiguredKey;
        var proxy = new RecordingClientProxy();
        var sut = CreateSut(ConfiguredKey, Environments.Production, context, proxy);

        Assert.IsInstanceOfType<OkResult>(await sut.PostStoragehookServicehealthAsync(NimBus.Core.Messages.Constants.ResolverId));
        CollectionAssert.AreEqual(new[] { NimBus.WebApp.Constants.EventSignalNames.ServiceHealthUpdate }, proxy.SentMethods);

        // The route must not become an open broadcast channel for arbitrary ids.
        Assert.IsInstanceOfType<BadRequestResult>(await sut.PostStoragehookServicehealthAsync(KnownEndpointId));
        Assert.AreEqual(1, proxy.SentMethods.Count);
    }

    [TestMethod]
    public async Task Servicehealth_hook_rejects_missing_key()
    {
        var sut = CreateSut(ConfiguredKey, Environments.Production, new DefaultHttpContext(), new RecordingClientProxy());

        var result = await sut.PostStoragehookServicehealthAsync(NimBus.Core.Messages.Constants.ResolverId);

        Assert.IsInstanceOfType<UnauthorizedResult>(result);
    }

    private static StorageHookImplementation CreateSut(
        string? configuredKey, string environment, HttpContext httpContext, RecordingClientProxy proxy)
    {
        var configValues = new Dictionary<string, string?>();
        if (configuredKey is not null)
        {
            configValues["EventGrid:WebhookKey"] = configuredKey;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();

        var hub = new FakeHubContext(proxy);
        var store = new InMemoryMessageStore();
        var platform = new FakePlatform(KnownEndpointId);
        var snapshots = new AccessControlSnapshotProvider(store, NullLogger<AccessControlSnapshotProvider>.Instance);
        var resolver = new EndpointAccessResolver(platform, configuration, NullLogger<EndpointAccessResolver>.Instance);
        var connections = new GridEventsHubConnectionRegistry(snapshots, resolver, NullLogger<GridEventsHubConnectionRegistry>.Instance);
        connections.RegisterForTesting("site-reader", HubConnectionPermissions.SiteReader);

        return new StorageHookImplementation(
            hub,
            connections,
            NullLogger<StorageHookImplementation>.Instance,
            new EndpointUpdateBroadcaster(
                hub,
                store,
                new StoreResultCache(new MemoryCache(new MemoryCacheOptions())),
                TimeProvider.System,
                NullLogger<EndpointUpdateBroadcaster>.Instance,
                connections),
            platform,
            new HttpContextAccessor { HttpContext = httpContext },
            new FakeHostEnvironment(environment),
            configuration);
    }

    internal sealed class FakeHostEnvironment : IHostEnvironment
    {
        public FakeHostEnvironment(string environmentName) => EnvironmentName = environmentName;

        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "NimBus.WebApp.Tests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    internal sealed class FakeHubContext : IHubContext<GridEventsHub>
    {
        private readonly FakeHubClients _clients;

        public FakeHubContext(RecordingClientProxy proxy) => _clients = new FakeHubClients(proxy);

        public IHubClients Clients => _clients;
        public IReadOnlyList<IReadOnlyList<string>> SentTargets => _clients.SentTargets;
        public IGroupManager Groups => throw new NotSupportedException();
    }

    internal sealed class FakeHubClients : IHubClients
    {
        private readonly RecordingClientProxy _proxy;
        private readonly object _gate = new();
        private readonly List<IReadOnlyList<string>> _sentTargets = new();

        public FakeHubClients(RecordingClientProxy proxy) => _proxy = proxy;

        public IReadOnlyList<IReadOnlyList<string>> SentTargets
        {
            get { lock (_gate) return [.. _sentTargets]; }
        }

        public IClientProxy All => throw new InvalidOperationException("Broadcasters must never target Clients.All.");
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new InvalidOperationException("Broadcasters must not target Clients.AllExcept.");
        public IClientProxy Client(string connectionId) => throw new InvalidOperationException("Unexpected Clients.Client call.");
        public IClientProxy Clients(IReadOnlyList<string> connectionIds)
        {
            lock (_gate) _sentTargets.Add([.. connectionIds]);
            return _proxy;
        }
        public IClientProxy Group(string groupName) => throw new InvalidOperationException("Unexpected Clients.Group call.");
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new InvalidOperationException("Unexpected Clients.GroupExcept call.");
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new InvalidOperationException("Unexpected Clients.Groups call.");
        public IClientProxy User(string userId) => throw new InvalidOperationException("Unexpected Clients.User call.");
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new InvalidOperationException("Unexpected Clients.Users call.");
    }

    internal sealed class RecordingClientProxy : IClientProxy
    {
        private readonly object _gate = new();
        private readonly List<string> _sentMethods = new();
        private readonly List<object?[]> _sentArgs = new();

        public List<string> SentMethods
        {
            get { lock (_gate) return [.. _sentMethods]; }
        }

        public List<object?[]> SentArgs
        {
            get { lock (_gate) return [.. _sentArgs]; }
        }

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _sentMethods.Add(method);
                _sentArgs.Add(args);
            }

            return Task.CompletedTask;
        }
    }

    internal sealed class FakePlatform : IPlatform
    {
        private readonly List<IEndpoint> _endpoints;

        public FakePlatform(params string[] endpointIds)
        {
            _endpoints = endpointIds.Select(id => (IEndpoint)new FakeEndpoint(id)).ToList();
        }

        public IEnumerable<IEndpoint> Endpoints => _endpoints;
        public IEnumerable<IEventType> EventTypes => Enumerable.Empty<IEventType>();
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
    }

    internal sealed class FakeEndpoint : IEndpoint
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
