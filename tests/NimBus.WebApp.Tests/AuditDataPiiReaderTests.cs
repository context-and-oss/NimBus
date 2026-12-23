#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using NimBus.MessageStore;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;
using Roles = NimBus.WebApp.Tests.AuditSearchDataAccessTests.Roles;

namespace NimBus.WebApp.Tests;

/// <summary>
/// The Data of an audit type that can hold message content is returned only to an Owner who is
/// PiiReader too. Every other type's Data is returned to an Owner as before.
/// </summary>
[TestClass]
public class AuditDataPiiReaderTests
{
    private const string Orders = "Orders";

    /// <summary>Types whose Data can hold message content.</summary>
    private static readonly MessageAuditType[] MessageContent =
    [
        MessageAuditType.CompleteHandoff,
        MessageAuditType.FailHandoff,
        MessageAuditType.ResubmitWithChanges,
        MessageAuditType.Compose,
        MessageAuditType.SearchEvents,
    ];

    /// <summary>
    /// Types whose Data holds ids, names, counts, settings or an operator's reason. The alert rule
    /// types also hold the text a rule matches error text with; they follow the rule for that text.
    /// </summary>
    private static readonly MessageAuditType[] NoMessageContent =
    [
        MessageAuditType.Resubmit,
        MessageAuditType.Skip,
        MessageAuditType.Retry,
        MessageAuditType.Comment,
        MessageAuditType.GetEventDetails,
        MessageAuditType.GetEndpointDetails,
        MessageAuditType.EnableEndpoint,
        MessageAuditType.DisableEndpoint,
        MessageAuditType.EnableEndpointSend,
        MessageAuditType.DisableEndpointSend,
        MessageAuditType.PurgeMessages,
        MessageAuditType.ReportEvent,
        MessageAuditType.GrantRole,
        MessageAuditType.RevokeRole,
        MessageAuditType.ManageSubscription,
        MessageAuditType.UpdateHeartbeatSettings,
        MessageAuditType.SendHeartbeatNow,
        MessageAuditType.EnableEndpointHeartbeat,
        MessageAuditType.DisableEndpointHeartbeat,
        MessageAuditType.DeleteStorageContainer,
        MessageAuditType.ReconcileStalePending,
        MessageAuditType.FailureClassified,
        MessageAuditType.UpdateIntelligenceSettings,
        MessageAuditType.UpdateSimulationSettings,
        MessageAuditType.ControlSimulation,
        MessageAuditType.UpdateSimulationConfig,
        MessageAuditType.AcknowledgeEndpoint,
        MessageAuditType.ClearEndpointAcknowledgement,
        MessageAuditType.UpdateAuditSettings,
        MessageAuditType.CommandNotSent,
        MessageAuditType.UpdateMcpSettings,
        MessageAuditType.McpAccessRefused,
        MessageAuditType.AgentApiKeyCreated,
        MessageAuditType.AgentApiKeyRevoked,
        MessageAuditType.AgentApiKeyRemoved,
        MessageAuditType.CopyEndpointData,
        MessageAuditType.ChangeSessionState,
        MessageAuditType.DashboardTokenCreated,
        MessageAuditType.DashboardTokenRevoked,
        MessageAuditType.DashboardTokenRemoved,
        MessageAuditType.UpdateEndpointMetadata,
        MessageAuditType.ReprocessDeferred,
        MessageAuditType.AlertRuleCreated,
        MessageAuditType.AlertRuleUpdated,
        MessageAuditType.AlertRuleDeleted,
        MessageAuditType.EraseEvent,
        MessageAuditType.ApprovalRequested,
        MessageAuditType.ApprovalDecided,
        MessageAuditType.AlertSubscriptionCreated,
        MessageAuditType.AlertSubscriptionDeleted,
    ];

    private static IEnumerable<object[]> EveryType() => Enum.GetValues<MessageAuditType>().Select(t => new object[] { t });

