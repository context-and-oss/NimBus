#pragma warning disable CA1707, CA2007
#pragma warning disable CA1861

using System.Text.Json;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The endpoint alert webhook settings: the signing key from the environment, the
/// <c>--alert-webhook-token</c> option, and how both reach the two Bicep templates.
/// </summary>
[TestClass]
public sealed class AlertWebhookDeploymentTests
{
    private const string SigningKey = "0123456789abcdef0123456789abcdef";

    // ── Parsing ────────────────────────────────────────────────────────────────────────

    [TestMethod]
    public void Without_a_key_or_a_token_alert_webhooks_are_off()
        => Assert.IsNull(AlertWebhookSelection.Parse([], signingKey: null));

    [TestMethod]
    public void A_key_alone_turns_alert_webhooks_on()
    {
        var webhook = AlertWebhookSelection.Parse([], SigningKey);

        Assert.IsNotNull(webhook);
        Assert.AreEqual(SigningKey, webhook.SigningKey);
        Assert.IsEmpty(webhook.BearerTokens);
    }

    [TestMethod]
    public void A_short_key_is_rejected_without_being_printed()
    {
        var exception = Assert.ThrowsExactly<CommandException>(() => AlertWebhookSelection.Parse([], "short-key-marker"));

        Assert.Contains(DeploymentSecrets.AlertWebhookSigningKeyEnvironmentVariable, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("short-key-marker", exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_token_without_a_key_is_rejected()
    {
        var exception = Assert.ThrowsExactly<CommandException>(
            () => AlertWebhookSelection.Parse(["https://agent.example.com/api/=https://azuresre.dev"], signingKey: null));

        Assert.Contains(DeploymentSecrets.AlertWebhookSigningKeyEnvironmentVariable, exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Tokens_are_split_into_a_prefix_and_an_audience()
    {
        var webhook = AlertWebhookSelection.Parse(
            [" https://agent.example.com/api/triggers=https://azuresre.dev ", "https://other.example.com/=59f0a04a-b322-4310-adc9-39ac41e9631e"],
            SigningKey);

        Assert.AreSequenceEqual(
            [
                new AlertWebhookBearerTokenDeployment("https://agent.example.com/api/triggers", "https://azuresre.dev"),
                new AlertWebhookBearerTokenDeployment("https://other.example.com/", "59f0a04a-b322-4310-adc9-39ac41e9631e"),
            ],
            webhook!.BearerTokens);
    }

    [TestMethod]
    [DataRow("https://agent.example.com/api/")]
    [DataRow("https://agent.example.com/api/=")]
    [DataRow("=https://azuresre.dev")]
    [DataRow("http://agent.example.com/api/=https://azuresre.dev")]
    [DataRow("agent.example.com=https://azuresre.dev")]
    [DataRow("https://agent.example.com/api/?code=1=https://azuresre.dev")]
    [DataRow("https://user@agent.example.com/api/=https://azuresre.dev")]
    [DataRow("https://agent.example.com/api/=two words")]
    public void A_malformed_token_is_rejected(string token)
    {
        var exception = Assert.ThrowsExactly<CommandException>(() => AlertWebhookSelection.Parse([token], SigningKey));

        Assert.Contains(AlertWebhookSelection.TokenOption, exception.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_signing_key_is_read_from_and_removed_from_the_environment()
    {
        var environment = new Dictionary<string, string?>
        {
            [DeploymentSecrets.AlertWebhookSigningKeyEnvironmentVariable] = SigningKey,
            ["PATH"] = "expected-path",
        };

        var secrets = DeploymentSecrets.Load(name => environment.GetValueOrDefault(name));
        DeploymentSecrets.RemoveFrom(environment);

        Assert.AreEqual(SigningKey, secrets.AlertWebhookSigningKey);
        Assert.DoesNotContain(DeploymentSecrets.AlertWebhookSigningKeyEnvironmentVariable, environment.Keys);
        Assert.AreEqual("expected-path", environment["PATH"]);
    }

    // ── What reaches the templates ─────────────────────────────────────────────────────

    private static async Task<(RecordedDeployment Core, RecordedDeployment WebApp)> DeployAsync(AlertWebhookDeployment? alertWebhook)
    {
        var azureCli = new RecordingAzureCliRunner();
        var deployer = new InfrastructureDeployer(new CommandContext(Path.GetTempPath()), azureCli);
        var options = new InfrastructureOptions(
            "nimbus",
            "dev",
            "rg-nimbus-dev",
            ResourceNamePostFix: null,
            Location: null,
            WebAppVersion: "test",
            AlertWebhook: alertWebhook);

        await deployer.ApplyAsync(options, CancellationToken.None);

        var core = azureCli.Deployments.Single(d => d.Arguments.Any(a => a.EndsWith("deploy.core.bicep", StringComparison.Ordinal)));
        var webApp = azureCli.Deployments.Single(d => d.Arguments.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal)));
        return (core, webApp);
    }

    [TestMethod]
    public async Task Without_alert_webhooks_no_alert_webhook_parameter_is_passed()
    {
        var (core, webApp) = await DeployAsync(alertWebhook: null);

        Assert.DoesNotContain(argument => argument.StartsWith("alertWebhook", StringComparison.Ordinal), core.Arguments);
        Assert.DoesNotContain(name => name.StartsWith("alertWebhook", StringComparison.Ordinal), core.SecureParameters.Keys);
        Assert.DoesNotContain(argument => argument.StartsWith("alertWebhook", StringComparison.Ordinal), webApp.Arguments);
        Assert.DoesNotContain(name => name.StartsWith("alertWebhook", StringComparison.Ordinal), webApp.SecureParameters.Keys);
    }

    [TestMethod]
    public async Task The_signing_key_reaches_both_templates_and_only_securely()
    {
        var (core, webApp) = await DeployAsync(new AlertWebhookDeployment(SigningKey, []));

        Assert.AreEqual(SigningKey, core.SecureParameters["alertWebhookSigningKey"]);
        Assert.AreEqual(SigningKey, webApp.SecureParameters["alertWebhookSigningKey"]);
        Assert.DoesNotContain(argument => argument.Contains(SigningKey, StringComparison.Ordinal), core.Arguments);
        Assert.DoesNotContain(argument => argument.Contains(SigningKey, StringComparison.Ordinal), webApp.Arguments);
        Assert.DoesNotContain(argument => argument.StartsWith("alertWebhookBearerTokens", StringComparison.Ordinal), core.Arguments);
    }

    [TestMethod]
    public async Task The_token_entries_reach_both_templates_as_json()
    {
        var (core, webApp) = await DeployAsync(new AlertWebhookDeployment(
            SigningKey,
            [new AlertWebhookBearerTokenDeployment("https://agent.example.com/api/triggers", "https://azuresre.dev")]));

        const string name = "alertWebhookBearerTokens=";
        var argument = core.Arguments.Single(a => a.StartsWith(name, StringComparison.Ordinal));
        using var json = JsonDocument.Parse(argument[name.Length..]);
        var entry = json.RootElement.EnumerateArray().Single();
        Assert.AreEqual("https://agent.example.com/api/triggers", entry.GetProperty("urlPrefix").GetString());
        Assert.AreEqual("https://azuresre.dev", entry.GetProperty("audience").GetString());
        // Spec 053: the WebApp delivers alert rule notices, so it gets the same prefixes.
        Assert.AreEqual(argument, webApp.Arguments.Single(a => a.StartsWith(name, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Both_templates_declare_the_parameters_and_keep_the_key_secure()
    {
        var root = FindRepositoryRoot();
        var core = ReadNormalized(Path.Combine(root, "deploy", "bicep", "deploy.core.bicep"));
        var webApp = ReadNormalized(Path.Combine(root, "deploy", "bicep", "deploy.webapp.bicep"));

        Assert.Contains("@secure()\nparam alertWebhookSigningKey string", core, StringComparison.Ordinal);
        Assert.Contains("param alertWebhookBearerTokens array", core, StringComparison.Ordinal);
        Assert.Contains("@secure()\nparam alertWebhookSigningKey string", webApp, StringComparison.Ordinal);

        // The key reaches the apps only through the secrets module (a Key Vault reference, or the
        // module's secure output without a vault): a plain settings array is kept in the nested
        // deployment's history.
        Assert.Contains("{ 'resolver-alert-webhook-signing-key': alertWebhookSigningKey }", core, StringComparison.Ordinal);
        Assert.Contains("{ NimBus__Alerts__Webhook__SigningKey: 'resolver-alert-webhook-signing-key' }", core, StringComparison.Ordinal);
        Assert.Contains("{ 'webapp-alert-webhook-signing-key': alertWebhookSigningKey }", webApp, StringComparison.Ordinal);
        Assert.Contains("{ NimBus__Alerts__Webhook__SigningKey: 'webapp-alert-webhook-signing-key' }", webApp, StringComparison.Ordinal);
        Assert.DoesNotContain("value: alertWebhookSigningKey", core, StringComparison.Ordinal);
        Assert.DoesNotContain("value: alertWebhookSigningKey", webApp, StringComparison.Ordinal);
    }

    private static string ReadNormalized(string path) => File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "deploy", "bicep", "deploy.core.bicep")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
