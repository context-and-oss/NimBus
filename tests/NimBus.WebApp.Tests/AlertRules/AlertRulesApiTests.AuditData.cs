#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests.AlertRules;

/// <summary>
/// Alert-rule audit rows are readable by endpoint Readers through the scoped audit search, so they
/// record each target's id, type and webhook scheme+host only — never the mail address, URL path
/// or query, or signing secret — and are written before the store write.
/// </summary>
public sealed partial class AlertRulesApiTests
{
    private const string AuditMail = "team@example.com";
    private const string AuditUrl = "https://hooks.example.com/secret-path?token=xyz";
    private const string AuditUrl2 = "https://hooks.example.com:8443/other-secret";

    [TestMethod]
    public async Task Alert_rule_audit_rows_record_target_ids_types_and_url_host_only_without_address_path_or_secret()
    {
        var created = Ok(await Sut(mail: true).PostEndpointAlertRuleAsync(
            Request(3, true, null, Mail(AuditMail), Webhook(AuditUrl)), Endpoint));
        Ok(await Sut(mail: true).PutEndpointAlertRuleAsync(
            Request(3, true, null, Webhook(AuditUrl, "t2"), Webhook(AuditUrl2)), Endpoint, created.Rule.Id));
        Assert.IsInstanceOfType<NoContentResult>(await Sut(mail: true).DeleteEndpointAlertRuleAsync(Endpoint, created.Rule.Id));

        var createdRow = _audit.Logged.Single(l => l.Type == MessageAuditType.AlertRuleCreated);
        var updatedRow = _audit.Logged.Single(l => l.Type == MessageAuditType.AlertRuleUpdated);
        var deletedRow = _audit.Logged.Single(l => l.Type == MessageAuditType.AlertRuleDeleted && !l.AccessDenied);

        foreach (var row in new[] { createdRow, updatedRow, deletedRow })
        {
            foreach (var secret in new[] { AuditMail, AuditUrl, AuditUrl2, "secret-path", "other-secret", "token=xyz", "nbwh_" })
                Assert.IsFalse(row.Data!.Contains(secret, StringComparison.OrdinalIgnoreCase), $"{row.Type} audit holds '{secret}'.");
        }

        var createdView = JObject.Parse(createdRow.Data!);
        Assert.AreEqual("ui", (string?)createdView["channel"]);
        AssertRuleView(createdView, created.Rule.Id, ("t1", "Mail", null), ("t2", "Webhook", "https://hooks.example.com"));

        var updated = JObject.Parse(updatedRow.Data!);
        Assert.AreEqual("ui", (string?)updated["channel"]);
        AssertRuleView((JObject)updated["before"]!, created.Rule.Id, ("t1", "Mail", null), ("t2", "Webhook", "https://hooks.example.com"));
        AssertRuleView((JObject)updated["after"]!, created.Rule.Id, ("t2", "Webhook", "https://hooks.example.com"), ("t3", "Webhook", "https://hooks.example.com:8443"));

        var deletedView = JObject.Parse(deletedRow.Data!);
        Assert.AreEqual("ui", (string?)deletedView["channel"]);
        AssertRuleView(deletedView, created.Rule.Id, ("t2", "Webhook", "https://hooks.example.com"), ("t3", "Webhook", "https://hooks.example.com:8443"));
    }

