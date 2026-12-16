#pragma warning disable CA1707, CA2007
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.Mcp;
using static NimBus.WebApp.Tests.Mcp.ApprovalTestHost;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Approval requests are filed only by agents over the operator MCP endpoint, so the inbox
/// listing tells the Web UI whether MCP is on: the deployment serves <c>/mcp</c> and the site
/// Owner's MCP access policy is enabled. The sidebar shows Approvals only then.
/// </summary>
[TestClass]
public class ApprovalsInboxMcpStateTests
{
    private static T Value<T>(ActionResult<T> result)
    {
        Assert.IsNull(result.Result);
        return result.Value!;
    }

    [TestMethod]
    public async Task The_inbox_reports_MCP_on_when_the_deployment_serves_it_and_the_policy_is_enabled()
    {
        await using var host = await StartAsync();

        var list = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("pending")));

        Assert.IsTrue(list.McpEnabled);
    }

    [TestMethod]
    public async Task The_inbox_reports_MCP_off_when_the_site_Owner_turned_MCP_access_off()
    {
        await using var host = await StartAsync(policy: settings => settings.Enabled = false);

        var list = Value(await AsPersonAsync(host, (api, _) => api.GetApprovalsAsync("pending")));

        Assert.IsFalse(list.McpEnabled);
    }

    [TestMethod]
    public async Task The_inbox_reports_MCP_off_when_the_deployment_does_not_serve_it()
    {
        await using var host = await StartAsync();

        var list = Value(await AsPersonAsync(
            host,
            (api, _) => api.GetApprovalsAsync("pending"),
            runtime: new McpOperatorRuntime(McpAuthenticationMode.Disabled, new McpOperatorOptions())));

        Assert.IsFalse(list.McpEnabled);
    }
}
