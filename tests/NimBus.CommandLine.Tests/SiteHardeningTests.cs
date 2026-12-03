#pragma warning disable CA1707, CA2007

using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Hardening part 0: the Flex Consumption always-ready option, and the low-risk site and
/// namespace settings the templates apply to every deployment.
/// </summary>
[TestClass]
public sealed class SiteHardeningTests
{
    [TestMethod]
    [DataRow(null, null)]
    [DataRow("", null)]
    [DataRow("0", 0)]
    [DataRow("3", 3)]
    [DataRow(" 1000 ", 1000)]
    public void ParseResolverAlwaysReadyOption_AcceptsZeroToOneThousand(string? value, int? expected)
    {
        Assert.AreEqual(expected, PlanSelection.ParseResolverAlwaysReadyOption(value));
    }

    [TestMethod]
    [DataRow("-1")]
    [DataRow("1001")]
    [DataRow("two")]
    public void ParseResolverAlwaysReadyOption_RejectsOtherValues(string value)
    {
        var error = Assert.ThrowsExactly<CommandException>(() => PlanSelection.ParseResolverAlwaysReadyOption(value));

        Assert.Contains("--resolver-always-ready", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ResolveResolverAlwaysReady_PassesTheCountOnFlexConsumption()
    {
        Assert.AreEqual(2, PlanSelection.ResolveResolverAlwaysReady(2, ResolverPlanChoice.FlexConsumption));
        Assert.AreEqual(0, PlanSelection.ResolveResolverAlwaysReady(0, ResolverPlanChoice.FlexConsumption));
        Assert.IsNull(PlanSelection.ResolveResolverAlwaysReady(null, ResolverPlanChoice.FlexConsumption));
    }

    [TestMethod]
    public void ResolveResolverAlwaysReady_RefusesAWarmCountOnElasticPremium()
    {
        Assert.IsNull(PlanSelection.ResolveResolverAlwaysReady(0, ResolverPlanChoice.ElasticPremium));

        var error = Assert.ThrowsExactly<CommandException>(() => PlanSelection.ResolveResolverAlwaysReady(1, ResolverPlanChoice.ElasticPremium));
        Assert.Contains("Flex Consumption", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ApplyAsync_PassesTheAlwaysReadyCountOnFlexConsumption()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Deployer(azureCli).ApplyAsync(Options(ResolverPlanChoice.FlexConsumption, alwaysReady: 2), CancellationToken.None);

        Assert.Contains("resolverAlwaysReady=2", azureCli.Deployments[0].Arguments);
    }

    [TestMethod]
    public async Task ApplyAsync_LeavesTheTemplateDefaultWithoutTheOption()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Deployer(azureCli).ApplyAsync(Options(ResolverPlanChoice.FlexConsumption, alwaysReady: null), CancellationToken.None);

        Assert.DoesNotContain(a => a.StartsWith("resolverAlwaysReady=", StringComparison.Ordinal), azureCli.Deployments[0].Arguments);
    }

    /// <summary>An explicit Elastic Premium plan fails before login or any Azure call.</summary>
    [TestMethod]
    public async Task ApplyAsync_RefusesAlwaysReadyOnAnExplicitElasticPremiumPlanBeforeDeploying()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Assert.ThrowsExactlyAsync<CommandException>(
            () => Deployer(azureCli).ApplyAsync(Options(ResolverPlanChoice.ElasticPremium, alwaysReady: 1), CancellationToken.None));

        Assert.IsEmpty(azureCli.Commands);
    }

    [TestMethod]
    public void Flex_template_names_the_resolver_function_for_always_ready()
    {
        var flex = Template("templates", "flexConsumptionFunctionApp.bicep");

        Assert.Contains("name: 'function:${alwaysReadyFunctionName}'", flex, StringComparison.Ordinal);
        Assert.Contains("param alwaysReadyFunctionName string = 'Resolver'", flex, StringComparison.Ordinal);
        Assert.Contains("alwaysReadyInstanceCount: resolverAlwaysReady", Template("deploy.core.bicep"), StringComparison.Ordinal);
    }

    /// <summary>The always-ready group name must match the Resolver's [Function] name.</summary>
    [TestMethod]
    public void Resolver_function_name_matches_the_always_ready_group()
    {
        var functions = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "NimBus.Resolver", "Functions.cs"));

        Assert.Contains("[Function(\"Resolver\")]", functions, StringComparison.Ordinal);
    }

    [TestMethod]
    public void WebApp_requires_TLS_1_2_serves_HTTP_2_and_probes_liveness_not_readiness()
    {
        var webApp = Template("templates", "webApp.bicep");

        Assert.Contains("minTlsVersion: '1.2'", webApp, StringComparison.Ordinal);
        Assert.Contains("http20Enabled: true", webApp, StringComparison.Ordinal);
        Assert.Contains("param healthCheckPath string = '/alive'", webApp, StringComparison.Ordinal);
        Assert.DoesNotContain("'/ready'", webApp, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Standard_and_Premium_namespaces_both_require_TLS_1_2()
    {
        var serviceBus = Template("templates", "servicebusNamespace.bicep");

        Assert.AreEqual(2, Regex.Count(serviceBus, @"minimumTlsVersion: '1\.2'"));
    }

    private static InfrastructureDeployer Deployer(RecordingAzureCliRunner azureCli) =>
        new(new CommandContext(Path.GetTempPath()), azureCli);

    private static InfrastructureOptions Options(ResolverPlanChoice plan, int? alwaysReady) =>
        new(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: null,
            WebAppVersion: "test",
            ResolverPlan: plan,
            ResolverAlwaysReady: alwaysReady);

    internal static string Template(params string[] relative) =>
        File.ReadAllText(Path.Combine(new[] { RepositoryRoot(), "deploy", "bicep" }.Concat(relative).ToArray())).Replace("\r\n", "\n", StringComparison.Ordinal);

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "deploy", "bicep", "deploy.core.bicep")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
