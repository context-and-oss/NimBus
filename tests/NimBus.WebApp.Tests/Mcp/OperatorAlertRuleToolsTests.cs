#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Mcp.Tools;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// End-to-end tests over the real MCP pipeline for <c>nimbus_create_endpoint_alert_rule</c>,
/// <c>nimbus_update_endpoint_alert_rule</c>, <c>nimbus_delete_endpoint_alert_rule</c>,
/// <c>ruleVersion</c> concurrency, bearer-token webhook prefix enforcement, zero-secret parity,
/// REST-vs-MCP validation parity, required pre-write audit, capabilities, and guided next actions.
/// </summary>
[TestClass]
public sealed partial class OperatorAlertRuleToolsTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string OtherEndpoint = "ErpEndpoint";
    private const string SetupScopes = "nimbus.observe nimbus.setup";
    private const string ObserveScope = "nimbus.observe";
    private const string SigningKey = "0123456789abcdef0123456789abcdef";
    private const string AllowedPrefix = "https://agents.contoso.example/hooks";
    private const string ValidWebhookUrl = "https://agents.contoso.example/hooks/crm";
    private const string ValidWebhookUrl2 = "https://agents.contoso.example/hooks/crm-secondary";
    private const string OutsidePrefixUrl = "https://other.contoso.example/hooks/crm";
    private const string MailAddress = "ops-team@contoso.example";

    private static readonly string[] AlertRuleTools =
    [
        "nimbus_create_endpoint_alert_rule",
        "nimbus_update_endpoint_alert_rule",
        "nimbus_delete_endpoint_alert_rule",
    ];

    // ── Access matrix (all three tools) ───────────────────────────────────

    [TestMethod]
    public async Task Owner_and_site_owner_can_create_update_and_delete_alert_rules()
    {
        foreach (var access in new[]
        {
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            new McpTestHost.StubAccess { SiteOwner = true },
        })
        {
            await using var host = await StartHostAsync(access);
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

            var created = await CallJsonAsync(client, "nimbus_create_endpoint_alert_rule", CreateArgs());
            Assert.IsFalse(created.GetProperty("existing").GetBoolean());
            var ruleId = created.GetProperty("rule").GetProperty("id").GetString()!;
            var ruleVersion = created.GetProperty("rule").GetProperty("ruleVersion").GetString()!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(ruleVersion));

            var updated = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
            {
                ["endpointId"] = Endpoint,
                ["ruleId"] = ruleId,
                ["ruleVersion"] = ruleVersion,
                ["enabled"] = false,
                ["reason"] = "Pause during maintenance",
            });
            Assert.IsFalse(updated.GetProperty("unchanged").GetBoolean());
            Assert.IsFalse(updated.GetProperty("rule").GetProperty("enabled").GetBoolean());
            var nextVersion = updated.GetProperty("rule").GetProperty("ruleVersion").GetString()!;
            Assert.AreNotEqual(ruleVersion, nextVersion);

            var deleted = await CallJsonAsync(client, "nimbus_delete_endpoint_alert_rule", new()
            {
                ["endpointId"] = Endpoint,
                ["ruleId"] = ruleId,
                ["ruleVersion"] = nextVersion,
                ["reason"] = "No longer needed",
            });
            Assert.IsTrue(deleted.GetProperty("removed").GetBoolean());
        }
    }

    [TestMethod]
    public async Task Access_matrix_refuses_contributor_missing_scope_workload_agent_key_switch_off_read_only_client_and_disallowed_endpoint()
    {
        // Contributor (not Owner)
        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Contributor = true }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }

        // Missing nimbus.setup scope
        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }

        // Workload token even with Owner on the list
        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint], SiteOwner = true }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: McpOperatorPermissions.ObserveRole));
            var listed = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var tool in AlertRuleTools)
                Assert.IsFalse(listed.Contains(tool), $"Workload should not see {tool}.");
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }

        // MCP agent key even with Owner on the list
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint], SiteOwner = true },
            extraSettings: new Dictionary<string, string?> { ["NimBus:Mcp:AgentKeys:Enabled"] = "true" },
            configurePolicy: p =>
            {
                p.AllowWorkloads = true;
                p.AllowAgentKeys = true;
            }))
        {
            var generated = Services.AgentApiKeys.AgentApiKeyFormat.Generate();
            var key = new AgentApiKey
            {
                KeyId = generated.KeyId,
                AgentId = "ops-agent",
                SecretHash = generated.SecretHash,
                Use = AgentApiKeyUse.Mcp,
                Mcp = new AgentApiKeyMcpGrant { Resubmit = true },
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1),
                ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
            };
            host.Get<Services.AgentApiKeys.IAgentApiKeyProvider>().Accept(new AgentApiKeySettings { Keys = [key] });
            await using var client = await host.CreateClientAsync(generated.Key);
            var listed = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var tool in AlertRuleTools)
                Assert.IsFalse(listed.Contains(tool), $"Agent key should not see {tool}.");
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }

        // Switch off: hidden from tools/list and direct call refused
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p => p.Capabilities.SetupEndpoints = false))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            var listed = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var tool in AlertRuleTools)
                Assert.IsFalse(listed.Contains(tool), $"Switch off should hide {tool}.");
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }

        // Hidden endpoint -> [EndpointNotFound]
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p =>
            {
                p.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                p.Endpoints.Hidden = [Endpoint];
            }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            await AssertAllThreeRefusedAsync(client, "[EndpointNotFound]");
        }

        // Endpoint outside "change only on"
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p =>
            {
                p.Endpoints.Changes = McpChangeScope.Listed;
                p.Endpoints.ChangeOn = [OtherEndpoint];
            }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }

        // Client may not change
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p =>
            {
                p.Clients.Mode = McpClientMode.Approved;
                p.Clients.Approved.Add(new McpApprovedClient { ClientId = McpTestHost.AgentClientId, Name = "ReadOnlyAgent", MayChange = false });
            }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            await AssertAllThreeRefusedAsync(client, "[PermissionDenied]");
        }
    }

    [TestMethod]
    public async Task Mutation_limiter_returns_rate_limited_after_permits_exhausted()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p => p.Limits.MutationsPerWindow = 1,
            extraSettings: new Dictionary<string, string?>
            {
                ["RateLimiting:Enabled"] = "true",
                ["RateLimiting:McpMutations:PermitLimit"] = "1",
                ["RateLimiting:McpMutations:WindowSeconds"] = "60",
            });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var first = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs(name: "First rule"));
        Assert.IsFalse(first.IsError == true, ErrorText(first));

        var second = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs(name: "Second rule"));
        Assert.IsTrue(second.IsError == true);
        StringAssert.StartsWith(ErrorText(second), "[RateLimited]", StringComparison.Ordinal);
    }

    // ── Version & concurrency ─────────────────────────────────────────────

    [TestMethod]
    public async Task Stale_rule_version_refuses_update_and_delete_without_writing()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        var seeded = await SeedRuleAsync(store);

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var updateResult = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = "stale-version",
            ["name"] = "Changed",
            ["reason"] = "Rename",
        });
        Assert.IsTrue(updateResult.IsError == true);
        StringAssert.StartsWith(ErrorText(updateResult), "[StaleEndpoint]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(updateResult), "nimbus_get_endpoint_configuration", StringComparison.Ordinal);

        var deleteResult = await client.CallToolAsync("nimbus_delete_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = "stale-version",
            ["reason"] = "Remove",
        });
        Assert.IsTrue(deleteResult.IsError == true);
        StringAssert.StartsWith(ErrorText(deleteResult), "[StaleEndpoint]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(deleteResult), "nimbus_get_endpoint_configuration", StringComparison.Ordinal);

        // Nothing was modified or audited.
        var still = (await store.GetAlertRule(Endpoint, seeded.RuleId))!;
        Assert.AreEqual(seeded.Name, still.Name);
        var audits = host.Get<McpTestHost.RecordingAuditLog>().Rows;
        Assert.AreEqual(0, audits.Count(r => r.Type == MessageAuditType.AlertRuleUpdated));
        Assert.AreEqual(0, audits.Count(r => r.Type == MessageAuditType.AlertRuleDeleted));
    }

    [TestMethod]
    public async Task Evaluator_state_write_does_not_invalidate_rule_version_and_retries_transparently()
    {
        var innerStore = new InMemoryMessageStore();
        var racingStore = new RacingAlertRuleStore(innerStore);
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IAlertRuleStore>(racingStore)));

        var seeded = await SeedRuleAsync(innerStore);
        var originalVersion = AlertRuleEditor.RuleVersion(seeded);

        // Simulate evaluator writing state before the MCP call.
        var state = seeded.State.Clone();
        state.LastValue = 5;
        Assert.IsNotNull(await innerStore.TrySaveAlertRuleState(Endpoint, seeded.RuleId, seeded.Version, state));
        var afterState = (await innerStore.GetAlertRule(Endpoint, seeded.RuleId))!;
        Assert.AreNotEqual(seeded.Version, afterState.Version);
        Assert.AreEqual(originalVersion, AlertRuleEditor.RuleVersion(afterState));

        // Also simulate an evaluator state write landing between MCP's read and write.
        racingStore.SimulateEvaluatorWriteOnNextSave = true;

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var updated = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = originalVersion,
            ["name"] = "Updated after evaluator write",
            ["reason"] = "Rename",
        });

        Assert.AreEqual("Updated after evaluator write", updated.GetProperty("rule").GetProperty("name").GetString());
        Assert.IsFalse(updated.GetProperty("unchanged").GetBoolean());
    }

    [TestMethod]
    public async Task Concurrent_definition_change_between_read_and_write_answers_stale_endpoint()
    {
        var innerStore = new InMemoryMessageStore();
        var racingStore = new RacingAlertRuleStore(innerStore);
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IAlertRuleStore>(racingStore)));

        var seeded = await SeedRuleAsync(innerStore);
        var version = AlertRuleEditor.RuleVersion(seeded);
        racingStore.SimulateDefinitionChangeOnNextSave = true;

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var result = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["name"] = "My edit",
            ["reason"] = "Rename",
        });

        Assert.IsTrue(result.IsError == true);
        StringAssert.StartsWith(ErrorText(result), "[StaleEndpoint]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task No_op_update_writes_no_audit_and_missing_delete_returns_removed_false()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        var seeded = await SeedRuleAsync(store);
        var version = AlertRuleEditor.RuleVersion(seeded);

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var noOp = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["name"] = seeded.Name,
            ["reason"] = "No change",
        });
        Assert.IsTrue(noOp.GetProperty("unchanged").GetBoolean());
        Assert.AreEqual(0, noOp.GetProperty("changed").GetArrayLength());
        Assert.AreEqual(0, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.AlertRuleUpdated));

        var missingDelete = await CallJsonAsync(client, "nimbus_delete_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = "nonexistent-rule",
            ["ruleVersion"] = version,
            ["reason"] = "Cleanup retry",
        });
        Assert.IsFalse(missingDelete.GetProperty("removed").GetBoolean());
        Assert.AreEqual(0, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.AlertRuleDeleted));

        var missingUpdate = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = "nonexistent-rule",
            ["ruleVersion"] = version,
            ["enabled"] = false,
            ["reason"] = "Disable",
        });
        Assert.IsTrue(missingUpdate.IsError == true);
        StringAssert.StartsWith(ErrorText(missingUpdate), "[StaleEndpoint]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Rule_version_in_configuration_is_present_for_delegated_owner_and_null_for_reader_and_workload()
    {
        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        {
            var seeded = await SeedRuleAsync(host.Get<InMemoryMessageStore>());
            await using var ownerClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var config = await CallJsonAsync(ownerClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            Assert.AreEqual(AlertRuleEditor.RuleVersion(seeded), config.GetProperty("alertRules")[0].GetProperty("ruleVersion").GetString());

            await using var workloadClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: McpOperatorPermissions.ObserveRole));
            var workloadConfig = await CallJsonAsync(workloadClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            Assert.AreEqual(JsonValueKind.Null, workloadConfig.GetProperty("alertRules")[0].GetProperty("ruleVersion").ValueKind);
        }

        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Contributor = false }))
        {
            await SeedRuleAsync(host.Get<InMemoryMessageStore>());
            await using var readerClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
            var readerConfig = await CallJsonAsync(readerClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            Assert.AreEqual(JsonValueKind.Null, readerConfig.GetProperty("alertRules")[0].GetProperty("ruleVersion").ValueKind);
        }
    }

    // ── Targets & bearer-prefix enforcement ───────────────────────────────

    [TestMethod]
    [DataRow("https://other.contoso.example/hooks/crm", DisplayName = "Outside every prefix")]
    [DataRow("http://agents.contoso.example/hooks/crm", DisplayName = "Insecure http")]
    [DataRow("https://user:pass@agents.contoso.example/hooks/crm", DisplayName = "User info")]
    [DataRow("https://agents.contoso.example/hooks%2Fcrm", DisplayName = "Encoded slash under prefix")]
    public async Task Create_refuses_invalid_or_out_of_prefix_webhook_urls(string badUrl)
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs(url: badUrl));
        Assert.IsTrue(result.IsError == true);
        StringAssert.StartsWith(ErrorText(result), "[InvalidArgument]", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Create_refuses_when_no_bearer_prefixes_are_configured()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            includeBearerPrefix: false);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var result = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs());
        Assert.IsTrue(result.IsError == true);
        StringAssert.StartsWith(ErrorText(result), "[InvalidArgument]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(result), "BearerTokens", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Update_keeps_mail_and_non_prefix_webhook_by_id_and_refuses_editing_mail_unknown_id_empty_entry_or_last_target_removal()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p => p.Limits.MutationsPerWindow = 20,
            extraSettings: new Dictionary<string, string?> { ["RateLimiting:McpMutations:PermitLimit"] = "20" });
        var store = host.Get<InMemoryMessageStore>();
        var seeded = await SeedRuleAsync(store, targets:
        [
            new AlertRuleTarget { TargetId = "t1", Type = AlertRuleTargetType.Mail, Address = MailAddress },
            new AlertRuleTarget { TargetId = "t2", Type = AlertRuleTargetType.Webhook, Url = OutsidePrefixUrl },
        ]);
        var version = AlertRuleEditor.RuleVersion(seeded);

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        // Refused: { id, url } on a mail target
        var editMail = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["targets"] = new object[] { new { id = "t1", url = ValidWebhookUrl }, new { id = "t2" } },
            ["reason"] = "Try to overwrite mail",
        });
        Assert.IsTrue(editMail.IsError == true);
        StringAssert.StartsWith(ErrorText(editMail), "[InvalidArgument]", StringComparison.Ordinal);

        // Refused: unknown id
        var unknownId = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["targets"] = new object[] { new { id = "t99" } },
            ["reason"] = "Unknown target",
        });
        Assert.IsTrue(unknownId.IsError == true);
        StringAssert.StartsWith(ErrorText(unknownId), "[InvalidArgument]", StringComparison.Ordinal);

        // Refused: empty target entry
        var emptyEntry = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["targets"] = new object[] { new { } },
            ["reason"] = "Empty entry",
        });
        Assert.IsTrue(emptyEntry.IsError == true);
        StringAssert.StartsWith(ErrorText(emptyEntry), "[InvalidArgument]", StringComparison.Ordinal);

        // Refused: removing the last target
        var emptyTargets = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["targets"] = Array.Empty<object>(),
            ["reason"] = "Remove all",
        });
        Assert.IsTrue(emptyTargets.IsError == true);
        StringAssert.StartsWith(ErrorText(emptyTargets), "[InvalidArgument]", StringComparison.Ordinal);

        // Allowed: keep t1 (mail) and t2 (outside-prefix webhook) untouched by id, and add a new bearer webhook target (t3).
        var keptAndAdded = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["targets"] = new object[] { new { id = "t1" }, new { id = "t2" }, new { url = ValidWebhookUrl } },
            ["reason"] = "Add agent webhook while keeping existing targets",
        });
        var targets = keptAndAdded.GetProperty("rule").GetProperty("targets");
        Assert.AreEqual(3, targets.GetArrayLength());
        Assert.AreEqual("t1", targets[0].GetProperty("id").GetString());
        Assert.AreEqual(MailAddress, targets[0].GetProperty("address").GetString());
        Assert.AreEqual("t2", targets[1].GetProperty("id").GetString());
        Assert.AreEqual(OutsidePrefixUrl, targets[1].GetProperty("url").GetString());
        Assert.AreEqual("t3", targets[2].GetProperty("id").GetString());
        Assert.AreEqual(ValidWebhookUrl, targets[2].GetProperty("url").GetString());

        // Allowed: omit t1 to remove the mail target, and update t3's URL keeping id t3.
        var nextVersion = keptAndAdded.GetProperty("rule").GetProperty("ruleVersion").GetString()!;
        var removedAndUpdated = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = nextVersion,
            ["targets"] = new object[] { new { id = "t3", url = ValidWebhookUrl2 } },
            ["reason"] = "Remove old targets and update agent webhook",
        });
        var finalTargets = removedAndUpdated.GetProperty("rule").GetProperty("targets");
        Assert.AreEqual(1, finalTargets.GetArrayLength());
        Assert.AreEqual("t3", finalTargets[0].GetProperty("id").GetString());
        Assert.AreEqual(ValidWebhookUrl2, finalTargets[0].GetProperty("url").GetString());
    }

    // ── Zero secret ───────────────────────────────────────────────────────

    [TestMethod]
    public async Task Serialized_create_and_update_results_never_contain_secrets_and_no_tool_accepts_a_secret_parameter()
    {
        // Reflection check: no parameter on any alert-rule tool takes a secret.
        var toolMethods = typeof(OperatorAlertRuleTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .ToList();
        Assert.AreEqual(3, toolMethods.Count);
        foreach (var method in toolMethods)
        {
            foreach (var param in method.GetParameters())
                Assert.IsFalse(param.Name!.Contains("secret", StringComparison.OrdinalIgnoreCase), $"{method.Name} has parameter '{param.Name}'.");
        }

        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var createRaw = await CallRawJsonAsync(client, "nimbus_create_endpoint_alert_rule", CreateArgs());
        AssertNoSecretText(createRaw);

        using var createdDoc = JsonDocument.Parse(createRaw);
        var ruleId = createdDoc.RootElement.GetProperty("rule").GetProperty("id").GetString()!;
        var version = createdDoc.RootElement.GetProperty("rule").GetProperty("ruleVersion").GetString()!;

        var updateRaw = await CallRawJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = ruleId,
            ["ruleVersion"] = version,
            ["targets"] = new object[] { new { url = ValidWebhookUrl2 } },
            ["reason"] = "Rotate target URL",
        });
        AssertNoSecretText(updateRaw);
    }

    // ── REST vs MCP validation parity (table-driven) ──────────────────────

    [TestMethod]
    [DataRow("   ", "failure_backlog", 1, null, null, null, 0, 5, 1, DisplayName = "Blank name")]
    [DataRow("Valid name", "unknown_kind", 1, null, null, null, 0, 5, 1, DisplayName = "Unknown kind")]
    [DataRow("Valid name", "failure_backlog", 0, null, null, null, 0, 5, 1, DisplayName = "Threshold too low")]
    [DataRow("Valid name", "failure_backlog", 101, null, null, null, 0, 5, 1, DisplayName = "Threshold too high")]
    [DataRow("Valid name", "failure_occurrences", 1, 2, null, null, 0, 5, 1, DisplayName = "Window too short")]
    [DataRow("Valid name", "blocked_session", 1, null, null, null, 0, 5, 1, DisplayName = "Blocked session missing both fields")]
    [DataRow("Valid name", "silence", 1, null, 2, null, 0, 5, 1, DisplayName = "Silence minutes too short")]
    [DataRow("Valid name", "failure_backlog", 1, null, null, null, 61, 5, 1, DisplayName = "FireAfterMinutes out of range")]
    [DataRow("Valid name", "failure_backlog", 1, null, null, null, 0, 0, 1, DisplayName = "ResolveAfterMinutes out of range")]
    [DataRow("Valid name", "failure_backlog", 1, null, null, null, 0, 5, 0, DisplayName = "Zero targets")]
    [DataRow("Valid name", "failure_backlog", 1, null, null, null, 0, 5, 11, DisplayName = "Too many targets")]
    public async Task Rest_and_mcp_reject_invalid_definitions_with_identical_messages(
        string name,
        string kind,
        int threshold,
        int? windowMinutes,
        int? minutes,
        int? deferredThreshold,
        int fireAfterMinutes,
        int resolveAfterMinutes,
        int targetCount)
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();

        // Run through REST AlertRulesImplementation
        var restConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [AlertWebhookOptions.SectionName + ":SigningKey"] = SigningKey })
            .Build();
        var restDelivery = new AlertRuleDelivery(null, null, new StubWebhookSender(), "https://nimbus.example.com");
        var rest = new AlertRulesImplementation(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            host.Get<IEndpointAuthorizationService>(),
            host.Get<IAuditLogService>(),
            host.Get<IPlatform>(),
            restDelivery,
            restConfig,
            TimeProvider.System,
            store,
            store,
            store,
            classifications: null);

        var restRequest = new Api.AlertRuleRequest
        {
            Name = name,
            Enabled = true,
            Condition = new Api.AlertRuleCondition
            {
                Kind = kind,
                Threshold = threshold,
                WindowMinutes = windowMinutes,
                Minutes = minutes,
                DeferredThreshold = deferredThreshold,
                EventTypes = [],
                Statuses = [],
            },
            FireAfterMinutes = fireAfterMinutes,
            ResolveAfterMinutes = resolveAfterMinutes,
            Targets = Enumerable.Range(0, targetCount)
                .Select(_ => new Api.AlertRuleTargetModel { Type = "webhook", Url = ValidWebhookUrl })
                .ToList(),
        };

        var restResult = await rest.PostEndpointAlertRuleAsync(restRequest, Endpoint);
        var restProblem = restResult.Result as ObjectResult;
        Assert.IsNotNull(restProblem);
        Assert.AreEqual(StatusCodes.Status400BadRequest, restProblem.StatusCode);
        var restMessage = string.Join(" ", ((Api.ProblemDetails)restProblem.Value!).Errors);

        // Run through MCP nimbus_create_endpoint_alert_rule
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var mcpResult = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["name"] = name,
            ["condition"] = new Dictionary<string, object?>
            {
                ["kind"] = kind,
                ["threshold"] = threshold,
                ["windowMinutes"] = windowMinutes,
                ["minutes"] = minutes,
                ["deferredThreshold"] = deferredThreshold,
            },
            ["fireAfterMinutes"] = fireAfterMinutes,
            ["resolveAfterMinutes"] = resolveAfterMinutes,
            ["targets"] = Enumerable.Range(0, targetCount).Select(_ => new { url = ValidWebhookUrl }).ToArray(),
            ["reason"] = "Parity check",
        });

        Assert.IsTrue(mcpResult.IsError == true);
        Assert.AreEqual($"[InvalidArgument] {restMessage}", ErrorText(mcpResult));
    }

    // ── Audit & MCP activity ──────────────────────────────────────────────

    [TestMethod]
    public async Task Mcp_writes_required_audit_before_store_write_with_url_host_only_and_fails_with_audit_unavailable()
    {
        var failingAudit = new FailingRequiredAudit();
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IAuditLogService>(failingAudit))))
        {
            var store = host.Get<InMemoryMessageStore>();
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

            var createFail = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs());
            Assert.IsTrue(createFail.IsError == true);
            StringAssert.StartsWith(ErrorText(createFail), "[AuditUnavailable]", StringComparison.Ordinal);
            Assert.AreEqual(0, (await store.ListAlertRulesByEndpoint(Endpoint)).Count);

            var seeded = await SeedRuleAsync(store);
            var version = AlertRuleEditor.RuleVersion(seeded);

            var updateFail = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
            {
                ["endpointId"] = Endpoint,
                ["ruleId"] = seeded.RuleId,
                ["ruleVersion"] = version,
                ["enabled"] = false,
                ["reason"] = "Disable",
            });
            Assert.IsTrue(updateFail.IsError == true);
            StringAssert.StartsWith(ErrorText(updateFail), "[AuditUnavailable]", StringComparison.Ordinal);
            Assert.IsTrue((await store.GetAlertRule(Endpoint, seeded.RuleId))!.Enabled);

            var deleteFail = await client.CallToolAsync("nimbus_delete_endpoint_alert_rule", new Dictionary<string, object?>
            {
                ["endpointId"] = Endpoint,
                ["ruleId"] = seeded.RuleId,
                ["ruleVersion"] = version,
                ["reason"] = "Delete",
            });
            Assert.IsTrue(deleteFail.IsError == true);
            StringAssert.StartsWith(ErrorText(deleteFail), "[AuditUnavailable]", StringComparison.Ordinal);
            Assert.IsNotNull(await store.GetAlertRule(Endpoint, seeded.RuleId));
        }

        // Verify successful MCP audit rows carry channel=mcp, clientId, reason, urlHost (no path/mail/secret),
        // and show up in McpActivityService.
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IAuditLogService>(sp =>
                new AuditLogService(NullLogger<AuditLogService>.Instance, sp.GetRequiredService<IMessageTrackingStore>())))))
        {
            var store = host.Get<InMemoryMessageStore>();
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

            var created = await CallJsonAsync(client, "nimbus_create_endpoint_alert_rule", CreateArgs(url: $"{ValidWebhookUrl}?token=top-secret"));
            var ruleId = created.GetProperty("rule").GetProperty("id").GetString()!;
            var version = created.GetProperty("rule").GetProperty("ruleVersion").GetString()!;

            var updated = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
            {
                ["endpointId"] = Endpoint,
                ["ruleId"] = ruleId,
                ["ruleVersion"] = version,
                ["enabled"] = false,
                ["reason"] = "Pause rule",
            });
            var version2 = updated.GetProperty("rule").GetProperty("ruleVersion").GetString()!;

            await CallJsonAsync(client, "nimbus_delete_endpoint_alert_rule", new()
            {
                ["endpointId"] = Endpoint,
                ["ruleId"] = ruleId,
                ["ruleVersion"] = version2,
                ["reason"] = "Remove rule",
            });

            foreach (var type in new[] { MessageAuditType.AlertRuleCreated, MessageAuditType.AlertRuleUpdated, MessageAuditType.AlertRuleDeleted })
            {
                var row = (await store.SearchAudits(new AuditFilter { AuditType = type }, null, 100)).Audits.Single().Audit;
                Assert.DoesNotContain("top-secret", row.Data!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("/hooks/crm", row.Data!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("nbwh_", row.Data!, StringComparison.OrdinalIgnoreCase);

                var json = JObject.Parse(row.Data!);
                Assert.AreEqual("mcp", (string?)json["channel"]);
                Assert.AreEqual(McpTestHost.AgentClientId, (string?)json["clientId"]);
                Assert.IsFalse(string.IsNullOrWhiteSpace((string?)json["reason"]));

                var targetHost = type == MessageAuditType.AlertRuleUpdated
                    ? (string?)json["after"]!["targets"]![0]!["urlHost"]
                    : (string?)json["targets"]![0]!["urlHost"];
                Assert.AreEqual("https://agents.contoso.example", targetHost);
            }

            var activity = await new McpActivityService(store, TimeProvider.System).GetAsync(24);
            var types = activity.Actions.Select(a => a.Type).ToHashSet();
            Assert.IsTrue(types.Contains(MessageAuditType.AlertRuleCreated));
            Assert.IsTrue(types.Contains(MessageAuditType.AlertRuleUpdated));
            Assert.IsTrue(types.Contains(MessageAuditType.AlertRuleDeleted));
        }
    }

    // ── Create idempotency by name & 20-rule limit ────────────────────────

    [TestMethod]
    public async Task Create_is_idempotent_by_trimmed_case_insensitive_name_and_enforces_20_rule_limit()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var first = await CallJsonAsync(client, "nimbus_create_endpoint_alert_rule", CreateArgs(name: "CRM Backlog"));
        Assert.IsFalse(first.GetProperty("existing").GetBoolean());

        // Repeat with different casing, whitespace, and a different condition: returns existing with no new audit row.
        var repeat = await CallJsonAsync(client, "nimbus_create_endpoint_alert_rule", CreateArgs(name: "  crm backlog  ", threshold: 9));
        Assert.IsTrue(repeat.GetProperty("existing").GetBoolean());
        Assert.AreEqual(first.GetProperty("rule").GetProperty("id").GetString(), repeat.GetProperty("rule").GetProperty("id").GetString());
        Assert.AreEqual(1, (await store.ListAlertRulesByEndpoint(Endpoint)).Count);
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.AlertRuleCreated));

        // Fill up to 20 rules, then verify 21st is rejected with REST's message.
        for (var i = 2; i <= AlertRuleEditor.MaxRulesPerEndpoint; i++)
            await SeedRuleAsync(store, name: $"Rule {i}");

        var tooMany = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs(name: "Rule 21"));
        Assert.IsTrue(tooMany.IsError == true);
        Assert.AreEqual($"[InvalidArgument] An endpoint can have at most {AlertRuleEditor.MaxRulesPerEndpoint} alert rules.", ErrorText(tooMany));
    }

    // ── Guided actions & capabilities ─────────────────────────────────────

    [TestMethod]
    public async Task Guided_action_create_alert_rule_appears_only_when_setup_permitted_and_prefix_configured_and_labels_are_all_registered()
    {
        // Owner + switch on + bearer prefix -> create_alert_rule appears ONCE (even when both NoAlertRules and NoSilenceRule fire) before Alerts tab link.
        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

            var caps = await CallJsonAsync(client, "nimbus_get_capabilities", new());
            var permitted = caps.GetProperty("permittedActions").EnumerateArray().Select(e => e.GetString()).ToList();
            CollectionAssert.Contains(permitted, "manage_alert_rules");
            var prefixes = caps.GetProperty("features").GetProperty("alertWebhookPrefixes").EnumerateArray().Select(e => e.GetString()).ToList();
            CollectionAssert.Contains(prefixes, AllowedPrefix);

            var config = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            var actions = config.GetProperty("nextActions").EnumerateArray().ToList();
            foreach (var action in actions)
                Assert.IsTrue(OperatorNextActions.Labels.All.Contains(action.GetProperty("label").GetString()!), $"Unregistered label: {action.GetProperty("label")}");

            var createIndices = actions.Select((a, idx) => (a, idx)).Where(x => x.a.GetProperty("id").GetString() == "create_alert_rule").ToList();
            Assert.AreEqual(1, createIndices.Count);
            var createAction = createIndices[0].a;
            Assert.AreEqual(OperatorNextActions.Labels.CreateAlertRule, createAction.GetProperty("label").GetString());
            Assert.AreEqual("change", createAction.GetProperty("kind").GetString());
            Assert.AreEqual("nimbus_create_endpoint_alert_rule", createAction.GetProperty("tool").GetString());
            Assert.AreEqual(Endpoint, createAction.GetProperty("arguments").GetProperty("endpointId").GetString());
            Assert.IsTrue(createAction.GetProperty("confirm").GetBoolean());
            CollectionAssert.AreEqual(
                new[] { "name", "condition", "targets", "reason" },
                createAction.GetProperty("needs").EnumerateArray().Select(e => e.GetString()).ToArray());

            var alertsLinkIdx = actions.FindIndex(a => a.GetProperty("label").GetString() == OperatorNextActions.Labels.OpenEndpointAlerts);
            Assert.IsGreaterThan(createIndices[0].idx, alertsLinkIdx, "create_alert_rule must appear before the Alerts tab link.");
        }

        // No bearer prefix configured -> create_alert_rule omitted, Alerts tab link still present.
        await using (var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] }, includeBearerPrefix: false))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            var config = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            var actions = config.GetProperty("nextActions").EnumerateArray().ToList();
            Assert.IsFalse(actions.Any(a => a.GetProperty("id").GetString() == "create_alert_rule"));
            Assert.IsTrue(actions.Any(a => a.GetProperty("label").GetString() == OperatorNextActions.Labels.OpenEndpointAlerts));
        }

        // Switch off -> create_alert_rule omitted, Alerts tab link still present.
        await using (var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            configurePolicy: p => p.Capabilities.SetupEndpoints = false))
        {
            await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
            var config = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            var actions = config.GetProperty("nextActions").EnumerateArray().ToList();
            Assert.IsFalse(actions.Any(a => a.GetProperty("id").GetString() == "create_alert_rule"));
            Assert.IsTrue(actions.Any(a => a.GetProperty("label").GetString() == OperatorNextActions.Labels.OpenEndpointAlerts));
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static async Task<McpTestHost> StartHostAsync(
        McpTestHost.StubAccess access,
        Action<McpAccessSettings>? configurePolicy = null,
        Action<IServiceCollection>? configureServices = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        bool includeBearerPrefix = true,
        bool includeSigningKey = true)
    {
        var settings = new Dictionary<string, string?>();
        if (includeSigningKey)
            settings[$"{AlertWebhookOptions.SectionName}:SigningKey"] = SigningKey;
        if (includeBearerPrefix)
        {
            settings[$"{AlertWebhookOptions.SectionName}:BearerTokens:0:UrlPrefix"] = AllowedPrefix;
            settings[$"{AlertWebhookOptions.SectionName}:BearerTokens:0:Audience"] = "api://ops-agent";
        }

        if (extraSettings is not null)
        {
            foreach (var (k, v) in extraSettings)
                settings[k] = v;
        }

        var host = await McpTestHost.StartEntraAsync(settings, services =>
        {
            services.AddSingleton(access);
            services.AddSingleton<IAlertSignalStore>(sp => sp.GetRequiredService<InMemoryMessageStore>());
            configureServices?.Invoke(services);
        });

        var policy = new McpAccessSettings();
        policy.Capabilities.SetupEndpoints = true;
        configurePolicy?.Invoke(policy);
        await host.Get<InMemoryMessageStore>().TrySetMcpAccessSettings(policy, expectedRevision: null);
        host.Get<IMcpAccessPolicyProvider>().Accept(policy);

        return host;
    }

    private static Dictionary<string, object?> CreateArgs(
        string endpointId = Endpoint,
        string name = "CRM backlog alert",
        string url = ValidWebhookUrl,
        int threshold = 3) => new()
    {
        ["endpointId"] = endpointId,
        ["name"] = name,
        ["condition"] = new Dictionary<string, object?>
        {
            ["kind"] = AlertRuleConditionKinds.FailureBacklog,
            ["threshold"] = threshold,
        },
        ["targets"] = new object[] { new { url } },
        ["reason"] = "Onboard endpoint alerting",
    };

    private static async Task AssertAllThreeRefusedAsync(McpClient client, string expectedCode)
    {
        var create = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", CreateArgs());
        Assert.IsTrue(create.IsError == true, $"Expected {expectedCode} on create.");
        StringAssert.StartsWith(ErrorText(create), expectedCode, StringComparison.Ordinal);

        var update = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = "r1",
            ["ruleVersion"] = "v1",
            ["enabled"] = false,
            ["reason"] = "Disable",
        });
        Assert.IsTrue(update.IsError == true, $"Expected {expectedCode} on update.");
        StringAssert.StartsWith(ErrorText(update), expectedCode, StringComparison.Ordinal);

        var delete = await client.CallToolAsync("nimbus_delete_endpoint_alert_rule", new Dictionary<string, object?>
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = "r1",
            ["ruleVersion"] = "v1",
            ["reason"] = "Remove",
        });
        Assert.IsTrue(delete.IsError == true, $"Expected {expectedCode} on delete.");
        StringAssert.StartsWith(ErrorText(delete), expectedCode, StringComparison.Ordinal);
    }

    private static async Task<AlertRule> SeedRuleAsync(InMemoryMessageStore store, string name = "CRM backlog alert", List<AlertRuleTarget>? targets = null)
    {
        var now = DateTime.UtcNow;
        var rule = new AlertRule
        {
            RuleId = Guid.NewGuid().ToString("N"),
            EndpointId = Endpoint,
            Name = name,
            Enabled = true,
            Condition = new AlertRuleCondition { Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 3 },
            FireAfterMinutes = 0,
            ResolveAfterMinutes = 5,
            Targets = targets ?? [new AlertRuleTarget { TargetId = "t1", Type = AlertRuleTargetType.Webhook, Url = ValidWebhookUrl }],
            CreatedBy = "owner@contoso.example",
            CreatedAtUtc = now,
            UpdatedBy = "owner@contoso.example",
            UpdatedAtUtc = now,
            State = new AlertRuleState(),
        };
        return (await store.TrySaveAlertRuleDefinition(rule, expectedVersion: null))!;
    }

    private static void AssertNoSecretText(string rawJson)
    {
        Assert.DoesNotContain("nbwh_", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("signingSecret", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"secrets\"", rawJson, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var raw = await CallRawJsonAsync(client, tool, arguments);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static async Task<string> CallRawJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        Assert.IsFalse(result.IsError == true, $"Tool {tool} failed: {ErrorText(result)}");
        return result.Content.OfType<TextContentBlock>().Single().Text;
    }

    private static string ErrorText(CallToolResult result)
    {
        var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        const string prefix = "An error occurred invoking '";
        if (text.StartsWith(prefix, StringComparison.Ordinal))
        {
            var sep = text.IndexOf("': ", prefix.Length, StringComparison.Ordinal);
            if (sep > 0)
                return text[(sep + 3)..];
        }

        return text;
    }

    private sealed class StubWebhookSender : IAlertRuleWebhookSender
    {
        public bool CanSendTo(string? url) => EndpointAlertWebhook.IsValidUrl(url);
        public Task SendRuleNoticeAsync(AlertRuleNotice notice, AlertRuleTarget target, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FailingRequiredAudit : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, CancellationToken cancellationToken = default)
            => throw new AuditUnavailableException("audit offline", new InvalidOperationException("audit offline"));
    }

    private sealed class RacingAlertRuleStore(IAlertRuleStore inner) : IAlertRuleStore
    {
        public bool SimulateEvaluatorWriteOnNextSave { get; set; }
        public bool SimulateDefinitionChangeOnNextSave { get; set; }

        public Task<AlertRule?> GetAlertRule(string endpointId, string ruleId) => inner.GetAlertRule(endpointId, ruleId);
        public Task<IReadOnlyList<AlertRule>> ListAlertRulesByEndpoint(string endpointId) => inner.ListAlertRulesByEndpoint(endpointId);
        public Task<IReadOnlyList<AlertRule>> ListAlertRulesToEvaluate(int limit) => inner.ListAlertRulesToEvaluate(limit);
        public Task<IReadOnlyList<string>> ListEndpointsWithFiringAlertRules() => inner.ListEndpointsWithFiringAlertRules();
        public Task<long?> TrySaveAlertRuleState(string endpointId, string ruleId, long expectedVersion, AlertRuleState state) => inner.TrySaveAlertRuleState(endpointId, ruleId, expectedVersion, state);
        public Task<AlertRuleEvaluatorStatus> GetAlertRuleEvaluatorStatus() => inner.GetAlertRuleEvaluatorStatus();
        public Task<bool> TryClaimAlertRuleEvaluatorTick(DateTime dueBefore, DateTime nowUtc, string instanceId) => inner.TryClaimAlertRuleEvaluatorTick(dueBefore, nowUtc, instanceId);
        public Task<bool> CompleteAlertRuleEvaluatorTick(DateTime claimedAtUtc, DateTime completedAtUtc) => inner.CompleteAlertRuleEvaluatorTick(claimedAtUtc, completedAtUtc);
        public Task<bool> DeleteAlertRule(string endpointId, string ruleId, long expectedVersion) => inner.DeleteAlertRule(endpointId, ruleId, expectedVersion);

        public async Task<AlertRule?> TrySaveAlertRuleDefinition(AlertRule rule, long? expectedVersion)
        {
            if (SimulateEvaluatorWriteOnNextSave && expectedVersion is not null)
            {
                SimulateEvaluatorWriteOnNextSave = false;
                var current = (await inner.GetAlertRule(rule.EndpointId, rule.RuleId))!;
                var state = current.State.Clone();
                state.LastValue = 99;
                await inner.TrySaveAlertRuleState(rule.EndpointId, rule.RuleId, current.Version, state);
                return null;
            }

            if (SimulateDefinitionChangeOnNextSave && expectedVersion is not null)
            {
                SimulateDefinitionChangeOnNextSave = false;
                var current = (await inner.GetAlertRule(rule.EndpointId, rule.RuleId))!;
                var otherEdit = current.Clone();
                otherEdit.Name = "Concurrent editor changed this";
                await inner.TrySaveAlertRuleDefinition(otherEdit, current.Version);
                return null;
            }

            return await inner.TrySaveAlertRuleDefinition(rule, expectedVersion);
        }
    }
}
