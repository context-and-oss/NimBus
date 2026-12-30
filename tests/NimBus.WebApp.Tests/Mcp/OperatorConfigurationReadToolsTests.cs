#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AgentApiKeys;
using NimBus.WebApp.Services.AzureCost;
using NimBus.WebApp.Services.Heartbeat;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// End-to-end tests over the real MCP pipeline for the <c>ReadConfiguration</c> switch
/// and the three delegated Owner-only configuration read tools:
/// <c>nimbus_list_access</c>, <c>nimbus_get_platform_settings</c>, and <c>nimbus_get_topology_drift</c>.
/// </summary>
[TestClass]
public sealed class OperatorConfigurationReadToolsTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string OtherEndpoint = "ErpEndpoint";
    private const string ObserveScope = "nimbus.observe";

    private static readonly string[] ConfigReadTools =
    [
        "nimbus_list_access",
        "nimbus_get_platform_settings",
        "nimbus_get_topology_drift",
    ];

    // ── ReadConfiguration switch & read-only client compatibility ─────────

    [TestMethod]
    public async Task ReadConfiguration_off_hides_three_config_tools_refuses_and_audits_direct_calls_and_leaves_endpoint_config_unaffected()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            policy => policy.Capabilities.ReadConfiguration = false);

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
        var listed = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var tool in ConfigReadTools)
            Assert.IsFalse(listed.Contains(tool), $"Expected '{tool}' to be hidden when ReadConfiguration is off.");

        // nimbus_get_endpoint_configuration stays listed and callable.
        Assert.IsTrue(listed.Contains("nimbus_get_endpoint_configuration"));
        var epCfg = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        Assert.AreEqual(Endpoint, epCfg.GetProperty("endpointId").GetString());

        // Direct calls to the three tools are refused and audited as McpAccessRefused.
        foreach (var tool in ConfigReadTools)
        {
            var result = await client.CallToolAsync(tool, new Dictionary<string, object?>());
            Assert.IsTrue(result.IsError == true, $"Expected direct call to '{tool}' to fail.");
            StringAssert.Contains(ErrorText(result), "[PermissionDenied]", StringComparison.Ordinal);
            StringAssert.Contains(ErrorText(result), "turned off by an administrator", StringComparison.Ordinal);
        }

        var refusals = host.Get<McpTestHost.RecordingAuditLog>().Rows
            .Where(r => r.Type == MessageAuditType.McpAccessRefused)
            .ToList();
        Assert.AreEqual(3, refusals.Count, "Each refused config-read tool call should record an McpAccessRefused audit row.");
        foreach (var tool in ConfigReadTools)
            Assert.IsTrue(refusals.Any(r => r.Data?.Contains(tool, StringComparison.Ordinal) == true), $"Missing McpAccessRefused audit row for '{tool}'.");
    }

    [TestMethod]
    public async Task Read_only_approved_client_can_call_all_three_config_read_tools_when_ReadConfiguration_is_on()
    {
        var driftStub = InterfaceFake<IAdminService>.Create()
            .On("GetTopologyDriftAsync", args => Task.FromResult(new TopologyDriftResult(
                ((string)args[0]!).ToLowerInvariant(),
                TopicExists: true,
                HasDrift: false,
                MissingSubscriptions: [],
                MissingRules: [],
                DeprecatedSubscriptions: [],
                DeprecatedRules: [])))
            .Instance;

        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            policy =>
            {
                policy.Capabilities.ReadConfiguration = true;
                policy.Clients.Mode = McpClientMode.Approved;
                policy.Clients.Approved =
                [
                    new McpApprovedClient
                    {
                        ClientId = McpTestHost.AgentClientId,
                        Name = "Read-only Observer",
                        MayChange = false,
                    },
                ];
            },
            services =>
            {
                services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>());
                services.RemoveAll<IAdminService>();
                services.AddSingleton(driftStub);
            });

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
        var listed = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var tool in ConfigReadTools)
            Assert.IsTrue(listed.Contains(tool), $"Expected read-only client to see '{tool}' when ReadConfiguration is on.");

        var access = await CallJsonAsync(client, "nimbus_list_access", new());
        Assert.AreEqual("site", access.GetProperty("scope").GetString());

        var settings = await CallJsonAsync(client, "nimbus_get_platform_settings", new());
        Assert.IsTrue(settings.GetProperty("mcpAccess").GetProperty("capabilities").GetProperty("readConfiguration").GetBoolean());

        var drift = await CallJsonAsync(client, "nimbus_get_topology_drift", new() { ["endpointId"] = Endpoint });
        Assert.IsFalse(drift.GetProperty("hasDrift").GetBoolean());
    }

    // ── Delegated Owner-only enforcement (workloads & agent keys refused) ─

    [TestMethod]
    public async Task Workloads_and_agent_keys_are_refused_with_PermissionDenied_on_all_three_tools()
    {
        // 1. Workload (app-only token) — even when StubAccess reports SiteOwner.
        await using (var workloadHost = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            configureServices: services =>
                services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>())))
        {
            await using var workloadClient = await workloadHost.CreateClientAsync(
                McpTestHost.CreateToken(scopes: null, roles: McpOperatorPermissions.ObserveRole, name: null));

            foreach (var tool in ConfigReadTools)
            {
                var result = await workloadClient.CallToolAsync(tool, new Dictionary<string, object?>());
                Assert.IsTrue(result.IsError == true, $"Expected workload call to '{tool}' to fail.");
                StringAssert.Contains(ErrorText(result), "[PermissionDenied]", StringComparison.Ordinal);
            }

            var refusals = workloadHost.Get<McpTestHost.RecordingAuditLog>().Rows
                .Where(r => r.Type == MessageAuditType.McpAccessRefused)
                .ToList();
            Assert.AreEqual(3, refusals.Count);
        }

        // 2. MCP Agent Key — even when StubAccess reports SiteOwner.
        await using (var keyHost = await McpAgentKeyAuthenticationTests.StartKeysAsync(services =>
        {
            services.AddSingleton(new McpTestHost.StubAccess { SiteOwner = true });
            services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>());
        }))
        {
            var key = await McpAgentKeyAuthenticationTests.IssueAsync(keyHost, "ops-agent");
            await using var keyClient = await keyHost.CreateClientAsync(bearerToken: key);

            foreach (var tool in ConfigReadTools)
            {
                var result = await keyClient.CallToolAsync(tool, new Dictionary<string, object?>());
                Assert.IsTrue(result.IsError == true, $"Expected agent key call to '{tool}' to fail.");
                StringAssert.Contains(ErrorText(result), "[PermissionDenied]", StringComparison.Ordinal);
            }
        }
    }

    // ── nimbus_list_access ────────────────────────────────────────────────

    [TestMethod]
    public async Task List_access_enforces_site_and_endpoint_owner_roles_flags_agents_bounds_untrusted_labels_and_includes_effective_site_grants()
    {
        var longLabel = new string('L', 140);
        var siteAcl = new AccessControlList
        {
            Readers = ["reader@contoso.example", "agent:triage-bot"],
            Contributors = ["contrib@contoso.example"],
            Owners = ["site-owner@contoso.example"],
            PiiReaders = ["pii@contoso.example"],
            Labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["reader@contoso.example"] = longLabel,
                ["agent:triage-bot"] = "Triage Bot",
            },
        };
        var endpointAcl = new AccessControlList
        {
            Readers = ["ep-reader@contoso.example"],
            Contributors = ["agent:crm-worker"],
            Owners = ["ep-owner@contoso.example"],
            Labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["agent:crm-worker"] = "CRM Worker",
            },
        };

        // 1. Endpoint Owner (not Site Owner): refused for site access, allowed for their endpoint, refused for another endpoint.
        await using (var epOwnerHost = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            policy =>
            {
                policy.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                policy.Endpoints.Hidden = ["BillingEndpoint"];
            },
            services => services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>())))
        {
            var store = epOwnerHost.Get<InMemoryMessageStore>();
            await store.SetSiteAccessControl(siteAcl);
            await store.SetEndpointAccessControl(Endpoint, endpointAcl);

            await using var client = await epOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

            // Site access refused for non-site-owner.
            var siteDenied = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?>());
            Assert.IsTrue(siteDenied.IsError == true);
            StringAssert.Contains(ErrorText(siteDenied), "[PermissionDenied]", StringComparison.Ordinal);

            // Other endpoint (not owner on ErpEndpoint) refused.
            var otherDenied = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = OtherEndpoint });
            Assert.IsTrue(otherDenied.IsError == true);
            StringAssert.Contains(ErrorText(otherDenied), "[PermissionDenied]", StringComparison.Ordinal);

            // Unknown or hidden endpoint returns [EndpointNotFound].
            foreach (var bad in new[] { "NoSuchEndpoint", "BillingEndpoint" })
            {
                var notFound = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = bad });
                Assert.IsTrue(notFound.IsError == true);
                StringAssert.Contains(ErrorText(notFound), "[EndpointNotFound]", StringComparison.Ordinal);
            }

            // Own endpoint succeeds and includes effectiveSiteGrants.
            var epResult = await CallJsonAsync(client, "nimbus_list_access", new() { ["endpointId"] = Endpoint });
            Assert.AreEqual("endpoint", epResult.GetProperty("scope").GetString());
            Assert.AreEqual(Endpoint, epResult.GetProperty("endpointId").GetString());
            Assert.IsTrue(epResult.GetProperty("labelsAreUntrusted").GetBoolean());

            var epContrib = epResult.GetProperty("entries").GetProperty("contributors")[0];
            Assert.AreEqual("agent:crm-worker", epContrib.GetProperty("principal").GetString());
            Assert.IsTrue(epContrib.GetProperty("isAgent").GetBoolean());
            Assert.AreEqual("CRM Worker", epContrib.GetProperty("label").GetString());
            Assert.IsTrue(epContrib.GetProperty("labelUntrusted").GetBoolean());
            Assert.IsFalse(epContrib.GetProperty("labelTruncated").GetBoolean());

            // Effective site grants are included with truncated long label and agent flag.
            var siteReaders = epResult.GetProperty("effectiveSiteGrants").GetProperty("readers").EnumerateArray().ToList();
            var longReader = siteReaders.Single(r => r.GetProperty("principal").GetString() == "reader@contoso.example");
            Assert.IsFalse(longReader.GetProperty("isAgent").GetBoolean());
            Assert.IsTrue(longReader.GetProperty("labelTruncated").GetBoolean());
            Assert.IsTrue(longReader.GetProperty("labelUntrusted").GetBoolean());
            Assert.IsTrue(longReader.GetProperty("label").GetString()!.Length <= 100);

            var botReader = siteReaders.Single(r => r.GetProperty("principal").GetString() == "agent:triage-bot");
            Assert.IsTrue(botReader.GetProperty("isAgent").GetBoolean());
        }

        // 2. Site Owner: allowed for site access (effectiveSiteGrants is null) and any visible endpoint.
        await using (var siteOwnerHost = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            configureServices: services => services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>())))
        {
            var store = siteOwnerHost.Get<InMemoryMessageStore>();
            await store.SetSiteAccessControl(siteAcl);

            await using var client = await siteOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var siteResult = await CallJsonAsync(client, "nimbus_list_access", new());

            Assert.AreEqual("site", siteResult.GetProperty("scope").GetString());
            Assert.AreEqual(JsonValueKind.Null, siteResult.GetProperty("endpointId").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, siteResult.GetProperty("effectiveSiteGrants").ValueKind);
            Assert.AreEqual("site-owner@contoso.example", siteResult.GetProperty("entries").GetProperty("owners")[0].GetProperty("principal").GetString());
            Assert.AreEqual("pii@contoso.example", siteResult.GetProperty("entries").GetProperty("piiReaders")[0].GetProperty("principal").GetString());

            // Successful read writes no audit rows.
            Assert.AreEqual(0, siteOwnerHost.Get<McpTestHost.RecordingAuditLog>().Rows.Count);
        }
    }

    [TestMethod]
    public async Task List_access_requires_read_access_before_owner_check_and_reports_unreadable_endpoints_as_not_found()
    {
        // BillingEndpoint exists in the catalog and is not hidden, but the caller has no role on it.
        // ErpEndpoint is readable (not Owner); NoSuchEndpoint does not exist.
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>())))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

            var unreadable = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = "BillingEndpoint" });
            var unreadableLower = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = "billingendpoint" });
            var absent = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = "NoSuchEndpoint" });

            Assert.IsTrue(unreadable.IsError == true);
            Assert.IsTrue(unreadableLower.IsError == true);
            Assert.IsTrue(absent.IsError == true);
            StringAssert.Contains(ErrorText(unreadable), "[EndpointNotFound]", StringComparison.Ordinal);
            StringAssert.Contains(ErrorText(unreadableLower), "[EndpointNotFound]", StringComparison.Ordinal);
            StringAssert.Contains(ErrorText(absent), "[EndpointNotFound]", StringComparison.Ordinal);
            Assert.AreEqual(
                ErrorText(absent).Replace("NoSuchEndpoint", "BillingEndpoint", StringComparison.Ordinal),
                ErrorText(unreadable));
            Assert.IsFalse(ErrorText(unreadableLower).Contains("BillingEndpoint", StringComparison.Ordinal));
            Assert.AreEqual(0, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count);

            // A Reader on ErpEndpoint (including mixed casing) still receives the existing Owner refusal text.
            foreach (var name in new[] { OtherEndpoint, "eRpEnDpOiNt" })
            {
                var readableNonOwner = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = name });
                Assert.IsTrue(readableNonOwner.IsError == true);
                StringAssert.Contains(
                    ErrorText(readableNonOwner),
                    $"[PermissionDenied] nimbus_list_access requires Owner on endpoint '{OtherEndpoint}', or site Owner.",
                    StringComparison.Ordinal);
            }

            // An endpoint Owner with mixed casing gets the canonical endpoint id.
            var ownMixed = await CallJsonAsync(client, "nimbus_list_access", new() { ["endpointId"] = "cRmEnDpOiNt" });
            Assert.AreEqual(Endpoint, ownMixed.GetProperty("endpointId").GetString());
        }

        // A site Owner can read an endpoint not in ReadableEndpoints, including with mixed casing.
        await using (var siteOwnerHost = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            configureServices: services => services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>())))
        {
            await using var client = await siteOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var billingResult = await CallJsonAsync(client, "nimbus_list_access", new() { ["endpointId"] = "bIlLiNgEnDpOiNt" });
            Assert.AreEqual("endpoint", billingResult.GetProperty("scope").GetString());
            Assert.AreEqual("BillingEndpoint", billingResult.GetProperty("endpointId").GetString());
        }

        // A hidden endpoint answers the same [EndpointNotFound] as an unreadable or absent one.
        await using (var hiddenHost = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            policy =>
            {
                policy.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                policy.Endpoints.Hidden = [OtherEndpoint];
            },
            services => services.AddSingleton<IAccessControlStore>(sp => sp.GetRequiredService<InMemoryMessageStore>())))
        {
            await using var client = await hiddenHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var hidden = await client.CallToolAsync("nimbus_list_access", new Dictionary<string, object?> { ["endpointId"] = OtherEndpoint });
            Assert.IsTrue(hidden.IsError == true);
            StringAssert.Contains(ErrorText(hidden), "[EndpointNotFound]", StringComparison.Ordinal);
        }
    }

    // ── nimbus_get_platform_settings ──────────────────────────────────────

    [TestMethod]
    public async Task Get_platform_settings_enforces_site_owner_returns_all_sections_and_never_leaks_secrets_or_webhook_url()
    {
        const string secretWebhookUrl = "https://contoso.webhook.office.com/webhookb2/super-secret-token";
        var issuedSecret = string.Empty;

        // 1. Non-site-owner (even Endpoint Owner) is refused.
        await using (var epOwnerHost = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        {
            await using var client = await epOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var denied = await client.CallToolAsync("nimbus_get_platform_settings", new Dictionary<string, object?>());
            Assert.IsTrue(denied.IsError == true);
            StringAssert.Contains(ErrorText(denied), "[PermissionDenied]", StringComparison.Ordinal);
        }

        // 2. Site Owner gets heartbeat, audit, MCP summary, agent keys + anomalies, and cost visibility without secrets.
        var heartbeatFake = InterfaceFake<IHeartbeatService>.Create()
            .On("GetSettingsAsync", _ => Task.FromResult(new HeartbeatSettings
            {
                Enabled = true,
                IntervalSeconds = 120,
                TimeoutSeconds = 45,
                LastSentAtUtc = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc),
            }))
            .Instance;

        var auditFake = InterfaceFake<IAuditSettingsProvider>.Create()
            .On("GetDisabledAsync", _ => Task.FromResult<IReadOnlySet<MessageAuditType>>(
                new HashSet<MessageAuditType> { MessageAuditType.SearchEvents }))
            .Instance;

        var costFake = InterfaceFake<IAzureCostSnapshotService>.Create()
            .On("GetStatus", _ => new AzureCostFeatureStatus(
                Enabled: true,
                Configured: true,
                CacheTtlHours: 6,
                ResourceGroupName: "rg-nimbus-prod"))
            .Instance;

        var anomalyTracker = new AgentApiAnomalyTracker(TimeProvider.System, NullLogger<AgentApiAnomalyTracker>.Instance);
        for (int i = 0; i < 6; i++)
            anomalyTracker.Record("k-bad", "ops-agent", "ops-agent", AgentApiAnomalyReasons.RevokedKey, 401);

        await using var siteOwnerHost = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            policy =>
            {
                policy.ApprovalWebhookUrl = secretWebhookUrl;
                policy.AllowWorkloads = true;
                policy.AllowAgentKeys = true;
                policy.Capabilities.ReadConfiguration = true;
            },
            services =>
            {
                services.AddSingleton(heartbeatFake);
                services.AddSingleton(auditFake);
                services.AddSingleton<IAgentApiAnomalyTracker>(anomalyTracker);
                services.AddSingleton(costFake);
                var keyProviderFake = InterfaceFake<IAgentApiKeyProvider>.Create()
                    .On("Accept", _ => null)
                    .Instance;
                services.AddSingleton(sp => new AgentApiKeyService(
                    sp.GetRequiredService<IEndpointMetadataStore>(),
                    keyProviderFake,
                    TimeProvider.System));
            });

        var keyService = siteOwnerHost.Get<AgentApiKeyService>();
        var issued = await keyService.CreateAsync(
            agentId: "ops-agent",
            name: "Primary Key",
            expiresAtUtc: DateTime.UtcNow.AddDays(90),
            createdBy: "owner@contoso.example",
            use: AgentApiKeyUse.Mcp,
            mcp: new AgentApiKeyMcpGrant { Classify = true });
        Assert.AreEqual(AgentApiKeyChangeStatus.Saved, issued.Status);
        issuedSecret = issued.FullKey!;
        await siteOwnerHost.Get<IEndpointMetadataStore>().RecordAgentApiKeyUse(issued.Key!.KeyId, DateTime.UtcNow);

        await using var ownerClient = await siteOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
        var result = await CallJsonAsync(ownerClient, "nimbus_get_platform_settings", new());
        var raw = result.GetRawText();

        // Secrets & approval webhook URL must NEVER appear in the output.
        Assert.IsFalse(raw.Contains(secretWebhookUrl, StringComparison.Ordinal), "Approval webhook URL must not be leaked.");
        Assert.IsFalse(raw.Contains("super-secret-token", StringComparison.Ordinal), "Approval webhook URL must not be leaked.");
        Assert.IsFalse(raw.Contains(issuedSecret, StringComparison.Ordinal), "Agent API key secret must not be leaked.");

        // Heartbeat
        var hb = result.GetProperty("heartbeat");
        Assert.IsTrue(hb.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(120, hb.GetProperty("intervalSeconds").GetInt32());
        Assert.AreEqual(45, hb.GetProperty("timeoutSeconds").GetInt32());

        // Audit
        var audit = result.GetProperty("audit");
        CollectionAssert.Contains(
            audit.GetProperty("disabledTypes").EnumerateArray().Select(e => e.GetString()).ToList(),
            nameof(MessageAuditType.SearchEvents));
        Assert.IsTrue(audit.GetProperty("configurableTypes").GetArrayLength() > 0);
        Assert.IsTrue(audit.GetProperty("alwaysRecordedTypes").GetArrayLength() > 0);

        // MCP Access summary
        var mcp = result.GetProperty("mcpAccess");
        Assert.IsTrue(mcp.GetProperty("enabled").GetBoolean());
        Assert.IsTrue(mcp.GetProperty("hasApprovalWebhook").GetBoolean());
        Assert.IsTrue(mcp.GetProperty("capabilities").GetProperty("readConfiguration").GetBoolean());
        Assert.IsTrue(mcp.GetProperty("allowAgentKeys").GetBoolean());

        // Agent keys summary + anomalies
        var keys = result.GetProperty("agentKeys");
        Assert.AreEqual(1, keys.GetProperty("totalCount").GetInt32());
        Assert.AreEqual(1, keys.GetProperty("activeCount").GetInt32());
        Assert.AreEqual(0, keys.GetProperty("revokedCount").GetInt32());
        Assert.AreEqual(0, keys.GetProperty("expiredCount").GetInt32());
        Assert.AreNotEqual(JsonValueKind.Null, keys.GetProperty("lastUsedAtUtc").ValueKind);
        Assert.IsTrue(keys.GetProperty("openAnomalyCount").GetInt32() >= 1);
        Assert.AreEqual(issued.Key.KeyId, keys.GetProperty("keys")[0].GetProperty("keyId").GetString());
        Assert.AreEqual(AgentApiKeyFormat.Prefix + issued.Key.KeyId, keys.GetProperty("keys")[0].GetProperty("prefix").GetString());

        // Cost visibility
        var cost = result.GetProperty("costVisibility");
        Assert.IsTrue(cost.GetProperty("enabled").GetBoolean());
        Assert.IsTrue(cost.GetProperty("configured").GetBoolean());
        Assert.AreEqual(6, cost.GetProperty("cacheTtlHours").GetInt32());
        Assert.AreEqual("rg-nimbus-prod", cost.GetProperty("resourceGroupName").GetString());
    }

    // ── nimbus_get_topology_drift ─────────────────────────────────────────

    [TestMethod]
    public async Task Get_topology_drift_enforces_site_owner_supports_one_or_all_endpoints_handles_unavailable_admin_and_returns_next_actions()
    {
        // 1. Non-site-owner (even Endpoint Owner) is refused.
        await using (var epOwnerHost = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        {
            await using var client = await epOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var denied = await client.CallToolAsync("nimbus_get_topology_drift", new Dictionary<string, object?>());
            Assert.IsTrue(denied.IsError == true);
            StringAssert.Contains(ErrorText(denied), "[PermissionDenied]", StringComparison.Ordinal);
        }

        // 2. When IAdminService is unavailable, returns [FeatureUnavailable].
        await using (var noAdminHost = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            configureServices: services => services.RemoveAll<IAdminService>()))
        {
            await using var client = await noAdminHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var unavail = await client.CallToolAsync("nimbus_get_topology_drift", new Dictionary<string, object?>());
            Assert.IsTrue(unavail.IsError == true);
            StringAssert.Contains(ErrorText(unavail), "[FeatureUnavailable]", StringComparison.Ordinal);
        }

        // 3. Site Owner: single endpoint with drift, all visible endpoints (skipping hidden), and clean endpoint (empty nextActions).
        var driftByEndpoint = new Dictionary<string, TopologyDriftResult>(StringComparer.OrdinalIgnoreCase)
        {
            [Endpoint] = new TopologyDriftResult(
                "crmendpoint",
                TopicExists: true,
                HasDrift: true,
                MissingSubscriptions: ["crmendpoint-reply"],
                MissingRules: [new TopologyRuleDrift("agentdyn-erpendpoint", "dyn-orderplaced")],
                DeprecatedSubscriptions: ["orphan-sub"],
                DeprecatedRules: [new TopologyRuleDrift("orphan-sub", "orphan-rule")]),
            [OtherEndpoint] = new TopologyDriftResult(
                "erpendpoint",
                TopicExists: true,
                HasDrift: false,
                MissingSubscriptions: [],
                MissingRules: [],
                DeprecatedSubscriptions: [],
                DeprecatedRules: []),
        };

        var adminStub = InterfaceFake<IAdminService>.Create()
            .On("GetTopologyDriftAsync", args => Task.FromResult(driftByEndpoint[(string)args[0]!]))
            .Instance;

        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { SiteOwner = true },
            policy =>
            {
                policy.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                policy.Endpoints.Hidden = ["BillingEndpoint"];
            },
            services =>
            {
                services.RemoveAll<IAdminService>();
                services.AddSingleton(adminStub);
            });

        await using var ownerClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

        // Single endpoint with drift -> reports missing + deprecated + reconcileCommand + 2 nextActions.
        var single = await CallJsonAsync(ownerClient, "nimbus_get_topology_drift", new() { ["endpointId"] = Endpoint });
        Assert.IsTrue(single.GetProperty("hasDrift").GetBoolean());
        Assert.AreEqual("nb topology apply", single.GetProperty("reconcileCommand").GetString());
        Assert.AreEqual(1, single.GetProperty("endpoints").GetArrayLength());
        var ep = single.GetProperty("endpoints")[0];
        Assert.AreEqual(Endpoint, ep.GetProperty("endpointId").GetString());
        Assert.AreEqual("crmendpoint-reply", ep.GetProperty("missingSubscriptions")[0].GetString());
        Assert.AreEqual("orphan-sub", ep.GetProperty("deprecatedSubscriptions")[0].GetString());
        Assert.AreEqual("dyn-orderplaced", ep.GetProperty("missingRules")[0].GetProperty("ruleName").GetString());
        Assert.AreEqual("orphan-rule", ep.GetProperty("deprecatedRules")[0].GetProperty("ruleName").GetString());

        var nextActions = single.GetProperty("nextActions").EnumerateArray().ToList();
        Assert.AreEqual(2, nextActions.Count);
        Assert.IsTrue(nextActions.Any(a => a.GetProperty("id").GetString() == "apply_topology"
            && a.GetProperty("arguments").GetProperty("command").GetString() == "nb topology apply"));
        Assert.IsTrue(nextActions.Any(a => a.GetProperty("id").GetString() == "update_contracts"));
        foreach (var action in nextActions)
            CollectionAssert.Contains(OperatorNextActions.Labels.All.ToList(), action.GetProperty("label").GetString());

        // Clean single endpoint -> hasDrift=false, empty nextActions.
        var clean = await CallJsonAsync(ownerClient, "nimbus_get_topology_drift", new() { ["endpointId"] = OtherEndpoint });
        Assert.IsFalse(clean.GetProperty("hasDrift").GetBoolean());
        Assert.AreEqual(0, clean.GetProperty("nextActions").GetArrayLength());

        // Omitting endpointId inspects all visible endpoints (excludes hidden BillingEndpoint).
        var all = await CallJsonAsync(ownerClient, "nimbus_get_topology_drift", new());
        var inspectedIds = all.GetProperty("endpoints").EnumerateArray().Select(e => e.GetProperty("endpointId").GetString()).ToList();
        CollectionAssert.AreEquivalent(new[] { Endpoint, OtherEndpoint }, inspectedIds);
        Assert.IsTrue(all.GetProperty("hasDrift").GetBoolean());

        // Hidden or unknown endpoint -> [EndpointNotFound].
        var hidden = await ownerClient.CallToolAsync("nimbus_get_topology_drift", new Dictionary<string, object?> { ["endpointId"] = "BillingEndpoint" });
        Assert.IsTrue(hidden.IsError == true);
        StringAssert.Contains(ErrorText(hidden), "[EndpointNotFound]", StringComparison.Ordinal);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static async Task<McpTestHost> StartHostAsync(
        McpTestHost.StubAccess access,
        Action<McpAccessSettings>? customizePolicy = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var host = await McpTestHost.StartEntraAsync(services =>
        {
            services.AddSingleton(access);
            configureServices?.Invoke(services);
        });
        if (customizePolicy is not null)
        {
            var store = host.Get<IEndpointMetadataStore>();
            var current = await store.GetMcpAccessSettings();
            var next = current.Clone();
            customizePolicy(next);
            next.Revision = Guid.NewGuid().ToString();
            Assert.IsTrue(await store.TrySetMcpAccessSettings(next, current.Revision));
        }

        return host;
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        Assert.IsFalse(result.IsError == true, $"Tool '{tool}' failed: {ErrorText(result)}");
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static string ErrorText(CallToolResult result)
        => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
}
