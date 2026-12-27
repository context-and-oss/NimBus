#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.Management.ServiceBus;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using McpAccessSettings = NimBus.MessageStore.States.McpAccessSettings;
using McpEndpointVisibility = NimBus.MessageStore.States.McpEndpointVisibility;
using McpChangeScope = NimBus.MessageStore.States.McpChangeScope;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Spec 058 §6.2–§6.5 & §11: end-to-end tests over the real MCP pipeline for the four endpoint
/// setup tools, expanded <c>nimbus_get_capabilities</c>, validation parity with REST, zero-secret
/// guarantee, audit ordering, and full access enforcement.
/// </summary>
[TestClass]
public class OperatorEndpointSetupToolsTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string OtherEndpoint = "ErpEndpoint";
    private const string SetupScopes = "nimbus.observe nimbus.setup";
    private const string TestSigningKey = "0123456789abcdef0123456789abcdef-test-key";
    private const string AllowedPrefix = "https://ops-agent.example/hooks";
    private const string SecretAudience = "api://ops-agent-audience-do-not-expose";

    private static readonly string[] SetupTools =
    [
        "nimbus_set_endpoint_ownership",
        "nimbus_subscribe_endpoint_alerts",
        "nimbus_unsubscribe_endpoint_alerts",
        "nimbus_list_endpoint_alert_subscriptions",
    ];

    // ── Capabilities ──────────────────────────────────────────────────────

    [TestMethod]
    public async Task Capabilities_expose_setup_actions_and_prefixes_without_audiences_only_when_permitted()
    {
        await using var ownerHost = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        await using var ownerClient = await ownerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var ownerCaps = await CallJsonAsync(ownerClient, "nimbus_get_capabilities");

        var permitted = Strings(ownerCaps.GetProperty("permittedActions"));
        CollectionAssert.Contains(permitted, "set_endpoint_ownership");
        CollectionAssert.Contains(permitted, "manage_alert_subscriptions");

        var prefixes = Strings(ownerCaps.GetProperty("features").GetProperty("alertWebhookPrefixes"));
        CollectionAssert.AreEqual(new[] { AllowedPrefix }, prefixes);
        Assert.DoesNotContain(SecretAudience, ownerCaps.GetRawText(), StringComparison.Ordinal);

        // Missing nimbus.setup scope -> prefixes withheld
        await using var noScopeClient = await ownerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe"));
        var noScopeCaps = await CallJsonAsync(noScopeClient, "nimbus_get_capabilities");
        Assert.AreEqual(JsonValueKind.Null, noScopeCaps.GetProperty("features").GetProperty("alertWebhookPrefixes").ValueKind);

        // Contributor only -> prefixes withheld
        await using var contribHost = await StartHostAsync(new McpTestHost.StubAccess { Contributor = true });
        await using var contribClient = await contribHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var contribCaps = await CallJsonAsync(contribClient, "nimbus_get_capabilities");
        Assert.AreEqual(JsonValueKind.Null, contribCaps.GetProperty("features").GetProperty("alertWebhookPrefixes").ValueKind);
        CollectionAssert.DoesNotContain(Strings(contribCaps.GetProperty("permittedActions")), "manage_alert_subscriptions");

        // Switch off -> prefixes withheld
        await using var offHost = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true }, p => p.Capabilities.SetupEndpoints = false);
        await using var offClient = await offHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var offCaps = await CallJsonAsync(offClient, "nimbus_get_capabilities");
        Assert.AreEqual(JsonValueKind.Null, offCaps.GetProperty("features").GetProperty("alertWebhookPrefixes").ValueKind);
    }

    // ── Tool visibility & direct-call access enforcement ──────────────────

    [TestMethod]
    public async Task Setup_tools_are_hidden_and_refused_when_switch_is_off()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true }, p => p.Capabilities.SetupEndpoints = false);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var listed = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var tool in SetupTools)
            Assert.IsFalse(listed.Contains(tool), $"{tool} must be hidden when SetupEndpoints is off.");

        foreach (var tool in SetupTools)
        {
            var result = await client.CallToolAsync(tool, new Dictionary<string, object?> { ["endpointId"] = Endpoint });
            Assert.IsTrue(result.IsError, $"{tool} must fail when SetupEndpoints is off.");
            StringAssert.Contains(ErrorText(result), "[PermissionDenied]", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public async Task Setup_tools_are_listed_when_switch_is_on_for_person_and_hidden_for_workload()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true });
        await using var person = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        await using var workload = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: McpOperatorPermissions.ObserveRole, name: null));

        var personTools = (await person.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var workloadTools = (await workload.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var tool in SetupTools)
        {
            Assert.IsTrue(personTools.Contains(tool), $"{tool} must be listed for a person when SetupEndpoints is on.");
            Assert.IsFalse(workloadTools.Contains(tool), $"{tool} must be hidden for a workload.");
        }

        // Direct call by workload is refused even as SiteOwner
        var refused = await workload.CallToolAsync("nimbus_list_endpoint_alert_subscriptions", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
        Assert.IsTrue(refused.IsError);
        StringAssert.Contains(ErrorText(refused), "[PermissionDenied]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Setup_tools_enforce_owner_scope_hidden_endpoint_change_on_and_rate_limit()
    {
        // Contributor refused
        await using (var contribHost = await StartHostAsync(new McpTestHost.StubAccess { Contributor = true }))
        await using (var client = await contribHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes)))
        {
            var r = await client.CallToolAsync("nimbus_list_endpoint_alert_subscriptions", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
            Assert.IsTrue(r.IsError);
            StringAssert.Contains(ErrorText(r), "[PermissionDenied]", StringComparison.Ordinal);
        }

        // Missing nimbus.setup refused
        await using (var ownerHost = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        await using (var client = await ownerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: "nimbus.observe")))
        {
            var r = await client.CallToolAsync("nimbus_list_endpoint_alert_subscriptions", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
            Assert.IsTrue(r.IsError);
            StringAssert.Contains(ErrorText(r), "[PermissionDenied]", StringComparison.Ordinal);
            StringAssert.Contains(ErrorText(r), "nimbus.setup", StringComparison.Ordinal);
        }

        // Hidden endpoint -> [EndpointNotFound]
        await using (var hiddenHost = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true }, p =>
        {
            p.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
            p.Endpoints.Hidden = [Endpoint];
        }))
        await using (var client = await hiddenHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes)))
        {
            var r = await client.CallToolAsync("nimbus_list_endpoint_alert_subscriptions", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
            Assert.IsTrue(r.IsError);
            StringAssert.Contains(ErrorText(r), "[EndpointNotFound]", StringComparison.Ordinal);
        }

        // Outside ChangeOn -> [PermissionDenied]
        await using (var scopedHost = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true }, p =>
        {
            p.Endpoints.Changes = McpChangeScope.Listed;
            p.Endpoints.ChangeOn = [OtherEndpoint];
        }))
        await using (var client = await scopedHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes)))
        {
            var r = await client.CallToolAsync("nimbus_list_endpoint_alert_subscriptions", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
            Assert.IsTrue(r.IsError);
            StringAssert.Contains(ErrorText(r), "[PermissionDenied]", StringComparison.Ordinal);
        }

        // Mutation limiter caps write tools at configured permit limit, while list tool takes no permit
        await using (var limitedHost = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            p => p.Limits.MutationsPerWindow = 1,
            extraSettings: new Dictionary<string, string?> { ["RateLimiting:Enabled"] = "true" }))
        await using (var client = await limitedHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes)))
        {
            // List tool takes no permit: calling it repeatedly before and after exhausting the limit succeeds.
            var list1 = await CallJsonAsync(client, "nimbus_list_endpoint_alert_subscriptions", new() { ["endpointId"] = Endpoint });
            Assert.AreEqual(0, list1.GetProperty("subscriptions").GetArrayLength());

            var version = EndpointOwnershipEditor.Version(null);
            var first = await CallJsonAsync(client, "nimbus_set_endpoint_ownership", new()
            {
                ["endpointId"] = Endpoint,
                ["ownershipVersion"] = version,
                ["owner"] = "Alice",
                ["reason"] = "Initial setup",
            });
            Assert.IsFalse(first.GetProperty("unchanged").GetBoolean());

            // Second mutation in the same window is rate-limited
            var second = await client.CallToolAsync("nimbus_set_endpoint_ownership", new Dictionary<string, object?>
            {
                ["endpointId"] = Endpoint,
                ["ownershipVersion"] = first.GetProperty("ownershipVersion").GetString(),
                ["owner"] = "Bob",
                ["reason"] = "Second write",
            });
            Assert.IsTrue(second.IsError);
            StringAssert.Contains(ErrorText(second), "[RateLimited]", StringComparison.Ordinal);

            // List tool still works even after mutation limit is exhausted
            var list2 = await CallJsonAsync(client, "nimbus_list_endpoint_alert_subscriptions", new() { ["endpointId"] = Endpoint });
            Assert.AreEqual(0, list2.GetProperty("subscriptions").GetArrayLength());
        }
    }

    // ── nimbus_set_endpoint_ownership ─────────────────────────────────────

    [TestMethod]
    public async Task Set_ownership_first_write_from_empty_and_partial_merge_and_clear_and_list_replace()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        // 1. First write from empty metadata using canonical empty version
        var v0 = EndpointOwnershipEditor.Version(null);
        var first = await CallJsonAsync(client, "nimbus_set_endpoint_ownership", new()
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = v0,
            ["owner"] = "Alice",
            ["team"] = "CRM",
            ["email"] = "crm@example.com",
            ["technicalContacts"] = new[] { new { name = "Ops1", email = "ops1@example.com" }, new { name = "Ops2", email = "ops2@example.com" } },
            ["sourceSystem"] = "Dynamics 365",
            ["repositoryUrl"] = "https://github.com/example/crm-adapter",
            ["approvalExpiryHours"] = 24,
            ["reason"] = "Initial endpoint onboarding",
        });

        Assert.IsFalse(first.GetProperty("unchanged").GetBoolean());
        var v1 = first.GetProperty("ownershipVersion").GetString()!;
        Assert.AreNotEqual(v0, v1);
        Assert.AreEqual("Alice", first.GetProperty("ownership").GetProperty("owner").GetString());
        Assert.AreEqual(2, first.GetProperty("ownership").GetProperty("technicalContacts").GetArrayLength());

        // 2. Partial merge: omit owner/sourceSystem/repositoryUrl -> kept; explicit null clears team; list replaces whole list
        var second = await CallJsonAsync(client, "nimbus_set_endpoint_ownership", new()
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = v1,
            ["team"] = null,
            ["technicalContacts"] = new[] { new { name = "Ops3", email = "ops3@example.com" } },
            ["reason"] = "Update contacts and clear team",
        });

        Assert.IsFalse(second.GetProperty("unchanged").GetBoolean());
        CollectionAssert.AreEquivalent(new[] { "team", "technicalContacts" }, Strings(second.GetProperty("changed")));
        var stored = await store.GetEndpointMetadata(Endpoint);
        Assert.IsNotNull(stored);
        Assert.AreEqual("Alice", stored.EndpointOwner, "Omitted field must keep stored value.");
        Assert.IsNull(stored.EndpointOwnerTeam, "Explicit null must clear stored value.");
        Assert.AreEqual("Dynamics 365", stored.SourceSystem);
        Assert.AreEqual(24, stored.ApprovalExpiryHours);
        Assert.IsNotNull(stored.TechnicalContacts);
        Assert.HasCount(1, stored.TechnicalContacts);
        Assert.AreEqual("Ops3", stored.TechnicalContacts[0].Name);

        // Verify audit rows recorded before/after, channel=mcp, clientId, reason
        var audits = host.Get<McpTestHost.RecordingAuditLog>().Rows
            .Where(r => r.Type == MessageAuditType.UpdateEndpointMetadata && r.Required)
            .ToList();
        Assert.HasCount(2, audits);
        StringAssert.Contains(audits[1].Data!, "\"channel\":\"mcp\"", StringComparison.Ordinal);
        StringAssert.Contains(audits[1].Data!, McpTestHost.AgentClientId, StringComparison.Ordinal);
        StringAssert.Contains(audits[1].Data!, "Update contacts and clear team", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Set_ownership_refuses_stale_version_without_writing_or_auditing()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint, EndpointOwner = "Alice" });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_set_endpoint_ownership", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = EndpointOwnershipEditor.Version(null),
            ["owner"] = "Bob",
            ["reason"] = "Overwrite attempt",
        });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[StaleEndpoint]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(result), "nimbus_get_endpoint", StringComparison.Ordinal);
        Assert.AreEqual("Alice", (await store.GetEndpointMetadata(Endpoint))!.EndpointOwner);
        Assert.IsEmpty(host.Get<McpTestHost.RecordingAuditLog>().Rows);
    }

    [TestMethod]
    public async Task Set_ownership_noop_writes_no_audit_row()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        var existing = new EndpointMetadata { EndpointId = Endpoint, EndpointOwner = "Alice", SourceSystem = "CRM" };
        await store.SetEndpointMetadata(existing);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await CallJsonAsync(client, "nimbus_set_endpoint_ownership", new()
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = EndpointOwnershipEditor.Version(existing),
            ["owner"] = "Alice",
            ["sourceSystem"] = "  CRM  ",
            ["reason"] = "No-op update",
        });

        Assert.IsTrue(result.GetProperty("unchanged").GetBoolean());
        Assert.AreEqual(0, result.GetProperty("changed").GetArrayLength());
        Assert.IsEmpty(host.Get<McpTestHost.RecordingAuditLog>().Rows);
    }

    [TestMethod]
    public async Task Set_ownership_writes_audit_before_store_and_blocks_write_when_audit_fails()
    {
        var failingAudit = new FailingAuditLog();
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.AddSingleton<IAuditLogService>(failingAudit));
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_set_endpoint_ownership", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ownershipVersion"] = EndpointOwnershipEditor.Version(null),
            ["owner"] = "Alice",
            ["reason"] = "Audit failure test",
        });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[AuditUnavailable]", StringComparison.Ordinal);
        Assert.IsNull(await store.GetEndpointMetadata(Endpoint), "Store must not be written when audit fails.");
    }

    [TestMethod]
    public async Task Set_ownership_validation_messages_match_REST_identically()
    {
        var cases = new (string Name, Action<Metadata> RestBody, Action<Dictionary<string, object?>> McpArgs)[]
        {
            ("owner too long",
                m => m.EndpointOwner = new string('a', 201),
                a => a["owner"] = new string('a', 201)),
            ("team too long",
                m => m.EndpointOwnerTeam = new string('t', 201),
                a => a["team"] = new string('t', 201)),
            ("email too long",
                m => m.EndpointOwnerEmail = new string('e', 401),
                a => a["email"] = new string('e', 401)),
            ("too many contacts",
                m => m.TechnicalContacts = Enumerable.Range(0, 51).Select(i => new NimBus.WebApp.ManagementApi.TechnicalContact { Name = $"C{i}", Email = $"c{i}@example.com" }).ToList(),
                a => a["technicalContacts"] = Enumerable.Range(0, 51).Select(i => new { name = $"C{i}", email = $"c{i}@example.com" }).ToArray()),
            ("invalid approval expiry",
                m => m.ApprovalExpiryHours = 0,
                a => a["approvalExpiryHours"] = 0),
            ("invalid repository url",
                m => m.RepositoryUrl = "http://insecure.example/repo",
                a => a["repositoryUrl"] = "http://insecure.example/repo"),
            ("invalid ticket link template",
                m => m.TicketLinkTemplate = "https://tracker.example/issues/no-placeholder",
                a => a["ticketLinkTemplate"] = "https://tracker.example/issues/no-placeholder"),
            ("invalid adapter mcp url",
                m => m.AdapterMcpUrl = "http://adapter.example/mcp",
                a => a["adapterMcpUrl"] = "http://adapter.example/mcp"),
            ("invalid record binding",
                m => m.RecordBindings = [new NimBus.WebApp.ManagementApi.RecordBinding { EventTypeId = "", PayloadPath = "id", Entity = "account" }],
                a => a["recordBindings"] = new[] { new { eventTypeId = "", payloadPath = "id", entity = "account" } }),
        };

        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            extraSettings: new Dictionary<string, string?> { ["RateLimiting:Enabled"] = "false" });
        var platform = host.Get<IPlatform>();
        var store = host.Get<InMemoryMessageStore>();
        var restController = CreateRestEndpointController(platform, store, host.Get<IAuditLogService>());
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var emptyVersion = EndpointOwnershipEditor.Version(null);

        foreach (var (name, restSetup, mcpSetup) in cases)
        {
            var body = new Metadata { Id = Endpoint };
            restSetup(body);
            var restResult = await restController.PostMetadataEndpointAsync(body, Endpoint) as BadRequestObjectResult;
            Assert.IsNotNull(restResult, $"REST must reject '{name}' with 400.");
            var restMessage = restResult.Value?.ToString();

            var mcpArgs = new Dictionary<string, object?>
            {
                ["endpointId"] = Endpoint,
                ["ownershipVersion"] = emptyVersion,
                ["reason"] = $"Parity check: {name}",
            };
            mcpSetup(mcpArgs);
            var mcpResult = await client.CallToolAsync("nimbus_set_endpoint_ownership", mcpArgs);
            Assert.IsTrue(mcpResult.IsError, $"MCP must reject '{name}'.");
            StringAssert.EndsWith(ErrorText(mcpResult), $"[InvalidArgument] {restMessage}", StringComparison.Ordinal, $"Validation message mismatch for '{name}'.");
        }
    }

    // ── nimbus_subscribe_endpoint_alerts ──────────────────────────────────

    [TestMethod]
    public async Task Subscribe_accepts_valid_bearer_url_is_idempotent_and_never_emits_signing_secret()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var raw1 = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["url"] = $"{AllowedPrefix}/crm-alerts?token=secret-path-value",
            ["frequencySeconds"] = 900,
            ["eventTypes"] = new[] { "CustomerChanged" },
            ["reason"] = "Wake up operations agent",
        });

        Assert.IsFalse(raw1.IsError == true, ErrorText(raw1));
        var rawJson = JsonSerializer.Serialize(raw1);
        Assert.DoesNotContain("nbwh_", rawJson, StringComparison.Ordinal);
        Assert.DoesNotContain("signingSecret", rawJson, StringComparison.OrdinalIgnoreCase);

        var first = ParseJson(raw1);
        var subId = first.GetProperty("subscriptionId").GetString()!;
        Assert.IsFalse(string.IsNullOrWhiteSpace(subId));
        Assert.AreEqual(Endpoint, first.GetProperty("endpointId").GetString());
        Assert.AreEqual("webhook", first.GetProperty("type").GetString());
        Assert.AreEqual(900, first.GetProperty("frequencySeconds").GetInt32());
        CollectionAssert.AreEqual(new[] { "CustomerChanged" }, Strings(first.GetProperty("eventTypes")));
        Assert.AreEqual("entra", first.GetProperty("authentication").GetString());
        Assert.IsFalse(first.GetProperty("existing").GetBoolean());

        // Audit row written with urlHost only (never path/query)
        var audits = host.Get<McpTestHost.RecordingAuditLog>().Rows
            .Where(r => r.Type == MessageAuditType.AlertSubscriptionCreated && r.Required)
            .ToList();
        Assert.HasCount(1, audits);
        StringAssert.Contains(audits[0].Data!, "https://ops-agent.example", StringComparison.Ordinal);
        Assert.DoesNotContain("secret-path-value", audits[0].Data!, StringComparison.Ordinal);
        StringAssert.Contains(audits[0].Data!, "\"channel\":\"mcp\"", StringComparison.Ordinal);

        // Repeat call with same URL (even with different frequency/eventTypes) returns existing: true and writes/audits nothing
        var second = await CallJsonAsync(client, "nimbus_subscribe_endpoint_alerts", new()
        {
            ["endpointId"] = Endpoint,
            ["url"] = $"  {AllowedPrefix}/crm-alerts?token=secret-path-value  ",
            ["frequencySeconds"] = 3600,
            ["eventTypes"] = Array.Empty<string>(),
            ["reason"] = "Retry",
        });

        Assert.IsTrue(second.GetProperty("existing").GetBoolean());
        Assert.AreEqual(subId, second.GetProperty("subscriptionId").GetString());
        Assert.AreEqual(900, second.GetProperty("frequencySeconds").GetInt32(), "Existing subscription frequency must be returned unchanged.");
        Assert.HasCount(1, (await store.GetSubscriptionsOnEndpoint(Endpoint)).ToList());
        Assert.HasCount(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Where(r => r.Type == MessageAuditType.AlertSubscriptionCreated));
    }

    [TestMethod]
    public async Task Subscribe_rejects_invalid_urls_frequencies_and_event_types()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            extraSettings: new Dictionary<string, string?> { ["RateLimiting:Enabled"] = "false" });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var badUrls = new[]
        {
            "https://other.example/hooks/crm",
            "http://ops-agent.example/hooks/crm",
            "https://user:pass@ops-agent.example/hooks/crm",
            $"{AllowedPrefix}/crm%2f..%2fother",
            $"{AllowedPrefix}/{new string('x', 2000)}",
        };

        foreach (var badUrl in badUrls)
        {
            var r = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
            {
                ["endpointId"] = Endpoint,
                ["url"] = badUrl,
                ["reason"] = "Bad URL test",
            });
            Assert.IsTrue(r.IsError, $"Expected error for URL: {badUrl}");
            StringAssert.Contains(ErrorText(r), "[InvalidArgument]", StringComparison.Ordinal);
        }

        // URL outside prefixes names the accepted prefixes
        var outside = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["url"] = "https://other.example/hooks/crm",
            ["reason"] = "Outside prefix",
        });
        StringAssert.Contains(ErrorText(outside), AllowedPrefix, StringComparison.Ordinal);

        // Invalid frequency
        var badFreq = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["url"] = $"{AllowedPrefix}/crm",
            ["frequencySeconds"] = 60,
            ["reason"] = "Bad frequency",
        });
        Assert.IsTrue(badFreq.IsError);
        StringAssert.Contains(ErrorText(badFreq), "[InvalidArgument]", StringComparison.Ordinal);

        // Unknown event type
        var badEvent = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["url"] = $"{AllowedPrefix}/crm",
            ["eventTypes"] = new[] { "UnknownEvent" },
            ["reason"] = "Bad event type",
        });
        Assert.IsTrue(badEvent.IsError);
        StringAssert.Contains(ErrorText(badEvent), "[InvalidArgument]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Subscribe_returns_feature_unavailable_without_signing_key()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            webhooks: new AlertWebhookOptions
            {
                SigningKey = null,
                BearerTokens = [new AlertWebhookBearerToken { UrlPrefix = AllowedPrefix, Audience = SecretAudience }],
            });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["url"] = $"{AllowedPrefix}/crm",
            ["reason"] = "No signing key",
        });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[FeatureUnavailable]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Subscribe_blocks_write_when_audit_fails()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.AddSingleton<IAuditLogService>(new FailingAuditLog()));
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_subscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["url"] = $"{AllowedPrefix}/crm",
            ["reason"] = "Audit failure",
        });

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(ErrorText(result), "[AuditUnavailable]", StringComparison.Ordinal);
        Assert.IsEmpty((await store.GetSubscriptionsOnEndpoint(Endpoint)).ToList());
    }

    // ── nimbus_unsubscribe_endpoint_alerts & nimbus_list_endpoint_alert_subscriptions ──

    [TestMethod]
    public async Task Unsubscribe_refuses_other_endpoint_and_other_author_allows_site_owner_and_is_idempotent()
    {
        await using var ownerHost = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = ownerHost.Get<InMemoryMessageStore>();
        var ownSub = (await store.SubscribeToEndpointNotification(Endpoint, "", "webhook", "Agent Operator", $"{AllowedPrefix}/own", [], "", 300))!;
        var otherAuthorSub = (await store.SubscribeToEndpointNotification(Endpoint, "other@example.com", "mail", "Someone Else", "", [], "", 300))!;
        var otherEndpointSub = (await store.SubscribeToEndpointNotification(OtherEndpoint, "", "webhook", "Agent Operator", $"{AllowedPrefix}/erp", [], "", 300))!;

        await using var ownerClient = await ownerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes, name: "Agent Operator"));

        // Another endpoint's subscription id returns removed: false without deleting it or writing an audit row
        var wrongEndpoint = await CallJsonAsync(ownerClient, "nimbus_unsubscribe_endpoint_alerts", new()
        {
            ["endpointId"] = Endpoint,
            ["subscriptionId"] = otherEndpointSub.Id,
            ["reason"] = "Wrong endpoint",
        });
        Assert.IsFalse(wrongEndpoint.GetProperty("removed").GetBoolean());
        Assert.AreEqual(otherEndpointSub.Id, wrongEndpoint.GetProperty("subscriptionId").GetString());
        Assert.HasCount(1, (await store.GetSubscriptionsOnEndpoint(OtherEndpoint)).ToList());
        Assert.AreEqual(0, ownerHost.Get<McpTestHost.RecordingAuditLog>().Rows.Count);

        // Another author's subscription is refused for non-site-owner
        var wrongAuthor = await ownerClient.CallToolAsync("nimbus_unsubscribe_endpoint_alerts", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["subscriptionId"] = otherAuthorSub.Id,
            ["reason"] = "Not my subscription",
        });
        Assert.IsTrue(wrongAuthor.IsError);
        StringAssert.Contains(ErrorText(wrongAuthor), "[PermissionDenied]", StringComparison.Ordinal);

        // Author removes own subscription
        var removed = await CallJsonAsync(ownerClient, "nimbus_unsubscribe_endpoint_alerts", new()
        {
            ["endpointId"] = Endpoint,
            ["subscriptionId"] = ownSub.Id,
            ["reason"] = "Clean up",
        });
        Assert.IsTrue(removed.GetProperty("removed").GetBoolean());
        Assert.AreEqual(ownSub.Id, removed.GetProperty("subscriptionId").GetString());
        Assert.HasCount(1, ownerHost.Get<McpTestHost.RecordingAuditLog>().Rows.Where(r => r.Type == MessageAuditType.AlertSubscriptionDeleted && r.Required));

        // Repeat unsubscribe returns removed: false with no new audit row
        var repeat = await CallJsonAsync(ownerClient, "nimbus_unsubscribe_endpoint_alerts", new()
        {
            ["endpointId"] = Endpoint,
            ["subscriptionId"] = ownSub.Id,
            ["reason"] = "Retry clean up",
        });
        Assert.IsFalse(repeat.GetProperty("removed").GetBoolean());
        Assert.HasCount(1, ownerHost.Get<McpTestHost.RecordingAuditLog>().Rows.Where(r => r.Type == MessageAuditType.AlertSubscriptionDeleted && r.Required));

        // Site Owner can remove another author's mail subscription
        await using var siteOwnerHost = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true }, store: store);
        await using var siteOwnerClient = await siteOwnerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes, name: "Site Admin"));
        var adminRemoved = await CallJsonAsync(siteOwnerClient, "nimbus_unsubscribe_endpoint_alerts", new()
        {
            ["endpointId"] = Endpoint,
            ["subscriptionId"] = otherAuthorSub.Id,
            ["reason"] = "Admin cleanup",
        });
        Assert.IsTrue(adminRemoved.GetProperty("removed").GetBoolean());
    }

    [TestMethod]
    public async Task List_subscriptions_omits_payload_filters_and_marks_authentication()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        await store.SubscribeToEndpointNotification(Endpoint, "", "webhook", "Alice", $"{AllowedPrefix}/wake", ["CustomerChanged"], "secret-payload-filter", 300);
        await store.SubscribeToEndpointNotification(Endpoint, "", "webhook", "Alice", "https://external.example/hook", [], "another-payload-filter", 900);
        await store.SubscribeToEndpointNotification(Endpoint, "alerts@example.com", "mail", "Bob", "", [], "mail-payload-filter", 3600);

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var raw = await client.CallToolAsync("nimbus_list_endpoint_alert_subscriptions", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
        Assert.IsFalse(raw.IsError == true, ErrorText(raw));

        var rawText = JsonSerializer.Serialize(raw);
        Assert.DoesNotContain("secret-payload-filter", rawText, StringComparison.Ordinal);
        Assert.DoesNotContain("another-payload-filter", rawText, StringComparison.Ordinal);
        Assert.DoesNotContain("mail-payload-filter", rawText, StringComparison.Ordinal);

        var subs = ParseJson(raw).GetProperty("subscriptions").EnumerateArray().ToList();
        Assert.HasCount(3, subs);

        var entraSub = subs.Single(s => s.GetProperty("url").GetString() == $"{AllowedPrefix}/wake");
        Assert.AreEqual("entra", entraSub.GetProperty("authentication").GetString());

        var sigSub = subs.Single(s => s.GetProperty("url").GetString() == "https://external.example/hook");
        Assert.AreEqual("signature", sigSub.GetProperty("authentication").GetString());

        var mailSub = subs.Single(s => s.GetProperty("type").GetString() == "mail");
        Assert.AreEqual("signature", mailSub.GetProperty("authentication").GetString());
        Assert.IsFalse(mailSub.TryGetProperty("payload", out _), "Payload filter must be omitted completely.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static async Task<McpTestHost> StartHostAsync(
        McpTestHost.StubAccess access,
        Action<McpAccessSettings>? policy = null,
        AlertWebhookOptions? webhooks = null,
        InMemoryMessageStore? store = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        store ??= new InMemoryMessageStore();
        var existing = await store.GetMcpAccessSettings();
        if (existing.Revision is null)
        {
            var settings = new McpAccessSettings { Revision = Guid.NewGuid().ToString() };
            settings.Capabilities.SetupEndpoints = true;
            policy?.Invoke(settings);
            Assert.IsTrue(await store.TrySetMcpAccessSettings(settings, null));
        }

        webhooks ??= new AlertWebhookOptions
        {
            SigningKey = TestSigningKey,
            BearerTokens = [new AlertWebhookBearerToken { UrlPrefix = AllowedPrefix, Audience = SecretAudience }],
        };

        void Configure(IServiceCollection services)
        {
            services.AddSingleton(access);
            McpTestHost.UseStore(services, store, webhooks);
            configureServices?.Invoke(services);
        }

        return extraSettings is null
            ? await McpTestHost.StartEntraAsync(Configure)
            : await McpTestHost.StartEntraAsync(extraSettings, Configure);
    }

    private static EndpointImplementation CreateRestEndpointController(IPlatform platform, InMemoryMessageStore store, IAuditLogService audit)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Alice")], "Test")),
        };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var auth = InterfaceFake<IEndpointAuthorizationService>.Create()
            .On(nameof(IEndpointAuthorizationService.HasRoleAsync), _ => Task.FromResult(true))
            .Instance;
        return new EndpointImplementation(
            accessor,
            platform,
            new ConfigurationBuilder().Build(),
            store,
            store,
            store,
            InterfaceFake<IServiceBusManagement>.Create().Instance,
            auth,
            NullLogger<EndpointImplementation>.Instance,
            audit,
            InterfaceFake<IStoreResultCache>.Create().Instance,
            new PayloadRedaction(NimBus.Core.Messages.PII.NullEventJsonMasker.Instance));
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(tool, args ?? new Dictionary<string, object?>());
        Assert.IsFalse(result.IsError == true, $"{tool} failed: {ErrorText(result)}");
        return ParseJson(result);
    }

    private static JsonElement ParseJson(CallToolResult result)
        => result.StructuredContent?.Deserialize<JsonElement>()
            ?? JsonDocument.Parse(result.Content.OfType<TextContentBlock>().First().Text).RootElement;

    private static string ErrorText(CallToolResult result)
        => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static string[] Strings(JsonElement array)
        => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    private sealed class CountingSubscriptionStore(ISubscriptionStore inner) : ISubscriptionStore
    {
        public List<string> QueriedEndpoints { get; } = [];

        public Task<NimBus.MessageStore.States.EndpointSubscription?> SubscribeToEndpointNotification(string endpointId, string mail, string type,
            string author, string url, List<string> eventTypes, string payload, int frequency)
            => inner.SubscribeToEndpointNotification(endpointId, mail, type, author, url, eventTypes, payload, frequency);

        public Task<IEnumerable<NimBus.MessageStore.States.EndpointSubscription>> GetSubscriptionsOnEndpoint(string endpointId)
        {
            QueriedEndpoints.Add(endpointId);
            return inner.GetSubscriptionsOnEndpoint(endpointId);
        }

        public Task<IEnumerable<NimBus.MessageStore.States.EndpointSubscription>> GetSubscriptionsOnEndpointWithEventtype(string endpoint,
            string eventtypes, string payload, string errorText)
            => inner.GetSubscriptionsOnEndpointWithEventtype(endpoint, eventtypes, payload, errorText);

        public Task<bool> UpdateSubscription(NimBus.MessageStore.States.EndpointSubscription subscription) => inner.UpdateSubscription(subscription);
        public Task<bool> UnsubscribeById(string endpointId, string id) => inner.UnsubscribeById(endpointId, id);
        public Task<bool> UnsubscribeByMail(string endpointId, string mail) => inner.UnsubscribeByMail(endpointId, mail);
        public Task<bool> DeleteSubscription(string subscriptionId) => inner.DeleteSubscription(subscriptionId);
    }

    [TestMethod]
    public async Task Unsubscribe_local_miss_returns_removed_false_with_one_local_read_only()
    {
        // Seed subscriptions on a readable other endpoint (ErpEndpoint), an unreadable endpoint
        // (BillingEndpoint), and test with hidden and absent ids too.
        var backing = new InMemoryMessageStore();
        var counting = new CountingSubscriptionStore(backing);
        var readableOtherSub = (await backing.SubscribeToEndpointNotification(OtherEndpoint, "", "webhook", "Agent Operator", $"{AllowedPrefix}/erp", [], "", 300))!;
        var unreadableSub = (await backing.SubscribeToEndpointNotification("BillingEndpoint", "", "webhook", "Agent Operator", $"{AllowedPrefix}/billing", [], "", 300))!;

        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            policy =>
            {
                policy.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                policy.Endpoints.Hidden = ["BillingEndpoint"];
            },
            store: backing,
            configureServices: services => services.AddSingleton<ISubscriptionStore>(counting));

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes, name: "Agent Operator"));

        foreach (var id in new[] { readableOtherSub.Id, unreadableSub.Id, "missing-subscription-id" })
        {
            counting.QueriedEndpoints.Clear();
            var result = await CallJsonAsync(client, "nimbus_unsubscribe_endpoint_alerts", new()
            {
                ["endpointId"] = Endpoint,
                ["subscriptionId"] = id,
                ["reason"] = "Check local miss",
            });

            Assert.IsFalse(result.GetProperty("removed").GetBoolean(), id);
            Assert.AreEqual(id, result.GetProperty("subscriptionId").GetString());
            CollectionAssert.AreEqual(new[] { Endpoint }, counting.QueriedEndpoints, $"Must read only {Endpoint} for {id}.");
        }

        Assert.AreEqual(0, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count);
        Assert.HasCount(1, (await backing.GetSubscriptionsOnEndpoint(OtherEndpoint)).ToList());
        Assert.HasCount(1, (await backing.GetSubscriptionsOnEndpoint("BillingEndpoint")).ToList());
    }

    private sealed class FailingAuditLog : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, CancellationToken cancellationToken = default)
            => throw new AuditUnavailableException("Audit store down.", new InvalidOperationException("Simulated failure."));

        public Task LogRequiredAuditForAsync(string auditorName, MessageAuditType type, HttpContext context, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, CancellationToken cancellationToken = default)
            => throw new AuditUnavailableException("Audit store down.", new InvalidOperationException("Simulated failure."));
    }
}
