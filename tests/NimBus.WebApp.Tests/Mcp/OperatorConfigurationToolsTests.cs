#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// End-to-end tests over the real MCP pipeline for <c>nimbus_get_endpoint_configuration</c>,
/// server-derived advisory setup findings, alert-rule target redaction, guided next actions,
/// and the <c>review-endpoint-setup</c> prompt with endpoint completion.
/// </summary>
[TestClass]
public sealed class OperatorConfigurationToolsTests
{
    private const string Endpoint = "CrmEndpoint";
    private const string OtherEndpoint = "ErpEndpoint";
    private const string UnreadableEndpoint = "BillingEndpoint";
    private const string SetupScopes = "nimbus.observe nimbus.setup";
    private const string ObserveScope = "nimbus.observe";

    // ── Snapshot & ownership parity ───────────────────────────────────────

    [TestMethod]
    public async Task Snapshot_returns_ownership_parity_heartbeat_subscription_status_and_alert_rules_without_webhook_subscriptions()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();

        var metadata = FullMetadata(Endpoint);
        metadata.SubscriptionStatus = true;
        metadata.IsHeartbeatEnabled = true;
        await store.SetEndpointMetadata(metadata);

        // Seed a webhook alert subscription to prove it is NOT included in configuration output.
        await store.SubscribeToEndpointNotification(
            Endpoint,
            mail: "alerts@contoso.example",
            type: "webhook",
            author: "owner@contoso.example",
            url: "https://hooks.contoso.example/secret-sub",
            eventTypes: ["CustomerChanged"],
            payload: string.Empty,
            frequency: 300);

