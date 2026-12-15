#pragma warning disable CA1707, CA2007

using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Every resource NimBus deploys that supports diagnostic settings sends them to Log Analytics
/// (hardening part 1). A resource type added to any template must either get a diagnostics
/// module wired from an entry template, or be listed below as deliberately exempt, with the
/// reason. Without this, a new resource would silently ship without logs.
/// </summary>
[TestClass]
public sealed partial class BicepDiagnosticSettingsSyncTests
{
    /// <summary>Resource type → the diagnostics module that covers it.</summary>
    private static readonly Dictionary<string, string> Covered = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.ServiceBus/namespaces"] = "serviceBusDiagnostics.bicep",
        ["Microsoft.DocumentDB/databaseAccounts"] = "cosmosDbDiagnostics.bicep",
        ["Microsoft.Sql/servers/databases"] = "sqlDatabaseDiagnostics.bicep",
        ["Microsoft.Storage/storageAccounts/blobServices"] = "storageDiagnostics.bicep",
        ["Microsoft.Web/sites"] = "siteDiagnostics.bicep",
        ["Microsoft.KeyVault/vaults"] = "keyVaultDiagnostics.bicep",
    };

    /// <summary>Resource types that get no diagnostic setting, and why.</summary>
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.ServiceBus/namespaces/networkRuleSets"] = "Child configuration of the namespace, which has the setting.",
        ["Microsoft.DocumentDB/databaseAccounts/sqlDatabases"] = "Logged through the account's setting.",
        ["Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers"] = "Logged through the account's setting.",
        ["Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments"] = "Role assignment; no logs.",
        ["Microsoft.Sql/servers"] = "Diagnostic settings for Azure SQL are per database.",
        ["Microsoft.Sql/servers/firewallRules"] = "Configuration; no logs.",
        ["Microsoft.Sql/servers/virtualNetworkRules"] = "Configuration; no logs.",
        ["Microsoft.Storage/storageAccounts"] = "The account's blob service carries the setting; the Functions host's queue and table traffic is its own housekeeping.",
        ["Microsoft.Storage/storageAccounts/blobServices/containers"] = "Logged through the blob service's setting.",
        ["Microsoft.Storage/storageAccounts/fileServices"] = "The Elastic Premium content share; its traffic is the Functions host's own.",
        ["Microsoft.Storage/storageAccounts/fileServices/shares"] = "Logged through the file service, which is exempt.",
        ["Microsoft.Web/serverfarms"] = "App Service plans emit metrics only, available in Azure Monitor without a setting.",
        ["Microsoft.KeyVault/vaults/secrets"] = "Logged through the vault's setting (AuditEvent).",
        ["Microsoft.Insights/components"] = "Its telemetry already lands in its Log Analytics workspace.",
        ["Microsoft.OperationalInsights/workspaces"] = "The destination itself.",
        ["Microsoft.Insights/diagnosticSettings"] = "Monitoring configuration.",
        ["Microsoft.Insights/metricAlerts"] = "Monitoring configuration.",
        ["Microsoft.Insights/scheduledQueryRules"] = "Monitoring configuration.",
        ["Microsoft.Insights/actionGroups"] = "Monitoring configuration.",
        ["Microsoft.Insights/workbooks"] = "Monitoring configuration.",
        ["Microsoft.Authorization/roleAssignments"] = "Recorded in the subscription's Activity Log.",
        ["Microsoft.Network/privateEndpoints"] = "Metrics only, available in Azure Monitor without a setting.",
        ["Microsoft.Network/privateEndpoints/privateDnsZoneGroups"] = "Configuration; no logs.",
        ["Microsoft.Network/privateDnsZones"] = "No resource logs; metrics only.",
        ["Microsoft.Network/privateDnsZones/virtualNetworkLinks"] = "Configuration; no logs.",
        ["Microsoft.Network/virtualNetworks"] = "Optional starter network plumbing deployed before the core monitoring workspace exists; metrics available in Azure Monitor.",
        ["Microsoft.Network/natGateways"] = "Optional starter network outbound NAT; metrics only, available in Azure Monitor without a setting.",
        ["Microsoft.Network/publicIPAddresses"] = "Optional starter network NAT gateway public IP; metrics available in Azure Monitor without a setting.",
    };

    [TestMethod]
    public void Every_deployed_resource_type_is_covered_or_deliberately_exempt()
    {
        var undecided = DeclaredResourceTypes()
            .Where(type => !Covered.ContainsKey(type) && !Exempt.ContainsKey(type))
            .ToList();

        Assert.IsEmpty(undecided,
            $"These resource types have no diagnostic setting and no exemption: {string.Join(", ", undecided)}. " +
            "Add a module under deploy/bicep/templates/diagnostics and wire it from the entry template, or add the type to Exempt with the reason.");
    }

    [TestMethod]
    public void Every_covered_type_is_deployed_and_its_diagnostics_module_is_wired()
    {
        var declared = DeclaredResourceTypes();
        var entries = EntryTemplates();

        foreach (var (type, module) in Covered)
        {
            Assert.Contains(type, declared, $"{type} is listed as covered but no template deploys it; remove it from Covered.");
            Assert.IsTrue(
                entries.Any(entry => entry.Contains($"'templates/diagnostics/{module}'", StringComparison.Ordinal)),
                $"No entry template uses templates/diagnostics/{module}, so {type} gets no diagnostic setting.");
        }
    }

    [TestMethod]
    public void Every_diagnostics_module_writes_a_setting_on_its_resource_and_honours_an_empty_workspace()
    {
        foreach (var path in Directory.GetFiles(Path.Combine(BicepRoot(), "templates", "diagnostics"), "*.bicep"))
        {
            var module = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);

            Assert.Contains("'Microsoft.Insights/diagnosticSettings@", module, StringComparison.Ordinal, Path.GetFileName(path));
            Assert.MatchesRegex(@"\n  scope: \w+\n", module, Path.GetFileName(path));
            Assert.Contains("= if (!empty(workspaceId))", module, StringComparison.Ordinal, Path.GetFileName(path));
        }
    }

    [TestMethod]
    public void Diagnostics_follow_the_monitor_diagnostics_parameter_in_both_entry_templates()
    {
        foreach (var entry in EntryTemplates())
        {
            Assert.Contains("param monitorDiagnostics string = 'audit'", entry, StringComparison.Ordinal);
            Assert.Contains("var diagnosticsWorkspaceId = monitorDiagnostics == 'off' ? '' : effectiveWorkspaceId", entry, StringComparison.Ordinal);
        }
    }

    internal static HashSet<string> DeclaredResourceTypes()
    {
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.GetFiles(BicepRoot(), "*.bicep", SearchOption.AllDirectories))
        {
            foreach (Match match in ResourceDeclaration().Matches(File.ReadAllText(path)))
            {
                if (!match.Groups["existing"].Success)
                {
                    types.Add(match.Groups["type"].Value);
                }
            }
        }

        return types;
    }

    private static string[] EntryTemplates() =>
    [
        SiteHardeningTests.Template("deploy.core.bicep"),
        SiteHardeningTests.Template("deploy.webapp.bicep"),
    ];

    private static string BicepRoot() => Path.Combine(SiteHardeningTests.RepositoryRoot(), "deploy", "bicep");

    [GeneratedRegex(@"^resource\s+\w+\s+'(?<type>[^@']+)@[^']+'\s+(?<existing>existing\s+)?=", RegexOptions.Multiline)]
    private static partial Regex ResourceDeclaration();
}
