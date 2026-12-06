#pragma warning disable CA1707, CA2007

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>Hardening part 3: the Key Vault options and the check that the apps' Key Vault references resolve.</summary>
[TestClass]
public sealed class KeyVaultDeploymentTests
{
    private const string VaultId = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-secrets/providers/Microsoft.KeyVault/vaults/kv-shared";
    private const string ResolverSiteId = RecordingAzureCliRunner.ResourceGroupIdPrefix + "rg-nimbus-dev/providers/Microsoft.Web/sites/func-nimbus-dev-resolver";

    [TestMethod]
    public void Parse_LeavesTheDefaultWhenNothingIsGiven()
    {
        var keyVault = KeyVaultSelection.Parse(null, " ");

        Assert.AreEqual(KeyVaultDeployment.None, keyVault);
        Assert.IsTrue(keyVault.UsesVault);
        Assert.IsTrue(keyVault.CreatesVault);
    }

    [TestMethod]
    public void Parse_ReadsTheModesAndAVaultId()
    {
        Assert.IsFalse(KeyVaultSelection.Parse("none", null).UsesVault);
        Assert.IsTrue(KeyVaultSelection.Parse("Create", null).CreatesVault);

        var customer = KeyVaultSelection.Parse(null, VaultId + "/");
        Assert.AreEqual(VaultId, customer.VaultId);
        Assert.IsTrue(customer.UsesVault);
        Assert.IsFalse(customer.CreatesVault);
    }

    [TestMethod]
    [DataRow("always", null)]
    [DataRow(null, "kv-shared")]
    [DataRow(null, "/subscriptions/1/resourceGroups/rg/providers/Microsoft.Storage/storageAccounts/st")]
    [DataRow("none", VaultId)]
    public void Parse_RejectsBadOrContradictoryValues(string? mode, string? vaultId)
    {
        Assert.ThrowsExactly<CommandException>(() => KeyVaultSelection.Parse(mode, vaultId));
    }

    [TestMethod]
    public void ResolveVaultName_FallsBackToPlainSettingsForATooLongDefaultName()
    {
        var names = NamingConventions.Build("acmeintegration", "prod", serviceBusNamespaceName: null, resourceNamePostfix: "legacy01");

        Assert.AreEqual(KeyVaultModeChoice.None, KeyVaultSelection.ResolveVaultName(KeyVaultDeployment.None, names).Mode);
        Assert.ThrowsExactly<CommandException>(() => KeyVaultSelection.ResolveVaultName(new KeyVaultDeployment(KeyVaultModeChoice.Create), names));
        Assert.AreEqual(VaultId, KeyVaultSelection.ResolveVaultName(new KeyVaultDeployment(VaultId: VaultId), names).VaultId);
    }

    [TestMethod]
    public async Task Default_PassesNothingAndPinsAnExistingVaultsLocation()
    {
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments => arguments.Contains("resource") && arguments.Contains("list")
                ? """[{"name":"kv-nimbus-dev","location":"northeurope"}]"""
                : null,
        };

        await Deployer(azureCli).ApplyAsync(Options(), CancellationToken.None);

