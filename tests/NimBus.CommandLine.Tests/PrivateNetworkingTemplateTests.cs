#pragma warning disable CA1707, CA2007
using System.Text.RegularExpressions;
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Pins the private networking rules in the embedded Bicep templates. CI has
/// no Bicep compiler, so these are text checks on the templates the CLI ships; compile
/// them with `az bicep build` when changing them.
/// </summary>
/// <remarks>
/// Reads the Bicep templates extracted from the CLI assembly, so it never runs in parallel
/// with the other template readers:
/// <see cref="BicepTemplateProviderTests.Extraction_IsIdempotentAndRepairsTruncatedFiles"/>
/// empties an extracted template on purpose and a parallel reader would see it empty.
/// </remarks>
[DoNotParallelize]
[TestClass]
public class PrivateNetworkingTemplateTests
{
    private static readonly CommandContext Context = new(null);

    private static string Core => File.ReadAllText(Context.CoreBicepPath);

    private static string WebAppEntry => File.ReadAllText(Context.WebAppBicepPath);

    private static string Module(string fileName) => File.ReadAllText(Path.Combine(
        Path.GetDirectoryName(Context.CoreBicepPath)!,
        "templates",
        fileName));

    [TestMethod]
    public void Public_mode_is_the_default_in_both_entry_templates()
    {
        Assert.Contains("param networkMode string = 'public'", Core, StringComparison.Ordinal);
        Assert.Contains("param networkMode string = 'public'", WebAppEntry, StringComparison.Ordinal);
    }

