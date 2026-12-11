#pragma warning disable CA1707, CA2007

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[TestClass]
public sealed class CostVisibilityTests
{
    [TestMethod]
    [DataRow("on", true)]
    [DataRow("ON", true)]
    [DataRow("off", false)]
    [DataRow(" OFF ", false)]
    public void Parse_AcceptsOnAndOff(string value, bool expected)
    {
        Assert.AreEqual(expected, CostVisibilitySelection.Parse(value));
    }

    [TestMethod]
    public void Parse_ReturnsNullWhenUnsetAndRejectsUnknownValues()
    {
        Assert.IsNull(CostVisibilitySelection.Parse(null));
        Assert.IsNull(CostVisibilitySelection.Parse("  "));
        Assert.ThrowsExactly<CommandException>(() => CostVisibilitySelection.Parse("true"));
    }

    [TestMethod]
    public async Task ApplyAsync_OmitsCostVisibilityWhenUnset()
    {
        var azureCli = new RecordingAzureCliRunner();

        await new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli).ApplyAsync(
            new InfrastructureOptions("nimbus", "prod", "rg-nimbus-prod", null, null, "test", ResolverPlan: ResolverPlanChoice.FlexConsumption),
            CancellationToken.None);

        var webAppDeploy = azureCli.Deployments.Last();
        Assert.DoesNotContain(a => a.StartsWith("costVisibility=", StringComparison.Ordinal), webAppDeploy.Arguments);
    }

    [TestMethod]
    public async Task ApplyAsync_PassesCostVisibilityOnToWebAppTemplate()
    {
        var azureCli = new RecordingAzureCliRunner();

        await new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli).ApplyAsync(
            new InfrastructureOptions("nimbus", "prod", "rg-nimbus-prod", null, null, "test", ResolverPlan: ResolverPlanChoice.FlexConsumption, CostVisibility: true),
            CancellationToken.None);

        var webAppDeploy = azureCli.Deployments.Last();
        Assert.Contains("costVisibility=on", webAppDeploy.Arguments);
    }

    [TestMethod]
    public async Task ApplyAsync_PassesCostVisibilityOffAndDeletesRoleAssignment()
    {
        const string principalId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = args =>
                args.Count >= 3 && args[0] == "webapp" && args[1] == "identity" && args[2] == "show"
                    ? principalId
                    : null,
        };

        await new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli).ApplyAsync(
            new InfrastructureOptions("nimbus", "prod", "rg-nimbus-prod", null, null, "test", ResolverPlan: ResolverPlanChoice.FlexConsumption, CostVisibility: false),
            CancellationToken.None);

        var webAppDeploy = azureCli.Deployments.Last();
        Assert.Contains("costVisibility=off", webAppDeploy.Arguments);

        var deleteCmd = azureCli.Commands.FirstOrDefault(c =>
            c.Count >= 3 && c[0] == "role" && c[1] == "assignment" && c[2] == "delete");
        Assert.IsNotNull(deleteCmd, "Expected 'az role assignment delete' to remove Cost Management Reader.");
        Assert.Contains(principalId, deleteCmd);
        Assert.Contains(CostVisibilitySelection.CostManagementReaderRoleId, deleteCmd);
        Assert.Contains("rg-nimbus-prod", deleteCmd);
    }
}