        Assert.Contains("keyVaultLocation=northeurope", azureCli.Deployments[0].Arguments);
        foreach (var deployment in azureCli.Deployments)
        {
            Assert.DoesNotContain(a => a.StartsWith("keyVault=", StringComparison.Ordinal) || a.StartsWith("keyVaultId=", StringComparison.Ordinal), deployment.Arguments);
        }
    }

    [TestMethod]
    [DataRow("none", null, "keyVault=none")]
    [DataRow(null, VaultId, "keyVaultId=" + VaultId)]
    public async Task Options_ReachBothDeployments(string? mode, string? vaultId, string expected)
    {
        var azureCli = new RecordingAzureCliRunner();

        await Deployer(azureCli).ApplyAsync(Options() with { KeyVault = KeyVaultSelection.Parse(mode, vaultId) }, CancellationToken.None);

        Assert.AreEqual(2, azureCli.Deployments.Count);
        foreach (var deployment in azureCli.Deployments)
        {
            Assert.Contains(expected, deployment.Arguments);
        }
    }

    [TestMethod]
    public async Task ExplicitCreateWithATooLongName_StopsBeforeDeploying()
    {
        var azureCli = new RecordingAzureCliRunner();
        var options = new InfrastructureOptions("acmeintegration", "prod", "rg-acme-prod", "legacy01", null, "test",
            ResolverPlan: ResolverPlanChoice.FlexConsumption, KeyVault: new KeyVaultDeployment(KeyVaultModeChoice.Create));

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => Deployer(azureCli).ApplyAsync(options, CancellationToken.None));

        Assert.Contains("24 characters", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(azureCli.Deployments);
    }

    /// <summary>Role assignments can lag: nb forces a refetch until App Service has resolved every reference.</summary>
    [TestMethod]
    public async Task UnresolvedReferences_AreRefreshedUntilTheyResolve()
    {
        var reads = 0;
        var delays = new List<TimeSpan>();
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments => IsReferenceRead(arguments, ResolverSiteId)
                ? (++reads == 1 ? References("AccessToKeyVaultDenied") : References("Resolved"))
                : IsReferenceRead(arguments, null) ? References("Resolved") : null,
        };

        await Deployer(azureCli, delays).ApplyAsync(Options(), CancellationToken.None);

        var refreshes = azureCli.Commands.Where(c => c.Contains("post") && c.Any(a => a.EndsWith("/appsettings/refresh?api-version=2022-03-01", StringComparison.Ordinal))).ToList();
        Assert.ContainsSingle(refreshes);
        Assert.Contains($"{ResolverSiteId}/config/configreferences/appsettings/refresh?api-version=2022-03-01", refreshes[0]);
        Assert.AreSequenceEqual(new[] { InfrastructureDeployer.KeyVaultReferenceCheckInterval }, delays.ToArray());
    }

    [TestMethod]
    public async Task ResolvedReferences_NeedNoRefresh()
    {
        var delays = new List<TimeSpan>();
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments => IsReferenceRead(arguments, null) ? References("Resolved") : null,
        };

        await Deployer(azureCli, delays).ApplyAsync(Options(), CancellationToken.None);

        Assert.AreEqual(2, azureCli.Commands.Count(c => IsReferenceRead(c, null)));
        Assert.DoesNotContain(c => c.Contains("post"), azureCli.Commands);
        Assert.IsEmpty(delays);
    }

    /// <summary>The check never fails a deployment; it gives up after a bounded number of tries.</summary>
    [TestMethod]
    public async Task ReferencesThatNeverResolve_OnlyWarn()
    {
        var delays = new List<TimeSpan>();
        var azureCli = new RecordingAzureCliRunner
        {
            Responder = arguments => IsReferenceRead(arguments, null) ? References("SecretNotFound") : null,
        };

        await Deployer(azureCli, delays).ApplyAsync(Options(), CancellationToken.None);

        Assert.HasCount(2 * InfrastructureDeployer.KeyVaultReferenceChecks, delays);
    }

    [TestMethod]
    public async Task WithoutAVault_ReferencesAreNotChecked()
    {
        var azureCli = new RecordingAzureCliRunner();

        await Deployer(azureCli).ApplyAsync(Options() with { KeyVault = new KeyVaultDeployment(KeyVaultModeChoice.None) }, CancellationToken.None);

        Assert.DoesNotContain(c => c.Contains("rest"), azureCli.Commands);
    }

    [TestMethod]
    public void Vault_uses_RBAC_soft_delete_and_purge_protection_and_locks_with_public_access()
    {
        var vault = SiteHardeningTests.Template("templates", "keyVault.bicep");

        Assert.Contains("enableRbacAuthorization: true", vault, StringComparison.Ordinal);
        Assert.Contains("enableSoftDelete: true", vault, StringComparison.Ordinal);
        Assert.Contains("enablePurgeProtection: true", vault, StringComparison.Ordinal);
        Assert.Contains("bypass: 'AzureServices'", vault, StringComparison.Ordinal);
        Assert.Contains("defaultAction: isLocked ? 'Deny' : 'Allow'", vault, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Private_mode_gives_the_vault_an_endpoint_and_a_zone_before_the_resolver_starts()
    {
        var core = SiteHardeningTests.Template("deploy.core.bicep");

        Assert.Contains("module peKeyVault 'templates/privateEndpoint.bicep' = if (isPrivate && createsVault)", core, StringComparison.Ordinal);
        Assert.Contains("groupId: 'vault'", core, StringComparison.Ordinal);
        Assert.Contains("keyVault: 'privatelink.vaultcore.azure.net'", core, StringComparison.Ordinal);
        Assert.Contains("createsVault ? [dnsZoneNames.keyVault] : []", core, StringComparison.Ordinal);
    }

    /// <summary>Microsoft documents extra steps for a Key Vault reference in this setting; it stays plain until verified.</summary>
    [TestMethod]
    public void The_content_share_connection_string_stays_a_plain_setting()
    {
        var core = SiteHardeningTests.Template("deploy.core.bicep");

        Assert.Contains("WEBSITE_CONTENTAZUREFILECONNECTIONSTRING: funcstorageaccount.outputs.connectionString", core, StringComparison.Ordinal);
        Assert.Contains("  elasticPremiumSecretSettings,\n  resolverSecrets.outputs.settings)", core, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Both_apps_get_Key_Vault_Secrets_User()
    {
        Assert.Contains("var keyVaultSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'", SiteHardeningTests.Template("templates", "keyVaultAccess.bicep"), StringComparison.Ordinal);
        Assert.Contains("principalId: resolverPrincipalId", SiteHardeningTests.Template("deploy.core.bicep"), StringComparison.Ordinal);
        Assert.Contains("module webAppKeyVaultAccess 'templates/keyVaultAccess.bicep' = if (usesKeyVault)", SiteHardeningTests.Template("deploy.webapp.bicep"), StringComparison.Ordinal);
    }

    private static InfrastructureDeployer Deployer(RecordingAzureCliRunner azureCli, List<TimeSpan>? delays = null) =>
        new(new CommandContext(Path.GetTempPath()), azureCli, delay: (interval, _) =>
        {
            delays?.Add(interval);
            return Task.CompletedTask;
        });

    private static InfrastructureOptions Options() =>
        new("nimbus", "dev", "rg-nimbus-dev", ResourceNamePostFix: null, Location: null, WebAppVersion: "test", ResolverPlan: ResolverPlanChoice.FlexConsumption);

    private static bool IsReferenceRead(IReadOnlyList<string> arguments, string? siteId) =>
        arguments.Contains("rest") && arguments.Contains("get")
        && arguments.Any(a => a.EndsWith("/config/configreferences/appsettings?api-version=2022-03-01", StringComparison.Ordinal)
            && (siteId is null || a.StartsWith(siteId + "/", StringComparison.Ordinal)));

    private static string References(string status) =>
        $$$"""{"value":[{"name":"func-nimbus-dev-resolver/SqlConnection","properties":{"reference":"@Microsoft.KeyVault(VaultName=kv-nimbus-dev;SecretName=resolver-sql-connection)","status":"{{{status}}}"}}]}""";
}
