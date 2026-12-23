#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services.Approvals;
using NimBus.WebApp.Services.Operations;
using static NimBus.WebApp.Tests.Mcp.ApprovalTestHost;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Approval decisions: what a person is shown, deciding, and that
/// NimBus carries an approved request out exactly once, also when it is interrupted. A request is
/// filed over MCP and decided through the REST implementation the Approvals inbox calls.
/// </summary>
[TestClass]
public class ApprovalDecisionTests
{
    private static T Value<T>(ActionResult<T> result)
    {
        Assert.IsNull(result.Result, Describe(result.Result));
        return result.Value!;
    }

    private static string Describe(ActionResult? result) => result switch
    {
        ObjectResult { Value: ManagementApi.ProblemDetails problem } o => $"{o.StatusCode} {problem.Code} {problem.Detail}",
        ObjectResult o => $"{o.StatusCode} {o.Value}",
        null => string.Empty,
        _ => result.GetType().Name,
    };

    private static (int? Status, string? Code, string? Text) Refusal<T>(ActionResult<T> result) => result.Result switch
    {
        ObjectResult { Value: ManagementApi.ProblemDetails problem } o => (o.StatusCode, problem.Code, problem.Detail),
        ObjectResult o => (o.StatusCode, null, o.Value?.ToString()),
        ForbidResult => (403, null, null),
        _ => (null, null, null),
    };

    private static async Task<(McpTestHost Host, string RequestId, string Key)> FiledAsync(
        McpTestHost.StubAccess? access = null, Action<IServiceCollection>? configure = null, params Dictionary<string, object?>[] fields)
    {
        var host = await StartAsync(access, configure: configure);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid().ToString();
        var id = await FileAsync(client, key, fields: fields.Length == 0
            ? [Field("$.CountryCode", "Not an ISO code.", evidence: "DK"), Field("$.Employees", "Negative in the source."), Field("$.IsActive"), Field("$.Address.City")]
            : fields);
        return (host, id, key);
    }

