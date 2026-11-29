#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The legacy naming options: the postfix goes only where the legacy pipeline put it, and the
/// function storage account can be pointed at an existing account.
/// </summary>
[TestClass]
public sealed class ResourceNamingTests
{
    /// <summary>
    /// Pins the names the legacy templates produced with postfix 'avk', so deploying with the
    /// postfix matches those resources instead of creating a parallel set.
    /// </summary>
    [TestMethod]
    public void Build_WithPostfixMatchesTheLegacyNames()
    {
        var names = NamingConventions.Build("dis", "dev", serviceBusNamespaceName: null, resourceNamePostfix: "avk");

        Assert.AreEqual("sb-dis-dev-avk", names.ServiceBusNamespace);
        Assert.AreEqual("cosmos-dis-dev-avk", names.CosmosAccountName);
        Assert.AreEqual("sql-dis-dev-avk", names.SqlServerName);
        Assert.AreEqual("func-dis-dev-resolver-avk", names.ResolverFunctionAppName);
        Assert.AreEqual("webapp-dis-dev-management-avk", names.WebAppName);
        Assert.AreEqual("avk", names.ResourceNamePostfix);
    }

    /// <summary>
    /// The legacy templates never postfixed App Insights or the App Service plans, and the
    /// function storage account has its own override. Postfixing them would miss the existing ones.
    /// </summary>
    [TestMethod]
    public void Build_WithPostfixLeavesAppInsightsPlansAndStorageAlone()
    {
        var names = NamingConventions.Build("dis", "dev", serviceBusNamespaceName: null, resourceNamePostfix: "avk");

        Assert.AreEqual("ai-dis-dev-global-tracelog", names.AppInsightsName);
        Assert.AreEqual("asp-dis-dev-management", names.ManagementAppServicePlanName);
        Assert.AreEqual("asp-dis-dev-core", names.CoreAppServicePlanName);
        Assert.AreEqual("stdisdevfunc", names.FuncStorageAccountName);
    }

    [TestMethod]
    public void Build_WithoutPostfixKeepsTheCurrentNames()
    {
        Assert.AreEqual(NamingConventions.Build("nimbus", "dev"), NamingConventions.Build("nimbus", "dev", null, null, null));
        Assert.IsNull(NamingConventions.Build("nimbus", "dev").ResourceNamePostfix);
    }

    [TestMethod]
    public void Build_NamespaceOverrideBeatsThePostfix()
    {
        var names = NamingConventions.Build("dis", "dev", "sb-custom-name", "avk");

        Assert.AreEqual("sb-custom-name", names.ServiceBusNamespace);
        Assert.AreEqual("cosmos-dis-dev-avk", names.CosmosAccountName);
    }

    [TestMethod]
    public void Build_FuncStorageOverrideReplacesTheDerivedAccount()
    {
        var names = NamingConventions.Build("dis", "dev", null, "avk", "stdisdevmsgstoreavk");

        Assert.AreEqual("stdisdevmsgstoreavk", names.FuncStorageAccountName);
    }

    [TestMethod]
    [DataRow("avk", "avk")]
    [DataRow(" AVK ", "avk")]
    [DataRow("-avk", "avk")]
    [DataRow("01", "01")]
    public void NormalizePostfix_TrimsLowercasesAndDropsALeadingDash(string input, string expected)
    {
        Assert.AreEqual(expected, ResourceNaming.NormalizePostfix(input));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("  ")]
    public void NormalizePostfix_BlankMeansNone(string? input)
    {
        Assert.IsNull(ResourceNaming.NormalizePostfix(input));
    }

    [TestMethod]
    [DataRow("a-b")]
    [DataRow("a_b")]
    [DataRow("--avk")]
    [DataRow("-")]
    public void NormalizePostfix_RejectsAnythingButLettersAndDigits(string input)
    {
        Assert.ThrowsExactly<CommandException>(() => ResourceNaming.NormalizePostfix(input));
    }

    private static readonly ResourceNaming.DerivedNameScope CosmosOnFlex = new(UsesCosmos: true, ProvisionsSqlServer: false, CreatesResolverContentShare: false);

