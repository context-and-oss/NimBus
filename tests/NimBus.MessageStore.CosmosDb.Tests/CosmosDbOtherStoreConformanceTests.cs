#pragma warning disable CA1707, CA2007
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;

namespace NimBus.MessageStore.CosmosDb.Tests;

[TestClass]
public sealed class CosmosDbSubscriptionStoreTests : SubscriptionStoreConformanceTests
{
    protected override ISubscriptionStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbSubscriptionNotificationStoreTests : SubscriptionNotificationStoreConformanceTests
{
    protected override ISubscriptionStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();

    protected override ISubscriptionNotificationStore NotificationStoreFor(ISubscriptionStore store)
        => (ISubscriptionNotificationStore)store;
}

[TestClass]
public sealed class CosmosDbEndpointMetadataStoreTests : EndpointMetadataStoreConformanceTests
{
    protected override IEndpointMetadataStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbMetricsStoreTests : MetricsStoreConformanceTests
{
    protected override INimBusMessageStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbMonitorMetricsStoreTests : MonitorMetricsStoreConformanceTests
{
    protected override INimBusMessageStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbDashboardTokenStoreTests : DashboardTokenStoreConformanceTests
{
    protected override IDashboardTokenStore CreateStore()
        => (IDashboardTokenStore)CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbEventSchemaStoreConformanceTests : EventSchemaStoreConformanceTests
{
    protected override IEventSchemaStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbAccessControlStoreConformanceTests : AccessControlStoreConformanceTests
{
    protected override IAccessControlStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbServiceHealthStoreConformanceTests : ServiceHealthStoreConformanceTests
{
    protected override IServiceHealthStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbEndpointAcknowledgementStoreConformanceTests : EndpointAcknowledgementStoreConformanceTests
{
    protected override IEndpointAcknowledgementStore CreateStore()
        => CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbHeartbeatHistoryStoreConformanceTests : HeartbeatHistoryStoreConformanceTests
{
    protected override IHeartbeatHistoryStore CreateStore()
        => (IHeartbeatHistoryStore)CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbOperatorOperationStoreTests : OperatorOperationStoreConformanceTests
{
    protected override IOperatorOperationStore CreateStore()
        => (IOperatorOperationStore)CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbAlertRuleStoreTests : AlertRuleStoreConformanceTests
{
    // One database shared by every run with no reset: the lease outlives a test.
    protected override bool SharesEvaluatorLease => true;

    protected override IAlertRuleStore CreateStore()
        => (IAlertRuleStore)CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbAlertSignalStoreTests : AlertSignalStoreConformanceTests
{
    protected override IAlertSignalStore CreateStore()
        => (IAlertSignalStore)CosmosDbStoreTestHarness.CreateStore();
}

[TestClass]
public sealed class CosmosDbApprovalRequestStoreTests : ApprovalRequestStoreConformanceTests
{
    protected override IApprovalRequestStore CreateStore()
        => (IApprovalRequestStore)CosmosDbStoreTestHarness.CreateStore();
}
