#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Results = Microsoft.AspNetCore.Http.Results;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Extensions.IntegrationIntelligence;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Mcp;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.RateLimiting;
using NimBus.WebApp.Services;
using CoreEndpoint = NimBus.Core.Endpoints.Endpoint;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>Policy rules, the settings service, the cached provider and the Admin API.</summary>
[TestClass]
public class McpAccessSettingsTests
{
    private static readonly string[] Catalog = ["CrmEndpoint", "ErpEndpoint", "PayrollEndpoint"];

    // ── Rules ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void Normalize_accepts_the_defaults()
        => Assert.AreEqual(0, McpAccessRules.Normalize(new McpAccessSettings(), Catalog, new RateLimitOptions()).Count);

    [TestMethod]
    public void Normalize_puts_endpoints_in_catalog_spelling_and_trims_entries()
    {
        var settings = new McpAccessSettings
        {
            People = new() { Mode = McpPeopleMode.Listed, Principals = [new() { Principal = "  Pilot@Example.com " }, new() { Principal = "pilot@example.com" }] },
            Endpoints = new() { Visibility = McpEndpointVisibility.AllExcept, Hidden = [" payrollendpoint", "PAYROLLENDPOINT"] },
        };

        var errors = McpAccessRules.Normalize(settings, Catalog, new RateLimitOptions());

        Assert.AreEqual(0, errors.Count, string.Join("; ", errors));
        Assert.AreEqual("Pilot@Example.com", settings.People.Principals.Single().Principal);
        CollectionAssert.AreEqual(new[] { "PayrollEndpoint" }, settings.Endpoints.Hidden);
    }

    [TestMethod]
    [DataRow("people", "Add at least one user or group")]
    [DataRow("clients", "Approve at least one client")]
    [DataRow("hidden", "Pick at least one endpoint to hide")]
    [DataRow("changeOn", "Pick at least one endpoint where agents may change")]
    [DataRow("unknownEndpoint", "is not an endpoint in the catalog")]
    [DataRow("badPrincipal", "is not an email address or an object id")]
    [DataRow("badClient", "is not an application (client) id")]
    [DataRow("hiddenChange", "is hidden, so agents cannot change")]
    [DataRow("limitAboveDeployment", "between 1 and 60")]
    public void Normalize_rejects_invalid_policies(string variant, string expected)
    {
        var settings = new McpAccessSettings();
        switch (variant)
        {
            case "people": settings.People.Mode = McpPeopleMode.Listed; break;
            case "clients": settings.Clients.Mode = McpClientMode.Approved; break;
            case "hidden": settings.Endpoints.Visibility = McpEndpointVisibility.AllExcept; break;
            case "changeOn": settings.Endpoints.Changes = McpChangeScope.Listed; break;
            case "unknownEndpoint": settings.Endpoints.Visibility = McpEndpointVisibility.AllExcept; settings.Endpoints.Hidden = ["Nope"]; break;
            case "badPrincipal": settings.People.Principals = [new() { Principal = "not a person" }]; break;
            case "badClient": settings.Clients.Approved = [new() { ClientId = "claude", Name = "Claude" }]; break;
            case "hiddenChange":
                settings.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
                settings.Endpoints.Hidden = ["ErpEndpoint"];
                settings.Endpoints.Changes = McpChangeScope.Listed;
                settings.Endpoints.ChangeOn = ["ErpEndpoint"];
                break;
            case "limitAboveDeployment": settings.Limits.RequestsPerWindow = 61; break;
        }

        var errors = McpAccessRules.Normalize(settings, Catalog, new RateLimitOptions());

        Assert.IsTrue(errors.Any(e => e.Contains(expected, StringComparison.Ordinal)), string.Join("; ", errors));
    }

