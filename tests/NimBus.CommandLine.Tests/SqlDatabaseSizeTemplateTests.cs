#pragma warning disable CA1707, CA2007

using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Pins the Azure SQL database size parameters and conditional resource in the embedded
/// Bicep templates: raw Bicep deployments keep creating the database as S0, while <c>nb</c>
/// can omit an existing database so an incremental deployment leaves its SKU and non-SKU
/// settings untouched, and both templates accept Basic and S0 through S4.
/// </summary>
/// <remarks>
/// Reads the Bicep templates extracted from the CLI assembly, so it never runs in parallel
/// with the other template readers:
/// <see cref="BicepTemplateProviderTests.Extraction_IsIdempotentAndRepairsTruncatedFiles"/>
/// empties an extracted template on purpose and a parallel reader would see it empty.
/// </remarks>
[DoNotParallelize]
[TestClass]
public sealed partial class SqlDatabaseSizeTemplateTests
{
    private static readonly CommandContext Context = new(null);

    private static readonly string[] ExpectedAllowedSkus = ["Basic", "S0", "S1", "S2", "S3", "S4"];

    private static string Core => File.ReadAllText(Context.CoreBicepPath);

    private static string AzureSql => File.ReadAllText(Path.Combine(
        Path.GetDirectoryName(Context.CoreBicepPath)!,
        "templates",
        "azureSql.bicep"));

    [TestMethod]
    public void AzureSql_module_guards_database_resource_with_deployDatabase_defaulting_to_true()
    {
        var sql = AzureSql;

        Assert.Contains("param deployDatabase bool = true", sql, StringComparison.Ordinal);
        Assert.MatchesRegex(ConditionalSqlDatabaseResource(), sql);
    }

    /// <summary>
    /// Referencing <c>sqlDatabase.name</c> on a conditional resource fails Bicep compilation
    /// (BCP318); the output must read the <c>databaseName</c> parameter instead.
    /// </summary>
    [TestMethod]
    public void AzureSql_module_outputs_databaseName_from_parameter_not_conditional_resource()
    {
        var sql = AzureSql;

        Assert.Contains("output databaseName string = databaseName", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("sqlDatabase.name", sql, StringComparison.Ordinal);
    }

    [TestMethod]
    public void AzureSql_module_allows_Basic_and_S0_through_S4_with_S0_default()
    {
        var allowed = ExtractAllowedList(AzureSql, "skuName");

        CollectionAssert.AreEqual(ExpectedAllowedSkus, allowed);
        Assert.Contains("param skuName string = 'S0'", AzureSql, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Core_template_forwards_deploySqlDatabase_and_sqlDatabaseSku_to_azureSql_module()
    {
        var core = Core;

        Assert.Contains("param deploySqlDatabase bool = true", core, StringComparison.Ordinal);
        Assert.Contains("param sqlDatabaseSku string = 'S0'", core, StringComparison.Ordinal);
        CollectionAssert.AreEqual(ExpectedAllowedSkus, ExtractAllowedList(core, "sqlDatabaseSku"));

        var moduleMatch = AzureSqlModuleBlock().Match(core);
        Assert.IsTrue(moduleMatch.Success, "module azureSql not found in deploy.core.bicep.");
        Assert.Contains("deployDatabase: deploySqlDatabase", moduleMatch.Value, StringComparison.Ordinal);
        Assert.Contains("skuName: sqlDatabaseSku", moduleMatch.Value, StringComparison.Ordinal);
    }

    private static List<string> ExtractAllowedList(string template, string parameterName)
    {
        var pattern = $@"@allowed\(\s*\[(?<values>[^\]]+)\]\s*\)\s*param\s+{Regex.Escape(parameterName)}\s+string\b";
        var match = Regex.Match(template, pattern, RegexOptions.Singleline);
        Assert.IsTrue(match.Success, $"@allowed(...) param {parameterName} string not found.");

        return QuotedValue().Matches(match.Groups["values"].Value)
            .Select(m => m.Groups["value"].Value)
            .ToList();
    }

    [GeneratedRegex(@"'(?<value>[^']+)'")]
    private static partial Regex QuotedValue();

    [GeneratedRegex(@"^resource\s+sqlDatabase\s+'Microsoft\.Sql/servers/databases@[^']+'\s*=\s*if\s*\(\s*deployDatabase\s*\)\s*\{", RegexOptions.Multiline)]
    private static partial Regex ConditionalSqlDatabaseResource();

    [GeneratedRegex(@"^module\s+azureSql\s+'templates/azureSql\.bicep'.*?(?=^module\s+|\z)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex AzureSqlModuleBlock();
}
