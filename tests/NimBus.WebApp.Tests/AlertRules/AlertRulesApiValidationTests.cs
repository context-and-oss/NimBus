#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Alerts;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services.AlertRules;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Tests.AlertRules;

/// <summary>
/// The refusal, validation and store-conflict branches of <see cref="AlertRulesImplementation"/>
/// (review follow-up T10). Pins today's behavior; shares the fakes of the main test file.
/// </summary>
public sealed partial class AlertRulesApiTests
{
    private const string UnknownEndpoint = "NoSuchEndpoint";

    // ── Refusals ───────────────────────────────────────────────────────────

    [TestMethod]
    public async Task Put_on_an_unknown_endpoint_is_not_found()
        => AssertNotFound((await Sut().PutEndpointAlertRuleAsync(Request(), UnknownEndpoint, "rule")).Result, "Endpoint not found");

    [TestMethod]
    public async Task Delete_on_an_unknown_endpoint_is_not_found()
        => AssertNotFound(await Sut().DeleteEndpointAlertRuleAsync(UnknownEndpoint, "rule"), "Endpoint not found");

    [TestMethod]
    public async Task Get_rules_on_an_unknown_endpoint_is_not_found()
        => AssertNotFound((await Sut().GetEndpointAlertRulesAsync(UnknownEndpoint)).Result, "Endpoint not found");

    [TestMethod]
    public async Task Preview_on_an_unknown_endpoint_is_not_found()
        => AssertNotFound((await Sut().PostEndpointAlertRulePreviewAsync(
            new Api.AlertRulePreviewRequest { Condition = new Api.AlertRuleCondition { Threshold = 1 }, ResolveAfterMinutes = 5 }, UnknownEndpoint)).Result,
            "Endpoint not found");