        // Seed an alert rule with state.
        var rule = SampleSilenceRule(Endpoint);
        Assert.IsNotNull(await store.TrySaveAlertRuleDefinition(rule, expectedVersion: null));

        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
        var config = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });

        Assert.AreEqual("test", config.GetProperty("environment").GetString());
        Assert.AreEqual(Endpoint, config.GetProperty("endpointId").GetString());
        Assert.IsTrue(config.GetProperty("heartbeatEnabled").GetBoolean());
        Assert.AreEqual("active", config.GetProperty("subscriptionStatus").GetString());

        // Ownership parity with EndpointOwnershipEditor.Version and all fields.
        var ownership = config.GetProperty("ownership");
        Assert.AreEqual("Ada Lovelace", ownership.GetProperty("owner").GetString());
        Assert.AreEqual("CRM Integrations", ownership.GetProperty("team").GetString());
        Assert.AreEqual("crm-team@contoso.example", ownership.GetProperty("email").GetString());
        Assert.AreEqual("Dynamics 365", ownership.GetProperty("sourceSystem").GetString());
        Assert.AreEqual("https://github.com/contoso/crm-adapter", ownership.GetProperty("repositoryUrl").GetString());
        Assert.AreEqual("https://tracker.contoso.example/issues/{ticketId}", ownership.GetProperty("ticketLinkTemplate").GetString());
        Assert.AreEqual("https://crm-adapter.contoso.example/mcp", ownership.GetProperty("adapterMcpUrl").GetString());
        Assert.AreEqual(48, ownership.GetProperty("approvalExpiryHours").GetInt32());
        Assert.AreEqual(EndpointOwnershipEditor.Version(metadata), ownership.GetProperty("ownershipVersion").GetString());
        Assert.AreEqual(1, ownership.GetProperty("technicalContacts").GetArrayLength());
        Assert.AreEqual(1, ownership.GetProperty("recordBindings").GetArrayLength());
        Assert.AreEqual(1, ownership.GetProperty("correctionSettings").GetArrayLength());

        // Alert rules present with definition and state.
        var rules = config.GetProperty("alertRules");
        Assert.AreEqual(1, rules.GetArrayLength());
        var returnedRule = rules[0];
        Assert.AreEqual(rule.RuleId, returnedRule.GetProperty("id").GetString());
        Assert.AreEqual(rule.Name, returnedRule.GetProperty("name").GetString());
        Assert.IsTrue(returnedRule.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(AlertRuleConditionKinds.Silence, returnedRule.GetProperty("condition").GetProperty("kind").GetString());
        Assert.AreEqual(AlertRuleStatus.Ok.ToString(), returnedRule.GetProperty("state").GetProperty("status").GetString());

        // Webhook alert subscriptions are NOT included here.
        Assert.IsFalse(config.TryGetProperty("alertSubscriptions", out _));
        Assert.IsFalse(config.TryGetProperty("subscriptions", out _));
        Assert.DoesNotContain("secret-sub", config.GetRawText(), StringComparison.Ordinal);

        // Fully configured endpoint has zero findings and zero nextActions.
        Assert.AreEqual(0, config.GetProperty("findings").GetArrayLength());
        Assert.AreEqual(0, config.GetProperty("nextActions").GetArrayLength());
    }

    [TestMethod]
    public async Task Unreadable_unknown_and_hidden_endpoints_return_endpoint_not_found()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            policy =>
            {
                policy.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                policy.Endpoints.Hidden = [OtherEndpoint];
            });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

        foreach (var target in new[] { UnreadableEndpoint, "DoesNotExist", OtherEndpoint })
        {
            var result = await client.CallToolAsync("nimbus_get_endpoint_configuration", new Dictionary<string, object?> { ["endpointId"] = target });
            Assert.IsTrue(result.IsError == true, $"Expected [EndpointNotFound] for '{target}'.");
            StringAssert.Contains(ErrorText(result), "[EndpointNotFound]", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public async Task Tool_remains_listed_when_setup_and_change_tools_are_turned_off()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Contributor = false },
            policy =>
            {
                policy.Capabilities.SetupEndpoints = false;
                policy.Capabilities.Resubmit = false;
                policy.Capabilities.Skip = false;
                policy.Capabilities.Report = false;
                policy.Capabilities.Classify = false;
            });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

        var tools = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.IsTrue(tools.Contains("nimbus_get_endpoint_configuration"));
    }

    [TestMethod]
    public async Task Absent_alert_rule_store_is_handled_gracefully()
    {
        await using var host = await McpTestHost.StartLocalDevelopmentAsync(services =>
        {
            services.RemoveAll<IAlertRuleStore>();
        });
        await using var client = await host.CreateClientAsync();

        var config = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });

        Assert.AreEqual(0, config.GetProperty("alertRules").GetArrayLength());
        var codes = FindingCodes(config);
        CollectionAssert.DoesNotContain(codes, EndpointConfigurationFindings.Codes.NoAlertRules);
        CollectionAssert.DoesNotContain(codes, EndpointConfigurationFindings.Codes.NoSilenceRule);
    }

    // ── Alert-rule target redaction ───────────────────────────────────────

    [TestMethod]
    public async Task Delegated_owner_sees_alert_rule_target_addresses_and_urls_without_secrets()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        await SeedRuleWithTargetsAsync(host, Endpoint);
        await using var ownerClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

        var config = await CallJsonAsync(ownerClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        var targets = config.GetProperty("alertRules")[0].GetProperty("targets").EnumerateArray().ToList();

        Assert.AreEqual(2, targets.Count);
        var mail = targets.Single(t => t.GetProperty("type").GetString() == "mail");
        Assert.AreEqual("t1", mail.GetProperty("id").GetString());
        Assert.AreEqual("oncall@contoso.example", mail.GetProperty("address").GetString());
        Assert.AreEqual(JsonValueKind.Null, mail.GetProperty("url").ValueKind);

        var webhook = targets.Single(t => t.GetProperty("type").GetString() == "webhook");
        Assert.AreEqual("t2", webhook.GetProperty("id").GetString());
        Assert.AreEqual(JsonValueKind.Null, webhook.GetProperty("address").ValueKind);
        Assert.AreEqual("https://hooks.contoso.example/alerts", webhook.GetProperty("url").GetString());
        Assert.IsFalse(webhook.TryGetProperty("signingSecret", out _));
        Assert.IsFalse(webhook.TryGetProperty("secret", out _));
    }

    [TestMethod]
    public async Task Reader_workload_and_agent_key_receive_alert_rules_with_target_addresses_and_urls_redacted()
    {
        // 1. Delegated Reader
        await using (var readerHost = await StartHostAsync(new McpTestHost.StubAccess { Contributor = false }))
        {
            await SeedRuleWithTargetsAsync(readerHost, Endpoint);
            await using var readerClient = await readerHost.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

            var config = await CallJsonAsync(readerClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            AssertTargetsRedacted(config);
        }

        // 2. Workload (app-only token) — even if StubAccess reports SiteOwner, workloads never see target addresses/URLs.
        await using (var workloadHost = await StartHostAsync(new McpTestHost.StubAccess { SiteOwner = true }))
        {
            await SeedRuleWithTargetsAsync(workloadHost, Endpoint);
            await using var workloadClient = await workloadHost.CreateClientAsync(
                McpTestHost.CreateToken(scopes: null, roles: McpOperatorPermissions.ObserveRole, name: null));

            var config = await CallJsonAsync(workloadClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            AssertTargetsRedacted(config);
        }

        // 3. MCP Agent Key — even if StubAccess reports SiteOwner, agent keys are workloads and never see target addresses/URLs.
        await using (var keyHost = await McpAgentKeyAuthenticationTests.StartKeysAsync(services =>
        {
            services.AddSingleton(new McpTestHost.StubAccess { SiteOwner = true });
        }))
        {
            await SeedRuleWithTargetsAsync(keyHost, Endpoint);
            var key = await McpAgentKeyAuthenticationTests.IssueAsync(keyHost, "ops-agent");
            await using var keyClient = await keyHost.CreateClientAsync(bearerToken: key);

            var config = await CallJsonAsync(keyClient, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
            AssertTargetsRedacted(config);
        }
    }

    // ── All seven advisory findings ───────────────────────────────────────

    [TestMethod]
    public async Task All_seven_findings_fire_when_conditions_hold_and_clear_individually()
    {
        await using var host = await StartHostAsync(new McpTestHost.StubAccess { Owners = [Endpoint] });
        var store = host.Get<InMemoryMessageStore>();
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

        // Blank metadata + heartbeat explicitly off + no alert rules -> all 7 findings fire.
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint, IsHeartbeatEnabled = false });
        var allSeven = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        CollectionAssert.AreEquivalent(
            new[]
            {
                EndpointConfigurationFindings.Codes.NoOwner,
                EndpointConfigurationFindings.Codes.NoContacts,
                EndpointConfigurationFindings.Codes.NoTicketLink,
                EndpointConfigurationFindings.Codes.NoAlertRules,
                EndpointConfigurationFindings.Codes.NoSilenceRule,
                EndpointConfigurationFindings.Codes.HeartbeatOff,
                EndpointConfigurationFindings.Codes.NoRepository,
            },
            FindingCodes(allSeven));
        Assert.IsFalse(allSeven.GetProperty("heartbeatEnabled").GetBoolean());

        // Each finding carries a non-empty message and a WebApp pageUrl.
        foreach (var finding in allSeven.GetProperty("findings").EnumerateArray())
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(finding.GetProperty("message").GetString()));
            StringAssert.StartsWith(finding.GetProperty("pageUrl").GetString(), "http", StringComparison.Ordinal);
        }

        // Default heartbeat (null) is enabled (opt-out semantics) -> HeartbeatOff clears.
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint, IsHeartbeatEnabled = null });
        var defaultHb = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        Assert.IsTrue(defaultHb.GetProperty("heartbeatEnabled").GetBoolean());
        CollectionAssert.DoesNotContain(FindingCodes(defaultHb), EndpointConfigurationFindings.Codes.HeartbeatOff);

        // Any one of owner / team / email clears NoOwner.
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint, EndpointOwnerTeam = "Platform" });
        var withTeam = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        CollectionAssert.DoesNotContain(FindingCodes(withTeam), EndpointConfigurationFindings.Codes.NoOwner);

        // Disabled silence rule clears NoAlertRules, but NoSilenceRule STILL fires.
        var disabledSilence = SampleSilenceRule(Endpoint, ruleId: "rule-disabled-silence", enabled: false);
        Assert.IsNotNull(await store.TrySaveAlertRuleDefinition(disabledSilence, expectedVersion: null));
        var afterDisabled = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        CollectionAssert.DoesNotContain(FindingCodes(afterDisabled), EndpointConfigurationFindings.Codes.NoAlertRules);
        CollectionAssert.Contains(FindingCodes(afterDisabled), EndpointConfigurationFindings.Codes.NoSilenceRule);

        // Enabled non-silence rule STILL leaves NoSilenceRule firing.
        var backlogRule = new AlertRule
        {
            RuleId = "rule-backlog",
            EndpointId = Endpoint,
            Name = "Backlog",
            Enabled = true,
            Condition = new AlertRuleCondition { Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 5 },
        };
        Assert.IsNotNull(await store.TrySaveAlertRuleDefinition(backlogRule, expectedVersion: null));
        var afterBacklog = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        CollectionAssert.Contains(FindingCodes(afterBacklog), EndpointConfigurationFindings.Codes.NoSilenceRule);

        // Enabled silence rule clears NoSilenceRule.
        var enabledSilence = SampleSilenceRule(Endpoint, ruleId: "rule-enabled-silence", enabled: true);
        Assert.IsNotNull(await store.TrySaveAlertRuleDefinition(enabledSilence, expectedVersion: null));
        var afterEnabledSilence = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        CollectionAssert.DoesNotContain(FindingCodes(afterEnabledSilence), EndpointConfigurationFindings.Codes.NoSilenceRule);

        // Full metadata clears all remaining findings.
        await store.SetEndpointMetadata(FullMetadata(Endpoint));
        var clean = await CallJsonAsync(client, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        Assert.AreEqual(0, clean.GetProperty("findings").GetArrayLength());
    }

    // ── Guided next actions ───────────────────────────────────────────────

    [TestMethod]
    public async Task Next_actions_offer_set_endpoint_ownership_only_when_permitted_and_ownership_findings_exist()
    {
        // Delegated Owner with nimbus.setup and SetupEndpoints on -> gets nimbus_set_endpoint_ownership + WebApp links.
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Owners = [Endpoint] },
            policy => policy.Capabilities.SetupEndpoints = true);
        var store = host.Get<InMemoryMessageStore>();
        await store.SetEndpointMetadata(new EndpointMetadata { EndpointId = Endpoint, IsHeartbeatEnabled = false });

        await using var ownerWithSetup = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: SetupScopes));
        var withSetup = await CallJsonAsync(ownerWithSetup, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        var actions = withSetup.GetProperty("nextActions").EnumerateArray().ToList();

        var setOwnership = actions.SingleOrDefault(a => a.GetProperty("tool").GetString() == "nimbus_set_endpoint_ownership");
        Assert.AreNotEqual(default(JsonElement), setOwnership, "Expected nimbus_set_endpoint_ownership next action.");
        Assert.AreEqual(Endpoint, setOwnership.GetProperty("arguments").GetProperty("endpointId").GetString());
        Assert.AreEqual(
            withSetup.GetProperty("ownership").GetProperty("ownershipVersion").GetString(),
            setOwnership.GetProperty("arguments").GetProperty("ownershipVersion").GetString());
        Assert.IsTrue(setOwnership.GetProperty("confirm").GetBoolean());

        var webUrls = actions.Where(a => a.GetProperty("id").GetString() == "open_web_ui")
            .Select(a => a.GetProperty("url").GetString())
            .ToList();
        Assert.IsTrue(webUrls.Any(u => u!.Contains("tab=ownership", StringComparison.Ordinal)));
        Assert.IsTrue(webUrls.Any(u => u!.Contains("tab=alerts", StringComparison.Ordinal)));
        Assert.IsTrue(webUrls.Any(u => u!.Contains("/Settings/heartbeat", StringComparison.Ordinal)));

        foreach (var action in actions)
            CollectionAssert.Contains(OperatorNextActions.Labels.All.ToList(), action.GetProperty("label").GetString());

        // Same owner without nimbus.setup scope -> WebApp links only, no nimbus_set_endpoint_ownership.
        await using var ownerNoSetup = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));
        var withoutScope = await CallJsonAsync(ownerNoSetup, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        Assert.IsFalse(withoutScope.GetProperty("nextActions").EnumerateArray()
            .Any(a => a.GetProperty("tool").GetString() == "nimbus_set_endpoint_ownership"));

        // When only alert-rule / heartbeat findings remain, nimbus_set_endpoint_ownership is NOT offered even with setup permitted.
        var fullWithHeartbeatOff = FullMetadata(Endpoint);
        fullWithHeartbeatOff.IsHeartbeatEnabled = false;
        await store.SetEndpointMetadata(fullWithHeartbeatOff);
        var onlyNonOwnership = await CallJsonAsync(ownerWithSetup, "nimbus_get_endpoint_configuration", new() { ["endpointId"] = Endpoint });
        var nonOwnershipActions = onlyNonOwnership.GetProperty("nextActions").EnumerateArray().ToList();
        Assert.IsFalse(nonOwnershipActions.Any(a => a.GetProperty("tool").GetString() == "nimbus_set_endpoint_ownership"));
        Assert.IsTrue(nonOwnershipActions.All(a => a.GetProperty("id").GetString() == "open_web_ui"));
        Assert.IsTrue(nonOwnershipActions.Any(a => a.GetProperty("url").GetString()!.Contains("tab=alerts", StringComparison.Ordinal)));
        Assert.IsTrue(nonOwnershipActions.Any(a => a.GetProperty("url").GetString()!.Contains("/Settings/heartbeat", StringComparison.Ordinal)));
    }

    // ── Prompt & completion ───────────────────────────────────────────────

    [TestMethod]
    public async Task Review_endpoint_setup_prompt_is_listed_renders_read_only_and_completes_readable_endpoints()
    {
        await using var host = await StartHostAsync(
            new McpTestHost.StubAccess { Contributor = false },
            policy =>
            {
                policy.Capabilities.SetupEndpoints = false;
                policy.Capabilities.Resubmit = false;
                policy.Capabilities.Skip = false;
                policy.Capabilities.Classify = false;
            });
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: ObserveScope));

        var prompts = (await client.ListPromptsAsync()).ToDictionary(p => p.Name);
        Assert.IsTrue(prompts.ContainsKey("review-endpoint-setup"));

        var rendered = await client.GetPromptAsync("review-endpoint-setup", new Dictionary<string, object?> { ["endpointId"] = Endpoint });
        Assert.AreEqual(1, rendered.Messages.Count);
        var text = string.Join("\n", rendered.Messages.Select(m => m.Content).OfType<TextContentBlock>().Select(c => c.Text));
        StringAssert.Contains(text, "nimbus_get_endpoint_configuration", StringComparison.Ordinal);
        StringAssert.Contains(text, "nimbus_get_message_volume", StringComparison.Ordinal);
        StringAssert.Contains(text, "\"CrmEndpoint\"", StringComparison.Ordinal);
        Assert.IsFalse(text.Contains("nimbus_set_endpoint_ownership", StringComparison.Ordinal));

        var completed = await client.CompleteAsync(new PromptReference { Name = "review-endpoint-setup" }, "endpointId", "");
        CollectionAssert.AreEqual(McpTestHost.ReadableEndpoints, completed.Completion.Values.ToArray());

        var filtered = await client.CompleteAsync(new PromptReference { Name = "review-endpoint-setup" }, "endpointId", "erp");
        CollectionAssert.AreEqual(new[] { OtherEndpoint }, filtered.Completion.Values.ToArray());
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static async Task<McpTestHost> StartHostAsync(McpTestHost.StubAccess access, Action<McpAccessSettings>? customizePolicy = null)
    {
        var host = await McpTestHost.StartEntraAsync(services =>
        {
            services.AddSingleton(access);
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

    private static EndpointMetadata FullMetadata(string endpointId) => new()
    {
        EndpointId = endpointId,
        EndpointOwner = "Ada Lovelace",
        EndpointOwnerTeam = "CRM Integrations",
        EndpointOwnerEmail = "crm-team@contoso.example",
        TechnicalContacts = [new TechnicalContact { Name = "Grace Hopper", Email = "grace@contoso.example" }],
        SourceSystem = "Dynamics 365",
        RepositoryUrl = "https://github.com/contoso/crm-adapter",
        TicketLinkTemplate = "https://tracker.contoso.example/issues/{ticketId}",
        AdapterMcpUrl = "https://crm-adapter.contoso.example/mcp",
        RecordBindings = [new RecordBinding { EventTypeId = "CustomerChanged", PayloadPath = "$.CustomerId", Entity = "customer" }],
        CorrectionSettings = [new CorrectionSetting { EventTypeId = "CustomerChanged", PayloadPath = "$.CountryCode", EvidenceRecordPath = "$.CustomerId", EvidenceField = "country" }],
        ApprovalExpiryHours = 48,
        IsHeartbeatEnabled = true,
    };

    private static AlertRule SampleSilenceRule(string endpointId, string ruleId = "rule-silence-1", bool enabled = true) => new()
    {
        RuleId = ruleId,
        EndpointId = endpointId,
        Name = "Silence watch",
        Enabled = enabled,
        Condition = new AlertRuleCondition { Kind = AlertRuleConditionKinds.Silence, Minutes = 60 },
        FireAfterMinutes = 5,
        ResolveAfterMinutes = 5,
        Targets = [new AlertRuleTarget { TargetId = "t1", Type = AlertRuleTargetType.Mail, Address = "oncall@contoso.example" }],
        State = new AlertRuleState { Status = AlertRuleStatus.Ok, SinceUtc = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc) },
    };

    private static async Task SeedRuleWithTargetsAsync(McpTestHost host, string endpointId)
    {
        var store = host.Get<InMemoryMessageStore>();
        var rule = new AlertRule
        {
            RuleId = "rule-targets-1",
            EndpointId = endpointId,
            Name = "Failure spike",
            Enabled = true,
            Condition = new AlertRuleCondition { Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = 10 },
            FireAfterMinutes = 5,
            ResolveAfterMinutes = 5,
            Targets =
            [
                new AlertRuleTarget { TargetId = "t1", Type = AlertRuleTargetType.Mail, Address = "oncall@contoso.example" },
                new AlertRuleTarget { TargetId = "t2", Type = AlertRuleTargetType.Webhook, Url = "https://hooks.contoso.example/alerts" },
            ],
            State = new AlertRuleState
            {
                Status = AlertRuleStatus.Firing,
                SinceUtc = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
                LastValue = 12,
            },
        };
        Assert.IsNotNull(await store.TrySaveAlertRuleDefinition(rule, expectedVersion: null));
    }

    private static void AssertTargetsRedacted(JsonElement config)
    {
        var rules = config.GetProperty("alertRules");
        Assert.AreEqual(1, rules.GetArrayLength());
        Assert.AreEqual("Failure spike", rules[0].GetProperty("name").GetString());
        Assert.AreEqual(AlertRuleStatus.Firing.ToString(), rules[0].GetProperty("state").GetProperty("status").GetString());
        Assert.AreEqual(12, rules[0].GetProperty("state").GetProperty("lastValue").GetInt64());

        var targets = rules[0].GetProperty("targets").EnumerateArray().ToList();
        Assert.AreEqual(2, targets.Count);
        foreach (var target in targets)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(target.GetProperty("id").GetString()));
            Assert.IsFalse(string.IsNullOrWhiteSpace(target.GetProperty("type").GetString()));
            Assert.AreEqual(JsonValueKind.Null, target.GetProperty("address").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, target.GetProperty("url").ValueKind);
        }

        Assert.DoesNotContain("oncall@contoso.example", config.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("hooks.contoso.example", config.GetRawText(), StringComparison.Ordinal);
    }

    private static string[] FindingCodes(JsonElement config)
        => config.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("code").GetString()!).ToArray();

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?>? arguments = null)
    {
        var result = await client.CallToolAsync(tool, arguments ?? new Dictionary<string, object?>());
        Assert.IsFalse(result.IsError == true, ErrorText(result));
        Assert.IsNotNull(result.StructuredContent, $"{tool} must return structured content.");
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    private static string ErrorText(CallToolResult result)
        => string.Join(" ", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
