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

    [TestMethod]
    [DataRow("EventGrid__WebhookKey")]
    [DataRow("TicketLinkTemplate")]
    [DataRow("RepositoryUrl")]
    public void Preserved_secure_settings_cover_the_hand_set_key(string key)
    {
        var preserved = Variable("preservedExistingSettings");

        Assert.Contains($"toLower(s.key) == '{key.ToLowerInvariant()}'", preserved, StringComparison.Ordinal);
        Assert.Contains(
            "((toLower(s.key) == 'eventgrid__webhookkey' || toLower(s.key) == 'ticketlinktemplate' || toLower(s.key) == 'repositoryurl') && !contains(templateManagedKeys, s.key))",
            preserved,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The three hand-set keys (including the webhook secret) travel only through the secure
    /// settings object and never through the plain settings array or any template output.
    /// </summary>
    [TestMethod]
    [DataRow("EventGrid__WebhookKey")]
    [DataRow("TicketLinkTemplate")]
    [DataRow("RepositoryUrl")]
    public void Preserved_hand_set_keys_travel_only_through_the_secure_path_and_never_in_an_output(string key)
    {
        Assert.Contains($"toLower(s.key) == '{key.ToLowerInvariant()}'", Variable("preservedExistingSettings"), StringComparison.Ordinal);
        Assert.Contains("var webAppSecretSettings = union(preservedExistingSettings, ", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("secretSettings: webAppSecretSettings", WebAppEntry, StringComparison.Ordinal);

        var plain = Variable("preservedOperatorAppSettings") + Variable("webappsettingsFinal");
        Assert.IsFalse(plain.Contains(key, StringComparison.OrdinalIgnoreCase), $"'{key}' must not travel in plain settings.");

        Assert.IsFalse(
            Regex.IsMatch(WebAppEntry, @"^\s*output\s+", RegexOptions.Multiline),
            "deploy.webapp.bicep must not declare outputs that could expose preserved settings.");

        var webAppModule = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Context.WebAppBicepPath)!, "templates", "webApp.bicep"));
        var outputs = Regex.Matches(webAppModule, @"^\s*output\s+(?<name>\w+)\s+", RegexOptions.Multiline)
            .Select(m => m.Groups["name"].Value)
            .ToList();
        CollectionAssert.AreEquivalent(new[] { "id", "name", "identity" }, outputs);
    }

    /// <summary>
    /// Verifies against the actual template declarations that neither deploy.webapp.bicep nor
    /// templates/webApp.bicep writes any of the three hand-set keys itself.
    /// </summary>
    [TestMethod]
    [DataRow("EventGrid__WebhookKey")]
    [DataRow("TicketLinkTemplate")]
    [DataRow("RepositoryUrl")]
    public void Template_does_not_write_the_preserved_hand_set_key_itself(string key)
    {
        var normalizedKey = key.Replace(":", "__", StringComparison.Ordinal);
        var webAppModule = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Context.WebAppBicepPath)!, "templates", "webApp.bicep"));

        var writtenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var varName in new[]
        {
            "coreWebAppSettings",
            "cosmosSetting",
            "identitySettings",
            "alertMailSettings",
            "alertWebhookTokenSettings",
            "costVisibilitySettings",
            "developmentDiagnosticSettings",
        })
        {
            foreach (Match match in Regex.Matches(Variable(varName), @"name:\s*'(?<name>[^']+)'"))
            {
                writtenKeys.Add(match.Groups["name"].Value.Replace(":", "__", StringComparison.Ordinal));
            }
        }

        foreach (var varName in new[] { "coreWebAppSecretSettings", "webAppSecretSettingNames" })
        {
            foreach (Match match in Regex.Matches(Variable(varName), @"(?<name>[A-Za-z_][A-Za-z0-9_:]*)\s*:"))
            {
                writtenKeys.Add(match.Groups["name"].Value.Replace(":", "__", StringComparison.Ordinal));
            }
        }

        foreach (Match match in Regex.Matches(webAppModule, @"name:\s*'(?<name>[^']+)'"))
        {
            writtenKeys.Add(match.Groups["name"].Value.Replace(":", "__", StringComparison.Ordinal));
        }

        Assert.IsNotEmpty(writtenKeys, "Expected to extract template-owned WebApp app setting names.");
        Assert.IsFalse(writtenKeys.Contains(normalizedKey), $"Template writes '{key}' itself; it must not be treated as a hand-set key.");
        Assert.Contains($"toLower(s.key) == '{key.ToLowerInvariant()}'", Variable("preservedExistingSettings"), StringComparison.Ordinal);
        Assert.Contains("var webAppSecretSettings = union(preservedExistingSettings, ", WebAppEntry, StringComparison.Ordinal);
        Assert.Contains("var templateManagedKeys = map(webappsettings, managed => managed.name)", WebAppEntry, StringComparison.Ordinal);
    }
}
