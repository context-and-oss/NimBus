#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;

namespace NimBus.WebApp.Tests.Mcp;

public sealed partial class OperatorAlertRuleToolsTests
{
    private const string ErrorTerm = "Jane Roe";

    [TestMethod]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, true)]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, false)]
    [DataRow(AlertRuleConditionKinds.FailureOccurrences, true)]
    [DataRow(AlertRuleConditionKinds.FailureOccurrences, false)]
    public async Task Mcp_create_with_error_text_requires_pii_reader_without_reading_or_saving(string kind, bool enabled)
    {
        CountingAlertRuleStore? counting = null;
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint], PiiReader = false },
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAlertRuleStore>(sp =>
                    counting = new CountingAlertRuleStore(sp.GetRequiredService<InMemoryMessageStore>())));
            });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var args = CreateArgsWithCondition(kind, $"  {ErrorTerm} ", enabled: enabled);
        var result = await client.CallToolAsync("nimbus_create_endpoint_alert_rule", args);

        Assert.IsTrue(result.IsError == true);
        var error = ErrorText(result);
        StringAssert.StartsWith(error, "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(error, ErrorTextSearchPolicy.RefusalCode, StringComparison.Ordinal);
        Assert.IsFalse(error.Contains(ErrorTerm, StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(0, counting!.ListCalls, "Create must refuse before listing rules.");
        Assert.AreEqual(0, counting.SaveCalls);

        var audits = (await host.Get<InMemoryMessageStore>().SearchAudits(
            new AuditFilter { AuditType = MessageAuditType.AlertRuleCreated }, null, 10)).Audits.ToList();
        var refusal = audits.Single();
        Assert.IsTrue(refusal.Audit.AccessDenied);
        Assert.IsFalse(refusal.Audit.Data!.Contains(ErrorTerm, StringComparison.OrdinalIgnoreCase));
        var data = JObject.Parse(refusal.Audit.Data);
        Assert.AreEqual("errorTextHash", data.Properties().First().Name);
        Assert.AreEqual(OperatorPayloadEdit.Hash(ErrorTerm), (string?)data["errorTextHash"]);
    }

    [TestMethod]
    public async Task Mcp_create_copying_existing_error_text_still_requires_pii_reader()
    {
        CountingAlertRuleStore? counting = null;
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint], PiiReader = false },
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAlertRuleStore>(sp =>
                    counting = new CountingAlertRuleStore(sp.GetRequiredService<InMemoryMessageStore>())));
            });
        await SeedRuleWithConditionAsync(host.Get<InMemoryMessageStore>(), new AlertRuleCondition
        {
            Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 3, ErrorTextContains = ErrorTerm,
        });
        counting!.Reset();

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var result = await client.CallToolAsync("nimbus_create_endpoint_alert_rule",
            CreateArgsWithCondition(AlertRuleConditionKinds.FailureBacklog, ErrorTerm, name: "CRM backlog alert"));

        Assert.IsTrue(result.IsError == true);
        StringAssert.Contains(ErrorText(result), ErrorTextSearchPolicy.RefusalCode, StringComparison.Ordinal);
        Assert.AreEqual(0, counting.ListCalls, "Refusal comes before the duplicate-name lookup.");
        Assert.AreEqual(0, counting.SaveCalls);
    }

    [TestMethod]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, null)]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, "   ")]
    [DataRow(AlertRuleConditionKinds.BlockedSession, ErrorTerm)]
    [DataRow(AlertRuleConditionKinds.Silence, ErrorTerm)]
    public async Task Mcp_create_without_effective_error_text_works_without_pii_reader(string kind, string? errorText)
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint], PiiReader = false });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var created = await CallJsonAsync(client, "nimbus_create_endpoint_alert_rule", CreateArgsWithCondition(kind, errorText));

        Assert.IsFalse(created.GetProperty("existing").GetBoolean());
        Assert.IsTrue(created.GetProperty("rule").GetProperty("condition").GetProperty("errorTextContains").ValueKind == System.Text.Json.JsonValueKind.Null);
    }

    [TestMethod]
    public async Task Mcp_create_and_update_with_error_text_succeed_for_pii_reader_and_configuration_still_shows_it()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint], PiiReader = true });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        var created = await CallJsonAsync(client, "nimbus_create_endpoint_alert_rule",
            CreateArgsWithCondition(AlertRuleConditionKinds.FailureBacklog, $" {ErrorTerm} "));
        var ruleId = created.GetProperty("rule").GetProperty("id").GetString()!;
        var version = created.GetProperty("rule").GetProperty("ruleVersion").GetString()!;
        Assert.AreEqual(ErrorTerm, created.GetProperty("rule").GetProperty("condition").GetProperty("errorTextContains").GetString());

        var updated = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = ruleId,
            ["ruleVersion"] = version,
            ["condition"] = new Dictionary<string, object?>
            {
                ["kind"] = AlertRuleConditionKinds.FailureBacklog,
                ["threshold"] = 7,
                ["errorTextContains"] = "new-term",
            },
            ["reason"] = "Adjust error text filter",
        });
        Assert.AreEqual("new-term", updated.GetProperty("rule").GetProperty("condition").GetProperty("errorTextContains").GetString());

        var config = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        Assert.AreEqual("new-term", config.GetProperty("alertRules")[0].GetProperty("condition").GetProperty("errorTextContains").GetString());
    }

    [TestMethod]
    public async Task Mcp_update_without_pii_reader_allows_omitted_condition_maintenance_and_removal_and_refuses_scope_or_case_change()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint], PiiReader = false });
        var store = host.Get<InMemoryMessageStore>();
        var seeded = await SeedRuleWithConditionAsync(store, new AlertRuleCondition
        {
            Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 3, ErrorTextContains = ErrorTerm,
        });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        // Omitted condition (toggle enabled + rename) succeeds.
        var version = AlertRuleEditor.RuleVersion(seeded);
        var disabled = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["name"] = "Paused CRM rule",
            ["enabled"] = false,
            ["reason"] = "Pause during maintenance",
        });
        Assert.IsFalse(disabled.GetProperty("rule").GetProperty("enabled").GetBoolean());
        Assert.AreEqual(ErrorTerm, disabled.GetProperty("rule").GetProperty("condition").GetProperty("errorTextContains").GetString());
        version = disabled.GetProperty("rule").GetProperty("ruleVersion").GetString()!;

        // Stale ruleVersion fails with [StaleEndpoint] before the PiiReader check.
        var stale = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = "stale-version",
            ["condition"] = new Dictionary<string, object?>
            {
                ["kind"] = AlertRuleConditionKinds.FailureBacklog,
                ["threshold"] = 5,
                ["errorTextContains"] = "other",
            },
            ["reason"] = "Stale edit",
        });
        Assert.IsTrue(stale.IsError == true);
        StringAssert.StartsWith(ErrorText(stale), "[StaleEndpoint]", StringComparison.Ordinal);

        // Changing counting scope (threshold) while retaining the same term -> refused.
        var scopeChange = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["condition"] = new Dictionary<string, object?>
            {
                ["kind"] = AlertRuleConditionKinds.FailureBacklog,
                ["threshold"] = 8,
                ["errorTextContains"] = ErrorTerm,
            },
            ["reason"] = "Raise threshold",
        });
        Assert.IsTrue(scopeChange.IsError == true);
        StringAssert.StartsWith(ErrorText(scopeChange), "[PermissionDenied]", StringComparison.Ordinal);
        StringAssert.Contains(ErrorText(scopeChange), ErrorTextSearchPolicy.RefusalCode, StringComparison.Ordinal);

        // Case change on the term (ordinal comparison) -> refused.
        var caseChange = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["condition"] = new Dictionary<string, object?>
            {
                ["kind"] = AlertRuleConditionKinds.FailureBacklog,
                ["threshold"] = 3,
                ["errorTextContains"] = ErrorTerm.ToUpperInvariant(),
            },
            ["reason"] = "Uppercase term",
        });
        Assert.IsTrue(caseChange.IsError == true);
        StringAssert.Contains(ErrorText(caseChange), ErrorTextSearchPolicy.RefusalCode, StringComparison.Ordinal);

        // Audit rows for refusals hold hash only, never the term.
        var refusals = (await store.SearchAudits(new AuditFilter { AuditType = MessageAuditType.AlertRuleUpdated }, null, 20))
            .Audits.Where(a => a.Audit.AccessDenied).ToList();
        Assert.AreEqual(2, refusals.Count);
        foreach (var r in refusals)
        {
            Assert.IsFalse(r.Audit.Data!.Contains(ErrorTerm, StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual("errorTextHash", JObject.Parse(r.Audit.Data).Properties().First().Name);
        }

        // Removing the error text succeeds (even while changing threshold).
        var removed = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = version,
            ["condition"] = new Dictionary<string, object?>
            {
                ["kind"] = AlertRuleConditionKinds.FailureBacklog,
                ["threshold"] = 9,
                ["errorTextContains"] = null,
            },
            ["reason"] = "Clear error text filter",
        });
        Assert.AreEqual(9, removed.GetProperty("rule").GetProperty("condition").GetProperty("threshold").GetInt32());
        Assert.AreEqual(System.Text.Json.JsonValueKind.Null, removed.GetProperty("rule").GetProperty("condition").GetProperty("errorTextContains").ValueKind);
    }

    [TestMethod]
    public async Task Mcp_update_handles_competing_state_write_and_rejects_competing_definition_write()
    {
        RacingAlertRuleStore? racing = null;
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint], PiiReader = false },
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAlertRuleStore>(sp =>
                    racing = new RacingAlertRuleStore(sp.GetRequiredService<InMemoryMessageStore>())));
            });
        var store = host.Get<InMemoryMessageStore>();
        var seeded = await SeedRuleWithConditionAsync(store, new AlertRuleCondition
        {
            Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 3, ErrorTextContains = ErrorTerm,
        });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));

        // Evaluator state write during omitted-condition update -> retries and succeeds.
        racing!.SimulateEvaluatorWriteOnNextSave = true;
        var ok = await CallJsonAsync(client, "nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = AlertRuleEditor.RuleVersion(seeded),
            ["enabled"] = false,
            ["reason"] = "Disable across evaluator tick",
        });
        Assert.IsFalse(ok.GetProperty("rule").GetProperty("enabled").GetBoolean());

        // Competing definition write -> next attempt sees stale ruleVersion and refuses.
        racing.SimulateDefinitionChangeOnNextSave = true;
        var conflict = await client.CallToolAsync("nimbus_update_endpoint_alert_rule", new()
        {
            ["endpointId"] = Endpoint,
            ["ruleId"] = seeded.RuleId,
            ["ruleVersion"] = ok.GetProperty("rule").GetProperty("ruleVersion").GetString()!,
            ["enabled"] = true,
            ["reason"] = "Re-enable during competing edit",
        });
        Assert.IsTrue(conflict.IsError == true);
        StringAssert.StartsWith(ErrorText(conflict), "[StaleEndpoint]", StringComparison.Ordinal);
    }

    private static Dictionary<string, object?> CreateArgsWithCondition(
        string kind,
        string? errorText,
        string name = "CRM filtered alert",
        bool enabled = true)
    {
        var condition = new Dictionary<string, object?> { ["kind"] = kind };
        switch (kind)
        {
            case AlertRuleConditionKinds.FailureOccurrences:
                condition["threshold"] = 3;
                condition["windowMinutes"] = 15;
                condition["errorTextContains"] = errorText;
                break;
            case AlertRuleConditionKinds.BlockedSession:
                condition["minutes"] = 30;
                condition["errorTextContains"] = errorText;
                break;
            case AlertRuleConditionKinds.Silence:
                condition["minutes"] = 60;
                condition["errorTextContains"] = errorText;
                break;
            default:
                condition["threshold"] = 3;
                condition["errorTextContains"] = errorText;
                break;
        }

        return new()
        {
            ["endpointId"] = Endpoint,
            ["name"] = name,
            ["enabled"] = enabled,
            ["condition"] = condition,
            ["targets"] = new object[] { new { url = ValidWebhookUrl } },
            ["reason"] = "Onboard filtered alert rule",
        };
    }

    private static async Task<AlertRule> SeedRuleWithConditionAsync(InMemoryMessageStore store, AlertRuleCondition condition)
    {
        var now = DateTime.UtcNow;
        var rule = new AlertRule
        {
            RuleId = Guid.NewGuid().ToString("N"),
            EndpointId = Endpoint,
            Name = "CRM backlog alert",
            Enabled = true,
            Condition = condition,
            FireAfterMinutes = 0,
            ResolveAfterMinutes = 5,
            Targets = [new AlertRuleTarget { TargetId = "t1", Type = AlertRuleTargetType.Webhook, Url = ValidWebhookUrl }],
            CreatedBy = "owner@contoso.example",
            CreatedAtUtc = now,
            UpdatedBy = "owner@contoso.example",
            UpdatedAtUtc = now,
            State = new AlertRuleState(),
        };
        return (await store.TrySaveAlertRuleDefinition(rule, expectedVersion: null))!;
    }

    private sealed class CountingAlertRuleStore(IAlertRuleStore inner) : IAlertRuleStore
    {
        public int ListCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public void Reset() { ListCalls = 0; SaveCalls = 0; }

        public Task<AlertRule?> GetAlertRule(string endpointId, string ruleId) => inner.GetAlertRule(endpointId, ruleId);
        public Task<IReadOnlyList<AlertRule>> ListAlertRulesByEndpoint(string endpointId) { ListCalls++; return inner.ListAlertRulesByEndpoint(endpointId); }
        public Task<IReadOnlyList<AlertRule>> ListAlertRulesToEvaluate(int limit) => inner.ListAlertRulesToEvaluate(limit);
        public Task<IReadOnlyList<string>> ListEndpointsWithFiringAlertRules() => inner.ListEndpointsWithFiringAlertRules();
        public Task<AlertRule?> TrySaveAlertRuleDefinition(AlertRule rule, long? expectedVersion) { SaveCalls++; return inner.TrySaveAlertRuleDefinition(rule, expectedVersion); }
        public Task<long?> TrySaveAlertRuleState(string endpointId, string ruleId, long expectedVersion, AlertRuleState state) => inner.TrySaveAlertRuleState(endpointId, ruleId, expectedVersion, state);
        public Task<bool> DeleteAlertRule(string endpointId, string ruleId, long expectedVersion) => inner.DeleteAlertRule(endpointId, ruleId, expectedVersion);
        public Task<AlertRuleEvaluatorStatus> GetAlertRuleEvaluatorStatus() => inner.GetAlertRuleEvaluatorStatus();
        public Task<bool> TryClaimAlertRuleEvaluatorTick(DateTime dueBefore, DateTime nowUtc, string instanceId) => inner.TryClaimAlertRuleEvaluatorTick(dueBefore, nowUtc, instanceId);
        public Task<bool> CompleteAlertRuleEvaluatorTick(DateTime claimedAtUtc, DateTime completedAtUtc) => inner.CompleteAlertRuleEvaluatorTick(claimedAtUtc, completedAtUtc);
    }
}
