#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.Alerts;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.Core.Messages;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AlertRules;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Tests.AlertRules;

/// <summary>
/// PiiReader gating for error text matching on alert-rule preview, create and update, existing-rule
/// maintenance, evaluator reads, and outbound notification omission.
/// </summary>
[TestClass]
public sealed class AlertRuleErrorTextPiiReaderTests
{
    private const string Endpoint = "ErpEndpoint";
    private const string SigningKey = "0123456789abcdef0123456789abcdef";
    private const string Term = "Jane Roe";

    // ── Preview ───────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(AccessRole.Reader, AlertRuleConditionKinds.FailureBacklog)]
    [DataRow(AccessRole.Contributor, AlertRuleConditionKinds.FailureBacklog)]
    [DataRow(AccessRole.Owner, AlertRuleConditionKinds.FailureBacklog)]
    [DataRow(AccessRole.Reader, AlertRuleConditionKinds.FailureOccurrences)]
    [DataRow(AccessRole.Owner, AlertRuleConditionKinds.FailureOccurrences)]
    public async Task Preview_with_error_text_requires_pii_reader_and_makes_no_matching_read(AccessRole role, string kind)
    {
        var h = new Harness(pii: false, role: role);
        var request = PreviewRequest(kind, $"  {Term}\t ");

        var result = await h.Api.PostEndpointAlertRulePreviewAsync(request, Endpoint);

        AssertRefused(result.Result);
        Assert.AreEqual(0, h.Store.MatchingReads, "Preview must not query the store before PiiReader is verified.");
        AssertHashedAudit(h.Audit.Logged.Single(), MessageAuditType.SearchEvents, Term);
    }

    [TestMethod]
    public async Task Preview_with_error_text_copied_from_an_existing_rule_still_requires_pii_reader()
    {
        var h = new Harness(pii: false, role: AccessRole.Reader);
        await h.SeedRuleAsync(errorText: Term);

        var result = await h.Api.PostEndpointAlertRulePreviewAsync(
            PreviewRequest(AlertRuleConditionKinds.FailureBacklog, Term), Endpoint);

        AssertRefused(result.Result);
        Assert.AreEqual(0, h.Store.MatchingReads);
    }

    [TestMethod]
    [DataRow(AlertRuleConditionKinds.FailureBacklog)]
    [DataRow(AlertRuleConditionKinds.FailureOccurrences)]
    public async Task Preview_with_error_text_succeeds_for_pii_reader(string kind)
    {
        var h = new Harness(pii: true, role: AccessRole.Reader);

        var preview = Ok(await h.Api.PostEndpointAlertRulePreviewAsync(PreviewRequest(kind, $"  {Term}  "), Endpoint));

        Assert.IsNotNull(preview);
        Assert.IsTrue(h.Store.MatchingReads > 0);
        if (kind == AlertRuleConditionKinds.FailureBacklog)
        {
            CollectionAssert.AreEqual(new[] { Term }, h.Store.BacklogErrorTexts);
        }
        else
        {
            CollectionAssert.AreEqual(new[] { Term }, h.Store.OccurrenceCountErrorTexts);
            CollectionAssert.AreEqual(new[] { Term }, h.Store.ReplayErrorTexts);
        }

        Assert.AreEqual(0, h.Audit.Logged.Count);
    }