    [TestMethod]
    public async Task A_non_owner_cannot_edit_a_rule_and_the_attempt_is_audited()
    {
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(), Endpoint));
        _audit.Logged.Clear();

        var result = await Sut(owner: false).PutEndpointAlertRuleAsync(Request(threshold: 9), Endpoint, created.Rule.Id);

        Assert.IsInstanceOfType<ForbidResult>(result.Result);
        var entry = _audit.Logged.Single();
        Assert.AreEqual(MessageAuditType.AlertRuleUpdated, entry.Type);
        Assert.IsTrue(entry.AccessDenied);
        Assert.AreEqual(3, (await _store.GetAlertRule(Endpoint, created.Rule.Id))!.Condition.Threshold);
    }

    [TestMethod]
    public async Task A_non_owner_cannot_delete_a_rule_and_the_attempt_is_audited()
    {
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(), Endpoint));
        _audit.Logged.Clear();

        var result = await Sut(owner: false).DeleteEndpointAlertRuleAsync(Endpoint, created.Rule.Id);

        Assert.IsInstanceOfType<ForbidResult>(result);
        var entry = _audit.Logged.Single();
        Assert.AreEqual(MessageAuditType.AlertRuleDeleted, entry.Type);
        Assert.IsTrue(entry.AccessDenied);
        Assert.IsNotNull(await _store.GetAlertRule(Endpoint, created.Rule.Id));
    }

    [TestMethod]
    public async Task Deleting_an_unknown_rule_id_is_not_found()
        => AssertNotFound(await Sut().DeleteEndpointAlertRuleAsync(Endpoint, "no-such-rule"), "Alert rule not found on this endpoint");

    // ── Request validation ─────────────────────────────────────────────────

    [TestMethod]
    public async Task A_missing_rule_is_invalid()
        => CollectionAssert.Contains(Invalid(await Sut().PostEndpointAlertRuleAsync(null!, Endpoint)), "A rule is required.");

    [TestMethod]
    [DataRow(null, DisplayName = "no name")]
    [DataRow("", DisplayName = "empty name")]
    [DataRow("   ", DisplayName = "whitespace name")]
    [DataRow(101, DisplayName = "101 characters")]
    public async Task The_name_must_be_1_to_100_characters(object? name)
    {
        var request = Request();
        request.Name = name is int length ? new string('n', length) : (string?)name;

        CollectionAssert.Contains(Invalid(await Sut().PostEndpointAlertRuleAsync(request, Endpoint)), "name must be 1 to 100 characters.");
    }

    [TestMethod]
    public async Task A_name_of_100_characters_after_trimming_is_accepted()
    {
        var request = Request();
        request.Name = "  " + new string('n', 100) + "  ";

        Ok(await Sut().PostEndpointAlertRuleAsync(request, Endpoint));
    }

    [TestMethod]
    public async Task A_rule_without_a_condition_is_invalid()
    {
        var request = Request();
        request.Condition = null!;

        CollectionAssert.Contains(Invalid(await Sut().PostEndpointAlertRuleAsync(request, Endpoint)), "condition is required.");
    }

    [TestMethod]
    public async Task A_preview_without_a_condition_is_invalid()
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRulePreviewAsync(new Api.AlertRulePreviewRequest { ResolveAfterMinutes = 5 }, Endpoint)),
            "condition is required.");

    [TestMethod]
    [DataRow(-1)]
    [DataRow(61)]
    public async Task FireAfterMinutes_must_be_0_to_60(int minutes)
    {
        var request = Request();
        request.FireAfterMinutes = minutes;

        CollectionAssert.Contains(Invalid(await Sut().PostEndpointAlertRuleAsync(request, Endpoint)), "fireAfterMinutes must be 0 to 60.");
        CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRulePreviewAsync(
                new Api.AlertRulePreviewRequest { Condition = new Api.AlertRuleCondition { Threshold = 1 }, FireAfterMinutes = minutes, ResolveAfterMinutes = 5 }, Endpoint)),
            "fireAfterMinutes must be 0 to 60.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(60)]
    public async Task FireAfterMinutes_of_0_to_60_is_accepted(int minutes)
    {
        var request = Request();
        request.FireAfterMinutes = minutes;

        Assert.AreEqual(minutes, Ok(await Sut().PostEndpointAlertRuleAsync(request, Endpoint)).Rule.FireAfterMinutes);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(61)]
    public async Task ResolveAfterMinutes_must_be_1_to_60(int minutes)
    {
        var request = Request();
        request.ResolveAfterMinutes = minutes;

        CollectionAssert.Contains(Invalid(await Sut().PostEndpointAlertRuleAsync(request, Endpoint)), "resolveAfterMinutes must be 1 to 60.");
    }

    [TestMethod]
    [DataRow(-1, DisplayName = "null targets")]
    [DataRow(0, DisplayName = "no targets")]
    [DataRow(11, DisplayName = "11 targets")]
    public async Task A_rule_needs_1_to_10_targets(int count)
    {
        var request = Request();
        request.Targets = count < 0 ? null! : Enumerable.Range(0, count).Select(i => Webhook($"https://hooks.example.com/{i}")).ToList();

        CollectionAssert.Contains(Invalid(await Sut().PostEndpointAlertRuleAsync(request, Endpoint)), "targets must have 1 to 10 entries.");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("not-an-address")]
    public async Task A_mail_target_needs_a_mail_address(string? address)
    {
        var errors = Invalid(await Sut(mail: true).PostEndpointAlertRuleAsync(Request(3, true, null, Mail(address!)), Endpoint));

        CollectionAssert.Contains(errors, "A mail target needs a mail address.");
    }

    [TestMethod]
    public async Task A_webhook_target_is_refused_while_webhooks_are_unconfigured()
    {
        var errors = Invalid(await SutWithoutWebhooks().PostEndpointAlertRuleAsync(Request(), Endpoint));

        CollectionAssert.Contains(errors, "Alert webhooks are not configured on this WebApp (NimBus:Alerts:Webhook:SigningKey).");
    }

    [TestMethod]
    [DataRow("http://hooks.example.com/a", DisplayName = "not https")]
    [DataRow("/relative/path", DisplayName = "not absolute")]
    [DataRow("https://user:secret@hooks.example.com/a", DisplayName = "user information")]
    [DataRow(null, DisplayName = "no URL")]
    [DataRow("too-long", DisplayName = "longer than 2000 characters")]
    public async Task A_webhook_target_needs_an_absolute_https_url_without_user_information(string? url)
    {
        if (url == "too-long")
            url = "https://hooks.example.com/" + new string('a', EndpointAlertWebhook.MaxUrlLength);

        var errors = Invalid(await Sut().PostEndpointAlertRuleAsync(Request(3, true, null, Webhook(url!)), Endpoint));

        CollectionAssert.Contains(errors, "A webhook target needs an absolute https URL without user information, at most 2000 characters.");
    }

    [TestMethod]
    [DataRow("sms")]
    [DataRow(null)]
    public async Task A_target_type_must_be_mail_or_webhook(string? type)
    {
        var target = new Api.AlertRuleTargetModel { Type = type, Url = "https://hooks.example.com/a" };

        CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(Request(3, true, null, target), Endpoint)),
            "A target's type must be mail or webhook.");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(101)]
    public async Task A_failure_occurrences_threshold_must_be_1_to_100(int threshold)
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(KindRequest(new Api.AlertRuleCondition { Kind = "failure_occurrences", Threshold = threshold, WindowMinutes = 15 }), Endpoint)),
            "condition.threshold must be 1 to 100.");

    [TestMethod]
    public async Task ErrorTextContains_must_be_at_most_200_characters()
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(Request(3, true, new string('e', 201)), Endpoint)),
            "condition.errorTextContains must be at most 200 characters.");

    [TestMethod]
    [DataRow("too-many", DisplayName = "21 names")]
    [DataRow("blank", DisplayName = "a blank name")]
    [DataRow("too-long", DisplayName = "a 201-character name")]
    public async Task EventTypes_must_be_at_most_20_names_of_1_to_200_characters(string shape)
    {
        List<string> eventTypes = shape switch
        {
            "too-many" => Enumerable.Range(0, 21).Select(i => $"Event{i}").ToList(),
            "blank" => ["OrderPlaced", " "],
            _ => [new string('t', 201)],
        };

        CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(KindRequest(new Api.AlertRuleCondition { Threshold = 1, EventTypes = eventTypes }), Endpoint)),
            "condition.eventTypes must be at most 20 names of 1 to 200 characters.");
    }

    [TestMethod]
    public async Task Backlog_statuses_must_be_known()
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(KindRequest(new Api.AlertRuleCondition { Threshold = 1, Statuses = ["Failed", "Completed"] }), Endpoint)),
            "condition.statuses must be Failed, DeadLettered or Unsupported.");

    [TestMethod]
    [DataRow(0)]
    [DataRow(1441)]
    public async Task Blocked_session_minutes_must_be_1_to_1440(int minutes)
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(KindRequest(new Api.AlertRuleCondition { Kind = "blocked_session", Minutes = minutes }), Endpoint)),
            "condition.minutes must be 1 to 1440.");

    [TestMethod]
    public async Task Blocked_session_deferred_threshold_must_be_at_least_1()
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(KindRequest(new Api.AlertRuleCondition { Kind = "blocked_session", DeferredThreshold = 0 }), Endpoint)),
            "condition.deferredThreshold must be 1 to 1000.");

    [TestMethod]
    public async Task Silence_minutes_below_the_minimum_are_invalid()
        => CollectionAssert.Contains(
            Invalid(await Sut().PostEndpointAlertRuleAsync(KindRequest(new Api.AlertRuleCondition { Kind = "silence", Minutes = AlertRulesImplementation.MinSilenceMinutes - 1 }), Endpoint)),
            "condition.minutes must be 5 to 1440.");

    // ── Store conflicts ────────────────────────────────────────────────────

    [TestMethod]
    public async Task Create_answers_409_when_the_store_refuses_the_save()
    {
        var store = new ConflictingStore(_store) { FailSaves = int.MaxValue };

        var result = await Sut(store: store).PostEndpointAlertRuleAsync(Request(), Endpoint);

        CollectionAssert.Contains(Problem(result.Result, 409, "Conflict"), "A rule with this id already exists. Try again.");
        Assert.AreEqual(1, _audit.Logged.Count, "Required audit row is written before the store attempt.");
        Assert.AreEqual(MessageAuditType.AlertRuleCreated, _audit.Logged.Single().Type);
    }

    [TestMethod]
    public async Task Update_answers_409_after_three_failed_version_checks_and_audits_once()
    {
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(), Endpoint));
        _audit.Logged.Clear();
        var store = new ConflictingStore(_store) { FailSaves = int.MaxValue };

        var result = await Sut(store: store).PutEndpointAlertRuleAsync(Request(threshold: 9), Endpoint, created.Rule.Id);

        CollectionAssert.Contains(Problem(result.Result, 409, "Conflict"), "The rule kept changing while it was being saved. Try again.");
        Assert.AreEqual(3, store.SaveAttempts);
        Assert.AreEqual(3, store.Reads, "Each attempt reads the rule again.");
        Assert.AreEqual(1, _audit.Logged.Count, "Required audit row is written once before the first store attempt.");
        Assert.AreEqual(MessageAuditType.AlertRuleUpdated, _audit.Logged.Single().Type);
        Assert.AreEqual(3, (await _store.GetAlertRule(Endpoint, created.Rule.Id))!.Condition.Threshold);
    }

    [TestMethod]
    public async Task Update_succeeds_when_the_second_attempt_saves()
    {
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(), Endpoint));
        _audit.Logged.Clear();
        var store = new ConflictingStore(_store) { FailSaves = 1 };

        var saved = Ok(await Sut(store: store).PutEndpointAlertRuleAsync(Request(threshold: 9), Endpoint, created.Rule.Id));

        Assert.AreEqual(9, saved.Rule.Condition.Threshold);
        Assert.AreEqual(2, store.SaveAttempts);
        Assert.AreEqual(MessageAuditType.AlertRuleUpdated, _audit.Logged.Single().Type);
    }

    [TestMethod]
    public async Task Delete_answers_409_after_three_failed_deletes_and_audits_once()
    {
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(), Endpoint));
        _audit.Logged.Clear();
        var store = new ConflictingStore(_store) { FailDeletes = int.MaxValue };

        var result = await Sut(store: store).DeleteEndpointAlertRuleAsync(Endpoint, created.Rule.Id);

        CollectionAssert.Contains(Problem(result, 409, "Conflict"), "The rule kept changing while it was being deleted. Try again.");
        Assert.AreEqual(3, store.DeleteAttempts);
        Assert.AreEqual(1, _audit.Logged.Count, "Required audit row is written once before the first delete attempt.");
        Assert.AreEqual(MessageAuditType.AlertRuleDeleted, _audit.Logged.Single().Type);
        Assert.IsNotNull(await _store.GetAlertRule(Endpoint, created.Rule.Id));
    }

    // ── No store and best-effort delivery ──────────────────────────────────

    [TestMethod]
    public async Task The_firing_list_is_empty_without_a_rule_store()
    {
        var sut = new AlertRulesImplementation(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new FixedAuthorization(true, true, null),
            _audit,
            new FakePlatform(Endpoint),
            new AlertRuleDelivery(null, null, null, null),
            new ConfigurationBuilder().Build(),
            _time,
            store: null);

        var result = await sut.GetAlertRulesFiringAsync();

        Assert.IsInstanceOfType<OkObjectResult>(result.Result);
        Assert.AreEqual(0, Ok(result).Count());
    }

    [TestMethod]
    public async Task Deleting_a_firing_rule_answers_204_when_its_notice_cannot_be_delivered()
    {
        var created = Ok(await Sut().PostEndpointAlertRuleAsync(Request(), Endpoint));
        await MakeFiring(created.Rule.Id);
        var failing = new FailingWebhooks();

        var result = await SutWithWebhooks(failing).DeleteEndpointAlertRuleAsync(Endpoint, created.Rule.Id);

        Assert.IsInstanceOfType<NoContentResult>(result);
        Assert.AreEqual(1, failing.Attempts, "Delivery was attempted.");
        Assert.IsNull(await _store.GetAlertRule(Endpoint, created.Rule.Id));
        Assert.AreEqual(MessageAuditType.AlertRuleDeleted, _audit.Logged.Last().Type);
    }

    // ── Helpers ────────────────────────────────────────────────────────────

    private AlertRulesImplementation SutWithoutWebhooks() => SutWithWebhooks(null);

    private AlertRulesImplementation SutWithWebhooks(IAlertRuleWebhookSender? webhooks)
        => new(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new FixedAuthorization(true, true, null),
            _audit,
            new FakePlatform(Endpoint, OtherEndpoint),
            new AlertRuleDelivery(null, null, webhooks, "https://nimbus.example.com"),
            new ConfigurationBuilder().Build(),
            _time,
            _store,
            new NoSignals(),
            _store,
            (IAlertRuleClassifications?)null);

    private static void AssertNotFound(IActionResult? result, string message)
    {
        var notFound = result as NotFoundObjectResult;
        Assert.IsNotNull(notFound, $"Expected 404, got {result?.GetType().Name}");
        Assert.AreEqual(message, notFound.Value);
    }

    private static List<string> Invalid<T>(ActionResult<T> result) => Problem(result.Result, 400, "Invalid");

    private static List<string> Problem(IActionResult? result, int status, string code)
    {
        var problem = result as ObjectResult;
        Assert.IsNotNull(problem, $"Expected {status}, got {result?.GetType().Name}");
        Assert.AreEqual(status, problem.StatusCode);
        var details = (Api.ProblemDetails)problem.Value!;
        Assert.AreEqual(code, details.Code);
        return details.Errors.ToList();
    }

    private sealed class FailingWebhooks : IAlertRuleWebhookSender
    {
        public int Attempts { get; private set; }

        public bool CanSendTo(string? url) => EndpointAlertWebhook.IsValidUrl(url);

        public Task SendRuleNoticeAsync(AlertRuleNotice notice, AlertRuleTarget target, CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw new InvalidOperationException("The webhook receiver is down.");
        }
    }

    /// <summary>Delegates to the in-memory store, refusing the first saves or deletes as a version conflict.</summary>
    private sealed class ConflictingStore(IAlertRuleStore inner) : IAlertRuleStore
    {
        public int FailSaves { get; init; }

        public int FailDeletes { get; init; }

        public int SaveAttempts { get; private set; }

        public int DeleteAttempts { get; private set; }

        public int Reads { get; private set; }

        public Task<IReadOnlyList<AlertRule>> ListAlertRulesByEndpoint(string endpointId) => inner.ListAlertRulesByEndpoint(endpointId);

        public Task<IReadOnlyList<AlertRule>> ListAlertRulesToEvaluate(int limit) => inner.ListAlertRulesToEvaluate(limit);

        public Task<IReadOnlyList<string>> ListEndpointsWithFiringAlertRules() => inner.ListEndpointsWithFiringAlertRules();

        public Task<AlertRule?> GetAlertRule(string endpointId, string ruleId)
        {
            Reads++;
            return inner.GetAlertRule(endpointId, ruleId);
        }

        public Task<AlertRule?> TrySaveAlertRuleDefinition(AlertRule rule, long? expectedVersion)
            => ++SaveAttempts <= FailSaves ? Task.FromResult<AlertRule?>(null) : inner.TrySaveAlertRuleDefinition(rule, expectedVersion);

        public Task<long?> TrySaveAlertRuleState(string endpointId, string ruleId, long expectedVersion, AlertRuleState state)
            => inner.TrySaveAlertRuleState(endpointId, ruleId, expectedVersion, state);

        public Task<bool> DeleteAlertRule(string endpointId, string ruleId, long expectedVersion)
            => ++DeleteAttempts <= FailDeletes ? Task.FromResult(false) : inner.DeleteAlertRule(endpointId, ruleId, expectedVersion);

        public Task<bool> TryClaimAlertRuleEvaluatorTick(DateTime dueBefore, DateTime nowUtc, string instanceId)
            => inner.TryClaimAlertRuleEvaluatorTick(dueBefore, nowUtc, instanceId);

        public Task<bool> CompleteAlertRuleEvaluatorTick(DateTime claimedAtUtc, DateTime completedAtUtc)
            => inner.CompleteAlertRuleEvaluatorTick(claimedAtUtc, completedAtUtc);

        public Task<AlertRuleEvaluatorStatus> GetAlertRuleEvaluatorStatus() => inner.GetAlertRuleEvaluatorStatus();
    }
}