    /// <summary>
    /// Only the private state closes public access; public and private-transition keep it
    /// open, so an existing deployment can add private paths first.
    /// </summary>
    [TestMethod]
    public void Public_access_is_disabled_only_in_the_private_state()
    {
        const string state = "var publicAccess = isPrivate && !allowPublicAccess ? 'Disabled' : 'Enabled'";
        Assert.Contains(state, Core, StringComparison.Ordinal);
        Assert.Contains(state, WebAppEntry, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("servicebusNamespace.bicep")]
    [DataRow("cosmosDB.bicep")]
    [DataRow("azureSql.bicep")]
    [DataRow("storageaccount.bicep")]
    [DataRow("functionApp.bicep")]
    [DataRow("flexConsumptionFunctionApp.bicep")]
    [DataRow("webApp.bicep")]
    public void Every_reachable_resource_takes_its_public_access_from_the_network_state(string template)
    {
        Assert.Contains("param publicNetworkAccess string = 'Enabled'", Module(template), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Core_template_passes_the_network_state_to_every_data_service_and_the_resolver()
    {
        // Service Bus, Cosmos, SQL, storage, the Key Vault and both Resolver plan branches.
        var passes = Core.Split("publicNetworkAccess: publicAccess").Length - 1;
        Assert.AreEqual(7, passes);
    }

    /// <summary>
    /// Storage's firewall default decides access even while publicNetworkAccess is Enabled,
    /// so Deny must follow the locked state and never the transition (review finding 3).
    /// </summary>
    [TestMethod]
    public void Storage_firewall_denies_only_when_public_access_is_disabled()
    {
        var storage = Module("storageaccount.bicep");

        Assert.Contains("var isLocked = publicNetworkAccess == 'Disabled'", storage, StringComparison.Ordinal);
        Assert.Contains("var networkAcls = isLocked", storage, StringComparison.Ordinal);
        Assert.Contains("defaultAction: 'Deny'", storage, StringComparison.Ordinal);
        Assert.Contains("defaultAction: 'Allow'", storage, StringComparison.Ordinal);
    }

    /// <summary>
    /// The allow-all-Azure rule admitted every Azure tenant. No network
    /// state declares it: public mode admits the apps' subnets through virtual network rules.
    /// </summary>
    [TestMethod]
    public void Sql_template_declares_no_allow_all_azure_rule()
    {
        var sql = Module("azureSql.bicep");

        Assert.DoesNotContain("AllowAllWindowsAzureIps", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("0.0.0.0", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.Sql/servers/firewallRules", sql, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Sql_template_admits_each_allowed_subnet_through_a_virtual_network_rule()
    {
        var sql = Module("azureSql.bicep");

        Assert.Contains("'Microsoft.Sql/servers/virtualNetworkRules@2023-08-01-preview' = [for rule in virtualNetworkRules:", sql, StringComparison.Ordinal);
        Assert.Contains("virtualNetworkSubnetId: rule.subnetId", sql, StringComparison.Ordinal);
        Assert.Contains("ignoreMissingVnetServiceEndpoint: false", sql, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Entra administrator sits in the server's administrators block, and the admin login
    /// and password are set only while SQL authentication is on.
    /// </summary>
    [TestMethod]
    public void Sql_template_declares_the_entra_administrator_and_the_login_only_while_sql_authentication_is_on()
    {
        var sql = Module("azureSql.bicep");

        Assert.Contains("administrators: hasEntraAdministrator ? union({", sql, StringComparison.Ordinal);
        Assert.Contains("var sqlAuthenticationEnabled = !hasEntraAdministrator || !entraOnly", sql, StringComparison.Ordinal);
        Assert.Contains("administratorLogin: sqlAuthenticationEnabled ? administratorLogin : null", sql, StringComparison.Ordinal);
        Assert.Contains("administratorLoginPassword: sqlAuthenticationEnabled ? administratorPassword : null", sql, StringComparison.Ordinal);
    }

    /// <summary>
    /// Regression: Azure refuses an update of an existing server whose administrators block names
    /// the Entra-only value false ("Invalid value given for parameter AzureADOnlyAuthentication"),
    /// so no existing password server could be given its administrator. The value is declared
    /// only when it is true; left out, a server keeps accepting SQL logins.
    /// </summary>
    [TestMethod]
    public void Sql_template_declares_the_entra_only_value_only_when_it_is_true()
    {
        var sql = Module("azureSql.bicep");

        Assert.Contains("}, entraOnly ? {", sql, StringComparison.Ordinal);
        Assert.Contains("azureADOnlyAuthentication: true", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("azureADOnlyAuthentication: entraOnly", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("azureADOnlyAuthentication: false", sql, StringComparison.Ordinal);
    }

    /// <summary>
    /// Raw Bicep keeps the password path: managed identity needs the user step only nb runs,
    /// and no administrators block is declared without an administrator id.
    /// </summary>
    [TestMethod]
    public void Both_entry_templates_default_to_the_password_connection_string()
    {
        Assert.Contains("param sqlAppAuth string = 'password'", Core, StringComparison.Ordinal);
        Assert.Contains("param sqlAppAuth string = 'password'", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("param sqlEntraAdminObjectId string = ''", Core, StringComparison.Ordinal);
        Assert.Contains("var hasEntraAdministrator = !empty(entraAdminObjectId)", Module("azureSql.bicep"), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Managed_identity_connection_string_carries_no_credentials()
    {
        const string managedIdentity = "? 'Server=tcp:${azureSql!.outputs.serverFqdn},1433;Initial Catalog=${sqlDbName};Authentication=Active Directory Managed Identity;Encrypt=true;'";
        Assert.Contains(managedIdentity, Core, StringComparison.Ordinal);
        Assert.Contains("sqlAppAuth == 'managed-identity'", Core, StringComparison.Ordinal);
    }

    /// <summary>
    /// Public provisioned SQL needs both app subnets: template validation fails without them,
    /// and the Resolver joins its subnet only after the SQL module (and its rules) exists.
    /// </summary>
    [TestMethod]
    public void Public_provisioned_sql_requires_both_app_subnets()
    {
        Assert.Contains("var publicSqlNetwork = !isPrivate && storageProvider == 'sqlserver' && sqlMode == 'provision'", Core, StringComparison.Ordinal);
        Assert.Contains("fail('resolverSubnetId is required for a provisioned SQL server in public network mode", Core, StringComparison.Ordinal);
        Assert.Contains("fail('managementSubnetId is required for a provisioned SQL server in public network mode", Core, StringComparison.Ordinal);
        Assert.Contains("name: 'azureSqlDeploy${sqlNetworkValidation}'", Core, StringComparison.Ordinal);
        Assert.Contains("virtualNetworkSubnetId: isPrivate || publicSqlNetwork ? resolverSubnetId : ''", Core, StringComparison.Ordinal);
        Assert.Contains("virtualNetworkSubnetId: managementSubnetId", WebAppEntry, StringComparison.Ordinal);
    }

    /// <summary>
    /// The legacy vnetRouteAllEnabled flag routes application traffic only; allTraffic also
    /// routes configuration traffic such as managed-identity token requests (review finding 2).
    /// </summary>
    [TestMethod]
    [DataRow("functionApp.bicep")]
    [DataRow("webApp.bicep")]
    public void App_Service_apps_route_all_traffic_not_just_application_traffic(string template)
    {
        var text = Module(template);

        Assert.Contains("'Microsoft.Web/sites@2024-11-01'", text, StringComparison.Ordinal);
        Assert.Contains("allTraffic: true", text, StringComparison.Ordinal);
        Assert.DoesNotMatchRegex(new Regex(@"^\s*vnetRouteAllEnabled\s*:", RegexOptions.Multiline), text);
    }

    [TestMethod]
    public void Elastic_Premium_resolver_monitors_its_own_scale_and_routes_its_content_share()
    {
        var elastic = Module("functionApp.bicep");

        Assert.Contains("functionsRuntimeScaleMonitoringEnabled: true", elastic, StringComparison.Ordinal);
        Assert.Contains("contentShareTraffic: true", elastic, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Private_Service_Bus_is_Premium_and_non_partitioned()
    {
        var serviceBus = Module("servicebusNamespace.bicep");

        Assert.Contains("'Microsoft.ServiceBus/namespaces@2024-01-01'", serviceBus, StringComparison.Ordinal);
        Assert.Contains("premiumMessagingPartitions: 1", serviceBus, StringComparison.Ordinal);
        Assert.Contains("trustedServiceAccessEnabled: false", serviceBus, StringComparison.Ordinal);
        Assert.Contains(
            "var effectiveServiceBusSku = serviceBusSku == 'Premium' || (empty(serviceBusSku) && isPrivate) ? 'Premium' : 'Standard'",
            Core,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Invalid private-mode input must fail at template validation, before anything deploys.
    /// An unused variable is never evaluated, so each check is referenced from a module name.
    /// </summary>
    [TestMethod]
    public void Network_validation_is_evaluated_through_a_module_name()
    {
        Assert.Contains("name : 'ServicebusNamespaceDeploy${networkValidation}'", Core, StringComparison.Ordinal);
        Assert.Contains("name: 'webAppDeploy${networkValidation}${storageValidation}${sqlAuthValidation}'", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("fail('Private networking needs a Premium Service Bus namespace", Core, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Resolver joins the VNet only after every data-service endpoint exists, so it never
    /// starts in a network where its dependencies don't resolve.
    /// </summary>
    [TestMethod]
    public void Resolver_depends_on_every_data_service_private_endpoint()
    {
        const string dependsOn = """
              dependsOn: [
                peServiceBus
                peCosmos
                peSql
                peStorage
                peKeyVault
              ]
            """;
        var normalizedCore = Core.Replace("\r\n", "\n", StringComparison.Ordinal);
        var occurrences = normalizedCore.Split(dependsOn.Replace("\r\n", "\n", StringComparison.Ordinal)).Length - 1;

        Assert.AreEqual(2, occurrences);
    }

    [TestMethod]
    public void Nimbus_created_dns_links_fall_back_to_public_resolution()
    {
        var zones = Module("privateDnsZones.bicep");

        Assert.Contains("resolutionPolicy: 'NxDomainRedirect'", zones, StringComparison.Ordinal);
        Assert.Contains("registrationEnabled: false", zones, StringComparison.Ordinal);
    }

    /// <summary>The rollback cleanup deletes only resources carrying this tag.</summary>
    [TestMethod]
    public void Network_resources_carry_the_ownership_tag()
    {
        // The postfix suffix keeps the tag equal to PrivateNetworkCleanup.OwnerValue.
        Assert.Contains("'nimbus-deployment': '${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'", Core, StringComparison.Ordinal);
        Assert.Contains("'nimbus-deployment': '${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("tags: tags", Module("privateEndpoint.bicep"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The templates postfix only what the legacy pipeline postfixed, the same split as
    /// NamingConventions.Build: App Insights, the plans and the function storage account keep
    /// their names.
    /// </summary>
    [TestMethod]
    public void Resource_name_postfix_follows_the_legacy_layout()
    {
        Assert.Contains("var nameSuffix = empty(resourceNamePostfix) ? '' : '-${toLower(resourceNamePostfix)}'", Core, StringComparison.Ordinal);
        Assert.Contains("var nameSuffix = empty(resourceNamePostfix) ? '' : '-${toLower(resourceNamePostfix)}'", WebAppEntry, StringComparison.Ordinal);

        Assert.Contains("'sb-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'", Core, StringComparison.Ordinal);
        Assert.Contains("var cosmosAccountName = 'cosmos-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'", Core, StringComparison.Ordinal);
        Assert.Contains("var defaultSqlServerName = 'sql-${toLower(solutionId)}-${toLower(environment)}${nameSuffix}'", Core, StringComparison.Ordinal);
        Assert.Contains("var resolverFunctionAppName = 'func-${toLower(solutionId)}-${toLower(environment)}-resolver${nameSuffix}'", Core, StringComparison.Ordinal);
        Assert.Contains("var managementWebAppName = 'webapp-${toLower(solutionId)}-${toLower(environment)}-management${nameSuffix}'", WebAppEntry, StringComparison.Ordinal);

        Assert.Contains("var appInsightsName = 'ai-${toLower(solutionId)}-${toLower(environment)}-global-tracelog'", Core, StringComparison.Ordinal);
        Assert.Contains("var managementAppServicePlanName = 'asp-${toLower(solutionId)}-${toLower(environment)}-management'", Core, StringComparison.Ordinal);
        Assert.Contains("var coreAppServicePlanName = 'asp-${toLower(solutionId)}-${toLower(environment)}-core'", Core, StringComparison.Ordinal);
        Assert.Contains("var appServicePlanName = 'asp-${toLower(solutionId)}-${toLower(environment)}-management'", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("empty(funcStorageAccountName) ? 'st${toLower(solutionId)}${toLower(environment)}func' : funcStorageAccountName", Core, StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_reused_storage_account_keeps_its_sku_and_kind()
    {
        var storage = Module("storageaccount.bicep");

        Assert.Contains("kind: kind", storage, StringComparison.Ordinal);
        Assert.Contains("name: skuName", storage, StringComparison.Ordinal);
        Assert.Contains("skuName: funcStorageSkuName", Core, StringComparison.Ordinal);
        Assert.Contains("kind: funcStorageKind", Core, StringComparison.Ordinal);
    }

    /// <summary>Regression: a reused account's firewall rules were replaced by the defaults on every deploy.</summary>
    [TestMethod]
    public void A_reused_storage_account_keeps_its_network_rules()
    {
        var storage = Module("storageaccount.bicep");

        Assert.Contains("param existingNetworkAcls object = {}", storage, StringComparison.Ordinal);
        Assert.Contains("union(existingNetworkAcls, {", storage, StringComparison.Ordinal);
        Assert.Contains("(empty(existingNetworkAcls) ? defaultNetworkAcls : existingNetworkAcls)", storage, StringComparison.Ordinal);
        Assert.Contains("networkAcls: networkAcls", storage, StringComparison.Ordinal);
        Assert.Contains("existingNetworkAcls: funcStorageNetworkAcls", Core, StringComparison.Ordinal);
    }

    [TestMethod]
    public void External_dns_mode_creates_endpoints_without_zone_groups()
    {
        Assert.Contains("var registersDns = isPrivate && privateDnsMode != 'external'", Core, StringComparison.Ordinal);
        Assert.Contains("= if (!empty(privateDnsZoneIds))", Module("privateEndpoint.bicep"), StringComparison.Ordinal);
    }

    [TestMethod]
    public void Cosmos_template_no_longer_reads_account_keys()
    {
        Assert.DoesNotContain("listConnectionStrings", Module("cosmosDB.bicep"), StringComparison.Ordinal);
    }
}
