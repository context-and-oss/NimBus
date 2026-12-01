#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore;
using Newtonsoft.Json.Linq;

namespace NimBus.WebApp.Tests.AlertRules;

/// <summary>
/// Security review M2: alert-rule audit rows are readable by endpoint Readers through the
/// scoped audit search, so they record each target's id and type only — never the mail
/// address or the (bearer-secret) webhook URL.
/// </summary>
public sealed partial class AlertRulesApiTests
{
    private const string AuditMail = "team@example.com";
    private const string AuditUrl = "https://hooks.example.com/secret-path";
    private const string AuditUrl2 = "https://hooks.example.com/other-secret";

    [TestMethod]
    public async Task Alert_rule_audit_rows_record_target_ids_and_types_but_no_address_or_url()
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
            foreach (var secret in new[] { AuditMail, AuditUrl, AuditUrl2 })
                Assert.IsFalse(row.Data!.Contains(secret, StringComparison.OrdinalIgnoreCase), $"{row.Type} audit holds '{secret}'.");
        }

        var createdView = JObject.Parse(createdRow.Data!);
        AssertRuleView(createdView, created.Rule.Id, "t1", "t2");
        var updated = JObject.Parse(updatedRow.Data!);
        AssertRuleView((JObject)updated["before"]!, created.Rule.Id, "t1", "t2");
        AssertRuleView((JObject)updated["after"]!, created.Rule.Id, "t2", "t3");
        AssertRuleView(JObject.Parse(deletedRow.Data!), created.Rule.Id, "t2", "t3");
    }

    private static void AssertRuleView(JObject view, string ruleId, params string[] targetIds)
    {
        Assert.AreEqual(ruleId, (string?)view["ruleId"]);
        Assert.AreEqual("ERP backlog", (string?)view["name"]);
        Assert.IsTrue(view.ContainsKey("enabled"));
        Assert.IsTrue(view.ContainsKey("condition"));
        Assert.AreEqual(5, (int?)view["resolveAfterMinutes"]);
        var targets = ((JArray)view["targets"]!).Cast<JObject>().ToList();
        CollectionAssert.AreEqual(targetIds, targets.Select(t => (string?)t["id"]).ToArray());
        foreach (var target in targets)
        {
            CollectionAssert.AreEquivalent(new[] { "id", "type" }, target.Properties().Select(p => p.Name).ToArray());
            Assert.IsFalse(string.IsNullOrEmpty((string?)target["type"]));
        }
    }
}