    [TestMethod]
    public void Normalize_refuses_limits_when_rate_limiting_is_off()
    {
        var settings = new McpAccessSettings { Limits = new() { MutationsPerWindow = 2 } };

        var errors = McpAccessRules.Normalize(settings, Catalog, new RateLimitOptions { Enabled = false });

        StringAssert.Contains(errors.Single(), "Rate limiting is off", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Changes_mark_what_widens_and_what_narrows()
    {
        var before = new McpAccessSettings();
        before.Capabilities.Skip = false;
        before.Limits.MutationsPerWindow = 2;
        before.Clients = new() { Mode = McpClientMode.Approved, Approved = [new() { ClientId = "a", Name = "Old", MayChange = false }] };

        var after = before.Clone();
        after.Capabilities.Skip = true;            // widens
        after.Capabilities.Payloads = false;       // narrows
        after.Limits.MutationsPerWindow = null;    // widens: back to the deployment value
        after.Clients.Approved[0].MayChange = true; // widens
        after.Enabled = false;                     // narrows

        var changes = McpAccessRules.Changes(before, after);

        CollectionAssert.AreEquivalent(
            new[]
            {
                ("Turn the MCP endpoint off", false),
                ("Allow skipping messages", true),
                ("Stop raw payloads", false),
                ("Let client Old change messages", true),
                ("Message changes per window: 2 → deployment value", true),
            },
            changes.Select(c => (c.Text, c.Widens)).ToArray());
    }

    // ── The recovery capabilities ────────────────────────

    private static readonly NimBus.WebApp.Mcp.Operations.OperatorAction[] RecoveryActions =
    [
        NimBus.WebApp.Mcp.Operations.OperatorAction.SettleHandoff,
        NimBus.WebApp.Mcp.Operations.OperatorAction.ReprocessDeferred,
        NimBus.WebApp.Mcp.Operations.OperatorAction.SkipDeferredTracking,
        NimBus.WebApp.Mcp.Operations.OperatorAction.ResubmitWithChanges,
    ];

    private static readonly string[] RecoveryTools =
    [
        "nimbus_settle_handoff", "nimbus_reprocess_deferred", "nimbus_skip_deferred_tracking", "nimbus_resubmit_with_changes",
    ];

    [TestMethod]
    public void The_recovery_capabilities_are_off_by_default_and_in_a_policy_saved_before_they_existed()
    {
        var unsaved = McpAccessPolicy.From(new McpAccessSettings(), new RateLimitOptions());
        // What a deployment saved before Phase 3: the document has no recovery switches.
        var saved = McpAccessPolicy.From(
            Newtonsoft.Json.JsonConvert.DeserializeObject<McpAccessSettings>(
                """{"Enabled":true,"Capabilities":{"Payloads":true,"Report":true,"Classify":true,"Resubmit":true,"Skip":true}}""")!,
            new RateLimitOptions());
        var caller = McpCaller.From(null, McpAuthenticationMode.LocalDevelopment);

        foreach (var policy in new[] { unsaved, saved })
        {
            Assert.IsTrue(policy.AllowsAction(NimBus.WebApp.Mcp.Operations.OperatorAction.Skip));
            foreach (var action in RecoveryActions)
                Assert.IsFalse(policy.AllowsAction(action), action.ToString());
            foreach (var tool in RecoveryTools)
                Assert.IsFalse(McpToolAccess.IsAvailable(tool, policy, caller), tool);
        }
    }

    [TestMethod]
    public void Each_recovery_capability_switches_on_its_own_tools_and_keeps_prepare_listed()
    {
        var caller = McpCaller.From(null, McpAuthenticationMode.LocalDevelopment);
        McpAccessPolicy With(Action<McpCapabilitySettings> enable)
        {
            var settings = new McpAccessSettings();
            settings.Capabilities.Resubmit = false;
            settings.Capabilities.Skip = false;
            enable(settings.Capabilities);
            return McpAccessPolicy.From(settings, new RateLimitOptions());
        }

        Assert.IsFalse(McpToolAccess.IsAvailable(McpToolAccess.PrepareTool, With(_ => { }), caller));

        var settle = With(c => c.SettleHandoffs = true);
        CollectionAssert.AreEqual(new[] { "nimbus_settle_handoff" }, RecoveryTools.Where(t => McpToolAccess.IsAvailable(t, settle, caller)).ToArray());
        Assert.IsTrue(McpToolAccess.IsAvailable(McpToolAccess.PrepareTool, settle, caller));

        var recover = With(c => c.RecoverDeferred = true);
        CollectionAssert.AreEqual(
            new[] { "nimbus_reprocess_deferred", "nimbus_skip_deferred_tracking" },
            RecoveryTools.Where(t => McpToolAccess.IsAvailable(t, recover, caller)).ToArray());
        Assert.IsTrue(McpToolAccess.IsAvailable(McpToolAccess.PrepareTool, recover, caller));

        var edit = With(c => c.EditPayloads = true);
        CollectionAssert.AreEqual(new[] { "nimbus_resubmit_with_changes" }, RecoveryTools.Where(t => McpToolAccess.IsAvailable(t, edit, caller)).ToArray());
        Assert.IsTrue(McpToolAccess.IsAvailable(McpToolAccess.PrepareTool, edit, caller));
    }

    [TestMethod]
    public void The_recovery_actions_have_their_own_scopes_and_names()
    {
        string Scope(NimBus.WebApp.Mcp.Operations.OperatorAction a) => NimBus.WebApp.Mcp.Operations.OperatorActionAccess.ScopeOf(a);
        string Name(NimBus.WebApp.Mcp.Operations.OperatorAction a) => NimBus.WebApp.Mcp.Operations.OperatorActionAccess.NameOf(a);

        Assert.AreEqual("nimbus.settle", Scope(RecoveryActions[0]));
        Assert.AreEqual("nimbus.recover", Scope(RecoveryActions[1]));
        Assert.AreEqual("nimbus.recover", Scope(RecoveryActions[2]));
        Assert.AreEqual("nimbus.edit", Scope(RecoveryActions[3]));
        CollectionAssert.AreEqual(
            new[] { "settle_handoff", "reprocess_deferred", "skip_deferred_tracking", "resubmit_with_changes" },
            RecoveryActions.Select(Name).ToArray());
        Assert.AreEqual("resubmit", Name(NimBus.WebApp.Mcp.Operations.OperatorAction.Resubmit));
    }

    [TestMethod]
    public void Turning_a_recovery_capability_on_widens_and_survives_the_api_mapping()
    {
        var before = new McpAccessSettings();
        var after = before.Clone();
        after.Capabilities.SettleHandoffs = true;
        after.Capabilities.RecoverDeferred = true;
        after.Capabilities.EditPayloads = true;

        CollectionAssert.AreEquivalent(
            new[]
            {
                ("Allow settling pending handoffs", true),
                ("Allow recovering deferred messages", true),
                ("Allow resubmitting with an edited payload", true),
            },
            McpAccessRules.Changes(before, after).Select(c => (c.Text, c.Widens)).ToArray());

        var mapped = McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(after));
        Assert.IsTrue(mapped.Capabilities.SettleHandoffs && mapped.Capabilities.RecoverDeferred && mapped.Capabilities.EditPayloads);
        var untouched = McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(before));
        Assert.IsFalse(untouched.Capabilities.SettleHandoffs || untouched.Capabilities.RecoverDeferred || untouched.Capabilities.EditPayloads);
    }

