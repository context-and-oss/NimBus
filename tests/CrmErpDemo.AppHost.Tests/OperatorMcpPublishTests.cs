#pragma warning disable CA1707, CA2007
extern alias AppHost;

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// The operator MCP endpoint on nimbus-ops in the Azure deployment: served through the deployment's
/// Entra MCP registration, with agent keys, only when the deploy supplies that registration.
/// </summary>
[TestClass]
public sealed class OperatorMcpPublishTests
{
    [TestMethod]
    public async Task Without_the_parameters_nimbus_ops_gets_no_MCP_settings()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish"]);

        var environment = await AppHostEnvironment.Of(builder, "nimbus-ops");

        Assert.IsFalse(environment.Keys.Any(k => k.StartsWith("NimBus__Mcp__", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task With_the_parameters_nimbus_ops_serves_MCP_through_Entra_and_agent_keys()
    {
        await using var builder = await DistributedApplicationTestingBuilder.CreateAsync<AppHost::Projects.CrmErpDemo_AppHost>(
            ["--operation", "publish", "--Parameters:ops-mcp-tenant-id=tenant", "--Parameters:ops-mcp-client-id=client"]);

        var environment = await AppHostEnvironment.Of(builder, "nimbus-ops");

        Assert.AreEqual("true", environment["NimBus__Mcp__Enabled"]);
        Assert.AreEqual("ops-mcp-tenant-id", ((ParameterResource)environment["NimBus__Mcp__Entra__TenantId"]).Name);
        Assert.AreEqual("ops-mcp-client-id", ((ParameterResource)environment["NimBus__Mcp__Entra__ClientId"]).Name);
        Assert.AreEqual("true", environment["NimBus__Mcp__AgentKeys__Enabled"]);
        Assert.IsFalse(
            environment.ContainsKey("NimBus__Mcp__EnableForLocalDevelopment"),
            "The local sign-in bypass doesn't exist in Azure.");
    }
}