    private static void AssertAuditData(string? data, object expected)
    {
        // A repeated member is refused: reading it would keep only the last value and hide the first.
        using var actual = JsonDocument.Parse(data!, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var expectedData = JsonSerializer.SerializeToElement(expected);
        Assert.IsTrue(JsonElement.DeepEquals(expectedData, actual.RootElement), $"Expected {expectedData}, but the row holds {data}");
    }

    private static McpTestHost.RecordingManagerClient Manager(McpTestHost host) => host.Get<McpTestHost.RecordingManagerClient>();

    // ───────── What a person is shown ─────────

    [TestMethod]
    public async Task The_inbox_lists_pending_requests_and_a_request_shows_the_value_the_unverified_evidence_and_the_kind()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        var list = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("pending")));
        var detail = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalAsync(id)));

        Assert.AreEqual(1, list.Pending);
        var summary = list.Items.Single();
        Assert.AreEqual(id, summary.RequestId);
        Assert.AreEqual("Pending", summary.State);
        Assert.AreEqual(Crm, summary.EndpointId);
        Assert.AreEqual(ApprovalTestHost.EventType, summary.EventTypeId);
        Assert.AreEqual(4, summary.FieldCount);
        Assert.AreEqual("The country code is not an ISO code.", summary.Summary);

        Assert.IsTrue(detail.MessageAvailable);
        var country = detail.Fields.Single(f => f.Path == "$.CountryCode");
        Assert.AreEqual("XX", country.CurrentValue);
        Assert.AreEqual("text", country.ValueKind);
        Assert.AreEqual("DK", country.Evidence.Value);
        Assert.AreEqual("customer", country.Evidence.Entity);
        Assert.AreEqual("country", country.Evidence.Field);
        Assert.AreEqual("$.AccountId", country.Evidence.RecordPath);
        Assert.IsNotNull(country.Evidence.ReadAtUtc);
        Assert.IsNull(country.EnteredValue);

        var employees = detail.Fields.Single(f => f.Path == "$.Employees");
        Assert.AreEqual("10", employees.CurrentValue);
        Assert.AreEqual("number", employees.ValueKind);
        Assert.IsNull(employees.Evidence);
        Assert.AreEqual("boolean", detail.Fields.Single(f => f.Path == "$.IsActive").ValueKind);
        Assert.AreEqual("true", detail.Fields.Single(f => f.Path == "$.IsActive").CurrentValue);
        Assert.AreEqual("Aarhus", detail.Fields.Single(f => f.Path == "$.Address.City").CurrentValue);
    }

    [TestMethod]
    public async Task A_request_is_shown_only_to_people_who_may_act_on_its_endpoint()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;
        // The request stays; the person's grant on the endpoint goes.
        await using var readerHost = await StartAsync(new McpTestHost.StubAccess { Contributor = false });
        await readerHost.Get<InMemoryMessageStore>().TryCreateApprovalRequest((await StoredAsync(host)).Single());

        var list = Value(await AsPersonAsync(readerHost, (api, _) => api.GetApprovalsAsync("all")));
        var detail = await AsPersonAsync(readerHost, (api, _) => api.GetApprovalAsync(id));
        var approve = await AsPersonAsync(readerHost, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK"))));

        Assert.AreEqual(0, list.Items.Count);
        Assert.AreEqual(0, list.Pending);
        Assert.AreEqual(404, Refusal(detail).Status);
        Assert.AreEqual(404, Refusal(approve).Status);
        Assert.AreEqual(ApprovalRequestState.Pending, (await StoredAsync(readerHost)).Single().State);
    }

    [TestMethod]
    public async Task The_role_is_checked_fresh_when_the_person_decides_and_a_refusal_is_audited()
    {
        var (host, id, _) = await FiledAsync(new McpTestHost.StubAccess { Contributor = true });
        await using var _ = host;
        await using var revoked = await StartAsync(new McpTestHost.StubAccess { Contributor = true, ContributorFresh = false });
        await SeedFailureAsync(revoked);
        await revoked.Get<InMemoryMessageStore>().TryCreateApprovalRequest((await StoredAsync(host)).Single());

        var approve = await AsPersonAsync(revoked, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK"))));
        var reject = await AsPersonAsync(revoked, (api, _) => api.PostApprovalRejectAsync(id, new ApprovalRejection()));

        Assert.AreEqual(403, Refusal(approve).Status);
        Assert.AreEqual(403, Refusal(reject).Status);
        Assert.AreEqual(ApprovalRequestState.Pending, (await StoredAsync(revoked)).Single().State);
        Assert.AreEqual(0, Manager(revoked).Sent.Count);
        var denied = revoked.Get<McpTestHost.RecordingAuditLog>().Rows.Where(r => r.Type == MessageAuditType.ApprovalDecided).ToList();
        Assert.AreEqual(2, denied.Count);
        Assert.IsTrue(denied.All(r => r.Denied));
    }

    // ───────── Deciding and executing ─────────

    [TestMethod]
    public async Task An_approved_request_resubmits_once_with_the_entered_values_only_and_the_audit_names_the_person_and_the_caller()
    {
        var (host, id, key) = await FiledAsync();
        await using var _ = host;
        var version = OperatorMessageVersion.From((await host.Get<InMemoryMessageStore>().GetEvent(Crm, "evt-1"))!).Encode();

        // The evidence for the country code is "DK"; the person types another value, and leaves
        // the other fields with evidence or without an input alone.
        var detail = Value(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id,
            Decision("Checked against the CRM.", ("$.CountryCode", " DE "), ("$.Employees", "250"), ("$.IsActive", ""), ("$.Address.City", "  ")))));

        Assert.AreEqual("Approved", detail.State);
        Assert.AreEqual("Reviewer Rita", detail.DecidedBy);
        Assert.AreEqual("Checked against the CRM.", detail.Note);
        Assert.AreEqual(ApprovalRequestService.OperationIdFor(id), detail.OperationId);
        Assert.AreEqual("DE", detail.Fields.Single(f => f.Path == "$.CountryCode").EnteredValue);
        Assert.IsNull(detail.Fields.Single(f => f.Path == "$.IsActive").EnteredValue);

        // One command, published under the request's operation, with only the two entered values changed.
        CollectionAssert.AreEqual(new[] { $"resubmit:{Crm}:evt-1" }, Manager(host).Sent.ToList());
        CollectionAssert.AreEqual(new[] { ApprovalRequestService.OperationIdFor(id) }, Manager(host).CommandIds.ToList());
        var sent = JObject.Parse(Manager(host).Payloads.Single());
        var original = JObject.Parse(Payload);
        Assert.AreEqual("DE", (string?)sent["CountryCode"]);
        Assert.AreEqual(JTokenType.Integer, sent["Employees"]!.Type);
        Assert.AreEqual(250, (int)sent["Employees"]!);
        sent["CountryCode"] = "XX";
        sent["Employees"] = 10;
        Assert.IsTrue(JToken.DeepEquals(original, sent), sent.ToString());
        // An untouched date is sent as it was stored, to the tick.
        StringAssert.Contains(Manager(host).Payloads.Single(), "\"2026-01-02T03:04:05.1234567Z\"", StringComparison.Ordinal);

        var audit = host.Get<McpTestHost.RecordingAuditLog>().Rows;
        var decided = audit.Single(r => r.Type == MessageAuditType.ApprovalDecided);
        Assert.AreEqual("Reviewer Rita", decided.Auditor);
        // The resubmit runs only once its audit row exists, under the person who approved, and
        // names the caller that asked.
        var resubmit = audit.Single(r => r.Type == MessageAuditType.ResubmitWithChanges);
        Assert.IsTrue(resubmit.Required);
        Assert.AreEqual("Reviewer Rita", resubmit.Auditor);
        // Neither row holds an entered value. Each is compared whole, so a value fails the test in
        // any member and any form. Searching the text for a value would also match the hex ids.
        var changedPaths = new[] { "$.CountryCode (changed)", "$.Employees (changed)" };
        AssertAuditData(decided.Data, new
        {
            requestId = id,
            outcome = "Approved",
            requestedBy = "Local Developer",
            messageId = "err-evt-1",
            changedPaths,
        });
        AssertAuditData(resubmit.Data, new
        {
            channel = "Approval",
            approvalRequestId = id,
            approvedBy = "Reviewer Rita",
            requestedBy = "Local Developer",
            requestedByClientId = (string?)null,
            requestedByWorkload = false,
            operationId = ApprovalRequestService.OperationIdFor(id),
            priorStatus = "Failed",
            messageId = "err-evt-1",
            messageVersion = version,
            eventTypeId = ApprovalTestHost.EventType,
            // Computed here, not with the method production uses, so the row can hold the digest only.
            contentHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Manager(host).Payloads.Single()))),
            changedPaths,
        });

        // The caller reads the decision, the note and the operation, and the operation's outcome.
        await using var client = await host.CreateClientAsync();
        var read = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        Assert.AreEqual("Approved", read.GetProperty("state").GetString());
        Assert.AreEqual("Checked against the CRM.", read.GetProperty("note").GetString());
        var operationId = read.GetProperty("operationId").GetString();
        Assert.AreEqual(ApprovalRequestService.OperationIdFor(id), operationId);
        var operation = await CallAsync(client, "nimbus_get_operation", new() { ["operationId"] = operationId });
        Assert.AreEqual("resubmit_with_changes", operation.GetProperty("action").GetString());
        Assert.AreEqual("Dispatched", operation.GetProperty("status").GetString());
        Assert.IsFalse(operation.GetProperty("unattended").GetBoolean());
    }

    [TestMethod]
    public async Task Evidence_is_applied_only_when_the_person_copied_or_typed_it()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        // Only the employees are entered: the country code keeps its value, whatever the evidence says.
        Value(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.Employees", "12")))));

        var sent = JObject.Parse(Manager(host).Payloads.Single());
        Assert.AreEqual("XX", (string?)sent["CountryCode"]);
        Assert.AreEqual(12, (int)sent["Employees"]!);
    }

    [TestMethod]
    public async Task A_nested_field_and_a_boolean_are_written_as_the_json_their_types_take()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        Value(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.IsActive", "false"), ("$.Address.City", "Odense")))));

        var sent = JObject.Parse(Manager(host).Payloads.Single());
        Assert.AreEqual(JTokenType.Boolean, sent["IsActive"]!.Type);
        Assert.IsFalse((bool)sent["IsActive"]!);
        Assert.AreEqual("Odense", (string?)sent["Address"]!["City"]);
        Assert.AreEqual("8000", (string?)sent["Address"]!["Zip"]);
    }

    [TestMethod]
    [DataRow("$.Employees", "many", "not a number")]
    [DataRow("$.Employees", "2.5", "not a valid")]
    [DataRow("$.IsActive", "yes", "true or false")]
    [DataRow("$.CreditLimit", "5", "not a field of this request")]
    [DataRow("$.CountryCode", "XX", "already holds")]
    public async Task A_value_the_field_cannot_take_is_refused_and_the_request_stays_pending(string path, string value, string expected)
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        var refusal = Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, (path, value)))));

        Assert.AreEqual(400, refusal.Status);
        StringAssert.Contains(refusal.Text, expected, StringComparison.Ordinal);
        Assert.AreEqual(ApprovalRequestState.Pending, (await StoredAsync(host)).Single().State);
        Assert.AreEqual(0, Manager(host).Sent.Count);
    }

    [TestMethod]
    public async Task Approving_without_any_value_is_refused_since_there_is_no_action_that_accepts_all_the_evidence()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        var refusal = Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision("Looks right."))));

        Assert.AreEqual(400, refusal.Status);
        StringAssert.Contains(refusal.Text, "at least one field", StringComparison.Ordinal);
        Assert.AreEqual(ApprovalRequestState.Pending, (await StoredAsync(host)).Single().State);
        Assert.AreEqual(0, Manager(host).Sent.Count);
    }

    [TestMethod]
    public async Task Two_approvals_at_once_produce_one_resubmit()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "D" + (char)('A' + i)))), $"Reviewer {i}"))));

        // One person succeeds; every other is told the request is already decided.
        Assert.AreEqual(1, results.Count(r => r.Result is null));
        foreach (var lost in results.Where(r => r.Result is not null))
        {
            var refusal = Refusal(lost);
            Assert.AreEqual(409, refusal.Status);
            Assert.AreEqual("AlreadyDecided", refusal.Code);
        }

        Assert.AreEqual(1, Manager(host).Sent.Count);
        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(ApprovalRequestState.Approved, stored.State);
        // The value that was sent is the winner's.
        Assert.AreEqual(stored.Values!.Single().Value, (string?)JObject.Parse(Manager(host).Payloads.Single())["CountryCode"]);
        Assert.AreEqual(1, host.Get<McpTestHost.RecordingAuditLog>().Rows.Count(r => r.Type == MessageAuditType.ResubmitWithChanges));
    }

    [TestMethod]
    public async Task An_approval_and_a_rejection_at_once_decide_it_one_way()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        var approve = Task.Run(() => AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));
        var reject = Task.Run(() => AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new ApprovalRejection { Note = "No." })));
        await Task.WhenAll(approve, reject);

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(1, new[] { approve.Result.Result is null, reject.Result.Result is null }.Count(won => won));
        Assert.AreEqual(stored.State == ApprovalRequestState.Approved ? 1 : 0, Manager(host).Sent.Count);
    }

    [TestMethod]
    [DataRow(nameof(IOperatorCommands.FindCurrentAsync), 1, DisplayName = "before the operation exists")]
    [DataRow(nameof(IOperatorCommands.ResubmitWithChangesAsync), 0, DisplayName = "after the operation was created, before anything was claimed")]
    public async Task An_approval_interrupted_before_the_resubmit_produces_one_resubmit_when_the_background_task_runs(string stopAt, int after)
    {
        var interrupt = new InterruptSwitch();
        var (host, id, key) = await FiledAsync(configure: services => UseInterruptibleCommands(services, interrupt));
        await using var _ = host;
        await using var client = await host.CreateClientAsync();

        // The WebApp stops between the decision and the resubmit.
        interrupt.StopAt(stopAt, after);
        var detail = Value(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));

        // The decision stands and the resubmit is owed: Approved, with no operation yet.
        Assert.AreEqual("Approved", detail.State);
        Assert.IsNull(detail.OperationId);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        var owed = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        Assert.AreEqual("Approved", owed.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, owed.GetProperty("operationId").ValueKind);
        StringAssert.Contains(owed.GetProperty("next").GetString(), "under way", StringComparison.Ordinal);

        // While the stopped request's lease holds, nobody else runs it.
        await RunWorkerAsync(host);
        Assert.AreEqual(0, Manager(host).Sent.Count);

        // After it starts again: the background task makes the resubmit, once, however often it runs.
        Advance(host, ApprovalRequestService.ExecutionLease + TimeSpan.FromSeconds(5));
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RunWorkerAsync(host))));
        await RunWorkerAsync(host);

        Assert.AreEqual(1, Manager(host).Sent.Count);
        Assert.AreEqual("DK", (string?)JObject.Parse(Manager(host).Payloads.Single())["CountryCode"]);
        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(ApprovalRequestState.Approved, stored.State);
        Assert.IsNotNull(stored.OperationId);
        CollectionAssert.AreEqual(new[] { stored.OperationId }, Manager(host).CommandIds.ToList());
        // Run without a request principal, it is still audited under the person who approved.
        var resubmit = host.Get<McpTestHost.RecordingAuditLog>().Rows.Single(r => r.Type == MessageAuditType.ResubmitWithChanges);
        Assert.IsTrue(resubmit.Required);
        Assert.AreEqual("Reviewer Rita", resubmit.Auditor);

        var done = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        Assert.AreEqual(stored.OperationId, done.GetProperty("operationId").GetString());
    }

    [TestMethod]
    public async Task A_send_that_may_have_left_is_not_repeated_and_the_operation_says_the_outcome_is_unknown()
    {
        var (host, id, key) = await FiledAsync();
        await using var _ = host;
        Manager(host).FailNextSend = new TimeoutException("Service Bus did not answer.");

        var detail = Value(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));
        Advance(host, ApprovalRequestService.ExecutionLease + TimeSpan.FromMinutes(1));
        await RunWorkerAsync(host);
        await RunWorkerAsync(host);

        Assert.AreEqual("Approved", detail.State);
        Assert.AreEqual(ApprovalRequestService.OperationIdFor(id), detail.OperationId);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        var operation = await host.Get<InMemoryMessageStore>().GetOperatorOperation(detail.OperationId);
        Assert.AreEqual(OperatorOperationStatus.OutcomeUnknown, operation!.Status);
        await using var client = await host.CreateClientAsync();
        var read = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        Assert.AreEqual("Approved", read.GetProperty("state").GetString());
        Assert.AreEqual(detail.OperationId, read.GetProperty("operationId").GetString());
    }

    [TestMethod]
    public async Task An_attempt_the_journal_says_was_never_sent_is_made_again_under_its_own_operation()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;
        var detail = Value(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));
        var store = host.Get<InMemoryMessageStore>();

        // As the operation reconciler leaves a command whose request stopped after the claim: the
        // row restored, the operation NotSent.
        var first = (await store.GetOperatorOperation(detail.OperationId))!;
        var version = first.Version;
        first.Status = OperatorOperationStatus.NotSent;
        Assert.IsTrue(await store.TryUpdateOperatorOperation(first, version));
        Assert.IsTrue(OperatorMessageVersion.TryDecode(first.MessageVersion, out var claimed));
        Assert.IsTrue(await store.TryRestoreArchivedEvent("evt-1", claimed!.SessionId!, Crm, claimed.Status, claimed.LastMessageId, claimed.UpdatedAt));

        await RunWorkerAsync(host);
        await RunWorkerAsync(host);

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(ApprovalRequestState.Approved, stored.State);
        Assert.AreEqual(ApprovalRequestService.OperationIdFor(id, 1), stored.OperationId);
        CollectionAssert.AreEqual(
            new[] { ApprovalRequestService.OperationIdFor(id), ApprovalRequestService.OperationIdFor(id, 1) }, Manager(host).CommandIds.ToList());
    }

    [TestMethod]
    public async Task A_message_that_changed_since_the_request_makes_it_stale_and_sends_nothing()
    {
        var (host, id, key) = await FiledAsync();
        await using var _ = host;
        // Somebody resubmitted it meanwhile, and it failed again: a later attempt.
        await SeedFailureAsync(host, attempt: "err-evt-1-again");

        var refusal = Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));
        var detail = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalAsync(id)));

        Assert.AreEqual(409, refusal.Status);
        Assert.AreEqual("Stale", refusal.Code);
        Assert.AreEqual("Stale", detail.State);
        Assert.IsFalse(detail.MessageAvailable);
        Assert.IsNull(detail.Fields[0].CurrentValue);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        await using var client = await host.CreateClientAsync();
        var read = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        Assert.AreEqual("Stale", read.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, read.GetProperty("operationId").ValueKind);
        // The message is free for a request against its new attempt.
        await CallAsync(client, "nimbus_request_approval", Request(messageId: "err-evt-1-again"));
    }

    [TestMethod]
    public async Task The_background_task_marks_a_pending_request_stale_when_its_message_moved_on()
    {
        var (host, _, key) = await FiledAsync();
        await using var _ = host;
        var store = host.Get<InMemoryMessageStore>();
        var row = (await store.GetEvent(Crm, "evt-1"))!;
        // A later attempt's response: its own message id, as the Resolver would record it.
        row.MessageType = NimBus.Core.Messages.MessageType.ResolutionResponse;
        row.LastMessageId = "rsp-evt-1";
        await store.UploadCompletedMessage("evt-1", row.SessionId!, Crm, row);

        await RunWorkerAsync(host, checkMessages: false);
        Assert.AreEqual(ApprovalRequestState.Pending, (await StoredAsync(host)).Single().State);
        await RunWorkerAsync(host, checkMessages: true);

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(ApprovalRequestState.Stale, stored.State);
        Assert.IsNull(stored.DecidedBy);
        var audit = host.Get<McpTestHost.RecordingAuditLog>().Rows.Single(r => r.Type == MessageAuditType.ApprovalDecided);
        Assert.AreEqual(ApprovalRequestService.WorkerAuditor, audit.Auditor);
        StringAssert.Contains(audit.Data, "\"outcome\":\"Stale\"", StringComparison.Ordinal);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        Assert.IsNotNull(key);
    }

    [TestMethod]
    public async Task An_expired_request_sends_nothing_whoever_notices_first()
    {
        var (host, id, key) = await FiledAsync();
        await using var _ = host;
        await using var client = await host.CreateClientAsync();
        Advance(host, TimeSpan.FromHours(72) + TimeSpan.FromMinutes(1));

        // The person is first to notice.
        var refusal = Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));

        Assert.AreEqual(409, refusal.Status);
        Assert.AreEqual("Expired", refusal.Code);
        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(ApprovalRequestState.Expired, stored.State);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        var read = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        Assert.AreEqual("Expired", read.GetProperty("state").GetString());
        // Nothing can be decided afterwards.
        Assert.AreEqual("Expired", Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new ApprovalRejection()))).Code);
    }

    [TestMethod]
    public async Task The_background_task_expires_a_request_nobody_decided_in_the_owners_time()
    {
        await using var host = await StartAsync();
        await SetSettingsAsync(host, expiryHours: 2);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid().ToString();
        await FileAsync(client, key);

        Advance(host, TimeSpan.FromMinutes(119));
        await RunWorkerAsync(host);
        Assert.AreEqual(ApprovalRequestState.Pending, (await StoredAsync(host)).Single().State);
        Advance(host, TimeSpan.FromMinutes(2));
        await RunWorkerAsync(host);

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(ApprovalRequestState.Expired, stored.State);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        Assert.AreEqual("Expired", Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("decided"))).Items.Single().State);
        Assert.AreEqual(0, Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("pending"))).Items.Count);
    }

    [TestMethod]
    public async Task A_rejection_sends_nothing_and_the_request_cannot_be_decided_again()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;

        var detail = Value(await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new ApprovalRejection { Note = "  The ERP is wrong, not the message.\u0007 " })));
        var again = Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalApproveAsync(id, Decision(null, ("$.CountryCode", "DK")))));

        Assert.AreEqual("Rejected", detail.State);
        Assert.AreEqual("The ERP is wrong, not the message.", detail.Note);
        Assert.AreEqual("Reviewer Rita", detail.DecidedBy);
        Assert.AreEqual(409, again.Status);
        Assert.AreEqual("AlreadyDecided", again.Code);
        StringAssert.Contains(again.Text, "Rejected by Reviewer Rita", StringComparison.Ordinal);
        Assert.AreEqual(0, Manager(host).Sent.Count);
        var audit = host.Get<McpTestHost.RecordingAuditLog>().Rows.Single(r => r.Type == MessageAuditType.ApprovalDecided);
        StringAssert.Contains(audit.Data, "\"outcome\":\"Rejected\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_message_takes_a_new_request_once_its_request_is_decided()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;
        await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new ApprovalRejection()));
        await using var client = await host.CreateClientAsync();

        var second = await FileAsync(client);

        Assert.AreNotEqual(id, second);
        Assert.AreEqual(2, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task The_inbox_lists_the_newest_decided_requests_and_only_those_on_endpoints_the_person_may_act_on()
    {
        await using var host = await StartAsync();
        var store = host.Get<InMemoryMessageStore>();
        var t0 = DateTime.UtcNow.AddDays(-2);
        ApprovalRequest Stored(int i, string endpoint, ApprovalRequestState state) => new()
        {
            RequestId = $"{i:D32}",
            EndpointId = endpoint,
            EventId = "evt-" + i,
            EventTypeId = ApprovalTestHost.EventType,
            MessageId = "err-" + i,
            Summary = "Summary " + i,
            State = state,
            CreatedAtUtc = t0.AddMinutes(i),
            UpdatedAtUtc = t0.AddMinutes(i),
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1),
            DecidedAtUtc = state == ApprovalRequestState.Pending ? null : t0.AddMinutes(i).AddHours(1),
            PurgeAtUtc = DateTime.UtcNow.AddDays(30),
        };
        // More decided requests than one listing holds, on the person's endpoint and on one they hold no role on.
        for (var i = 0; i < 230; i++)
            await store.TryCreateApprovalRequest(Stored(i, Crm, ApprovalRequestState.Rejected));
        for (var i = 1000; i < 1250; i++)
            await store.TryCreateApprovalRequest(Stored(i, "BillingEndpoint", i % 2 == 0 ? ApprovalRequestState.Pending : ApprovalRequestState.Rejected));
        await store.TryCreateApprovalRequest(Stored(5000, Crm, ApprovalRequestState.Pending));

        var decided = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("decided")));
        var pending = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("pending")));
        var all = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("all")));

        Assert.AreEqual(200, decided.Items.Count);
        Assert.IsTrue(decided.Items.All(item => item.EndpointId == Crm));
        // Newest first, starting with the last one decided.
        Assert.AreEqual($"{229:D32}", decided.Items[0].RequestId);
        Assert.AreEqual($"{30:D32}", decided.Items[^1].RequestId);
        Assert.AreEqual(1, decided.Pending);
        Assert.AreEqual($"{5000:D32}", pending.Items.Single().RequestId);
        Assert.AreEqual($"{5000:D32}", all.Items[0].RequestId);
        Assert.AreEqual(201, all.Items.Count);
    }

    [TestMethod]
    public async Task An_unknown_state_filter_and_an_unknown_request_are_refused()
    {
        await using var host = await StartAsync();

        Assert.AreEqual(400, Refusal(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("open"))).Status);
        Assert.AreEqual(404, Refusal(await AsPersonAsync(host, (api, _) => api.GetApprovalAsync("no-such-request"))).Status);
        Assert.AreEqual(404, Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync("no-such-request", new ApprovalRejection()))).Status);
    }

    [TestMethod]
    public async Task Without_an_approval_store_the_inbox_answers_not_implemented()
    {
        await using var host = await StartAsync(configure: services =>
        {
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IApprovalRequestStore)).ToList())
                services.Remove(descriptor);
        }, settings: false);

        Assert.AreEqual(501, Refusal(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("pending"))).Status);
        Assert.AreEqual(501, Refusal(await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync("x", new ApprovalRejection()))).Status);
        Assert.AreEqual(0, await RunWorkerAsync(host, removeOrphans: true));
    }

    // ───────── Deleted with its message ─────────

    [TestMethod]
    public async Task A_request_is_deleted_once_its_message_is_gone_and_kept_while_the_message_or_its_history_exists()
    {
        await using var host = await StartAsync();
        foreach (var eventId in new[] { "evt-gone", "evt-row", "evt-history" })
            await SeedFailureAsync(host, eventId);
        await using var client = await host.CreateClientAsync();
        foreach (var eventId in new[] { "evt-gone", "evt-row", "evt-history" })
            await FileAsync(client, eventId: eventId);
        var store = host.Get<InMemoryMessageStore>();

        // Purged or erased: neither the row nor the failed attempt is left.
        await store.RemoveMessage("evt-gone", "sess-evt-gone", Crm);
        await store.RemoveStoredMessage("evt-gone", "err-evt-gone");
        // Only the history is gone, or only the row.
        await store.RemoveStoredMessage("evt-row", "err-evt-row");
        await store.RemoveMessage("evt-history", "sess-evt-history", Crm);

        var deleted = await RunWorkerAsync(host, checkMessages: false, removeOrphans: true);

        Assert.AreEqual(1, deleted);
        CollectionAssert.AreEquivalent(new[] { "evt-row", "evt-history" }, (await StoredAsync(host)).Select(r => r.EventId).ToList());
    }

    [TestMethod]
    public async Task A_request_is_purged_thirty_days_after_it_was_decided()
    {
        var (host, id, _) = await FiledAsync();
        await using var _ = host;
        await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new ApprovalRejection()));

        Advance(host, ApprovalRequestService.Retention - TimeSpan.FromHours(1));
        await RunWorkerAsync(host, checkMessages: false, removeOrphans: true);
        Assert.AreEqual(1, (await StoredAsync(host)).Count);
        Advance(host, TimeSpan.FromHours(2));
        await RunWorkerAsync(host, checkMessages: false, removeOrphans: true);

        Assert.AreEqual(0, (await StoredAsync(host)).Count);
    }
}