    [TestMethod]
    public void Letting_workloads_request_approvals_widens_survives_the_api_mapping_and_an_omitted_value_is_off()
    {
        // Off by default, a confirmed widening, and an older page that omits it saves false.
        var before = new McpAccessSettings();
        Assert.IsFalse(before.AllowWorkloadApprovalRequests);
        var after = before.Clone();
        after.AllowWorkloadApprovalRequests = true;

        var change = McpAccessRules.Changes(before, after).Single();
        Assert.IsTrue(change.Widens);
        Assert.AreEqual("Let workloads request approvals", change.Text);
        Assert.AreEqual("Stop workloads requesting approvals", McpAccessRules.Changes(after, before).Single().Text);
        Assert.IsTrue(McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(after)).AllowWorkloadApprovalRequests);

        var omitted = System.Text.Json.JsonSerializer.Deserialize<NimBus.WebApp.ManagementApi.McpAccessSettings>(
            """{"enabled":true,"allowWorkloads":true}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.IsFalse(McpAccessApiMapper.FromApi(omitted).AllowWorkloadApprovalRequests);

        // The switch needs workload tokens to be accepted at all.
        after.AllowWorkloads = false;
        Assert.IsFalse(McpAccessPolicy.From(after, new RateLimitOptions()).AllowsWorkloadApprovalRequests);
    }

    [TestMethod]
    public void The_approval_webhook_is_trimmed_and_mapped_and_its_change_never_names_the_address()
    {
        var before = new McpAccessSettings();
        var after = before.Clone();
        after.ApprovalWebhookUrl = "  https://example.webhook.office.com/webhookb2/secret-token  ";

        Assert.AreEqual(0, McpAccessRules.Normalize(after, Catalog, new RateLimitOptions()).Count);
        Assert.AreEqual("https://example.webhook.office.com/webhookb2/secret-token", after.ApprovalWebhookUrl);
        Assert.AreEqual(after.ApprovalWebhookUrl, McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(after)).ApprovalWebhookUrl);

        var set = McpAccessRules.Changes(before, after).Single();
        Assert.AreEqual("Set the approval notification webhook", set.Text);
        Assert.IsFalse(set.Widens);
        var changed = after.Clone();
        changed.ApprovalWebhookUrl = "https://example.webhook.office.com/webhookb2/another";
        Assert.AreEqual("Change the approval notification webhook", McpAccessRules.Changes(after, changed).Single().Text);
        Assert.AreEqual("Remove the approval notification webhook", McpAccessRules.Changes(after, before).Single().Text);

        // Blank is "none".
        var blank = new McpAccessSettings { ApprovalWebhookUrl = "   " };
        Assert.AreEqual(0, McpAccessRules.Normalize(blank, Catalog, new RateLimitOptions()).Count);
        Assert.IsNull(blank.ApprovalWebhookUrl);
    }

    [TestMethod]
    [DataRow("http://example.webhook.office.com/hook", DisplayName = "plain http")]
    [DataRow("example.webhook.office.com/hook", DisplayName = "not absolute")]
    [DataRow("https://user:secret@example.com/hook", DisplayName = "user information")]
    public void An_approval_webhook_that_is_no_https_address_is_refused(string url)
    {
        var errors = McpAccessRules.Normalize(new McpAccessSettings { ApprovalWebhookUrl = url }, Catalog, new RateLimitOptions());

        StringAssert.Contains(errors.Single(), "approval notification webhook", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Allowing_agent_keys_widens_survives_the_api_mapping_and_an_omitted_value_is_off()
    {
        // A confirmed widening; an older page that omits it saves false.
        var before = new McpAccessSettings();
        var after = before.Clone();
        after.AllowAgentKeys = true;

        var change = McpAccessRules.Changes(before, after).Single();
        Assert.IsTrue(change.Widens);
        StringAssert.Contains(change.Text, "agent API keys", StringComparison.OrdinalIgnoreCase);
        Assert.IsTrue(McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(after)).AllowAgentKeys);

        var omitted = System.Text.Json.JsonSerializer.Deserialize<NimBus.WebApp.ManagementApi.McpAccessSettings>(
            """{"enabled":true,"allowWorkloads":true}""",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.IsFalse(McpAccessApiMapper.FromApi(omitted).AllowAgentKeys);
    }

    [TestMethod]
    public async Task Api_reports_whether_the_deployment_accepts_agent_keys()
    {
        using var host = await CreateApiHostAsync(new InMemoryMessageStore(), new RecordingAudit(), owner: true);

        var state = await GetStateAsync(host.GetTestClient());

        Assert.IsFalse(state["deployment"]!["agentKeysEnabled"]!.GetValue<bool>());
        Assert.IsFalse(state["saved"]!["allowAgentKeys"]!.GetValue<bool>());
    }

    // ── Settings service ───────────────────────────────────────────────────

    [TestMethod]
    public async Task Save_requires_confirmation_for_a_widening_change_and_stores_nothing_without_it()
    {
        var (service, store, _) = CreateService(seed: s => s.Capabilities.Skip = false);
        var current = await store.GetMcpAccessSettings();
        var next = current.Clone();
        next.Capabilities.Skip = true;

        var refused = await service.SaveAsync(next, current.Revision, confirmWidening: false, "owner");
        Assert.AreEqual(McpAccessSaveStatus.ConfirmationRequired, refused.Status);
        Assert.IsFalse((await store.GetMcpAccessSettings()).Capabilities.Skip);

        var saved = await service.SaveAsync(next, current.Revision, confirmWidening: true, "owner");
        Assert.AreEqual(McpAccessSaveStatus.Saved, saved.Status);
        Assert.IsTrue((await store.GetMcpAccessSettings()).Capabilities.Skip);
        Assert.AreEqual("owner", saved.Saved.UpdatedBy);
        Assert.AreNotEqual(current.Revision, saved.Saved.Revision);
    }

    [TestMethod]
    public async Task Save_needs_no_confirmation_to_narrow_and_refreshes_this_instance_at_once()
    {
        var (service, store, provider) = CreateService();
        Assert.IsTrue((await provider.GetAsync())!.AllowsAction(NimBus.WebApp.Mcp.Operations.OperatorAction.Skip));

        var next = new McpAccessSettings();
        next.Capabilities.Skip = false;
        var result = await service.SaveAsync(next, (await store.GetMcpAccessSettings()).Revision, confirmWidening: false, "owner");

        Assert.AreEqual(McpAccessSaveStatus.Saved, result.Status);
        Assert.IsFalse(provider.Current!.AllowsAction(NimBus.WebApp.Mcp.Operations.OperatorAction.Skip), "No TTL wait on the saving instance.");
    }

    [TestMethod]
    public async Task Save_with_a_stale_revision_is_a_conflict()
    {
        var (service, _, _) = CreateService(seed: _ => { });

        var result = await service.SaveAsync(new McpAccessSettings(), Guid.NewGuid().ToString(), confirmWidening: true, "owner");

        Assert.AreEqual(McpAccessSaveStatus.Conflict, result.Status);
    }

    [TestMethod]
    public async Task Turn_off_ignores_the_editors_revision_keeps_the_rest_and_works_with_nothing_saved()
    {
        var (service, store, _) = CreateService();

        var first = await service.TurnOffAsync("owner");
        Assert.AreEqual(McpAccessSaveStatus.Saved, first.Status);
        Assert.IsFalse((await store.GetMcpAccessSettings()).Enabled);

        var seeded = (await store.GetMcpAccessSettings()).Clone();
        seeded.Enabled = true;
        seeded.Capabilities.Skip = false;
        seeded.Revision = Guid.NewGuid().ToString();
        Assert.IsTrue(await store.TrySetMcpAccessSettings(seeded, first.Saved.Revision));

        var second = await service.TurnOffAsync("owner");
        var stored = await store.GetMcpAccessSettings();
        Assert.AreEqual(McpAccessSaveStatus.Saved, second.Status);
        Assert.IsFalse(stored.Enabled);
        Assert.IsFalse(stored.Capabilities.Skip, "Turning off keeps every other setting.");
    }

    // ── Provider ───────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Provider_caches_for_the_ttl_and_keeps_the_last_policy_when_a_read_fails()
    {
        var store = new FlakyStore();
        var time = new MutableTime();
        var provider = new McpAccessPolicyProvider(store, Options.Create(new RateLimitOptions()), NullLogger<McpAccessPolicyProvider>.Instance, time);

        Assert.IsTrue((await provider.GetAsync())!.Enabled);
        var off = new McpAccessSettings { Enabled = false, Revision = Guid.NewGuid().ToString() };
        Assert.IsTrue(await store.TrySetMcpAccessSettings(off, null));

        Assert.IsTrue((await provider.GetAsync())!.Enabled, "Within the TTL the cached policy is used.");
        time.Advance(McpAccessPolicyProvider.SuccessTtl);
        Assert.IsFalse((await provider.GetAsync())!.Enabled, "After the TTL the new policy applies.");

        store.Fail = true;
        time.Advance(McpAccessPolicyProvider.SuccessTtl);
        Assert.IsFalse((await provider.GetAsync())!.Enabled, "A failed read keeps the last policy.");
    }

    [TestMethod]
    public async Task Provider_returns_no_policy_until_a_read_succeeds()
    {
        var store = new FlakyStore { Fail = true };
        var time = new MutableTime();
        var provider = new McpAccessPolicyProvider(store, Options.Create(new RateLimitOptions()), NullLogger<McpAccessPolicyProvider>.Instance, time);

        Assert.IsNull(await provider.GetAsync());
        store.Fail = false;
        Assert.IsNull(await provider.GetAsync(), "The failure is cached briefly.");
        time.Advance(McpAccessPolicyProvider.FailureTtl);
        Assert.IsNotNull(await provider.GetAsync());
    }

    [TestMethod]
    public void Policy_lowers_limits_to_the_deployment_and_ignores_them_when_rate_limiting_is_off()
    {
        var settings = new McpAccessSettings { Limits = new() { RequestsPerWindow = 500, MutationsPerWindow = 2 } };

        var limited = McpAccessPolicy.From(settings, new RateLimitOptions());
        var unlimited = McpAccessPolicy.From(settings, new RateLimitOptions { Enabled = false });

        Assert.AreEqual(60, limited.RequestLimit);
        Assert.AreEqual(2, limited.MutationLimit);
        Assert.IsNull(unlimited.RequestLimit);
        Assert.IsNull(unlimited.MutationLimit);
    }

    // ── Admin API ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Api_is_for_site_owners_only_and_audits_a_denied_save()
    {
        var audit = new RecordingAudit();
        using var host = await CreateApiHostAsync(new InMemoryMessageStore(), audit, owner: false);
        var client = host.GetTestClient();

        using var get = await client.GetAsync("/api/v1/admin/mcp/settings");
        Assert.AreEqual(HttpStatusCode.Forbidden, get.StatusCode);

        // Without a token the antiforgery filter refuses before the Owner check: nothing to audit.
        using (var unsigned = await client.PutAsJsonAsync("/api/v1/admin/mcp/settings", new { settings = new { enabled = false } }))
            Assert.AreEqual(HttpStatusCode.BadRequest, unsigned.StatusCode);
        Assert.AreEqual(0, audit.Rows.Count);

        // A non-Owner with a valid token reaches the Owner check, which refuses and audits.
        var token = await GetStateAsync(client, TokenRoute);
        using var put = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", token,
            new JsonObject { ["settings"] = new JsonObject { ["enabled"] = false } });
        Assert.AreEqual(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.IsTrue(audit.Rows.Single() is { Type: MessageAuditType.UpdateMcpSettings, Denied: true });
    }

    [TestMethod]
    public async Task Api_saves_with_antiforgery_and_revision_and_audits_the_changes()
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        using var host = await CreateApiHostAsync(store, audit, owner: true);
        var client = host.GetTestClient();

        var state = await GetStateAsync(client);
        Assert.IsNull(state["saved"]!["revision"]?.GetValue<string>());
        Assert.AreEqual("disabled", state["deployment"]!["mode"]!.GetValue<string>());
        CollectionAssert.AreEqual(Catalog, state["deployment"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()).ToArray());

        var settings = state["saved"]!.DeepClone();
        settings["capabilities"]!["skip"] = false;
        settings["endpoints"]!["visibility"] = "allExcept";
        settings["endpoints"]!["hidden"] = new JsonArray("payrollendpoint");

        // No antiforgery header: refused by [AutoValidateAntiforgeryToken], nothing saved.
        using (var missing = await client.PutAsJsonAsync("/api/v1/admin/mcp/settings", new { revision = (string?)null, settings, confirmWidening = false }))
            Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.IsNull((await store.GetMcpAccessSettings()).Revision);

        using var saved = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = null, ["settings"] = settings, ["confirmWidening"] = false });
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        var stored = await store.GetMcpAccessSettings();
        Assert.IsFalse(stored.Capabilities.Skip);
        CollectionAssert.AreEqual(new[] { "PayrollEndpoint" }, stored.Endpoints.Hidden);

        var row = audit.Rows.Single();
        Assert.AreEqual(MessageAuditType.UpdateMcpSettings, row.Type);
        StringAssert.Contains(row.Data, "Stop skipping messages", StringComparison.Ordinal);
        StringAssert.Contains(row.Data, "Hide PayrollEndpoint from agents", StringComparison.Ordinal);

        // The same body again carries a revision that is now stale.
        using var stale = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = null, ["settings"] = settings.DeepClone(), ["confirmWidening"] = false });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [TestMethod]
    public async Task Api_answers_confirmation_required_with_the_widening_changes()
    {
        var store = new InMemoryMessageStore();
        var seeded = new McpAccessSettings { Revision = Guid.NewGuid().ToString() };
        seeded.Capabilities.Skip = false;
        Assert.IsTrue(await store.TrySetMcpAccessSettings(seeded, null));
        using var host = await CreateApiHostAsync(store, new RecordingAudit(), owner: true);
        var client = host.GetTestClient();
        var state = await GetStateAsync(client);
        var settings = state["saved"]!.DeepClone();
        settings["capabilities"]!["skip"] = true;

        using var response = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = seeded.Revision, ["settings"] = settings, ["confirmWidening"] = false });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.AreEqual("ConfirmationRequired", problem["code"]!.GetValue<string>());
        Assert.IsTrue(problem["changes"]!.AsArray().Any(c => c!["widens"]!.GetValue<bool>()));
    }

    [TestMethod]
    public void Turning_endpoint_setup_on_widens_and_survives_the_api_mapping()
    {
        var before = new McpAccessSettings();
        var after = before.Clone();
        after.Capabilities.SetupEndpoints = true;

        var change = McpAccessRules.Changes(before, after).Single();
        Assert.AreEqual(("Allow setting up endpoints", true), (change.Text, change.Widens));
        Assert.IsFalse(McpAccessRules.Changes(after, before).Single().Widens);

        Assert.IsTrue(McpAccessApiMapper.ToApi(after).Capabilities.SetupEndpoints);
        Assert.IsTrue(McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(after)).Capabilities.SetupEndpoints);
        Assert.IsFalse(McpAccessApiMapper.FromApi(McpAccessApiMapper.ToApi(before)).Capabilities.SetupEndpoints);
    }

    [TestMethod]
    public async Task Api_saving_endpoint_setup_needs_confirmation_and_audits_the_change()
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        using var host = await CreateApiHostAsync(store, audit, owner: true);
        var client = host.GetTestClient();
        var state = await GetStateAsync(client);
        Assert.IsFalse(state["saved"]!["capabilities"]!["setupEndpoints"]!.GetValue<bool>());
        var settings = state["saved"]!.DeepClone();
        settings["capabilities"]!["setupEndpoints"] = true;

        using (var unconfirmed = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = null, ["settings"] = settings.DeepClone(), ["confirmWidening"] = false }))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
            var problem = JsonNode.Parse(await unconfirmed.Content.ReadAsStringAsync())!;
            Assert.AreEqual("ConfirmationRequired", problem["code"]!.GetValue<string>());
            Assert.IsTrue(problem["changes"]!.AsArray().Any(c => c!["text"]!.GetValue<string>() == "Allow setting up endpoints" && c["widens"]!.GetValue<bool>()));
        }

        Assert.IsFalse((await store.GetMcpAccessSettings()).Capabilities.SetupEndpoints);

        using var saved = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = null, ["settings"] = settings, ["confirmWidening"] = true });
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        Assert.IsTrue((await store.GetMcpAccessSettings()).Capabilities.SetupEndpoints);
        var row = audit.Rows.Single(r => r.Type == MessageAuditType.UpdateMcpSettings);
        StringAssert.Contains(row.Data, "Allow setting up endpoints", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Read_configuration_defaults_on_survives_old_json_and_omitted_put_and_widens_when_re_enabled()
    {
        // Default is true, and legacy persisted Newtonsoft JSON without the property deserializes as true.
        Assert.IsTrue(new McpAccessSettings().Capabilities.ReadConfiguration);
        var fromLegacyJson = Newtonsoft.Json.JsonConvert.DeserializeObject<McpAccessSettings>(
            """{"enabled":true,"capabilities":{"payloads":true,"report":true,"classify":true,"resubmit":true,"skip":false}}""")!;
        Assert.IsTrue(fromLegacyJson.Capabilities.ReadConfiguration);

        // Diff classification: turning off narrows, turning back on widens.
        var on = new McpAccessSettings();
        var off = on.Clone();
        off.Capabilities.ReadConfiguration = false;
        var narrow = McpAccessRules.Changes(on, off).Single();
        Assert.AreEqual(("Stop reading configuration", false), (narrow.Text, narrow.Widens));
        var widen = McpAccessRules.Changes(off, on).Single();
        Assert.AreEqual(("Allow reading configuration", true), (widen.Text, widen.Widens));

        // API mapping: null readConfiguration from an older client preserves true.
        var apiWithNull = McpAccessApiMapper.ToApi(on);
        apiWithNull.Capabilities.ReadConfiguration = null;
        Assert.IsTrue(McpAccessApiMapper.FromApi(apiWithNull).Capabilities.ReadConfiguration);

        // Full API round-trip: PUT omitting readConfiguration keeps it true; turning it off narrows; turning back on requires confirmation.
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        using var host = await CreateApiHostAsync(store, audit, owner: true);
        var client = host.GetTestClient();
        var state = await GetStateAsync(client);
        Assert.IsTrue(state["saved"]!["capabilities"]!["readConfiguration"]!.GetValue<bool>());

        // Older client omits readConfiguration on PUT while toggling something else (e.g. report=false).
        var legacyPut = state["saved"]!.DeepClone();
        legacyPut["capabilities"]!.AsObject().Remove("readConfiguration");
        legacyPut["capabilities"]!["report"] = false;
        using (var savedLegacy = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = null, ["settings"] = legacyPut, ["confirmWidening"] = false }))
        {
            Assert.AreEqual(HttpStatusCode.OK, savedLegacy.StatusCode, await savedLegacy.Content.ReadAsStringAsync());
            Assert.IsTrue((await store.GetMcpAccessSettings()).Capabilities.ReadConfiguration);
        }

        // Turning readConfiguration off narrows (no confirmation needed).
        state = await GetStateAsync(client);
        var turnOff = state["saved"]!.DeepClone();
        turnOff["capabilities"]!["readConfiguration"] = false;
        using (var savedOff = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = state["saved"]!["revision"]!.GetValue<string>(), ["settings"] = turnOff, ["confirmWidening"] = false }))
        {
            Assert.AreEqual(HttpStatusCode.OK, savedOff.StatusCode, await savedOff.Content.ReadAsStringAsync());
            Assert.IsFalse((await store.GetMcpAccessSettings()).Capabilities.ReadConfiguration);
        }

        // Turning readConfiguration back on widens (requires confirmation).
        state = await GetStateAsync(client);
        var turnOn = state["saved"]!.DeepClone();
        turnOn["capabilities"]!["readConfiguration"] = true;
        using (var unconfirmed = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = state["saved"]!["revision"]!.GetValue<string>(), ["settings"] = turnOn.DeepClone(), ["confirmWidening"] = false }))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
            var problem = JsonNode.Parse(await unconfirmed.Content.ReadAsStringAsync())!;
            Assert.AreEqual("ConfirmationRequired", problem["code"]!.GetValue<string>());
            Assert.IsTrue(problem["changes"]!.AsArray().Any(c => c!["text"]!.GetValue<string>() == "Allow reading configuration" && c["widens"]!.GetValue<bool>()));
        }

        using (var confirmed = await SendAsync(client, HttpMethod.Put, "/api/v1/admin/mcp/settings", state,
            new JsonObject { ["revision"] = state["saved"]!["revision"]!.GetValue<string>(), ["settings"] = turnOn, ["confirmWidening"] = true }))
        {
            Assert.AreEqual(HttpStatusCode.OK, confirmed.StatusCode, await confirmed.Content.ReadAsStringAsync());
            Assert.IsTrue((await store.GetMcpAccessSettings()).Capabilities.ReadConfiguration);
        }
    }

    [TestMethod]
    public async Task Api_turn_off_saves_and_audits()
    {
        var store = new InMemoryMessageStore();
        var audit = new RecordingAudit();
        using var host = await CreateApiHostAsync(store, audit, owner: true);
        var client = host.GetTestClient();
        var state = await GetStateAsync(client);

        using var response = await SendAsync(client, HttpMethod.Post, "/api/v1/admin/mcp/turn-off", state, null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse((await store.GetMcpAccessSettings()).Enabled);
        StringAssert.Contains(audit.Rows.Single().Data, "\"turnOff\":true", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Activity_keeps_mcp_rows_and_groups_refused_clients()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessageAudit("evt-1", Audit(MessageAuditType.Resubmit, """{"channel":"Mcp","reason":"ERP back","clientId":"c1"}"""), "CrmEndpoint");
        await store.StoreMessageAudit("evt-2", Audit(MessageAuditType.Resubmit, """{"channel":"WebApp","reason":"UI"}"""), "CrmEndpoint");
        await store.StoreMessageAudit("", Audit(MessageAuditType.McpAccessRefused, """{"channel":"Mcp","reason":"client","clientId":"c9"}""", denied: true));
        await store.StoreMessageAudit("", Audit(MessageAuditType.McpAccessRefused, """{"channel":"Mcp","reason":"client","clientId":"c9"}""", denied: true));
        await store.StoreMessageAudit("", Audit(MessageAuditType.UpdateMcpSettings, """{"revision":"12345678-aaaa","turnOff":true,"changes":[]}"""));

        var activity = await new McpActivityService(store, TimeProvider.System).GetAsync(24);

        Assert.AreEqual(1, activity.Actions.Count());
        Assert.AreEqual("ERP back", activity.Actions.Single().Reason);
        Assert.AreEqual(2, activity.Refusals.Count());
        Assert.AreEqual(("c9", 2), (activity.RefusedClients.Single().ClientId, activity.RefusedClients.Single().Calls));
        Assert.AreEqual("Turned MCP access off", activity.Items.Single(i => i.Kind == "settings").Detail);
    }

    [TestMethod]
    public async Task Activity_keeps_endpoint_setup_rows_whatever_the_channel_case()
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessageAudit("", Audit(MessageAuditType.UpdateEndpointMetadata, """{"channel":"mcp","reason":"onboard","clientId":"c1"}"""), "CrmEndpoint");
        await store.StoreMessageAudit("", Audit(MessageAuditType.AlertSubscriptionCreated, """{"channel":"mcp","reason":"wake","clientId":"c1"}"""), "CrmEndpoint");
        await store.StoreMessageAudit("", Audit(MessageAuditType.AlertSubscriptionDeleted, """{"channel":"Mcp","reason":"cleanup","clientId":"c1"}""", denied: true), "CrmEndpoint");
        await store.StoreMessageAudit("", Audit(MessageAuditType.AlertSubscriptionCreated, """{"channel":"ui"}"""), "CrmEndpoint");
        await store.StoreMessageAudit("", Audit(MessageAuditType.UpdateEndpointMetadata, """{"before":null,"after":{}}"""), "CrmEndpoint");

        var activity = await new McpActivityService(store, TimeProvider.System).GetAsync(24);

        CollectionAssert.AreEquivalent(
            new[] { MessageAuditType.UpdateEndpointMetadata, MessageAuditType.AlertSubscriptionCreated },
            activity.Actions.Select(a => a.Type).ToArray());
        Assert.AreEqual("unsubscribe_endpoint_alerts", activity.Refusals.Single().Detail);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Activity_shows_the_reason_of_a_handoff_or_an_edit_only_to_a_PiiReader(bool piiReader)
    {
        var store = new InMemoryMessageStore();
        const string caller = "\"clientId\":\"c1\",\"agentKeyId\":\"k1\",\"ticketId\":\"T-1\"";
        await store.StoreMessageAudit("evt-1", Audit(MessageAuditType.FailHandoff, $$"""{"channel":"Mcp","reason":"the error text",{{caller}}}"""), "CrmEndpoint");
        await store.StoreMessageAudit("evt-2", Audit(MessageAuditType.CompleteHandoff, $$"""{"channel":"Mcp","reason":"the note",{{caller}}}"""), "CrmEndpoint");
        await store.StoreMessageAudit("evt-3", Audit(MessageAuditType.Resubmit, $$"""{"channel":"Mcp","reason":"ERP back",{{caller}}}"""), "CrmEndpoint");
        await store.StoreMessageAudit("evt-4", Audit(MessageAuditType.FailHandoff, """{"channel":"Mcp","reason":"refused text"}""", denied: true), "CrmEndpoint");
        await store.StoreMessageAudit("evt-5", Audit(MessageAuditType.ResubmitWithChanges, $$"""{"channel":"Mcp","reason":"the edit",{{caller}}}"""), "CrmEndpoint");
        using var host = await CreateApiHostAsync(store, new RecordingAudit(), owner: true, piiReader);

        using var response = await host.GetTestClient().GetAsync("/api/v1/admin/mcp/activity?hours=24");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var items = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["items"]!.AsArray().ToDictionary(i => i!["eventId"]!.GetValue<string>(), i => i!);
        Assert.AreEqual(piiReader ? "the error text" : null, items["evt-1"]["reason"]?.GetValue<string>());
        Assert.AreEqual(piiReader ? "the note" : null, items["evt-2"]["reason"]?.GetValue<string>());
        Assert.AreEqual(piiReader ? "the edit" : null, items["evt-5"]["reason"]?.GetValue<string>());
        Assert.AreEqual("ERP back", items["evt-3"]["reason"]?.GetValue<string>(), "A resubmit's reason stays.");
        Assert.AreEqual("role", items["evt-4"]["reason"]?.GetValue<string>(), "A refusal shows its fixed reason.");
        foreach (var id in new[] { "evt-1", "evt-2", "evt-3", "evt-5" })
        {
            Assert.AreEqual("action", items[id]["kind"]!.GetValue<string>());
            Assert.AreEqual("CrmEndpoint", items[id]["endpointId"]!.GetValue<string>());
            Assert.AreEqual("Agent Operator", items[id]["auditor"]!.GetValue<string>());
            Assert.AreEqual("c1", items[id]["clientId"]!.GetValue<string>());
            Assert.AreEqual("k1", items[id]["agentKeyId"]!.GetValue<string>());
            Assert.AreEqual("T-1", items[id]["detail"]!.GetValue<string>());
        }
    }

    private static MessageAuditEntity Audit(MessageAuditType type, string data, bool denied = false) => new()
    {
        AuditorName = "Agent Operator",
        AuditTimestamp = DateTime.UtcNow,
        AuditType = type,
        AccessDenied = denied,
        Data = data,
    };

    private const string TokenRoute = "/test/csrf-token";

    private static (McpAccessSettingsService Service, InMemoryMessageStore Store, McpAccessPolicyProvider Provider) CreateService(Action<McpAccessSettings>? seed = null)
    {
        var store = new InMemoryMessageStore();
        if (seed is not null)
        {
            var settings = new McpAccessSettings { Revision = Guid.NewGuid().ToString() };
            seed(settings);
            Assert.IsTrue(store.TrySetMcpAccessSettings(settings, null).GetAwaiter().GetResult());
        }

        var options = Options.Create(new RateLimitOptions());
        var provider = new McpAccessPolicyProvider(store, options, NullLogger<McpAccessPolicyProvider>.Instance, TimeProvider.System);
        return (new McpAccessSettingsService(store, new TestCatalog(), options, TimeProvider.System, [provider]), store, provider);
    }

    private static async Task<JsonNode> GetStateAsync(HttpClient client, string url = "/api/v1/admin/mcp/settings")
    {
        using var response = await client.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        // The test client keeps no cookies; the antiforgery token is bound to its cookie.
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", cookies.Select(c => c.Split(';')[0])));
        }

        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, JsonNode state, JsonNode? body)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-NimBus-CSRF", state["csrfToken"]!.GetValue<string>());
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return client.SendAsync(request);
    }

    private static async Task<IHost> CreateApiHostAsync(InMemoryMessageStore store, RecordingAudit audit, bool owner, bool piiReader = false)
    {
        var builder = new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services =>
        {
            services.AddLogging();
            services.AddRouting();
            services.AddAuthorization();
            services.AddAuthentication(TestScheme.Name).AddScheme<AuthenticationSchemeOptions, TestScheme>(TestScheme.Name, null);
            services.AddAntiforgery(options => options.HeaderName = "X-NimBus-CSRF");
            services.AddHttpContextAccessor();
            services.AddSingleton<IEndpointMetadataStore>(store);
            services.AddSingleton<IMessageTrackingStore>(store);
            services.AddSingleton<IPlatform>(new TestCatalog());
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IAuditLogService>(audit);
            services.AddSingleton<IEndpointAuthorizationService>(new OwnerAuthorization(owner, piiReader));
            services.AddSingleton(new McpOperatorRuntime(McpAuthenticationMode.Disabled, new McpOperatorOptions()));
            services.AddScoped<McpAccessSettingsService>();
            services.AddScoped<McpActivityService>();
            services.AddTransient<NimBus.WebApp.ManagementApi.IMcpAccessApiController, McpAccessImplementation>();
            // As in production (Startup.Security): view features provide the antiforgery filters.
            services.AddControllersWithViews()
                .AddApplicationPart(typeof(McpAccessImplementation).Assembly)
                .AddJsonOptions(opts =>
                {
                    opts.JsonSerializerOptions.Converters.Add(new EnumMemberJsonConverterFactory());
                    opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                });
        }).Configure(app =>
        {
            app.Use(async (context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "owner")], "test"));
                await next(context);
            });
            app.UseRouting();
            app.UseAuthorization();
            app.UseEndpoints(e =>
            {
                e.MapControllers();
                // Test-only: lets a non-Owner obtain a token the Owner-only GET would not issue.
                e.MapGet(TokenRoute, (HttpContext http, IAntiforgery antiforgery) =>
                    Results.Json(new { csrfToken = antiforgery.GetAndStoreTokens(http).RequestToken }));
            });
        }));
        return await builder.StartAsync();
    }

    // Lets ForbidResult answer 403, as the WebApp's own schemes do.
    private sealed class TestScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
    }

    private sealed class TestCatalog : Platform
    {
        public TestCatalog()
        {
            AddEndpoint(new CrmEndpoint());
            AddEndpoint(new ErpEndpoint());
            AddEndpoint(new PayrollEndpoint());
        }
    }

    private sealed class CrmEndpoint : CoreEndpoint { }

    private sealed class ErpEndpoint : CoreEndpoint { }

    private sealed class PayrollEndpoint : CoreEndpoint { }

    private sealed class OwnerAuthorization(bool owner, bool piiReader) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(owner);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(piiReader);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess());
        public string? GetCurrentUserName() => "owner@example.com";
    }

    private sealed record Row(MessageAuditType Type, bool Denied, string? Data);

    private sealed class RecordingAudit : IAuditLogService
    {
        private readonly List<Row> _rows = [];

        public IReadOnlyList<Row> Rows => _rows;

        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
        {
            _rows.Add(new Row(type, accessDenied, data));
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyStore : InMemoryMessageStore
    {
        public bool Fail { get; set; }

        public override Task<McpAccessSettings> GetMcpAccessSettings()
            => Fail ? throw new InvalidOperationException("Storage is unreachable.") : base.GetMcpAccessSettings();
    }

    private sealed class MutableTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
