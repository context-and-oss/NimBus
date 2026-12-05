#pragma warning disable CA1707, CA2007

using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// With the vault on, no <c>@secure()</c> parameter of an entry template reaches an app setting as
/// a literal (hardening part 3). The templates make that checkable by construction:
/// <list type="number">
///   <item>a secure parameter is used only in an emptiness check, in a <c>*SecretValues</c>
///   variable, in the connection string built from it, or as the SQL server's own admin password;</item>
///   <item>a <c>*SecretValues</c> variable is used only as the <c>secretValues</c> of
///   <c>templates/appSecrets.bicep</c>;</item>
///   <item>that module returns Key Vault references whenever it has a vault, built from the secret
///   names alone.</item>
/// </list>
/// A new secret wired straight into an app setting breaks rule 1 and fails here.
/// </summary>
[TestClass]
public sealed partial class BicepKeyVaultSecretSyncTests
{
    /// <summary>Deprecated, ignored parameters: declared for compatibility, used nowhere.</summary>
    private static readonly string[] Deprecated = ["apiKey", "instrumentationKey"];

    /// <summary>Declarations, besides <c>*SecretValues</c> variables, allowed to hold a secure parameter, and why.</summary>
    private static readonly Dictionary<string, string> AllowedHolders = new(StringComparer.Ordinal)
    {
        ["azureSql"] = "The SQL server's own administrator password, not an app setting.",
        ["sqlResolverConnectionString"] = "The provisioned or external connection string; used only in resolverSecretValues.",
        ["storageValidation"] = "Its error message names the parameter.",
        ["sqlAuthValidation"] = "Checks that a managed-identity connection string carries no password; its error message names the parameter.",
    };

    [TestMethod]
    [DataRow("deploy.core.bicep")]
    [DataRow("deploy.webapp.bicep")]
    public void Secure_parameters_reach_app_settings_only_through_the_secrets_module(string template)
    {
        var text = SiteHardeningTests.Template(template);
        var secureParameters = SecureParameter().Matches(text).Select(m => m.Groups["name"].Value).Except(Deprecated).ToList();
        Assert.IsNotEmpty(secureParameters, $"{template} declares no secure parameters.");

        foreach (var (declaration, body) in Declarations(text))
        {
            var code = CodeOnly(body);
            foreach (var parameter in secureParameters)
            {
                var uses = Regex.Count(code, $@"\b{parameter}\b") - Regex.Count(code, $@"empty\({parameter}\)");
                if (uses == 0 || declaration == $"param {parameter}")
                {
                    continue;
                }

                var name = declaration.Split(' ')[1];
                Assert.IsTrue(
                    name.EndsWith("SecretValues", StringComparison.Ordinal) || AllowedHolders.ContainsKey(name),
                    $"{template}: '{declaration}' uses the secure parameter '{parameter}'. Route it through a *SecretValues variable and templates/appSecrets.bicep.");
            }
        }

        foreach (var parameter in Deprecated.Where(parameter => text.Contains($"param {parameter} ", StringComparison.Ordinal)))
        {
            Assert.AreEqual(1, Regex.Count(CodeOnly(text), $@"\b{parameter}\b"), $"{template}: the deprecated '{parameter}' must stay unused.");
        }
    }

    [TestMethod]
    [DataRow("deploy.core.bicep", "resolverSecretValues", "resolverSecrets")]
    [DataRow("deploy.webapp.bicep", "webAppSecretValues", "webAppSecrets")]
    public void Secret_values_go_only_to_the_secrets_module(string template, string variable, string module)
    {
        var text = SiteHardeningTests.Template(template);
        var uses = Declarations(text).Where(d => Regex.IsMatch(CodeOnly(d.Body), $@"\b{variable}\b")).Select(d => d.Declaration).ToList();

        CollectionAssert.AreEquivalent(new[] { $"var {variable}", $"module {module}" }, uses);
        var moduleBody = Declarations(text).Single(d => d.Declaration == $"module {module}").Body;
        Assert.Contains("'templates/appSecrets.bicep'", moduleBody, StringComparison.Ordinal);
        Assert.Contains($"secretValues: {variable}", moduleBody, StringComparison.Ordinal);
        Assert.Contains("vaultName: usesKeyVault ? keyVaultName : ''", moduleBody, StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_secrets_module_returns_references_built_from_names_alone_whenever_it_has_a_vault()
    {
        var module = SiteHardeningTests.Template("templates", "appSecrets.bicep");
        var declarations = Declarations(module).ToDictionary(d => d.Declaration, d => d.Body, StringComparer.Ordinal);

        Assert.Contains("@secure()\noutput settings object = useKeyVault ? referenceSettings : literalSettings", module, StringComparison.Ordinal);
        Assert.Contains("var useKeyVault = !empty(vaultName)", module, StringComparison.Ordinal);
        Assert.Contains("@Microsoft.KeyVault(VaultName=${vaultName};SecretName=${setting.value})", declarations["var referenceSettings"], StringComparison.Ordinal);
        Assert.DoesNotContain("secretValues", declarations["var referenceSettings"], StringComparison.Ordinal);
    }

    /// <summary>Top-level declarations (keyword and name) with their full text, decorators excluded.</summary>
    private static List<(string Declaration, string Body)> Declarations(string text)
    {
        var result = new List<(string, string)>();
        var starts = TopLevelDeclaration().Matches(text).ToList();
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1].Index : text.Length;
            result.Add(($"{starts[i].Groups["kind"].Value} {starts[i].Groups["name"].Value}", text[starts[i].Index..end]));
        }

        return result;
    }

    /// <summary>The text without comments and string literals, keeping the expressions inside <c>${...}</c>.</summary>
    private static string CodeOnly(string text)
    {
        var withoutComments = Regex.Replace(text, @"//[^\n]*", string.Empty);
        return StringLiteral().Replace(withoutComments, literal =>
        {
            var interpolations = new StringBuilder(" ");
            foreach (Match expression in Regex.Matches(literal.Value, @"\$\{(?<expr>[^}]*)\}"))
            {
                interpolations.Append(expression.Groups["expr"].Value).Append(' ');
            }

            return interpolations.ToString();
        });
    }

    [GeneratedRegex(@"@secure\(\)\n(?:[@#].*\n)*param (?<name>\w+)")]
    private static partial Regex SecureParameter();

    [GeneratedRegex(@"^(?<kind>param|var|module|resource|output|func)\s+(?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex TopLevelDeclaration();

    [GeneratedRegex(@"'(?:[^'\\]|\\.)*'")]
    private static partial Regex StringLiteral();
}
