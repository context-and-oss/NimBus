#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services.Approvals;
using static NimBus.WebApp.Tests.Mcp.ApprovalTestHost;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Filing and reading approval requests over MCP. What NimBus refuses,
/// with the reason a caller branches on; that a refusal stores nothing; the key that finds only
/// its own caller's request; and who may file.
/// </summary>
[TestClass]
public class OperatorApprovalToolsTests
{
    // ───────── Filing ─────────

    [TestMethod]
    public async Task A_request_is_filed_pending_with_the_bound_evidence_source_and_three_days_to_decide()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var readAt = DateTime.UtcNow.AddMinutes(-3);

        var result = await CallAsync(client, "nimbus_request_approval", Request(fields:
        [
            Field("$.CountryCode", "Not an ISO 3166 code.", evidence: "DK", readAtUtc: readAt.ToString("o")),
            Field("$.Employees", "Negative in the source."),
        ]));

        Assert.AreEqual("Pending", result.GetProperty("state").GetString());
        Assert.IsFalse(result.GetProperty("replayed").GetBoolean());
        Assert.AreEqual(Crm, result.GetProperty("endpointId").GetString());
        Assert.AreEqual("evt-1", result.GetProperty("eventId").GetString());
        Assert.AreEqual("err-evt-1", result.GetProperty("messageId").GetString());
        StringAssert.Contains(result.GetProperty("webUiUrl").GetString(), "/Approvals?open=", StringComparison.Ordinal);

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(result.GetProperty("requestId").GetString(), stored.RequestId);
        Assert.AreEqual(ApprovalRequestState.Pending, stored.State);
        Assert.AreEqual(EventType, stored.EventTypeId);
        Assert.AreEqual("sess-evt-1", stored.SessionId);
        Assert.AreEqual(TimeSpan.FromHours(72), stored.ExpiresAtUtc - stored.CreatedAtUtc);
        Assert.AreEqual(result.GetProperty("expiresAtUtc").GetDateTime(), stored.ExpiresAtUtc);
        Assert.AreEqual(stored.ExpiresAtUtc + ApprovalRequestService.Retention, stored.PurgeAtUtc);

        // The caller named no source: NimBus attached the one the Owner bound to the path.
        var country = stored.Fields.Single(f => f.Path == "$.CountryCode");
        Assert.AreEqual("customer", country.EvidenceEntity);
        Assert.AreEqual("country", country.EvidenceField);
        Assert.AreEqual("$.AccountId", country.EvidenceRecordPath);
        Assert.AreEqual("DK", country.EvidenceValue);
        Assert.AreEqual(readAt, country.EvidenceReadAtUtc);
        var employees = stored.Fields.Single(f => f.Path == "$.Employees");
        Assert.IsNull(employees.EvidenceValue);
        Assert.IsNull(employees.EvidenceEntity);

        // Audited with the paths, never a value.
        var audit = host.Get<McpTestHost.RecordingAuditLog>().Rows.Single(r => r.Type == MessageAuditType.ApprovalRequested);
        Assert.IsFalse(audit.Denied);
        StringAssert.Contains(audit.Data, stored.RequestId, StringComparison.Ordinal);
        StringAssert.Contains(audit.Data, "$.CountryCode", StringComparison.Ordinal);
        Assert.IsFalse(audit.Data!.Contains("\"DK\"", StringComparison.Ordinal), audit.Data);

