#pragma warning disable CA1707, CA2007
#pragma warning disable CA1861

using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.CommandLine.Commands;

namespace NimBus.CommandLine.Tests;

/// <summary>How the alert mail options reach <c>deploy.core.bicep</c> and <c>deploy.webapp.bicep</c>.</summary>
[TestClass]
[DoNotParallelize]
public sealed class InfrastructureDeployerAlertMailTests
{
    private static async Task<RecordedDeployment> DeployCoreAsync(AlertMailDeployment? alertMail)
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
            AlertMail: alertMail);

        await deployer.ApplyAsync(options, CancellationToken.None);

        return azureCli.Deployments[0];
    }

    [TestMethod]
    public async Task Without_alert_mail_no_alert_mail_parameter_is_passed()
    {
        var core = await DeployCoreAsync(alertMail: null);

        Assert.DoesNotContain(argument => argument.StartsWith("alertMail", StringComparison.Ordinal), core.Arguments);
        Assert.IsFalse(core.SecureParameters.ContainsKey("alertMailSmtpPassword"));
    }

    [TestMethod]
    public async Task Host_and_sender_alone_leave_the_rest_to_the_template_defaults()
    {
        var core = await DeployCoreAsync(new AlertMailDeployment("smtp.azurecomm.net", "alerts@contoso.example"));

        Assert.Contains("alertMailSmtpHost=smtp.azurecomm.net", core.Arguments);
        Assert.Contains("alertMailFrom=alerts@contoso.example", core.Arguments);
        Assert.AreEqual(2, core.Arguments.Count(argument => argument.StartsWith("alertMail", StringComparison.Ordinal)));
        Assert.IsFalse(core.SecureParameters.ContainsKey("alertMailSmtpPassword"));
    }

    [TestMethod]
    public async Task Every_alert_mail_option_is_passed_and_the_password_only_securely()
    {
        const string password = "smtp-password-marker";
        var core = await DeployCoreAsync(new AlertMailDeployment(
            "smtp.example.com", "alerts@contoso.example", 2525, false, "nimbus", password, "https://ops.contoso.example", IncludeErrorText: true));

        Assert.Contains("alertMailSmtpHost=smtp.example.com", core.Arguments);
        Assert.Contains("alertMailFrom=alerts@contoso.example", core.Arguments);
        Assert.Contains("alertMailSmtpPort=2525", core.Arguments);
        Assert.Contains("alertMailSmtpUseSsl=false", core.Arguments);
        Assert.Contains("alertMailSmtpUsername=nimbus", core.Arguments);
        Assert.Contains("alertMailWebAppUrl=https://ops.contoso.example", core.Arguments);
        Assert.Contains("alertMailIncludeErrorText=true", core.Arguments);
        Assert.DoesNotContain(argument => argument.Contains(password, StringComparison.Ordinal), core.Arguments);
        Assert.AreEqual(password, core.SecureParameters["alertMailSmtpPassword"]);
    }

    [TestMethod]
    [DataRow(true, "true")]
    [DataRow(false, "false")]
    [DataRow(null, null)]
    public async Task Include_error_text_is_passed_to_core_only_when_set(bool? includeErrorText, string? expected)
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
            AlertMail: new AlertMailDeployment("smtp.example.com", "alerts@contoso.example", IncludeErrorText: includeErrorText));

        await deployer.ApplyAsync(options, CancellationToken.None);

        Assert.AreEqual(expected, SqlDeploymentFake.Parameter(azureCli.Deployments[0], "alertMailIncludeErrorText"));
        Assert.IsNull(SqlDeploymentFake.Parameter(azureCli.Deployments[1], "alertMailIncludeErrorText"));
    }

    [TestMethod]
    public async Task Every_alert_mail_parameter_the_CLI_passes_is_declared_by_the_core_template()
    {
        var core = await DeployCoreAsync(new AlertMailDeployment(
            "smtp.example.com", "alerts@contoso.example", 2525, false, "nimbus", "secret", "https://ops.contoso.example", IncludeErrorText: true));
        var template = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "bicep", "deploy.core.bicep"));

        var names = core.Arguments
            .Where(argument => argument.StartsWith("alertMail", StringComparison.Ordinal))
            .Select(argument => argument[..argument.IndexOf('=', StringComparison.Ordinal)])
            .Concat(core.SecureParameters.Keys.Where(name => name.StartsWith("alertMail", StringComparison.Ordinal)))
            .ToList();

        Assert.AreEqual(8, names.Count);
        foreach (var name in names)
        {
            Assert.Contains($"param {name} ", template, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public void Core_template_writes_IncludeErrorText_setting_only_when_parameter_is_set()
    {
        var root = FindRepositoryRoot();
        var core = File.ReadAllText(Path.Combine(root, "deploy", "bicep", "deploy.core.bicep")).ReplaceLineEndings("\n");
        var webApp = File.ReadAllText(Path.Combine(root, "deploy", "bicep", "deploy.webapp.bicep")).ReplaceLineEndings("\n");

        Assert.Contains(
            "@allowed([\n  ''\n  'true'\n  'false'\n])\nparam alertMailIncludeErrorText string = ''",
            core,
            StringComparison.Ordinal);
        Assert.Contains(
            "empty(alertMailIncludeErrorText) ? [] : [\n  {\n    name: 'NimBus__Alerts__Mail__IncludeErrorText'\n    value: alertMailIncludeErrorText\n  }\n]",
            core,
            StringComparison.Ordinal);
        Assert.DoesNotContain("alertMailIncludeErrorText", webApp, StringComparison.Ordinal);
        Assert.DoesNotContain("NimBus__Alerts__Mail__IncludeErrorText", webApp, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task The_WebApp_gets_the_same_alert_mail_settings_for_alert_rules()
    {
        const string password = "smtp-password-marker";
        var webApp = await DeployWebAppAsync(new AlertMailDeployment(
            "smtp.example.com", "alerts@contoso.example", 2525, false, "nimbus", password, "https://ops.contoso.example", IncludeErrorText: true));

        Assert.Contains("alertMailSmtpHost=smtp.example.com", webApp.Arguments);
        Assert.Contains("alertMailFrom=alerts@contoso.example", webApp.Arguments);
        Assert.Contains("alertMailWebAppUrl=https://ops.contoso.example", webApp.Arguments);
        Assert.DoesNotContain(argument => argument.StartsWith("alertMailIncludeErrorText=", StringComparison.Ordinal), webApp.Arguments);
        Assert.DoesNotContain(argument => argument.Contains(password, StringComparison.Ordinal), webApp.Arguments);
        Assert.AreEqual(password, webApp.SecureParameters["alertMailSmtpPassword"]);
    }

    [TestMethod]
    public async Task Every_alert_mail_parameter_the_CLI_passes_is_declared_by_the_webapp_template()
    {
        var webApp = await DeployWebAppAsync(new AlertMailDeployment(
            "smtp.example.com", "alerts@contoso.example", 2525, false, "nimbus", "secret", "https://ops.contoso.example", IncludeErrorText: true));
        var template = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "bicep", "deploy.webapp.bicep"));

        var names = webApp.Arguments
            .Where(argument => argument.StartsWith("alertMail", StringComparison.Ordinal))
            .Select(argument => argument[..argument.IndexOf('=', StringComparison.Ordinal)])
            .Concat(webApp.SecureParameters.Keys.Where(name => name.StartsWith("alertMail", StringComparison.Ordinal)))
            .ToList();

        Assert.AreEqual(7, names.Count);
        foreach (var name in names)
        {
            Assert.Contains($"param {name} ", template, StringComparison.Ordinal);
        }
        Assert.Contains("@secure()\r\nparam alertMailSmtpPassword string", template.ReplaceLineEndings("\r\n"), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task Without_alert_mail_the_WebApp_gets_no_alert_mail_parameter()
    {
        var webApp = await DeployWebAppAsync(alertMail: null);

        Assert.DoesNotContain(argument => argument.StartsWith("alertMail", StringComparison.Ordinal), webApp.Arguments);
        Assert.IsFalse(webApp.SecureParameters.ContainsKey("alertMailSmtpPassword"));
    }

    [TestMethod]
    [DataRow("TRUE", "true")]
    [DataRow("false", "false")]
    [DataRow(null, null)]
    public async Task Include_error_text_reaches_core_on_both_passes_of_a_sql_deployment(string? optionValue, string? expected)
    {
        using var command = new CommandLineApplication();
        var alertMailOptions = AlertMailCommandOptions.Register(command);
        var args = new List<string>
        {
            "--alert-mail-smtp-host", "smtp.example.com",
            "--alert-mail-from", "alerts@contoso.example",
        };
        if (optionValue is not null)
        {
            args.Add("--alert-mail-include-error-text");
            args.Add(optionValue);
        }

        command.Parse(args.ToArray());
        var mail = alertMailOptions.Build(new DeploymentSecrets(null, null, null));

        var fake = new SqlDeploymentFake().WithPasswordServer();
        await fake.Deployer().ApplyAsync(SqlDeploymentFake.PasswordOptions() with { AlertMail = mail }, CancellationToken.None);

        var coreDeployments = fake.CoreDeployments.ToList();
        var webAppDeployments = fake.WebAppDeployments.ToList();
        Assert.HasCount(2, coreDeployments);
        Assert.HasCount(2, webAppDeployments);
        CollectionAssert.AreEqual(
            new[] { "password", "managed-identity" },
            coreDeployments.Select(d => SqlDeploymentFake.Parameter(d, "sqlAppAuth")).ToList());
        foreach (var core in coreDeployments)
        {
            Assert.AreEqual(expected, SqlDeploymentFake.Parameter(core, "alertMailIncludeErrorText"));
        }

        foreach (var webApp in webAppDeployments)
        {
            Assert.IsNull(SqlDeploymentFake.Parameter(webApp, "alertMailIncludeErrorText"));
        }
    }

    [TestMethod]
    [DataRow("infra", "apply")]
    [DataRow("setup", null)]
    public async Task Both_commands_reject_include_error_text_without_host_and_sender(string command, string? subcommand)
    {
        using var app = CliApplicationFactory.Create();
        var args = new List<string> { command };
        if (subcommand is not null)
        {
            args.Add(subcommand);
        }

        args.AddRange([
            "--solution-id", "nimbus",
            "--environment", "dev",
            "--resource-group", "rg-nimbus-dev",
            "--alert-mail-include-error-text", "true",
        ]);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(args.ToArray()));
        Assert.Contains("--alert-mail-smtp-host", error.Message, StringComparison.Ordinal);
        Assert.Contains("--alert-mail-from", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("infra", "apply")]
    [DataRow("setup", null)]
    public async Task Both_commands_reject_invalid_include_error_text(string command, string? subcommand)
    {
        using var app = CliApplicationFactory.Create();
        var args = new List<string> { command };
        if (subcommand is not null)
        {
            args.Add(subcommand);
        }

        args.AddRange([
            "--solution-id", "nimbus",
            "--environment", "dev",
            "--resource-group", "rg-nimbus-dev",
            "--alert-mail-smtp-host", "smtp.example.com",
            "--alert-mail-from", "alerts@contoso.example",
            "--alert-mail-include-error-text", "yes",
        ]);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(args.ToArray()));
        Assert.Contains("--alert-mail-include-error-text", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void Setup_wizard_forwards_include_error_text()
    {
        using var app = CliApplicationFactory.Create();
        var setup = app.Commands.Single(c => c.Name == "setup");
        setup.Options.Single(o => o.LongName == "alert-mail-include-error-text").TryParse("true");

        CollectionAssert.Contains(
            SetupCommand.CollectWizardExtraArguments(setup).ToList(),
            "--alert-mail-include-error-text true");
    }

    private static async Task<RecordedDeployment> DeployWebAppAsync(AlertMailDeployment? alertMail)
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
            AlertMail: alertMail);

        await deployer.ApplyAsync(options, CancellationToken.None);

        return azureCli.Deployments[1];
    }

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
