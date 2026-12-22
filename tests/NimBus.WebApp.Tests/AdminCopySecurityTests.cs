#pragma warning disable CA1707, CA2007

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using NimBus.WebApp.Tests.Mcp;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Regression tests for admin Cosmos copy: requires both site Owner and PiiReader, restricts
/// targets to HTTPS Azure Cosmos DB endpoints passing the public-address guard, and records
/// the target host (never the key) in the audit log.
/// </summary>
[TestClass]
public sealed class AdminCopySecurityTests
{
    private const string EndpointId = "endpoint-a";
    private const string ValidCosmosHost = "nimbus-target.documents.azure.com";
    private const string SecretKey = "S3cr3tK3yValue==";
    private const string ValidConnectionString = $"AccountEndpoint=https://{ValidCosmosHost}:443/;AccountKey={SecretKey}";
    private static readonly IPAddress PublicIp = IPAddress.Parse("20.38.107.1");

    [TestMethod]
    public async Task Site_owner_without_PiiReader_is_refused_and_audited()
    {
        var harness = new Harness();

        var response = await harness.OwnerOnly().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });

        Assert.IsInstanceOfType<ForbidResult>(response.Result,
            "Site Owner without PiiReader must be refused when copying unmasked endpoint data.");
        Assert.AreEqual(0, harness.CopyCalls, "Denied caller must not invoke CopyEndpointDataAsync.");
        Assert.AreEqual(0, harness.DnsCalls, "Denied caller must not trigger DNS resolution.");
        var audit = harness.Audit.Logged.Single();
        Assert.AreEqual(MessageAuditType.CopyEndpointData, audit.Type);
        Assert.IsTrue(audit.AccessDenied);
        Assert.AreEqual(EndpointId, audit.EndpointId);
        Assert.IsNull(audit.Data, "Denied audit must not log any part of the caller's target string.");
    }

    [TestMethod]
    public async Task PiiReader_without_site_owner_is_refused_and_audited()
    {
        var harness = new Harness();

        var response = await harness.PiiReaderOnly().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });

        Assert.IsInstanceOfType<ForbidResult>(response.Result,
            "PiiReader without site Owner must be refused.");
        Assert.AreEqual(0, harness.CopyCalls);
        Assert.AreEqual(0, harness.DnsCalls);
        var audit = harness.Audit.Logged.Single();
        Assert.AreEqual(MessageAuditType.CopyEndpointData, audit.Type);
        Assert.IsTrue(audit.AccessDenied);
    }

    [TestMethod]
    [DataRow("http://nimbus-target.documents.azure.com:443/")]
    [DataRow("https://evil.example.com:443/")]
    [DataRow("https://documents.azure.com:443/")]
    [DataRow("https://nimbus-target.documents.azure.com.:443/")]
    [DataRow("https://169.254.169.254:443/")]
    [DataRow("https://127.0.0.1:8081/")]
    [DataRow("https://localhost:8081/")]
    [DataRow("https://nimbus-target.documents.azure.com:8081/")]
    [DataRow("https://user:pass@nimbus-target.documents.azure.com:443/")]
    [DataRow("https://nimbus-target.documents.azure.com:443/extra")]
    [DataRow("https://nimbus-target.documents.azure.com:443/?x=1")]
    [DataRow("https://nimbus-target.documents.azure.com:443/#frag")]
    public async Task Non_https_or_non_cosmos_or_malformed_target_is_refused(string endpointUrl)
    {
        var harness = new Harness();

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = $"AccountEndpoint={endpointUrl};AccountKey={SecretKey}" });

        var bad = response.Result as BadRequestObjectResult;
        Assert.IsNotNull(bad, $"Target '{endpointUrl}' must be rejected with 400 Bad Request.");
        Assert.AreEqual(0, harness.CopyCalls, "Invalid copy target must not reach CopyEndpointDataAsync.");
        Assert.AreEqual(0, harness.DnsCalls, "Syntactically invalid targets must be rejected before DNS.");
        Assert.IsFalse(((string)bad.Value!).Contains(SecretKey, StringComparison.OrdinalIgnoreCase),
            "Validation errors must never echo AccountKey.");
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("AccountEndpoint=https://nimbus-target.documents.azure.com:443/")]
    [DataRow("AccountKey=S3cr3tK3yValue==")]
    [DataRow("AccountEndpoint=https://nimbus-target.documents.azure.com:443/;AccountEndpoint=https://evil.example/;AccountKey=S3cr3tK3yValue==")]
    [DataRow("AccountEndpoint=https://nimbus-target.documents.azure.com:443/;AccountKey=a==;AccountKey=b==")]
    [DataRow("AccountEndpoint=https://nimbus-target.documents.azure.com:443/;AccountKey=S3cr3tK3yValue==;ExtraSetting=1")]
    public async Task Malformed_or_duplicate_connection_string_fields_are_refused(string connectionString)
    {
        var harness = new Harness();

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = connectionString });

        Assert.IsInstanceOfType<BadRequestObjectResult>(response.Result);
        Assert.AreEqual(0, harness.CopyCalls);
        Assert.AreEqual(0, harness.DnsCalls);
    }

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("10.0.0.5")]
    [DataRow("169.254.169.254")]
    [DataRow("172.16.0.1")]
    [DataRow("192.168.1.10")]
    [DataRow("::1")]
    [DataRow("fe80::1")]
    public async Task Cosmos_host_resolving_to_private_address_is_refused(string privateIp)
    {
        var harness = new Harness(resolvedAddresses: [IPAddress.Parse(privateIp)]);

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });

        Assert.IsInstanceOfType<BadRequestObjectResult>(response.Result,
            $"Target resolving to private address '{privateIp}' must be refused.");
        Assert.AreEqual(0, harness.CopyCalls);
    }

    [TestMethod]
    public async Task Cosmos_host_with_mixed_public_and_private_or_empty_or_failed_dns_is_refused()
    {
        // Mixed public + private DNS records must fail closed.
        var mixedHarness = new Harness(resolvedAddresses: [PublicIp, IPAddress.Parse("10.1.2.3")]);
        var mixedResp = await mixedHarness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });
        Assert.IsInstanceOfType<BadRequestObjectResult>(mixedResp.Result);
        Assert.AreEqual(0, mixedHarness.CopyCalls);

        // Empty DNS result must fail closed.
        var emptyHarness = new Harness(resolvedAddresses: []);
        var emptyResp = await emptyHarness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });
        Assert.IsInstanceOfType<BadRequestObjectResult>(emptyResp.Result);
        Assert.AreEqual(0, emptyHarness.CopyCalls);

        // DNS SocketException must return a sanitized 400.
        var failingHarness = new Harness(dnsException: new SocketException((int)SocketError.HostNotFound));
        var failingResp = await failingHarness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });
        Assert.IsInstanceOfType<BadRequestObjectResult>(failingResp.Result);
        Assert.AreEqual(0, failingHarness.CopyCalls);
    }

    [TestMethod]
    public async Task Wrapped_connect_guard_exception_returns_sanitized_400()
    {
        var harness = new Harness(
            copyException: new HttpRequestException(
                "Connection refused",
                new AlertWebhookBlockedException($"blocked {SecretKey}")));

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = ValidConnectionString });

        var bad = response.Result as BadRequestObjectResult;
        Assert.IsNotNull(bad, "Wrapped AlertWebhookBlockedException must map to 400 Bad Request.");
        Assert.AreEqual(AdminCopyTargetValidator.BlockedTargetMessage, bad.Value);
        Assert.AreEqual(0, harness.Audit.Logged.Count, "Blocked copy must not write a completed audit row.");
    }

    [TestMethod]
    public async Task Unsupported_storage_provider_returns_400_before_dns_resolution()
    {
        var harness = new Harness(supportsCrossAccountCopy: false);

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = "AccountEndpoint=https://invalid.example/;AccountKey=x" });

        var bad = response.Result as BadRequestObjectResult;
        Assert.IsNotNull(bad);
        StringAssert.Contains((string)bad.Value!, "supported only when the Cosmos DB storage provider is active", StringComparison.Ordinal);
        Assert.AreEqual(0, harness.DnsCalls, "Unsupported storage must fail before target DNS resolution.");
        Assert.AreEqual(0, harness.CopyCalls);
    }

    [TestMethod]
    [DataRow("nimbus-target.documents.azure.com")]
    [DataRow("NIMBUS-TARGET.DOCUMENTS.AZURE.US")]
    [DataRow("nimbus-target.documents.azure.cn")]
    public async Task Completed_copy_audit_records_canonical_target_host_first_and_never_the_key(string host)
    {
        var harness = new Harness();

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = $"AccountEndpoint=https://{host}:443/;AccountKey={SecretKey}" });

        Assert.IsInstanceOfType<OkObjectResult>(response.Result);
        var audit = harness.Audit.Logged.Single();
        Assert.AreEqual(MessageAuditType.CopyEndpointData, audit.Type);
        Assert.IsFalse(audit.AccessDenied);
        Assert.IsNotNull(audit.Data);
        var data = JObject.Parse(audit.Data!);
        Assert.AreEqual(host.ToLowerInvariant(), (string?)data["targetHost"],
            "Audit record must name the canonical lowercase target host.");
        // targetHost must appear right after action so 4 KB truncation cannot drop it.
        var propertyOrder = data.Properties().Select(p => p.Name).Take(2).ToArray();
        CollectionAssert.AreEqual(new[] { "action", "targetHost" }, propertyOrder);
        Assert.IsFalse(audit.Data!.Contains(SecretKey, StringComparison.OrdinalIgnoreCase),
            "Audit record must never contain the AccountKey.");
        Assert.IsFalse(audit.Data.Contains("AccountKey", StringComparison.OrdinalIgnoreCase),
            "Audit record must never contain the connection string.");
    }

    [TestMethod]
    public async Task Hostname_exceeding_rfc_length_limit_is_refused_before_dns()
    {
        var harness = new Harness();
        var longLabel = new string('a', 60);
        var host = $"{longLabel}.{longLabel}.{longLabel}.{longLabel}.documents.azure.com";
        Assert.IsGreaterThan(253, host.Length);

        var response = await harness.OwnerWithPii().PostAdminCopyAsync(
            EndpointId,
            new CopyRequest { TargetConnectionString = $"AccountEndpoint=https://{host}:443/;AccountKey={SecretKey}" });

        Assert.IsInstanceOfType<BadRequestObjectResult>(response.Result);
        Assert.AreEqual(0, harness.DnsCalls, "Overlong hostnames must be rejected before DNS resolution.");
        Assert.AreEqual(0, harness.CopyCalls);
    }

    [TestMethod]
    public void Guarded_cosmos_client_options_use_gateway_mode_and_limit_to_endpoint()
    {
        var options = AdminCopyTargetValidator.CreateGuardedClientOptions();

        Assert.AreEqual(ConnectionMode.Gateway, options.ConnectionMode,
            "Copy CosmosClient must use Gateway mode so all traffic passes through the guarded HTTP handler.");
        Assert.IsTrue(options.LimitToEndpoint,
            "Copy CosmosClient must set LimitToEndpoint = true to prevent SDK region discovery to unvalidated hosts.");
        Assert.IsNotNull(options.HttpClientFactory);
        using var client = options.HttpClientFactory();
        Assert.IsNotNull(client);
    }

    private sealed class Harness
    {
        private readonly IPlatform _platform = new FakePlatform(EndpointId);
        private readonly IPAddress[] _resolvedAddresses;
        private readonly Exception? _dnsException;
        private readonly Exception? _copyException;
        private readonly bool _supportsCrossAccountCopy;

        public Harness(
            IPAddress[]? resolvedAddresses = null,
            Exception? dnsException = null,
            Exception? copyException = null,
            bool supportsCrossAccountCopy = true)
        {
            _resolvedAddresses = resolvedAddresses ?? [PublicIp];
            _dnsException = dnsException;
            _copyException = copyException;
            _supportsCrossAccountCopy = supportsCrossAccountCopy;
        }

        public RecordingAudit Audit { get; } = new();
        public int CopyCalls { get; private set; }
        public int DnsCalls { get; private set; }

        public AdminImplementation OwnerOnly() => Create(
            new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue));

        public AdminImplementation PiiReaderOnly() => Create(
            new Claim(ClaimTypes.Role, EndpointAuthorizationService.PiiReaderRoleName));

        public AdminImplementation OwnerWithPii() => Create(
            new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue),
            new Claim(ClaimTypes.Role, EndpointAuthorizationService.PiiReaderRoleName));

        private AdminImplementation Create(params Claim[] claims)
        {
            var accessor = new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test")),
                },
            };
            var configuration = new ConfigurationBuilder().Build();
            var authorization = new EndpointAuthorizationService(
                accessor,
                _platform,
                NullLogger<EndpointAuthorizationService>.Instance,
                configuration,
                new AccessControlSnapshotProvider(new InMemoryMessageStore(), NullLogger<AccessControlSnapshotProvider>.Instance));

            var adminFake = InterfaceFake<IAdminService>.Create()
                .On(nameof(IAdminService.CopyEndpointDataAsync), _ =>
                {
                    CopyCalls++;
                    if (_copyException is not null)
                        return Task.FromException<CopyResult>(_copyException);
                    return Task.FromResult(new CopyResult { EventsCopied = 3, MessagesCopied = 5 });
                });

            var validator = new AdminCopyTargetValidator((_, _) =>
            {
                DnsCalls++;
                if (_dnsException is not null)
                    return Task.FromException<IPAddress[]>(_dnsException);
                return Task.FromResult(_resolvedAddresses);
            });

            return new AdminImplementation(
                accessor,
                adminFake.Instance,
                subscriptionAdminService: null!,
                _platform,
                configuration,
                Audit,
                authorization,
                heartbeatService: null!,
                storageCapabilities: new FixedCapabilities(_supportsCrossAccountCopy),
                copyTargetValidator: validator);
        }
    }

    private sealed class FixedCapabilities(bool supportsCrossAccountCopy) : IStorageProviderCapabilities
    {
        public bool SupportsCrossAccountCopy => supportsCrossAccountCopy;
    }

    private sealed record AuditCall(MessageAuditType Type, bool AccessDenied, string? EndpointId, string? Data);

    private sealed class RecordingAudit : IAuditLogService
    {
        private readonly ConcurrentQueue<AuditCall> _logged = new();
        public IReadOnlyList<AuditCall> Logged => _logged.ToList();

        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
        {
            _logged.Enqueue(new AuditCall(type, accessDenied, endpointId, data));
            return Task.CompletedTask;
        }
    }

    private sealed class FakePlatform(params string[] endpointIds) : IPlatform
    {
        private readonly List<IEndpoint> _endpoints = endpointIds.Select(id => (IEndpoint)new FakeEndpoint(id)).ToList();
        public IEnumerable<IEndpoint> Endpoints => _endpoints;
        public IEnumerable<IEventType> EventTypes => Enumerable.Empty<IEventType>();
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
    }

    private sealed class FakeEndpoint(string id) : IEndpoint
    {
        public string Id { get; } = id;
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