    [TestMethod]
    public void Every_audit_type_is_on_exactly_one_side()
    {
        var undecided = Enum.GetValues<MessageAuditType>().Except(MessageContent).Except(NoMessageContent).ToList();

        Assert.AreEqual(0, undecided.Count,
            "Decide whether the Data of these audit types can hold message content. If it can, add them to AuditDataPolicy "
            + $"and to {nameof(MessageContent)}; if not, to {nameof(NoMessageContent)}: {string.Join(", ", undecided)}");
        Assert.AreEqual(0, MessageContent.Intersect(NoMessageContent).Count());
    }

    [TestMethod]
    [DynamicData(nameof(EveryType))]
    public async Task Owner_without_PiiReader_gets_data_unless_the_type_can_hold_message_content(MessageAuditType type)
    {
        var expected = MessageContent.Contains(type) ? null : Data(type);

        Assert.AreEqual(expected, (await SearchAsync(type, Roles.OnEndpoint(Orders, AccessRole.Owner), Orders)).Data, "endpoint Owner");
        Assert.AreEqual(expected, (await SearchAsync(type, Roles.Site(AccessRole.Owner), Orders)).Data, "site Owner, one endpoint");
        Assert.AreEqual(expected, (await SearchAsync(type, Roles.Site(AccessRole.Owner), null)).Data, "site Owner, every endpoint");
    }

    [TestMethod]
    [DynamicData(nameof(EveryType))]
    public async Task Owner_with_PiiReader_gets_data_of_every_type(MessageAuditType type)
    {
        Assert.AreEqual(Data(type), (await SearchAsync(type, WithPii(Roles.OnEndpoint(Orders, AccessRole.Owner)), Orders)).Data);
        Assert.AreEqual(Data(type), (await SearchAsync(type, WithPii(Roles.Site(AccessRole.Owner)), Orders)).Data);
        Assert.AreEqual(Data(type), (await SearchAsync(type, WithPii(Roles.Site(AccessRole.Owner)), null)).Data);
    }

    [TestMethod]
    [DynamicData(nameof(EveryType))]
    public async Task Reader_gets_no_data_with_or_without_PiiReader(MessageAuditType type)
    {
        Assert.IsNull((await SearchAsync(type, Roles.OnEndpoint(Orders, AccessRole.Reader), Orders)).Data);
        Assert.IsNull((await SearchAsync(type, WithPii(Roles.OnEndpoint(Orders, AccessRole.Reader)), Orders)).Data);
    }

    [TestMethod]
    public async Task Row_without_its_data_keeps_every_other_field()
    {
        var without = await SearchAsync(MessageAuditType.FailHandoff, Roles.OnEndpoint(Orders, AccessRole.Owner), Orders);
        var with = await SearchAsync(MessageAuditType.FailHandoff, WithPii(Roles.OnEndpoint(Orders, AccessRole.Owner)), Orders);

        Assert.IsNull(without.Data);
        Assert.AreEqual("evt-1", without.EventId);
        Assert.AreEqual("alice", without.AuditorName);
        Assert.AreEqual("a comment", without.Comment);
        Assert.IsTrue(without.AccessDenied);
        with.Data = null;
        Assert.AreEqual(JsonConvert.SerializeObject(with), JsonConvert.SerializeObject(without));
    }

    private static readonly DateTime Timestamp = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private static string Data(MessageAuditType type) => $"{{\"row\":\"{type}\"}}";

    private static Roles WithPii(Roles roles)
    {
        roles.Pii = true;
        return roles;
    }

    private static async Task<AuditEntry> SearchAsync(MessageAuditType type, Roles roles, string? endpointId)
    {
        var store = new InMemoryMessageStore();
        await store.StoreMessageAudit("evt-1", new MessageAuditEntity
        {
            AuditorName = "alice",
            AuditTimestamp = Timestamp,
            AuditType = type,
            Comment = "a comment",
            AccessDenied = true,
            Data = Data(type),
        }, Orders, "OrderPlaced");

        var result = await new AuditImplementation(store, roles).PostAuditsSearchAsync(
            new AuditSearchRequest { Filter = new AuditSearchFilter { EndpointId = endpointId } });

        Assert.IsNotNull(result.Value, $"Expected 200, got {result.Result?.GetType().Name}");
        return result.Value.Audits.Single();
    }
}