    [TestMethod]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, null)]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, "   ")]
    [DataRow(AlertRuleConditionKinds.FailureOccurrences, "")]
    [DataRow(AlertRuleConditionKinds.BlockedSession, Term)]
    [DataRow(AlertRuleConditionKinds.Silence, Term)]
    public async Task Preview_without_effective_error_text_works_without_pii_reader(string kind, string? errorText)
    {
        var h = new Harness(pii: false, role: AccessRole.Reader);

        var preview = Ok(await h.Api.PostEndpointAlertRulePreviewAsync(PreviewRequest(kind, errorText), Endpoint));

        Assert.IsNotNull(preview);
        Assert.AreEqual(0, h.Audit.Logged.Count);
    }

    // ── Create ────────────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, true)]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, false)]
    [DataRow(AlertRuleConditionKinds.FailureOccurrences, true)]
    [DataRow(AlertRuleConditionKinds.FailureOccurrences, false)]
    public async Task Create_with_error_text_requires_pii_reader_even_when_disabled(string kind, bool enabled)
    {
        var h = new Harness(pii: false, role: AccessRole.Owner);
        var request = RuleRequest(kind, $" {Term} ", enabled: enabled);
        request.Name = $"Alert for {Term}";

        var result = await h.Api.PostEndpointAlertRuleAsync(request, Endpoint);

        AssertRefused(result.Result);
        Assert.AreEqual(0, h.Store.ListRuleCalls, "Create must refuse before listing rules.");
        Assert.AreEqual(0, h.Store.SaveCalls);
        Assert.AreEqual(0, h.Store.MatchingReads);
        AssertHashedAudit(h.Audit.Logged.Single(), MessageAuditType.AlertRuleCreated, Term);
    }

    [TestMethod]
    public async Task Create_copying_error_text_from_an_existing_rule_still_requires_pii_reader()
    {
        var h = new Harness(pii: false, role: AccessRole.Owner);
        await h.SeedRuleAsync(errorText: Term);
        h.Store.ResetCounts();

        var result = await h.Api.PostEndpointAlertRuleAsync(RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term), Endpoint);

        AssertRefused(result.Result);
        Assert.AreEqual(0, h.Store.ListRuleCalls);
        Assert.AreEqual(0, h.Store.SaveCalls);
    }

    [TestMethod]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, null)]
    [DataRow(AlertRuleConditionKinds.FailureBacklog, "   ")]
    [DataRow(AlertRuleConditionKinds.BlockedSession, Term)]
    [DataRow(AlertRuleConditionKinds.Silence, Term)]
    public async Task Create_without_effective_error_text_works_without_pii_reader(string kind, string? errorText)
    {
        var h = new Harness(pii: false, role: AccessRole.Owner);

        var saved = Ok(await h.Api.PostEndpointAlertRuleAsync(RuleRequest(kind, errorText), Endpoint));

        Assert.IsNull(saved.Rule.Condition.ErrorTextContains);
    }

    [TestMethod]
    public async Task Create_with_error_text_succeeds_for_pii_reader_and_remains_readable_as_configuration()
    {
        var h = new Harness(pii: true, role: AccessRole.Owner);

        var saved = Ok(await h.Api.PostEndpointAlertRuleAsync(RuleRequest(AlertRuleConditionKinds.FailureBacklog, $"  {Term} "), Endpoint));

        Assert.AreEqual(Term, saved.Rule.Condition.ErrorTextContains);
        var listedForReader = Ok(await h.ApiFor(pii: false, role: AccessRole.Reader).GetEndpointAlertRulesAsync(Endpoint));
        Assert.AreEqual(Term, listedForReader.Rules.Single().Condition.ErrorTextContains);
        StringAssert.Contains(h.Audit.Logged.Single().Data, Term, StringComparison.Ordinal);
    }

    // ── Update & existing-rule maintenance ────────────────────────────────

    [TestMethod]
    public async Task Update_adding_or_changing_or_case_changing_error_text_requires_pii_reader()
    {
        var h = new Harness(pii: false, role: AccessRole.Owner);
        var plain = await h.SeedRuleAsync(errorText: null);
        var filtered = await h.SeedRuleAsync(errorText: Term);
        h.Store.ResetCounts();

        // Adding a term to a rule without one.
        AssertRefused((await h.Api.PutEndpointAlertRuleAsync(
            RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term), Endpoint, plain.RuleId)).Result);
        // Changing an existing term.
        AssertRefused((await h.Api.PutEndpointAlertRuleAsync(
            RuleRequest(AlertRuleConditionKinds.FailureBacklog, "other"), Endpoint, filtered.RuleId)).Result);
        // Changing only the casing (ordinal comparison).
        AssertRefused((await h.Api.PutEndpointAlertRuleAsync(
            RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term.ToUpperInvariant()), Endpoint, filtered.RuleId)).Result);

        Assert.AreEqual(0, h.Store.SaveCalls);
        Assert.AreEqual(0, h.Store.MatchingReads);
        Assert.AreEqual(3, h.Audit.Logged.Count);
        AssertHashedAudit(h.Audit.Logged[0], MessageAuditType.AlertRuleUpdated, Term);
        AssertHashedAudit(h.Audit.Logged[1], MessageAuditType.AlertRuleUpdated, "other");
        AssertHashedAudit(h.Audit.Logged[2], MessageAuditType.AlertRuleUpdated, Term.ToUpperInvariant());
        Assert.IsNull((await h.Store.GetAlertRule(Endpoint, plain.RuleId))!.Condition.ErrorTextContains);
        Assert.AreEqual(Term, (await h.Store.GetAlertRule(Endpoint, filtered.RuleId))!.Condition.ErrorTextContains);
    }

    [TestMethod]
    public async Task Update_by_owner_without_pii_reader_allows_maintenance_and_padded_same_term_and_removal()
    {
        var h = new Harness(pii: false, role: AccessRole.Owner);
        var seeded = await h.SeedRuleAsync(errorText: Term);

        // Rename, change timing, toggle enabled, change targets, keeping padded identical condition.
        var maintain = RuleRequest(AlertRuleConditionKinds.FailureBacklog, $"  {Term}  ", enabled: false);
        maintain.Name = "Renamed rule";
        maintain.FireAfterMinutes = 10;
        maintain.ResolveAfterMinutes = 15;
        maintain.Targets = [new Api.AlertRuleTargetModel { Type = "webhook", Url = "https://hooks.example.com/b" }];

        var maintained = Ok(await h.Api.PutEndpointAlertRuleAsync(maintain, Endpoint, seeded.RuleId));
        Assert.AreEqual("Renamed rule", maintained.Rule.Name);
        Assert.IsFalse(maintained.Rule.Enabled);
        Assert.AreEqual(10, maintained.Rule.FireAfterMinutes);
        Assert.AreEqual(Term, maintained.Rule.Condition.ErrorTextContains);

        // Remove the error text (and change threshold at the same time).
        var clear = RuleRequest(AlertRuleConditionKinds.FailureBacklog, "   ", threshold: 9);
        var cleared = Ok(await h.Api.PutEndpointAlertRuleAsync(clear, Endpoint, seeded.RuleId));
        Assert.IsNull(cleared.Rule.Condition.ErrorTextContains);
        Assert.AreEqual(9, cleared.Rule.Condition.Threshold);

        // Delete a rule that still has error text.
        var another = await h.SeedRuleAsync(errorText: Term);
        Assert.IsInstanceOfType<NoContentResult>(await h.Api.DeleteEndpointAlertRuleAsync(Endpoint, another.RuleId));
        Assert.IsNull(await h.Store.GetAlertRule(Endpoint, another.RuleId));
    }

    [TestMethod]
    [DataRow("threshold")]
    [DataRow("eventTypes")]
    [DataRow("statuses")]
    [DataRow("categories")]
    [DataRow("kind")]
    public async Task Update_changing_counting_scope_while_keeping_error_text_requires_pii_reader(string change)
    {
        var h = new Harness(pii: false, role: AccessRole.Owner, classifications: true);
        var seeded = await h.SeedRuleAsync(errorText: Term);
        h.Store.ResetCounts();

        var request = RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term);
        switch (change)
        {
            case "threshold": request.Condition.Threshold = 10; break;
            case "eventTypes": request.Condition.EventTypes = ["OrderPlaced"]; break;
            case "statuses": request.Condition.Statuses = ["Failed"]; break;
            case "categories": request.Condition.Categories = ["transient_dependency"]; break;
            case "kind":
                request.Condition.Kind = AlertRuleConditionKinds.FailureOccurrences;
                request.Condition.WindowMinutes = 15;
                break;
        }

        var result = await h.Api.PutEndpointAlertRuleAsync(request, Endpoint, seeded.RuleId);

        AssertRefused(result.Result);
        Assert.AreEqual(0, h.Store.SaveCalls);
        AssertHashedAudit(h.Audit.Logged.Single(), MessageAuditType.AlertRuleUpdated, Term);
    }

    [TestMethod]
    public async Task Update_changing_window_while_keeping_error_text_requires_pii_reader()
    {
        var h = new Harness(pii: false, role: AccessRole.Owner);
        var seeded = await h.SeedRuleAsync(kind: AlertRuleConditionKinds.FailureOccurrences, windowMinutes: 15, errorText: Term);
        h.Store.ResetCounts();

        var request = RuleRequest(AlertRuleConditionKinds.FailureOccurrences, Term, windowMinutes: 30);
        var result = await h.Api.PutEndpointAlertRuleAsync(request, Endpoint, seeded.RuleId);

        AssertRefused(result.Result);
        Assert.AreEqual(0, h.Store.SaveCalls);
        AssertHashedAudit(h.Audit.Logged.Single(), MessageAuditType.AlertRuleUpdated, Term);
    }

    [TestMethod]
    public async Task Update_rechecks_on_retry_refusing_competing_definition_change_and_succeeding_on_state_write()
    {
        // Competing definition write removes the stored term before our save commits -> retry must refuse.
        var hDef = new Harness(pii: false, role: AccessRole.Owner);
        var seededDef = await hDef.SeedRuleAsync(errorText: Term);
        hDef.Store.OnNextSaveConflict = async (inner, rule) =>
        {
            var fresh = (await inner.GetAlertRule(rule.EndpointId, rule.RuleId))!;
            var other = fresh.Clone();
            other.Condition.ErrorTextContains = null;
            await inner.TrySaveAlertRuleDefinition(other, fresh.Version);
        };

        var maintain = RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term);
        maintain.Name = "Renamed during race";
        var raceResult = await hDef.Api.PutEndpointAlertRuleAsync(maintain, Endpoint, seededDef.RuleId);

        AssertRefused(raceResult.Result);
        var afterRace = (await hDef.Store.GetAlertRule(Endpoint, seededDef.RuleId))!;
        Assert.IsNull(afterRace.Condition.ErrorTextContains, "The competing edit must not be overwritten.");
        Assert.AreNotEqual("Renamed during race", afterRace.Name);
        Assert.IsTrue(hDef.Audit.Logged.Any(a => a.Type == MessageAuditType.AlertRuleUpdated && a.AccessDenied));

        // Competing evaluator state write keeps the same definition -> retry succeeds.
        var hState = new Harness(pii: false, role: AccessRole.Owner);
        var seededState = await hState.SeedRuleAsync(errorText: Term);
        hState.Store.OnNextSaveConflict = async (inner, rule) =>
        {
            var fresh = (await inner.GetAlertRule(rule.EndpointId, rule.RuleId))!;
            var state = fresh.State.Clone();
            state.LastValue = 2;
            await inner.TrySaveAlertRuleState(rule.EndpointId, rule.RuleId, fresh.Version, state);
        };

        var stateMaintain = RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term);
        stateMaintain.Name = "Renamed across tick";
        var saved = Ok(await hState.Api.PutEndpointAlertRuleAsync(stateMaintain, Endpoint, seededState.RuleId));
        Assert.AreEqual("Renamed across tick", saved.Rule.Name);
    }

    [TestMethod]
    public async Task Update_with_error_text_succeeds_for_pii_reader()
    {
        var h = new Harness(pii: true, role: AccessRole.Owner);
        var seeded = await h.SeedRuleAsync(errorText: null);

        var updated = Ok(await h.Api.PutEndpointAlertRuleAsync(
            RuleRequest(AlertRuleConditionKinds.FailureBacklog, Term, threshold: 7), Endpoint, seeded.RuleId));

        Assert.AreEqual(Term, updated.Rule.Condition.ErrorTextContains);
        Assert.AreEqual(7, updated.Rule.Condition.Threshold);
    }

    // ── Evaluator tick, readable counts & outbound retry notice ───────────

    [TestMethod]
    public async Task First_evaluator_tick_produces_readable_count_and_retried_notices_omit_error_text()
    {
        var h = new Harness(pii: false, role: AccessRole.Owner, mail: true);
        var rule = await h.SeedRuleAsync(errorText: Term, threshold: 1, includeMailTarget: true);
        await h.Store.UploadFailedMessage("e1", "s1", Endpoint, new UnresolvedEvent
        {
            EventId = "e1",
            SessionId = "s1",
            EndpointId = Endpoint,
            EventTypeId = "OrderPlaced",
            EnqueuedTimeUtc = h.Time.GetUtcNow().UtcDateTime,
            UpdatedAt = h.Time.GetUtcNow().UtcDateTime,
            LastMessageId = "m1",
            MessageContent = new MessageContent { ErrorContent = new ErrorContent { ErrorText = $"Failed for {Term}" } },
        });

        // First tick fires, saves pending notices, fails initial delivery so notices stay queued.
        h.Webhooks.FailNext = true;
        h.Mail.FailNext = true;
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.Evaluator.RunTickAsync(CancellationToken.None);

        var listed = Ok(await h.ApiFor(pii: false, role: AccessRole.Reader).GetEndpointAlertRulesAsync(Endpoint)).Rules.Single();
        Assert.AreEqual("Firing", listed.State.Status);
        Assert.AreEqual(1, listed.State.LastValue);

        // A PiiReader updates the rule's error text and removes the old targets while the queued notices remain for the old targets.
        var edit = RuleRequest(AlertRuleConditionKinds.FailureBacklog, "NewSecretTerm", threshold: 1);
        edit.Targets = [new Api.AlertRuleTargetModel { Type = "webhook", Url = "https://hooks.example.com/new" }];
        Ok(await h.ApiFor(pii: true, role: AccessRole.Owner).PutEndpointAlertRuleAsync(edit, Endpoint, rule.RuleId));

        // Next tick retries the queued notices to the old targets using the current rule condition.
        h.Time.Advance(TimeSpan.FromMinutes(1));
        await h.Evaluator.RunTickAsync(CancellationToken.None);

        var firingMail = h.Mail.Sent.Single(m =>
            m.To == "ops@example.com" && m.Subject.StartsWith("[NimBus] Firing:", StringComparison.Ordinal));
        StringAssert.Contains(firingMail.TextBody, "with an error text filter", StringComparison.Ordinal);
        Assert.IsFalse(firingMail.TextBody.Contains(Term, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(firingMail.TextBody.Contains("NewSecretTerm", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(WebUtility.HtmlDecode(firingMail.HtmlBody).Contains("NewSecretTerm", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(firingMail.TextBody.Contains("errorText=", StringComparison.OrdinalIgnoreCase));

        var (firingNotice, _) = h.Webhooks.Sent.Single(w =>
            w.Target.Url == "https://hooks.example.com/a" && w.Notice.Status == AlertRuleStatus.Firing);
        Assert.AreEqual(AlertRuleText.NoticeId(rule.RuleId, 1, "t1"), firingNotice.NoticeId);
        Assert.IsNotNull(firingNotice.WebUiUrl);
        Assert.IsFalse(firingNotice.WebUiUrl!.Contains("errorText=", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(firingNotice.WebUiUrl.Contains(Term, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(firingNotice.WebUiUrl.Contains("NewSecretTerm", StringComparison.OrdinalIgnoreCase));

        foreach (var mail in h.Mail.Sent)
        {
            StringAssert.Contains(mail.TextBody, "with an error text filter", StringComparison.Ordinal);
            Assert.IsFalse(mail.TextBody.Contains(Term, StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(mail.TextBody.Contains("NewSecretTerm", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(WebUtility.HtmlDecode(mail.HtmlBody).Contains("NewSecretTerm", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(mail.TextBody.Contains("errorText=", StringComparison.OrdinalIgnoreCase));
        }

        foreach (var (notice, _) in h.Webhooks.Sent)
        {
            Assert.IsNotNull(notice.WebUiUrl);
            Assert.IsFalse(notice.WebUiUrl!.Contains("errorText=", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(notice.WebUiUrl.Contains(Term, StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(notice.WebUiUrl.Contains("NewSecretTerm", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static Api.AlertRulePreviewRequest PreviewRequest(string kind, string? errorText) => new()
    {
        Condition = ConditionFor(kind, errorText),
        FireAfterMinutes = 0,
        ResolveAfterMinutes = 5,
    };

    private static Api.AlertRuleRequest RuleRequest(string kind, string? errorText, int threshold = 3, bool enabled = true, int windowMinutes = 15) => new()
    {
        Name = "ERP rule",
        Enabled = enabled,
        Condition = ConditionFor(kind, errorText, threshold, windowMinutes),
        FireAfterMinutes = 0,
        ResolveAfterMinutes = 5,
        Targets = [new Api.AlertRuleTargetModel { Type = "webhook", Url = "https://hooks.example.com/a" }],
    };

    private static Api.AlertRuleCondition ConditionFor(string kind, string? errorText, int threshold = 3, int windowMinutes = 15) => kind switch
    {
        AlertRuleConditionKinds.FailureOccurrences => new Api.AlertRuleCondition
        {
            Kind = kind, Threshold = threshold, WindowMinutes = windowMinutes, ErrorTextContains = errorText, EventTypes = [], Statuses = [], Categories = [],
        },
        AlertRuleConditionKinds.BlockedSession => new Api.AlertRuleCondition
        {
            Kind = kind, Minutes = 30, ErrorTextContains = errorText,
        },
        AlertRuleConditionKinds.Silence => new Api.AlertRuleCondition
        {
            Kind = kind, Minutes = 60, ErrorTextContains = errorText,
        },
        _ => new Api.AlertRuleCondition
        {
            Kind = AlertRuleConditionKinds.FailureBacklog, Threshold = threshold, ErrorTextContains = errorText, EventTypes = [], Statuses = [], Categories = [],
        },
    };

    private static T Ok<T>(ActionResult<T> result)
    {
        var ok = result.Result as OkObjectResult;
        Assert.IsNotNull(ok, $"Expected 200, got {result.Result?.GetType().Name}: {(result.Result as ObjectResult)?.Value}");
        return (T)ok.Value!;
    }

    private static void AssertRefused(ActionResult? result)
    {
        Assert.IsInstanceOfType<ObjectResult>(result);
        var refused = (ObjectResult)result!;
        Assert.AreEqual(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.IsInstanceOfType<Api.ProblemDetails>(refused.Value);
        var problem = (Api.ProblemDetails)refused.Value!;
        Assert.AreEqual(ErrorTextSearchPolicy.RefusalCode, problem.Code);
        StringAssert.Contains(problem.Detail, "PiiReader", StringComparison.Ordinal);
        StringAssert.Contains(problem.Detail, "Access Control", StringComparison.Ordinal);
        Assert.IsFalse(problem.Detail.Contains(Term, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertHashedAudit((MessageAuditType Type, bool AccessDenied, string? Data, string? EndpointId) row, MessageAuditType expectedType, string term)
    {
        Assert.AreEqual(expectedType, row.Type);
        Assert.IsTrue(row.AccessDenied);
        Assert.AreEqual(Endpoint, row.EndpointId);
        Assert.IsNotNull(row.Data);
        Assert.IsFalse(row.Data!.Contains(term, StringComparison.OrdinalIgnoreCase), "Refusal audit must never store the error text term.");
        var parsed = JObject.Parse(row.Data);
        Assert.AreEqual("errorTextHash", parsed.Properties().First().Name, "errorTextHash must come first so it survives truncation.");
        Assert.IsNull(parsed["name"], "Refusal audit must omit the caller-supplied rule name.");
        Assert.AreEqual(OperatorPayloadEdit.Hash(term), (string?)parsed["errorTextHash"]);
    }

    private sealed class Harness
    {
        private readonly bool _mail;
        private readonly bool _classifications;
        private readonly IConfiguration _configuration;

        public Harness(bool pii, AccessRole role = AccessRole.Owner, bool mail = false, bool classifications = false)
        {
            _mail = mail;
            _classifications = classifications;
            _configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [AlertWebhookOptions.SectionName + ":SigningKey"] = SigningKey })
                .Build();
            Api = ApiFor(pii, role);
            Evaluator = new AlertRuleEvaluator(
                Store, Store, Delivery(), Time, NullLogger<AlertRuleEvaluator>.Instance, "a", Store,
                classifications ? new EmptyClassifications() : null);
        }

        public CountingStore Store { get; } = new();
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero));
        public RecordingAudit Audit { get; } = new();
        public FlakyWebhooks Webhooks { get; } = new();
        public FlakyMail Mail { get; } = new();
        public AlertRulesImplementation Api { get; }
        public AlertRuleEvaluator Evaluator { get; }

        public AlertRulesImplementation ApiFor(bool pii, AccessRole role) => new(
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            new FixedAuth(pii, role),
            Audit,
            new SingleEndpointPlatform(Endpoint),
            Delivery(),
            _configuration,
            Time,
            Store,
            Store,
            Store,
            _classifications ? new EmptyClassifications() : null);

        private AlertRuleDelivery Delivery() => new(
            _mail ? Mail : null,
            _mail ? new AlertMailComposer(new AlertMailOptions()) : null,
            Webhooks,
            "https://nimbus.example.com");

        public async Task<AlertRule> SeedRuleAsync(
            string kind = AlertRuleConditionKinds.FailureBacklog,
            string? errorText = null,
            int threshold = 3,
            int? windowMinutes = null,
            bool includeMailTarget = false)
        {
            var now = Time.GetUtcNow().UtcDateTime;
            var targets = new List<AlertRuleTarget>
            {
                new() { TargetId = "t1", Type = AlertRuleTargetType.Webhook, Url = "https://hooks.example.com/a" },
            };
            if (includeMailTarget)
                targets.Add(new() { TargetId = "t2", Type = AlertRuleTargetType.Mail, Address = "ops@example.com" });

            var rule = new AlertRule
            {
                RuleId = Guid.NewGuid().ToString("N"),
                EndpointId = Endpoint,
                Name = "ERP rule",
                Enabled = true,
                Condition = new AlertRuleCondition
                {
                    Kind = kind,
                    Threshold = threshold,
                    WindowMinutes = windowMinutes,
                    ErrorTextContains = errorText,
                },
                FireAfterMinutes = 0,
                ResolveAfterMinutes = 5,
                Targets = targets,
                CreatedBy = "owner@example.com",
                CreatedAtUtc = now,
                UpdatedBy = "owner@example.com",
                UpdatedAtUtc = now,
            };
            return (await Store.TrySaveAlertRuleDefinition(rule, expectedVersion: null))!;
        }
    }

    private sealed class CountingStore : InMemoryMessageStore
    {
        public int MatchingReads { get; private set; }
        public int ListRuleCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public List<string?> BacklogErrorTexts { get; } = [];
        public List<string?> OccurrenceCountErrorTexts { get; } = [];
        public List<string?> ReplayErrorTexts { get; } = [];
        public Func<InMemoryMessageStore, AlertRule, Task>? OnNextSaveConflict { get; set; }

        public void ResetCounts()
        {
            MatchingReads = 0;
            ListRuleCalls = 0;
            SaveCalls = 0;
            BacklogErrorTexts.Clear();
            OccurrenceCountErrorTexts.Clear();
            ReplayErrorTexts.Clear();
        }

        public override Task<SearchResponse> GetFailedEventsAcrossEndpoints(
            EventFilter filter, IReadOnlyCollection<string> endpointIds, string? continuationToken, int maxItemCount)
        {
            MatchingReads++;
            BacklogErrorTexts.Add(filter.ErrorText);
            return base.GetFailedEventsAcrossEndpoints(filter, endpointIds, continuationToken, maxItemCount);
        }

        public override Task<int> CountFailedAttempts(
            string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int cap)
        {
            MatchingReads++;
            OccurrenceCountErrorTexts.Add(errorTextContains);
            return base.CountFailedAttempts(endpointId, fromUtc, toUtc, eventTypes, errorTextContains, cap);
        }

        public override Task<IReadOnlyList<MinuteCount>> CountMessagesPerMinute(
            string endpointId, MessageType type, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains)
        {
            MatchingReads++;
            ReplayErrorTexts.Add(errorTextContains);
            return base.CountMessagesPerMinute(endpointId, type, fromUtc, toUtc, eventTypes, errorTextContains);
        }

        public override Task<FailedAttemptPage> ListFailedAttempts(
            string endpointId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<string>? eventTypes, string? errorTextContains, int limit)
        {
            MatchingReads++;
            return base.ListFailedAttempts(endpointId, fromUtc, toUtc, eventTypes, errorTextContains, limit);
        }

        public override Task<IReadOnlyList<AlertRule>> ListAlertRulesByEndpoint(string endpointId)
        {
            ListRuleCalls++;
            return base.ListAlertRulesByEndpoint(endpointId);
        }

        public override async Task<AlertRule?> TrySaveAlertRuleDefinition(AlertRule rule, long? expectedVersion)
        {
            if (OnNextSaveConflict is { } hook && expectedVersion is not null)
            {
                OnNextSaveConflict = null;
                await hook(this, rule);
                return null;
            }

            SaveCalls++;
            return await base.TrySaveAlertRuleDefinition(rule, expectedVersion);
        }
    }

    private sealed class FixedAuth(bool pii, AccessRole role) : IEndpointAuthorizationService
    {
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) => Task.FromResult(required <= role);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(pii);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() => Task.FromResult(new CurrentUserAccess { IsPiiReader = pii, SiteRole = role });
        public string GetCurrentUserName() => "owner@example.com";
    }

    private sealed class RecordingAudit : IAuditLogService
    {
        public List<(MessageAuditType Type, bool AccessDenied, string? Data, string? EndpointId)> Logged { get; } = [];

        public Task LogAuditAsync(MessageAuditType type, HttpContext context, bool accessDenied = false, string? data = null,
            string? eventId = null, string? endpointId = null, string? eventTypeId = null, string? auditorNameOverride = null,
            CancellationToken cancellationToken = default)
        {
            Logged.Add((type, accessDenied, data, endpointId));
            return Task.CompletedTask;
        }

        public Task LogRequiredAuditAsync(MessageAuditType type, HttpContext context, string? data = null, string? eventId = null,
            string? endpointId = null, string? eventTypeId = null, CancellationToken cancellationToken = default)
            => LogAuditAsync(type, context, data: data, endpointId: endpointId, cancellationToken: cancellationToken);
    }

    private sealed class FlakyWebhooks : IAlertRuleWebhookSender
    {
        public bool FailNext { get; set; }
        public List<(AlertRuleNotice Notice, AlertRuleTarget Target)> Sent { get; } = [];
        public bool CanSendTo(string? url) => EndpointAlertWebhook.IsValidUrl(url);

        public Task SendRuleNoticeAsync(AlertRuleNotice notice, AlertRuleTarget target, CancellationToken cancellationToken = default)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("temporary webhook failure");
            }

            Sent.Add((notice, target));
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyMail : IAlertMailSender
    {
        public bool FailNext { get; set; }
        public List<AlertMail> Sent { get; } = [];

        public Task SendAsync(AlertMail mail, CancellationToken cancellationToken = default)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("temporary mail failure");
            }

            Sent.Add(mail);
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyClassifications : IAlertRuleClassifications
    {
        public Task<NimBus.Extensions.IntegrationIntelligence.ClassificationBulkReadResult> ReadLatestInBulkAsync(
            IReadOnlyCollection<string> failureMessageIds, CancellationToken cancellationToken)
            => Task.FromResult(new NimBus.Extensions.IntegrationIntelligence.ClassificationBulkReadResult(
                NimBus.Extensions.IntegrationIntelligence.ClassificationBulkReadStatus.Available,
                new Dictionary<string, NimBus.Extensions.IntegrationIntelligence.ClassificationSnapshot>()));
    }

    private sealed class SingleEndpointPlatform(string endpointId) : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints { get; } = [new FakeEndpoint(endpointId)];
        public IEnumerable<IEventType> EventTypes => [];
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => [];
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => [];
    }

    private sealed class FakeEndpoint(string id) : IEndpoint
    {
        public string Id { get; } = id;
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => [];
        public IEnumerable<IEventType> EventTypesConsumed => [];
        public IEnumerable<IRoleAssignment> RoleAssignments => [];
    }
}