        // It changed no message and somebody was told.
        Assert.AreEqual(0, host.Get<McpTestHost.RecordingManagerClient>().Sent.Count);
        CollectionAssert.AreEqual(new[] { stored.RequestId }, host.Get<RecordingNotifier>().Told.ToList());
    }

    [TestMethod]
    public async Task The_endpoint_owners_expiry_is_used()
    {
        await using var host = await StartAsync();
        await SetSettingsAsync(host, expiryHours: 6);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        await FileAsync(client);

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual(TimeSpan.FromHours(6), stored.ExpiresAtUtc - stored.CreatedAtUtc);
    }

    [TestMethod]
    public async Task A_path_is_stored_in_the_payloads_spelling_whatever_case_the_caller_used()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        await FileAsync(client, fields: Field("$.countrycode"));

        Assert.AreEqual("$.CountryCode", (await StoredAsync(host)).Single().Fields.Single().Path);
    }

    [TestMethod]
    public async Task A_failed_notification_does_not_fail_the_request()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        host.Get<RecordingNotifier>().Fail = true;
        await using var client = await host.CreateClientAsync();

        await FileAsync(client);

        Assert.AreEqual(1, (await StoredAsync(host)).Count);
    }

    // ───────── What NimBus refuses, and that nothing is stored ─────────

    [TestMethod]
    [DataRow("$.CreditLimit", DisplayName = "not on the Owner's list")]
    [DataRow("$.Email", DisplayName = "sensitive, even when listed")]
    [DataRow("$.Address", DisplayName = "an object, even when listed")]
    [DataRow("$.Tags", DisplayName = "a list, even when listed")]
    [DataRow("$.NoSuchField", DisplayName = "not in the payload, even when listed")]
    [DataRow("$.Address[0]", DisplayName = "not a dotted path")]
    public async Task A_path_that_is_not_correctable_is_refused_with_the_reason_and_nothing_is_stored(string path)
    {
        await using var host = await StartAsync();
        // The store holds what a validating write would have refused: the request checks again.
        await SetSettingsAsync(host, null,
            new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.Email" },
            new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.Address" },
            new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.Tags" },
            new CorrectionSetting { EventTypeId = EventType, PayloadPath = "$.NoSuchField" });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_request_approval", Request(fields: [Field("$.CountryCode"), Field(path)]), "ActionNotAllowed");

        StringAssert.Contains(error, $"[ActionNotAllowed] reason=path_not_correctable; path={path}; ", StringComparison.Ordinal);
        Assert.AreEqual(0, (await StoredAsync(host)).Count);
        Assert.AreEqual(0, host.Get<RecordingNotifier>().Told.Count);
    }

    [TestMethod]
    public async Task A_path_listed_for_another_event_type_is_not_correctable()
    {
        await using var host = await StartAsync(settings: false);
        await host.Get<InMemoryMessageStore>().SetEndpointMetadata(new EndpointMetadata
        {
            EndpointId = Crm,
            CorrectionSettings = [new CorrectionSetting { EventTypeId = "SomethingElse", PayloadPath = "$.CountryCode" }],
        });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_request_approval", Request(), "ActionNotAllowed");

        StringAssert.Contains(error, "reason=path_not_correctable;", StringComparison.Ordinal);
        Assert.AreEqual(0, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task Nothing_can_be_filed_until_an_owner_lists_a_field()
    {
        await using var host = await StartAsync(settings: false);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_request_approval", Request(), "ActionNotAllowed");

        StringAssert.Contains(error, "reason=path_not_correctable; path=$.CountryCode;", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Evidence_for_a_field_with_no_bound_source_is_refused_with_the_reason_and_nothing_is_stored()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_request_approval",
            Request(fields: [Field("$.Employees", evidence: "250")]), "ActionNotAllowed");

        StringAssert.Contains(error, "[ActionNotAllowed] reason=evidence_not_bound; path=$.Employees; ", StringComparison.Ordinal);
        Assert.AreEqual(0, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task A_second_request_for_a_message_names_the_pending_one_its_client_and_whether_it_is_the_callers()
    {
        await using var host = await StartAsync(entra: true, policy: p => p.AllowWorkloadApprovalRequests = true);
        await SeedFailureAsync(host);
        var mine = McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null, oid: "agent-1", azp: "client-1");
        var theirs = McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null, oid: "agent-2", azp: "client-2");
        await using var first = await host.CreateClientAsync(mine);
        await using var second = await host.CreateClientAsync(theirs);
        var pending = await FileAsync(first);

        var other = await ErrorAsync(second, "nimbus_request_approval", Request(), "ActionNotAllowed");
        var own = await ErrorAsync(first, "nimbus_request_approval", Request(), "ActionNotAllowed");

        StringAssert.Contains(other, $"[ActionNotAllowed] reason=request_pending; requestId={pending}; clientId=client-1; yours=false; ", StringComparison.Ordinal);
        StringAssert.Contains(own, $"[ActionNotAllowed] reason=request_pending; requestId={pending}; clientId=client-1; yours=true; ", StringComparison.Ordinal);
        Assert.AreEqual(1, (await StoredAsync(host)).Count);

        // The refusal's id is readable by the caller that got it.
        var read = await CallAsync(second, "nimbus_get_approval", new() { ["requestId"] = pending });
        Assert.AreEqual("Pending", read.GetProperty("state").GetString());
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Completed)]
    [DataRow(ResolutionStatus.Pending)]
    [DataRow(ResolutionStatus.Deferred)]
    public async Task A_message_that_is_no_longer_failed_is_stale_and_nothing_is_stored(ResolutionStatus status)
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host, status: status);
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_request_approval", Request(), "StaleMessage");

        StringAssert.Contains(error, "Nothing was filed.", StringComparison.Ordinal);
        Assert.AreEqual(0, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    [DataRow(ResolutionStatus.DeadLettered)]
    [DataRow(ResolutionStatus.Unsupported)]
    public async Task A_dead_lettered_or_unsupported_message_takes_a_request(ResolutionStatus status)
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host, status: status);
        await using var client = await host.CreateClientAsync();

        await FileAsync(client);

        Assert.AreEqual(1, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task A_message_whose_latest_attempt_is_not_the_one_the_caller_read_is_stale()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host, attempt: "err-2");
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_request_approval", Request(messageId: "err-1"), "StaleMessage");

        StringAssert.Contains(error, "later attempt", StringComparison.Ordinal);
        Assert.AreEqual(0, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task A_classification_recorded_after_the_caller_read_the_message_does_not_make_it_stale()
    {
        // Revision 7: the request names the attempt, not the full message version, which changes
        // with every write to the row.
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        var store = host.Get<InMemoryMessageStore>();
        var row = (await store.GetEvent(Crm, "evt-1"))!;
        row.UpdatedAt = row.UpdatedAt.AddSeconds(30);
        await store.UploadFailedMessage("evt-1", row.SessionId!, Crm, row);
        await using var client = await host.CreateClientAsync();

        await FileAsync(client);

        Assert.AreEqual(1, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task An_unknown_message_answers_like_the_other_tools()
    {
        await using var host = await StartAsync();
        await using var client = await host.CreateClientAsync();

        await ErrorAsync(client, "nimbus_request_approval", Request(eventId: "no-such-event"), "MessageNotFound");
        await ErrorAsync(client, "nimbus_request_approval", new(Request()) { ["endpointId"] = "BillingEndpoint" }, "EndpointNotFound");
    }

    [TestMethod]
    public async Task A_malformed_request_is_refused_and_nothing_is_stored()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        var cases = new (string Name, Dictionary<string, object?> Arguments)[]
        {
            ("a key that is no GUID", new(Request()) { ["idempotencyKey"] = "not-a-guid" }),
            ("no fields", new(Request()) { ["fields"] = Array.Empty<object>() }),
            ("too many fields", new(Request()) { ["fields"] = Enumerable.Range(0, 21).Select(_ => (object)Field("$.CountryCode")).ToArray() }),
            ("no summary", Request(summary: " ")),
            ("a summary that is too long", Request(summary: new string('x', 1001))),
            ("a summary with control characters", Request(summary: "wrong\u0001value")),
            ("a summary with a stack trace", Request(summary: "It failed.\n   at Crm.Mapper.Map(Customer c) in Mapper.cs:line 4")),
            ("a field without a reason", Request(fields: Field("$.CountryCode", reason: ""))),
            ("a reason that is too long", Request(fields: Field("$.CountryCode", reason: new string('x', 501)))),
            ("evidence that is too long", Request(fields: Field("$.CountryCode", evidence: new string('x', 501)))),
            ("evidence without a read time", Request(fields: new Dictionary<string, object?>
            {
                ["path"] = "$.CountryCode", ["reason"] = "r", ["evidence"] = new Dictionary<string, object?> { ["value"] = "DK" },
            })),
            ("a read time that is no time", Request(fields: Field("$.CountryCode", evidence: "DK", readAtUtc: "yesterday"))),
            ("a read time in the future", Request(fields: Field("$.CountryCode", evidence: "DK", readAtUtc: DateTime.UtcNow.AddHours(2).ToString("o")))),
            ("the same field twice", Request(fields: [Field("$.CountryCode"), Field("$.countryCode")])),
            ("no message id", new(Request()) { ["messageId"] = " " }),
        };

        foreach (var (name, arguments) in cases)
        {
            var result = await client.CallToolAsync("nimbus_request_approval", arguments);
            Assert.IsTrue(result.IsError == true, name);
            StringAssert.Contains(ErrorText(result), "[InvalidArgument]", StringComparison.Ordinal, name);
        }

        Assert.AreEqual(0, (await StoredAsync(host)).Count);
    }

    [TestMethod]
    public async Task Free_text_and_evidence_are_scrubbed_of_the_messages_sensitive_values_and_of_credentials()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        await CallAsync(client, "nimbus_request_approval", Request(
            summary: "The contact jane@example.com has the wrong country. Password=hunter2 was in the note.",
            fields: Field("$.CountryCode", reason: "Mail from jane@example.com says Denmark.", evidence: "DK (jane@example.com)")));

        var stored = (await StoredAsync(host)).Single();
        Assert.IsFalse(stored.Summary.Contains("jane@example.com", StringComparison.Ordinal), stored.Summary);
        Assert.IsFalse(stored.Summary.Contains("hunter2", StringComparison.Ordinal), stored.Summary);
        StringAssert.Contains(stored.Summary, "***", StringComparison.Ordinal);
        Assert.IsFalse(stored.Fields[0].Reason.Contains("jane@example.com", StringComparison.Ordinal));
        Assert.AreEqual("DK (***)", stored.Fields[0].EvidenceValue);
    }

    [TestMethod]
    public async Task Text_is_scrubbed_of_the_sensitive_values_in_a_dictionary()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host, payload: """{"AccountId":"A-1","CountryCode":"XX","Contacts":{"buyer":{"Name":"Jane Roe","Role":"buyer"},"owner":{"Name":"Jane Roe","Role":"owner"}}}""");
        await using var client = await host.CreateClientAsync();

        await CallAsync(client, "nimbus_request_approval", Request(
            summary: "Jane Roe, the buyer, has the wrong country.",
            fields: Field("$.CountryCode", reason: "Jane Roe says Denmark.", evidence: "DK (Jane Roe)")));

        var stored = (await StoredAsync(host)).Single();
        Assert.AreEqual("***, the buyer, has the wrong country.", stored.Summary);
        Assert.AreEqual("*** says Denmark.", stored.Fields[0].Reason);
        Assert.AreEqual("DK (***)", stored.Fields[0].EvidenceValue);
    }

    // ───────── Idempotency and the key lookup ─────────

    [TestMethod]
    public async Task Repeating_the_key_returns_the_same_request_whatever_its_state()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid().ToString();
        var arguments = Request(key);
        var first = await CallAsync(client, "nimbus_request_approval", arguments);
        var id = first.GetProperty("requestId").GetString()!;

        var again = await CallAsync(client, "nimbus_request_approval", arguments);
        await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new() { Note = "Not this field." }));
        var afterDecision = await CallAsync(client, "nimbus_request_approval", arguments);

        Assert.AreEqual(id, again.GetProperty("requestId").GetString());
        Assert.IsTrue(again.GetProperty("replayed").GetBoolean());
        Assert.AreEqual("Pending", again.GetProperty("state").GetString());
        Assert.AreEqual(id, afterDecision.GetProperty("requestId").GetString());
        Assert.AreEqual("Rejected", afterDecision.GetProperty("state").GetString());
        Assert.AreEqual(1, (await StoredAsync(host)).Count);
        Assert.AreEqual(1, host.Get<RecordingNotifier>().Told.Count);
    }

    [TestMethod]
    public async Task A_key_reused_with_other_content_is_refused()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid().ToString();
        await CallAsync(client, "nimbus_request_approval", Request(key, fields: Field("$.CountryCode", evidence: "DK")));

        var error = await ErrorAsync(client, "nimbus_request_approval", Request(key, fields: Field("$.CountryCode", evidence: "SE")), "InvalidArgument");

        StringAssert.Contains(error, "other content", StringComparison.Ordinal);
        Assert.AreEqual("DK", (await StoredAsync(host)).Single().Fields[0].EvidenceValue);
    }

    [TestMethod]
    public async Task A_caller_finds_its_own_request_by_its_key_and_no_other_client_does()
    {
        await using var host = await StartAsync(entra: true, policy: p => p.AllowWorkloadApprovalRequests = true);
        await SeedFailureAsync(host);
        var key = Guid.NewGuid().ToString();
        await using var mine = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null, oid: "agent-1", azp: "client-1"));
        await using var otherClient = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null, oid: "agent-1", azp: "client-2"));
        await using var otherCaller = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null, oid: "agent-2", azp: "client-1"));
        var id = await FileAsync(mine, key);

        var own = await CallAsync(mine, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        var sameKeyOtherClient = await CallAsync(otherClient, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        var sameKeyOtherCaller = await CallAsync(otherCaller, "nimbus_get_approval", new() { ["idempotencyKey"] = key });
        var nothingFiled = await CallAsync(mine, "nimbus_get_approval", new() { ["idempotencyKey"] = Guid.NewGuid().ToString() });

        Assert.IsTrue(own.GetProperty("found").GetBoolean());
        Assert.AreEqual(id, own.GetProperty("requestId").GetString());
        Assert.AreEqual("Pending", own.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, own.GetProperty("operationId").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, own.GetProperty("note").ValueKind);
        Assert.IsTrue(own.GetProperty("expiresAtUtc").GetDateTime() > DateTime.UtcNow.AddDays(2));

        foreach (var absent in new[] { sameKeyOtherClient, sameKeyOtherCaller, nothingFiled })
        {
            // An answer, not a refusal: the caller can tell "never arrived" from "cannot be read".
            Assert.IsFalse(absent.GetProperty("found").GetBoolean());
            Assert.AreEqual("No request under this key.", absent.GetProperty("detail").GetString());
            Assert.AreEqual(JsonValueKind.Null, absent.GetProperty("requestId").ValueKind);
            Assert.AreEqual(JsonValueKind.Null, absent.GetProperty("state").ValueKind);
        }
    }

    [TestMethod]
    public async Task A_caller_finds_its_request_by_key_in_any_state_with_the_note()
    {
        await using var host = await StartAsync();
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();
        var key = Guid.NewGuid().ToString();
        var id = await FileAsync(client, key);
        await AsPersonAsync(host, (api, _) => api.PostApprovalRejectAsync(id, new() { Note = "The CRM is right; fix the ERP." }));

        var read = await CallAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = key });

        Assert.AreEqual("Rejected", read.GetProperty("state").GetString());
        Assert.AreEqual("The CRM is right; fix the ERP.", read.GetProperty("note").GetString());
        Assert.AreEqual(JsonValueKind.Null, read.GetProperty("operationId").ValueKind);
        Assert.AreNotEqual(JsonValueKind.Null, read.GetProperty("decidedAtUtc").ValueKind);
    }

    [TestMethod]
    public async Task Reading_takes_exactly_one_of_the_id_and_the_key_and_an_unknown_id_is_an_error()
    {
        await using var host = await StartAsync();
        await using var client = await host.CreateClientAsync();

        await ErrorAsync(client, "nimbus_get_approval", new(), "InvalidArgument");
        await ErrorAsync(client, "nimbus_get_approval", new() { ["requestId"] = "abc", ["idempotencyKey"] = Guid.NewGuid().ToString() }, "InvalidArgument");
        await ErrorAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = "not-a-guid" }, "InvalidArgument");
        var unknown = await ErrorAsync(client, "nimbus_get_approval", new() { ["requestId"] = "0123456789abcdef0123456789abcdef" }, "InvalidArgument");
        StringAssert.Contains(unknown, "that you can read", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_request_on_an_endpoint_the_caller_cannot_read_answers_like_a_missing_one_by_id()
    {
        await using var host = await StartAsync();
        await host.Get<InMemoryMessageStore>().TryCreateApprovalRequest(new ApprovalRequest
        {
            RequestId = "ffffffffffffffffffffffffffffffff",
            EndpointId = "BillingEndpoint",
            EventId = "evt-9",
            State = ApprovalRequestState.Pending,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1),
            PurgeAtUtc = DateTime.UtcNow.AddDays(31),
        });
        await using var client = await host.CreateClientAsync();

        var error = await ErrorAsync(client, "nimbus_get_approval", new() { ["requestId"] = "ffffffffffffffffffffffffffffffff" }, "InvalidArgument");

        StringAssert.Contains(error, "that you can read", StringComparison.Ordinal);
    }

    // ───────── Access ─────────

    [TestMethod]
    [DataRow(true, true, true, true, DisplayName = "role, switch and Contributor")]
    [DataRow(false, true, true, false, DisplayName = "no role")]
    [DataRow(true, false, true, false, DisplayName = "switch off")]
    [DataRow(true, true, false, false, DisplayName = "no Contributor on the endpoint")]
    public async Task A_workload_files_only_with_the_role_the_switch_and_contributor_and_a_refusal_is_audited(
        bool role, bool workloadSwitch, bool contributor, bool allowed)
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = contributor }, entra: true,
            policy: p => p.AllowWorkloadApprovalRequests = workloadSwitch);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(
            scopes: null, roles: role ? WorkloadRoles : "Nimbus.Workload.Observe", name: null));

        var result = await client.CallToolAsync("nimbus_request_approval", Request());

        var audit = host.Get<McpTestHost.RecordingAuditLog>().Rows;
        if (allowed)
        {
            Assert.IsFalse(result.IsError == true, ErrorText(result));
            Assert.IsTrue((await StoredAsync(host)).Single().IsWorkload);
            return;
        }

        Assert.IsTrue(result.IsError == true);
        StringAssert.Contains(ErrorText(result), "[PermissionDenied]", StringComparison.Ordinal);
        Assert.AreEqual(0, (await StoredAsync(host)).Count);
        // Refused and audited: by the access policy for the role and the switch, as a denied
        // request for the endpoint role.
        Assert.IsTrue(audit.Any(r => r.Denied && r.Type == (contributor ? MessageAuditType.McpAccessRefused : MessageAuditType.ApprovalRequested)),
            string.Join(", ", audit.Select(r => r.Type)));
    }

    [TestMethod]
    [DataRow("nimbus.observe nimbus.edit", true)]
    [DataRow("nimbus.observe nimbus.resubmit", false)]
    public async Task A_persons_agent_files_with_the_scope_for_payload_edits_whatever_the_workload_switch(string scopes, bool allowed)
    {
        await using var host = await StartAsync(entra: true);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: scopes));

        var result = await client.CallToolAsync("nimbus_request_approval", Request());

        Assert.AreEqual(allowed, result.IsError != true, ErrorText(result));
        if (allowed)
            Assert.IsFalse((await StoredAsync(host)).Single().IsWorkload);
        else
            StringAssert.Contains(ErrorText(result), "Nimbus.Workload.RequestApproval", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task A_stale_cached_grant_does_not_file_and_the_refusal_is_audited_as_a_denied_request()
    {
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = true, ContributorFresh = false });
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync();

        await ErrorAsync(client, "nimbus_request_approval", Request(), "PermissionDenied");

        Assert.AreEqual(0, (await StoredAsync(host)).Count);
        var denied = host.Get<McpTestHost.RecordingAuditLog>().Rows.Single(r => r.Type == MessageAuditType.ApprovalRequested);
        Assert.IsTrue(denied.Denied);
    }

    [TestMethod]
    public async Task A_hidden_endpoint_and_one_off_the_change_list_take_no_request()
    {
        await using var hidden = await StartAsync(policy: p =>
        {
            p.Endpoints.Visibility = McpEndpointVisibility.AllExcept;
            p.Endpoints.Hidden = [Crm];
        });
        await SeedFailureAsync(hidden);
        await using var hiddenClient = await hidden.CreateClientAsync();
        await ErrorAsync(hiddenClient, "nimbus_request_approval", Request(), "EndpointNotFound");

        await using var readOnly = await StartAsync(policy: p =>
        {
            p.Endpoints.Changes = McpChangeScope.Listed;
            p.Endpoints.ChangeOn = ["ErpEndpoint"];
        });
        await SeedFailureAsync(readOnly);
        await using var readOnlyClient = await readOnly.CreateClientAsync();
        await ErrorAsync(readOnlyClient, "nimbus_request_approval", Request(), "PermissionDenied");
        Assert.AreEqual(0, (await StoredAsync(readOnly)).Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Capabilities_say_whether_the_caller_may_request_approvals(bool workloadSwitch)
    {
        await using var host = await StartAsync(entra: true, policy: p => p.AllowWorkloadApprovalRequests = workloadSwitch);
        await SeedFailureAsync(host);
        await using var client = await host.CreateClientAsync(McpTestHost.CreateToken(scopes: null, roles: WorkloadRoles, name: null));

        var capabilities = await CallAsync(client, "nimbus_get_capabilities", new());

        Assert.AreEqual(workloadSwitch, capabilities.GetProperty("caller").GetProperty("canRequestApprovals").GetBoolean());
        var permitted = capabilities.GetProperty("permittedActions").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.AreEqual(workloadSwitch, permitted.Contains("request_approval"));
    }

    [TestMethod]
    [DataRow(ResolutionStatus.Failed, true, true)]
    [DataRow(ResolutionStatus.Completed, true, false)]
    [DataRow(ResolutionStatus.Failed, false, false)]
    public async Task A_messages_eligible_actions_say_whether_a_request_can_be_filed_for_it(ResolutionStatus status, bool contributor, bool eligible)
    {
        // Per message, so per endpoint: the answer ahead of a request.
        await using var host = await StartAsync(new McpTestHost.StubAccess { Contributor = contributor });
        await SeedFailureAsync(host, status: status);
        var row = (await host.Get<InMemoryMessageStore>().GetEvent(Crm, "evt-1"))!;
        // The access policy is loaded by the first MCP request.
        await using var client = await host.CreateClientAsync();
        await client.ListToolsAsync();

        using var scope = host.Get<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>().CreateScope();
        var actions = await Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<NimBus.WebApp.Mcp.Operations.OperatorActionAccess>(scope.ServiceProvider)
            .EligibleActionsAsync(row, Crm, classificationAvailable: false);

        Assert.AreEqual(eligible, actions.Contains("request_approval"), string.Join(", ", actions));
    }

    [TestMethod]
    public async Task Without_an_approval_store_the_tools_say_the_feature_is_unavailable_and_capabilities_say_no()
    {
        await using var host = await StartAsync(configure: services =>
        {
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(NimBus.MessageStore.Abstractions.IApprovalRequestStore)).ToList())
                services.Remove(descriptor);
        }, settings: false);
        await using var client = await host.CreateClientAsync();

        await ErrorAsync(client, "nimbus_request_approval", Request(), "FeatureUnavailable");
        await ErrorAsync(client, "nimbus_get_approval", new() { ["idempotencyKey"] = Guid.NewGuid().ToString() }, "FeatureUnavailable");
        var capabilities = await CallAsync(client, "nimbus_get_capabilities", new());
        Assert.IsFalse(capabilities.GetProperty("caller").GetProperty("canRequestApprovals").GetBoolean());
    }

    [TestMethod]
    public async Task Filing_counts_against_the_request_limit_and_not_the_change_limit()
    {
        // One change per window: a tool that took a change permit would be refused the second time.
        await using var host = await StartAsync(policy: p => p.Limits.MutationsPerWindow = 1);
        await SeedFailureAsync(host, "evt-1");
        await SeedFailureAsync(host, "evt-2");
        await SeedFailureAsync(host, "evt-3");
        await using var client = await host.CreateClientAsync();

        await FileAsync(client, eventId: "evt-1");
        await FileAsync(client, eventId: "evt-2");
        await FileAsync(client, eventId: "evt-3");

        Assert.AreEqual(3, (await StoredAsync(host)).Count);
    }
}
