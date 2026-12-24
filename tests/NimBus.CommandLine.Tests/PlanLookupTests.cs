#pragma warning disable CA1707, CA2007

using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Plan-size protection: when the resource group's resource list shows an existing target
/// App Service Plan (<c>Microsoft.Web/serverfarms</c>) whose size cannot be read, and the
/// caller did not pass the option for that plan, <c>nb infra apply</c> stops before writing
/// tags or deploying. Each target plan is checked on its own; unrelated plans never matter;
/// absent plans, new groups, and explicit options proceed as before.
/// </summary>
[TestClass]
public sealed class PlanLookupTests
{
    private const string ManagementPlan = "asp-nimbus-dev-management";
    private const string CorePlan = "asp-nimbus-dev-core";
    private const string PlanResourceType = "Microsoft.Web/serverfarms";

    [TestMethod]
    public async Task ApplyAsync_RequestsResourceTypeInResourceListQuery()
    {
        var cli = new RecordingAzureCliRunner();

        await Deployer(cli).ApplyAsync(Options(), CancellationToken.None);

        var resourceList = cli.Commands.Single(c => c is ["resource", "list", ..]);
        var query = QueryOf(resourceList);
        Assert.Contains("type:type", query, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("command-fails")]
    [DataRow("blank")]
    [DataRow("malformed")]
    [DataRow("object")]
    [DataRow("plan-missing")]
    [DataRow("sku-null")]
    [DataRow("sku-blank")]
    [DataRow("sku-missing")]
    public async Task ApplyAsync_StopsWhenExistingManagementPlanSkuCannotBeRead(string fault)
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: fault,
            planListJson: FaultyManagementPlanAnswer(fault));

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cli).ApplyAsync(Options(), CancellationToken.None));

        Assert.Contains(ManagementPlan, error.Message, StringComparison.Ordinal);
        Assert.Contains("--management-plan-sku", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("plan-secret-marker", error.Message, StringComparison.Ordinal);
        if (fault == "command-fails")
        {
            Assert.Contains("permission denied", error.Message, StringComparison.Ordinal);
            Assert.Contains("exit code 1", error.Message, StringComparison.Ordinal);
        }

        Assert.IsEmpty(cli.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), cli.Commands);
    }

    [TestMethod]
    [DataRow("command-fails")]
    [DataRow("blank")]
    [DataRow("malformed")]
    [DataRow("object")]
    [DataRow("plan-missing")]
    [DataRow("tier-null")]
    [DataRow("tier-blank")]
    [DataRow("tier-missing")]
    public async Task ApplyAsync_StopsWhenExistingCorePlanTierCannotBeRead(string fault)
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = CorePlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: fault,
            planListJson: FaultyCorePlanAnswer(fault));

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cli).ApplyAsync(Options(), CancellationToken.None));

        Assert.Contains(CorePlan, error.Message, StringComparison.Ordinal);
        Assert.Contains("--resolver-plan", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("plan-secret-marker", error.Message, StringComparison.Ordinal);
        if (fault == "command-fails")
        {
            Assert.Contains("permission denied", error.Message, StringComparison.Ordinal);
            Assert.Contains("exit code 1", error.Message, StringComparison.Ordinal);
        }

        Assert.IsEmpty(cli.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), cli.Commands);
    }

    [TestMethod]
    public async Task ApplyAsync_StopsBeforeRecordingTagsWhenExistingPlanCannotBeRead()
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cli).ApplyAsync(Options() with { ResourceNamePostFix = "avk" }, CancellationToken.None));

        Assert.IsEmpty(cli.Deployments);
        Assert.DoesNotContain(c => c.Contains("tag") && c.Contains("update"), cli.Commands);
    }

    [TestMethod]
    public async Task ApplyAsync_ProceedsWhenExplicitManagementPlanSkuIsGiven()
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        await Deployer(cli).ApplyAsync(Options(managementPlanSku: "S1"), CancellationToken.None);

        Assert.AreEqual("S1", SqlDeploymentFake.Parameter(cli.Deployments[0], "managementPlanSku"));
        Assert.AreEqual("FlexConsumption", SqlDeploymentFake.Parameter(cli.Deployments[0], "resolverPlan"));
    }

    [TestMethod]
    public async Task ApplyAsync_ProceedsWhenExplicitResolverPlanIsGiven()
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = CorePlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        await Deployer(cli).ApplyAsync(Options(resolverPlan: ResolverPlanChoice.ElasticPremium), CancellationToken.None);

        Assert.AreEqual("ElasticPremium", SqlDeploymentFake.Parameter(cli.Deployments[0], "resolverPlan"));
        Assert.AreEqual("B1", SqlDeploymentFake.Parameter(cli.Deployments[0], "managementPlanSku"));
    }

    [TestMethod]
    public async Task ApplyAsync_ProceedsWhenBothExplicitOptionsAreGivenAndLookupFails()
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
                new { name = CorePlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        await Deployer(cli).ApplyAsync(
            Options(managementPlanSku: "P1v3", resolverPlan: ResolverPlanChoice.ElasticPremium),
            CancellationToken.None);

        Assert.AreEqual("P1v3", SqlDeploymentFake.Parameter(cli.Deployments[0], "managementPlanSku"));
        Assert.AreEqual("ElasticPremium", SqlDeploymentFake.Parameter(cli.Deployments[0], "resolverPlan"));
    }

    [TestMethod]
    public async Task ApplyAsync_StillStopsForUnreadableCorePlanWhenOnlyManagementSkuIsGiven()
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
                new { name = CorePlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cli).ApplyAsync(Options(managementPlanSku: "S1"), CancellationToken.None));

        Assert.Contains(CorePlan, error.Message, StringComparison.Ordinal);
        Assert.Contains("--resolver-plan", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(cli.Deployments);
    }

    [TestMethod]
    public async Task ApplyAsync_StillStopsForUnreadableManagementPlanWhenOnlyResolverPlanIsGiven()
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
                new { name = CorePlan, location = "westeurope", type = PlanResourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cli).ApplyAsync(Options(resolverPlan: ResolverPlanChoice.FlexConsumption), CancellationToken.None));

        Assert.Contains(ManagementPlan, error.Message, StringComparison.Ordinal);
        Assert.Contains("--management-plan-sku", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(cli.Deployments);
    }

    [TestMethod]
    public async Task ApplyAsync_ChecksEachPlanIndependentlyWhenOtherPlanIsHealthy()
    {
        var resources = JsonSerializer.Serialize(new[]
        {
            new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
            new { name = CorePlan, location = "westeurope", type = PlanResourceType },
        });

        const string missingMgmtSkuAnswer = """[{"name":"asp-nimbus-dev-core","skuName":"EP1","tier":"ElasticPremium"},{"name":"asp-nimbus-dev-management","skuName":null,"tier":"Standard"}]""";
        const string missingCoreTierAnswer = """[{"name":"asp-nimbus-dev-management","skuName":"S1","tier":"Standard"},{"name":"asp-nimbus-dev-core","skuName":"EP1","tier":null}]""";

        var cliMissingMgmtSkuWithoutOption = CreateRunner(
            resourceListJson: resources,
            planListFault: null,
            planListJson: missingMgmtSkuAnswer);
        var mgmtError = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cliMissingMgmtSkuWithoutOption).ApplyAsync(Options(), CancellationToken.None));
        Assert.Contains(ManagementPlan, mgmtError.Message, StringComparison.Ordinal);
        Assert.Contains("--management-plan-sku", mgmtError.Message, StringComparison.Ordinal);
        Assert.IsEmpty(cliMissingMgmtSkuWithoutOption.Deployments);

        var cliMissingMgmtSku = CreateRunner(
            resourceListJson: resources,
            planListFault: null,
            planListJson: missingMgmtSkuAnswer);

        await Deployer(cliMissingMgmtSku).ApplyAsync(Options(managementPlanSku: "P1v3"), CancellationToken.None);
        Assert.AreEqual("ElasticPremium", SqlDeploymentFake.Parameter(cliMissingMgmtSku.Deployments[0], "resolverPlan"));
        Assert.AreEqual("P1v3", SqlDeploymentFake.Parameter(cliMissingMgmtSku.Deployments[0], "managementPlanSku"));

        var cliMissingCoreTierWithoutOption = CreateRunner(
            resourceListJson: resources,
            planListFault: null,
            planListJson: missingCoreTierAnswer);
        var coreError = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cliMissingCoreTierWithoutOption).ApplyAsync(Options(), CancellationToken.None));
        Assert.Contains(CorePlan, coreError.Message, StringComparison.Ordinal);
        Assert.Contains("--resolver-plan", coreError.Message, StringComparison.Ordinal);
        Assert.IsEmpty(cliMissingCoreTierWithoutOption.Deployments);

        var cliMissingCoreTier = CreateRunner(
            resourceListJson: resources,
            planListFault: null,
            planListJson: missingCoreTierAnswer);

        await Deployer(cliMissingCoreTier).ApplyAsync(Options(resolverPlan: ResolverPlanChoice.ElasticPremium), CancellationToken.None);
        Assert.AreEqual("ElasticPremium", SqlDeploymentFake.Parameter(cliMissingCoreTier.Deployments[0], "resolverPlan"));
        Assert.AreEqual("S1", SqlDeploymentFake.Parameter(cliMissingCoreTier.Deployments[0], "managementPlanSku"));
    }

    [TestMethod]
    public async Task ApplyAsync_IgnoresUnrelatedBrokenPlansInTheGroup()
    {
        var cliWithTargets = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = PlanResourceType },
                new { name = CorePlan, location = "westeurope", type = PlanResourceType },
                new { name = "asp-unrelated", location = "westeurope", type = PlanResourceType },
            }),
            planListFault: null,
            planListJson: """[null, {"id":"nameless"}, "unexpected", {"name":"asp-unrelated","skuName":"B1","skuName":"S1","tier":null}, {"name":"asp-nimbus-dev-management","skuName":"S1","tier":"Standard"}, {"name":"asp-nimbus-dev-core","skuName":"EP1","tier":"ElasticPremium"}]""");

        await Deployer(cliWithTargets).ApplyAsync(Options(), CancellationToken.None);
        Assert.AreEqual("S1", SqlDeploymentFake.Parameter(cliWithTargets.Deployments[0], "managementPlanSku"));
        Assert.AreEqual("ElasticPremium", SqlDeploymentFake.Parameter(cliWithTargets.Deployments[0], "resolverPlan"));

        var cliWithoutTargets = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = "asp-unrelated", location = "westeurope", type = PlanResourceType },
            }),
            planListFault: null,
            planListJson: """[null, {"name":"asp-unrelated","skuName":null,"tier":null}]""");

        await Deployer(cliWithoutTargets).ApplyAsync(Options(), CancellationToken.None);
        Assert.AreEqual("B1", SqlDeploymentFake.Parameter(cliWithoutTargets.Deployments[0], "managementPlanSku"));
        Assert.AreEqual("FlexConsumption", SqlDeploymentFake.Parameter(cliWithoutTargets.Deployments[0], "resolverPlan"));
    }

    [TestMethod]
    public async Task ApplyAsync_RecordsPlanPresenceBeforeReadingLocation()
    {
        var cli = new RecordingAzureCliRunner
        {
            FailWhen = arguments => IsPlanList(arguments) || arguments is ["rest", ..],
            ErrorFor = arguments => arguments is ["rest", ..]
                ? """ERROR: Not Found({"error":{"code":"ResourceNotFound","message":"The Resource 'Microsoft.Web/sites/webapp-nimbus-dev-management' under resource group 'rg-nimbus-dev' was not found."}})"""
                : "ERROR: (AuthorizationFailed) cannot read plans. AccountKey=plan-secret-marker",
            Responder = arguments => arguments is ["resource", "list", ..]
                ? """[{"name":"asp-nimbus-dev-management","type":"Microsoft.Web/serverfarms","location":"\ud800"}]"""
                : null,
        };

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(cli).ApplyAsync(Options(), CancellationToken.None));

        Assert.Contains(ManagementPlan, error.Message, StringComparison.Ordinal);
        Assert.Contains("--management-plan-sku", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(cli.Deployments);
    }

    [TestMethod]
    [DataRow("Microsoft.Insights/components")]
    [DataRow(null)]
    public async Task ApplyAsync_DoesNotTreatNonPlanResourceWithMatchingNameAsExistingPlan(string? resourceType)
    {
        var cli = CreateRunner(
            resourceListJson: JsonSerializer.Serialize(new[]
            {
                new { name = ManagementPlan, location = "westeurope", type = resourceType },
                new { name = CorePlan, location = "westeurope", type = resourceType },
            }),
            planListFault: "command-fails",
            planListJson: null);

        await Deployer(cli).ApplyAsync(Options(), CancellationToken.None);

        Assert.AreEqual("B1", SqlDeploymentFake.Parameter(cli.Deployments[0], "managementPlanSku"));
        Assert.AreEqual("FlexConsumption", SqlDeploymentFake.Parameter(cli.Deployments[0], "resolverPlan"));
    }

    [TestMethod]
    public async Task ApplyAsync_ProceedsWithDefaultsOnNewEmptyGroupWhenPlanLookupFails()
    {
        var cli = CreateRunner(
            resourceListJson: "[]",
            planListFault: "command-fails",
            planListJson: null);

        await Deployer(cli).ApplyAsync(Options(), CancellationToken.None);

        Assert.AreEqual("B1", SqlDeploymentFake.Parameter(cli.Deployments[0], "managementPlanSku"));
        Assert.AreEqual("FlexConsumption", SqlDeploymentFake.Parameter(cli.Deployments[0], "resolverPlan"));
    }

    private static InfrastructureDeployer Deployer(RecordingAzureCliRunner cli) =>
        new(new CommandContext(Path.GetTempPath()), cli);

    private static InfrastructureOptions Options(
        string? managementPlanSku = null,
        ResolverPlanChoice? resolverPlan = null) =>
        new(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: "westeurope",
            WebAppVersion: "test",
            ResolverPlan: resolverPlan,
            ManagementPlanSku: managementPlanSku);

    private static RecordingAzureCliRunner CreateRunner(string resourceListJson, string? planListFault, string? planListJson) =>
        new()
        {
            FailWhen = arguments => planListFault == "command-fails" && IsPlanList(arguments),
            ErrorFor = arguments => IsPlanList(arguments)
                ? "ERROR: (AuthorizationFailed) cannot read plans. AccountKey=plan-secret-marker"
                : null,
            Responder = arguments =>
                arguments is ["resource", "list", ..] ? resourceListJson
                : IsPlanList(arguments) ? planListJson
                : null,
        };

    private static string? FaultyManagementPlanAnswer(string fault) => fault switch
    {
        "command-fails" => null,
        "blank" => "   ",
        "malformed" => "WARNING: not json",
        "object" => "{}",
        "plan-missing" => """[{"name":"asp-other","skuName":"S1","tier":"Standard"}]""",
        "sku-null" => """[{"name":"asp-nimbus-dev-management","skuName":null,"tier":"Standard"}]""",
        "sku-blank" => """[{"name":"asp-nimbus-dev-management","skuName":"  ","tier":"Standard"}]""",
        "sku-missing" => """[{"name":"asp-nimbus-dev-management","tier":"Standard"}]""",
        _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
    };

    private static string? FaultyCorePlanAnswer(string fault) => fault switch
    {
        "command-fails" => null,
        "blank" => "   ",
        "malformed" => "WARNING: not json",
        "object" => "{}",
        "plan-missing" => """[{"name":"asp-other","skuName":"S1","tier":"Standard"}]""",
        "tier-null" => """[{"name":"asp-nimbus-dev-core","skuName":"EP1","tier":null}]""",
        "tier-blank" => """[{"name":"asp-nimbus-dev-core","skuName":"EP1","tier":"  "}]""",
        "tier-missing" => """[{"name":"asp-nimbus-dev-core","skuName":"EP1"}]""",
        _ => throw new ArgumentOutOfRangeException(nameof(fault), fault, null),
    };

    private static bool IsPlanList(IReadOnlyList<string> arguments) =>
        arguments is ["appservice", "plan", "list", ..];

    private static string QueryOf(IReadOnlyList<string> arguments) =>
        arguments[arguments.ToList().IndexOf("--query") + 1];
}