    [TestMethod]
    public async Task Alert_rule_rest_writes_fail_with_503_and_store_nothing_when_required_audit_fails()
    {
        var failingAudit = new FailingRequiredAudit();
        var sutCreate = SutWithAudit(failingAudit);
        var createResult = await sutCreate.PostEndpointAlertRuleAsync(Request(), Endpoint);
        var createErrors = Errors(createResult, StatusCodes.Status503ServiceUnavailable);
        StringAssert.Contains(createErrors.Single(), "could not be audited", StringComparison.Ordinal);
        Assert.AreEqual(0, (await _store.ListAlertRulesByEndpoint(Endpoint)).Count);

        // Seed a rule with working audit, then verify PUT and DELETE fail with 503 and leave it unchanged.
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(3), Endpoint));

        var putResult = await SutWithAudit(failingAudit).PutEndpointAlertRuleAsync(Request(9), Endpoint, created.Rule.Id);
        var putErrors = Errors(putResult, StatusCodes.Status503ServiceUnavailable);
        StringAssert.Contains(putErrors.Single(), "could not be audited", StringComparison.Ordinal);
        Assert.AreEqual(3, (await _store.GetAlertRule(Endpoint, created.Rule.Id))!.Condition.Threshold);

        var deleteResult = await SutWithAudit(failingAudit).DeleteEndpointAlertRuleAsync(Endpoint, created.Rule.Id);
        var deleteProblem = deleteResult as ObjectResult;
        Assert.IsNotNull(deleteProblem);
        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, deleteProblem.StatusCode);
        Assert.IsNotNull(await _store.GetAlertRule(Endpoint, created.Rule.Id));
    }

    [TestMethod]
    public async Task Alert_rule_rest_writes_audit_before_the_store_write_and_retries_only_audit_once_on_evaluator_race()
    {
        var sequence = new List<string>();
        var orderedAudit = new SequenceAudit(sequence);
        var racingStore = new RacingAlertRuleStore(_store, sequence, failOnceOnSave: true);

        var created = Ok(await SutWithAudit(orderedAudit, store: racingStore).PostEndpointAlertRuleAsync(Request(3), Endpoint));
        CollectionAssert.AreEqual(new[] { "audit:AlertRuleCreated", "store:save" }, sequence);

        sequence.Clear();
        racingStore.FailNextSave = true;
        Ok(await SutWithAudit(orderedAudit, store: racingStore).PutEndpointAlertRuleAsync(Request(7), Endpoint, created.Rule.Id));
        // One audit row before the first store attempt, then the retry after an evaluator state write does not duplicate it.
        CollectionAssert.AreEqual(new[] { "audit:AlertRuleUpdated", "store:save-conflict", "store:save" }, sequence);

        sequence.Clear();
        racingStore.FailNextDelete = true;
        Assert.IsInstanceOfType<NoContentResult>(await SutWithAudit(orderedAudit, store: racingStore).DeleteEndpointAlertRuleAsync(Endpoint, created.Rule.Id));
        CollectionAssert.AreEqual(new[] { "audit:AlertRuleDeleted", "store:delete-conflict", "store:delete" }, sequence);
    }

    private Controllers.ApiContract.AlertRulesImplementation SutWithAudit(IAuditLogService audit, IAlertRuleStore? store = null)
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [NimBus.Alerts.AlertWebhookOptions.SectionName + ":SigningKey"] = SigningKey })
            .Build();
        var delivery = new Services.AlertRules.AlertRuleDelivery(null, null, _webhooks, "https://nimbus.example.com");
        return new Controllers.ApiContract.AlertRulesImplementation(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new FixedAuthorization(owner: true, reader: true, canRead: null),
            audit,
            new FakePlatform(Endpoint, OtherEndpoint),
            delivery,
            configuration,
            _time,
            store ?? _store,
            new NoSignals(),
            _store,
            classifications: null);
    }

    private static void AssertRuleView(JObject view, string ruleId, params (string Id, string Type, string? UrlHost)[] expectedTargets)
    {
        Assert.AreEqual(ruleId, (string?)view["ruleId"]);
        Assert.AreEqual("ERP backlog", (string?)view["name"]);
        Assert.IsTrue(view.ContainsKey("enabled"));
        Assert.IsTrue(view.ContainsKey("condition"));
        Assert.AreEqual(5, (int?)view["resolveAfterMinutes"]);
        var targets = ((JArray)view["targets"]!).Cast<JObject>().ToList();
        Assert.AreEqual(expectedTargets.Length, targets.Count);
        for (var i = 0; i < expectedTargets.Length; i++)
        {
            CollectionAssert.AreEquivalent(new[] { "id", "type", "urlHost" }, targets[i].Properties().Select(p => p.Name).ToArray());
            Assert.AreEqual(expectedTargets[i].Id, (string?)targets[i]["id"]);
            Assert.AreEqual(expectedTargets[i].Type, (string?)targets[i]["type"]);
            Assert.AreEqual(expectedTargets[i].UrlHost, (string?)targets[i]["urlHost"]);
        }
    }

    private sealed class FailingRequiredAudit : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, CancellationToken cancellationToken = default)
            => throw new AuditUnavailableException("audit store offline", new InvalidOperationException("audit store offline"));
    }

    private sealed class SequenceAudit(List<string> sequence) : IAuditLogService
    {
        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, CancellationToken cancellationToken = default)
        {
            sequence.Add($"audit:{type}");
            return Task.CompletedTask;
        }
    }

    private sealed class RacingAlertRuleStore(IAlertRuleStore inner, List<string> sequence, bool failOnceOnSave = false) : IAlertRuleStore
    {
        public bool FailNextSave { get; set; }
        public bool FailNextDelete { get; set; }

        public Task<AlertRule?> GetAlertRule(string endpointId, string ruleId) => inner.GetAlertRule(endpointId, ruleId);
        public Task<IReadOnlyList<AlertRule>> ListAlertRulesByEndpoint(string endpointId) => inner.ListAlertRulesByEndpoint(endpointId);
        public Task<IReadOnlyList<AlertRule>> ListAlertRulesToEvaluate(int limit) => inner.ListAlertRulesToEvaluate(limit);
        public Task<IReadOnlyList<string>> ListEndpointsWithFiringAlertRules() => inner.ListEndpointsWithFiringAlertRules();
        public Task<long?> TrySaveAlertRuleState(string endpointId, string ruleId, long expectedVersion, AlertRuleState state) => inner.TrySaveAlertRuleState(endpointId, ruleId, expectedVersion, state);
        public Task<AlertRuleEvaluatorStatus> GetAlertRuleEvaluatorStatus() => inner.GetAlertRuleEvaluatorStatus();
        public Task<bool> TryClaimAlertRuleEvaluatorTick(DateTime dueBefore, DateTime nowUtc, string instanceId) => inner.TryClaimAlertRuleEvaluatorTick(dueBefore, nowUtc, instanceId);
        public Task<bool> CompleteAlertRuleEvaluatorTick(DateTime claimedAtUtc, DateTime completedAtUtc) => inner.CompleteAlertRuleEvaluatorTick(claimedAtUtc, completedAtUtc);

        public async Task<AlertRule?> TrySaveAlertRuleDefinition(AlertRule rule, long? expectedVersion)
        {
            if (FailNextSave && expectedVersion is not null)
            {
                FailNextSave = false;
                sequence.Add("store:save-conflict");
                // Simulate an evaluator state write bumping the store version without changing the definition.
                var current = (await inner.GetAlertRule(rule.EndpointId, rule.RuleId))!;
                var state = current.State.Clone();
                state.LastValue = 42;
                await inner.TrySaveAlertRuleState(rule.EndpointId, rule.RuleId, current.Version, state);
                return null;
            }

            _ = failOnceOnSave;
            sequence.Add("store:save");
            return await inner.TrySaveAlertRuleDefinition(rule, expectedVersion);
        }

        public async Task<bool> DeleteAlertRule(string endpointId, string ruleId, long expectedVersion)
        {
            if (FailNextDelete)
            {
                FailNextDelete = false;
                sequence.Add("store:delete-conflict");
                var current = (await inner.GetAlertRule(endpointId, ruleId))!;
                var state = current.State.Clone();
                state.LastValue = 42;
                await inner.TrySaveAlertRuleState(endpointId, ruleId, current.Version, state);
                return false;
            }

            sequence.Add("store:delete");
            return await inner.DeleteAlertRule(endpointId, ruleId, expectedVersion);
        }
    }
}
