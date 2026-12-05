#pragma warning disable CA1707, CA2007
using System.Text.RegularExpressions;
using NimBus.CommandLine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Pins which existing WebApp app settings <c>deploy.webapp.bicep</c> carries across a
/// redeploy. App-settings deployment is a full replace, so a key the template neither sets nor
/// preserves is removed. CI has no Bicep compiler, so these are text checks on the template the
/// CLI ships; compile it with <c>bicep build</c> when changing it.
/// </summary>
/// <remarks>
/// Reads the Bicep templates extracted from the CLI assembly, so it never runs in parallel
/// with the other template readers:
/// <see cref="BicepTemplateProviderTests.Extraction_IsIdempotentAndRepairsTruncatedFiles"/>
/// empties an extracted template on purpose and a parallel reader would see it empty.
/// </remarks>
[DoNotParallelize]
[TestClass]
public class WebAppSettingsPreservationTemplateTests
{
    private static readonly CommandContext Context = new(null);

    private static string WebAppEntry => File.ReadAllText(Context.WebAppBicepPath);

    /// <summary>The full <c>var name = ...</c> expression, up to the next top-level declaration or comment.</summary>
    private static string Variable(string name)
    {
        var match = Regex.Match(
            WebAppEntry,
            $@"^var {Regex.Escape(name)} = .*?(?=^(?:var |param |module |resource |output |//|@)|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.IsTrue(match.Success, $"var {name} not found in deploy.webapp.bicep.");
        return match.Value;
    }

    [TestMethod]
    [DataRow("NimBusIdentity__")]
    [DataRow("NimBus__")]
    public void Preserved_secure_settings_cover_the_prefix(string prefix)
    {
        Assert.Contains($"startsWith(s.key, '{prefix}')", Variable("preservedExistingSettings"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The new prefixes survive regardless of the identity, alert or storage parameters of this
    /// deployment: a redeploy without identity options must keep NimBusIdentity__ConnectionString.
    /// </summary>
    [TestMethod]
    public void Preserved_secure_settings_do_not_depend_on_deployment_parameters()
    {
        var preserved = Variable("preservedExistingSettings");
        foreach (var name in new[] { "identityEnabled", "identityAdminEmail", "alertMailEnabled", "alertWebhookSigningKey", "hasSql", "hasCosmos" })
        {
            Assert.DoesNotContain(name, preserved, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void Template_managed_keys_and_the_mcp_prefix_are_excluded_from_the_secure_path()
    {
        var preserved = Variable("preservedExistingSettings");
        Assert.Contains("!contains(templateManagedKeys, s.key)", preserved, StringComparison.Ordinal);
        Assert.Contains("!startsWith(s.key, 'NimBus__Mcp__')", preserved, StringComparison.Ordinal);
    }

    /// <summary>
    /// Preserved values reach the WebApp only as the secure object, so secrets such as
    /// NimBusIdentity__ConnectionString stay out of deployment history, and template secrets
    /// listed after them in the union win on a key collision.
    /// </summary>
    [TestMethod]
    public void Preserved_values_travel_as_secret_settings_with_template_secrets_winning()
    {
        Assert.Contains(
            "var webAppSecretSettings = union(preservedExistingSettings, ",
            WebAppEntry,
            StringComparison.Ordinal);
        Assert.Contains("secretSettings: webAppSecretSettings", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("settings:webappsettingsFinal", WebAppEntry, StringComparison.Ordinal);

        var plain = Variable("preservedOperatorAppSettings") + Variable("webappsettingsFinal");
        Assert.DoesNotContain("preservedExistingSettings", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("'NimBusIdentity__'", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("'NimBus__')", plain, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Existing_settings_are_read_only_when_the_web_app_exists()
    {
        Assert.Contains(
            "var existingAppSettings = webAppExists ? list(resourceId('Microsoft.Web/sites/config', managementWebAppName, 'appsettings'), '2022-03-01').properties : {}",
            WebAppEntry,
            StringComparison.Ordinal);
        Assert.Contains("items(existingAppSettings)", Variable("preservedExistingSettings"), StringComparison.Ordinal);
    }
}