    /// <summary>Regression: these passed validation and produced a Service Bus name Azure rejects.</summary>
    [TestMethod]
    [DataRow("sb")]
    [DataRow("-SB")]
    [DataRow("mgmt")]
    public void ValidateDerivedNames_RejectsSuffixesServiceBusForbids(string input)
    {
        var names = NamingConventions.Build("dis", "dev", null, input);

        var error = Assert.ThrowsExactly<CommandException>(() => ResourceNaming.ValidateDerivedNames(names, null, null, CosmosOnFlex));

        Assert.Contains("Service Bus", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Regression: the reserved suffixes were rejected even when the namespace name was overridden.</summary>
    [TestMethod]
    [DataRow("sb")]
    [DataRow("mgmt")]
    public void ValidateDerivedNames_AcceptsReservedSuffixesWithANamespaceOverride(string postfix)
    {
        Assert.AreEqual(postfix, ResourceNaming.NormalizePostfix(postfix));
        var names = NamingConventions.Build("dis", "dev", "sb-custom-name", postfix);

        ResourceNaming.ValidateDerivedNames(names, "sb-custom-name", null, CosmosOnFlex);
    }

    /// <summary>Regression: the Cosmos limit rejected SQL deployments, which create no Cosmos account.</summary>
    [TestMethod]
    public void ValidateDerivedNames_ChecksTheCosmosNameOnlyForCosmosDeployments()
    {
        // cosmos-dis-dev-{30} is 45 characters; the SQL, Service Bus and app names fit.
        var names = NamingConventions.Build("dis", "dev", null, new string('a', 30));

        Assert.ThrowsExactly<CommandException>(() => ResourceNaming.ValidateDerivedNames(names, null, null, CosmosOnFlex));
        ResourceNaming.ValidateDerivedNames(names, null, null, new(UsesCosmos: false, ProvisionsSqlServer: true, CreatesResolverContentShare: false));
    }

    /// <summary>
    /// Regression: a new Elastic Premium Resolver's content share is its name plus 13 characters,
    /// so a 51-character app name made a 64-character share Azure Files rejects.
    /// </summary>
    [TestMethod]
    public void ValidateDerivedNames_LeavesRoomForANewContentShare()
    {
        // func-dis-dev-resolver-{29} is 51 characters.
        var names = NamingConventions.Build("dis", "dev", null, new string('a', 29));
        Assert.AreEqual(51, names.ResolverFunctionAppName.Length);
        var sqlScope = new ResourceNaming.DerivedNameScope(UsesCosmos: false, ProvisionsSqlServer: true, CreatesResolverContentShare: false);

        var error = Assert.ThrowsExactly<CommandException>(() => ResourceNaming.ValidateDerivedNames(names, null, null, sqlScope with { CreatesResolverContentShare = true }));
        Assert.Contains("Resolver function app", error.Message, StringComparison.Ordinal);
        ResourceNaming.ValidateDerivedNames(names, null, null, sqlScope);
    }

    [TestMethod]
    public void GuardAgainstParallelDeployment_APostfixNextToAnUnpostfixedDeploymentFails()
    {
        var target = NamingConventions.Build("dis", "dev", serviceBusNamespaceName: null, resourceNamePostfix: "avk");

        var error = Assert.ThrowsExactly<CommandException>(() => ResourceNaming.GuardAgainstParallelDeployment(
            target, new[] { "func-dis-dev-resolver", "webapp-dis-dev-management", "asp-dis-dev-core" }, "rg-dis-dev"));

        Assert.Contains("func-dis-dev-resolver", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void GuardAgainstParallelDeployment_NoPostfixNextToAPostfixedDeploymentNamesThePostfix()
    {
        var target = NamingConventions.Build("dis", "dev");

        var error = Assert.ThrowsExactly<CommandException>(() => ResourceNaming.GuardAgainstParallelDeployment(
            target, new[] { "func-dis-dev-resolver-avk", "webapp-dis-dev-management-avk" }, "rg-dis-dev"));

        Assert.Contains("--resource-name-postfix avk", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Regression: only un-postfixed resources were checked, so 'avx' next to an untagged 'avk' deployment passed.</summary>
    [TestMethod]
    public void GuardAgainstParallelDeployment_ADifferentPostfixNextToAPostfixedDeploymentNamesTheExistingOne()
    {
        var target = NamingConventions.Build("dis", "dev", serviceBusNamespaceName: null, resourceNamePostfix: "avx");

        var error = Assert.ThrowsExactly<CommandException>(() => ResourceNaming.GuardAgainstParallelDeployment(
            target, new[] { "func-dis-dev-resolver-avk", "webapp-dis-dev-management-avk" }, "rg-dis-dev"));

        Assert.Contains("--resource-name-postfix avk", error.Message, StringComparison.Ordinal);
        Assert.Contains("'avx'", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("avk", new[] { "func-dis-dev-resolver-avk", "func-dis-dev-resolver" })]
    [DataRow(null, new[] { "webapp-dis-dev-management", "webapp-dis-dev-management-avk" })]
    [DataRow("avk", new string[0])]
    [DataRow(null, new[] { "asp-dis-dev-core", "stdisdevfunc" })]
    public void GuardAgainstParallelDeployment_PassesForAMatchingOrFreshDeployment(string? postfix, string[] existing)
    {
        var target = NamingConventions.Build("dis", "dev", serviceBusNamespaceName: null, resourceNamePostfix: postfix);

        ResourceNaming.GuardAgainstParallelDeployment(target, existing, "rg-dis-dev");
    }

    [TestMethod]
    [DataRow("ab")]
    [DataRow("StDisDev")]
    [DataRow("st-dis-dev")]
    [DataRow("stdisdevmsgstoreavk123456")] // 25 characters
    public void NormalizeFuncStorageAccountName_RejectsInvalidNames(string input)
    {
        Assert.ThrowsExactly<CommandException>(() => ResourceNaming.NormalizeFuncStorageAccountName(input));
    }

    [TestMethod]
    public void NormalizeFuncStorageAccountName_AcceptsAValidName()
    {
        Assert.AreEqual("stdisdevmsgstoreavk", ResourceNaming.NormalizeFuncStorageAccountName(" stdisdevmsgstoreavk "));
    }

    [TestMethod]
    [DataRow("avk", null, "avk")]
    [DataRow(null, "avk", "avk")]
    [DataRow("avk", "avk", "avk")]
    [DataRow(null, null, null)]
    public void Resolve_ExplicitOrRecordedValueWins(string? explicitValue, string? recorded, string? expected)
    {
        Assert.AreEqual(expected, ResourceNaming.Resolve(explicitValue, recorded, "--resource-name-postfix", ResourceNaming.PostfixTag, "rg"));
    }

    [TestMethod]
    public void Resolve_DifferentExplicitAndRecordedValuesFail()
    {
        var error = Assert.ThrowsExactly<CommandException>(() =>
            ResourceNaming.Resolve("new", "avk", "--resource-name-postfix", ResourceNaming.PostfixTag, "rg-dis-dev"));

        Assert.Contains(ResourceNaming.PostfixTag, error.Message, StringComparison.Ordinal);
        Assert.Contains("'avk'", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ValidateDerivedNames_FailsWhenThePostfixMakesANameTooLong()
    {
        // cosmos-{s}-{e}-{p} must stay within 44 characters.
        var names = NamingConventions.Build("averylongsolutionid", "production", null, "postfixvalue12");

        var error = Assert.ThrowsExactly<CommandException>(() => ResourceNaming.ValidateDerivedNames(names, null, null, CosmosOnFlex));

        Assert.Contains("Cosmos DB account", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ValidateDerivedNames_IgnoresNamesWithoutAPostfix()
    {
        ResourceNaming.ValidateDerivedNames(NamingConventions.Build("averylongsolutionidthatgoesonandon", "production"), null, null, CosmosOnFlex);
    }

    [TestMethod]
    public void DescribePostfix_ListsWhatIsAndIsNotPostfixed()
    {
        var names = NamingConventions.Build("dis", "dev", null, "avk");

        var description = ResourceNaming.DescribePostfix(names, new[] { names.ServiceBusNamespace, names.WebAppName });

        Assert.AreEqual(
            "Resource-name postfix 'avk' applies to: sb-dis-dev-avk, webapp-dis-dev-management-avk. " +
            "Not postfixed: ai-dis-dev-global-tracelog, asp-dis-dev-management, asp-dis-dev-core, stdisdevfunc.",
            description);
    }

    [TestMethod]
    public void PostfixOptionDescription_KeepsTheCompatibilityNoteAndNamesThePostfixedResources()
    {
        var description = ResourceNaming.PostfixOptionDescription;

        Assert.Contains("compatibility with the legacy pipeline scripts", description, StringComparison.Ordinal);
        Assert.Contains("Service Bus namespace, Cosmos DB account, SQL server, Resolver function app and management WebApp names only", description, StringComparison.Ordinal);
        Assert.Contains("App Insights, the App Service plans and the function storage account are not postfixed", description, StringComparison.Ordinal);
    }

    [TestMethod]
    public void OwnerValue_CarriesThePostfixLikeTheTemplates()
    {
        Assert.AreEqual("dis-dev-avk", PrivateNetworkCleanup.OwnerValue(NamingConventions.Build("dis", "dev", null, "avk")));
        Assert.AreEqual("dis-dev", PrivateNetworkCleanup.OwnerValue(NamingConventions.Build("dis", "dev")));
    }
}
