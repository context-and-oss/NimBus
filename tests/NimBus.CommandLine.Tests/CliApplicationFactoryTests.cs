#pragma warning disable CA1707, CA2007
using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// Characterizes the <c>nb</c> command graph so relocating command registrations cannot
/// silently change command names, option names, required flags or shared-option wiring.
/// Help text is deliberately not snapshotted.
/// </summary>
[TestClass]
public class CliApplicationFactoryTests
{
    [TestMethod]
    public void Top_level_commands_are_stable()
    {
        using var app = CliApplicationFactory.Create();

        var names = app.Commands.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.AreSequenceEqual(
            new[] { "asyncapi", "auth", "catalog", "container", "deploy", "doctor", "endpoint", "infra", "init", "setup", "topology" },
            names);
    }

    [TestMethod]
    public void Command_tree_with_options_and_required_flags_is_stable()
    {
        using var app = CliApplicationFactory.Create();

        var actual = Describe(app).ToArray();

        Assert.AreSequenceEqual(ExpectedTree, actual);
    }

    [TestMethod]
    public void Shared_connection_options_are_the_same_instance_across_commands()
    {
        using var app = CliApplicationFactory.Create();

        var sbOptions = FindOptions(app, "sb-connection-string").Distinct().ToArray();
        var dbOptions = FindOptions(app, "db-connection-string").Distinct().ToArray();

        Assert.ContainsSingle(sbOptions);
        Assert.ContainsSingle(dbOptions);
    }

    [TestMethod]
    public void Topology_apply_help_lists_the_repeatable_recreate_subscription_option()
    {
        using var app = CliApplicationFactory.Create();
        var apply = app.Commands.Single(c => c.Name == "topology").Commands.Single(c => c.Name == "apply");

        var option = apply.Options.Single(o => o.LongName == "recreate-subscription");

        Assert.AreEqual(CommandOptionType.MultipleValue, option.OptionType);
        Assert.StartsWith("--recreate-subscription <TOPIC>/<SUBSCRIPTION>", ColoredHelpTextGenerator.FormatOptionLabel(option), StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task No_subcommand_shows_help_and_returns_1()
    {
        using var app = CliApplicationFactory.Create();
        app.Out = TextWriter.Null;

        Assert.AreEqual(1, await app.ExecuteAsync(Array.Empty<string>()));
    }

    [TestMethod]
    public async Task Missing_required_option_fails_validation_without_executing()
    {
        using var app = CliApplicationFactory.Create();
        app.Out = TextWriter.Null;
        app.Error = TextWriter.Null;

        Assert.AreNotEqual(0, await app.ExecuteAsync(new[] { "infra", "apply" }));
    }

    [TestMethod]
    public async Task Setup_without_required_options_in_non_interactive_mode_throws_command_exception()
    {
        var previous = Confirmation.IsInteractive;
        Confirmation.IsInteractive = () => false;
        try
        {
            using var app = CliApplicationFactory.Create();
            app.Out = TextWriter.Null;
            app.Error = TextWriter.Null;

            await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(new[] { "setup" }));
            await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(new[] { "setup", "-i" }));
            await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(new[]
            {
                "setup", "--solution-id", "acme", "--environment", "dev", "--resource-group", "rg-acme-dev",
                "--storage-provider", "sqlserver", "--auth", "none", "--identity-admin-email", "admin@acme.test",
            }));
            await Assert.ThrowsExactlyAsync<CommandException>(() => app.ExecuteAsync(new[]
            {
                "setup", "--solution-id", "acme", "--environment", "dev", "--resource-group", "rg-acme-dev",
                "--admin-user-oid", "oid-1",
            }));
        }
        finally
        {
            Confirmation.IsInteractive = previous;
        }
    }

    private static IEnumerable<string> Describe(CommandLineApplication command, string path = "nb")
    {
        var options = command.Options
            .Where(o => o.LongName != "help")
            .Select(o => "--" + (o.LongName ?? o.ShortName) + (o.Validators.Count != 0 ? "!" : ""))
            .OrderBy(o => o, StringComparer.Ordinal);
        var arguments = command.Arguments.Select(a => "<" + a.Name + (a.Validators.Count != 0 ? "!" : "") + ">");
        yield return $"{path}: {string.Join(" ", arguments.Concat(options))}".TrimEnd();
        foreach (var child in command.Commands.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            foreach (var line in Describe(child, $"{path} {child.Name}"))
                yield return line;
        }
    }

    private static IEnumerable<CommandOption> FindOptions(CommandLineApplication command, string longName)
    {
        foreach (var option in command.Options.Where(o => o.LongName == longName))
            yield return option;
        foreach (var child in command.Commands)
        {
            foreach (var option in FindOptions(child, longName))
                yield return option;
        }
    }

    private static readonly string[] ExpectedTree =
    [
        "nb:",
        "nb asyncapi:",
        "nb asyncapi diff: <old-file!> <new-file!>",
        "nb asyncapi export: --assembly --format --output --provider",
        "nb asyncapi validate: <file!>",
        "nb auth:",
        "nb auth entra: --admin-group-oid --admin-user-oid --display-name --environment! --force --resource-group! --resource-name-postfix --solution-id!",
        "nb catalog:",
        "nb catalog asyncapi: --format --output",
        "nb catalog export: --assembly --output --platform --title",
        "nb container:",
        "nb container copy: <endpoint-name!> --batch-size --db-connection-string --from --status --target-db-connection-string! --to",
        "nb container delete: <endpoint-name!> --db-connection-string --status",
        "nb container event:",
        "nb container event delete: <endpoint-name!> <event-id!> --db-connection-string",
        "nb container message:",
        "nb container message delete: <to!> --db-connection-string",
        "nb container resubmit: <endpoint-name!> --db-connection-string --sb-connection-string --unresolved-retention-days",
        "nb container skip: <endpoint-name!> --before --db-connection-string --sb-connection-string --status!",
        "nb deploy:",
        "nb deploy apps: --configuration --dns-wait --environment! --from-source --only --platform --platform-feed --platform-package --repo-root --resource-group! --resource-name-postfix --solution-id! --use-built-in-catalog",
        "nb doctor: --azure --environment --json --local --resource-group --solution-id --storage-provider",
        "nb endpoint:",
        "nb endpoint purge: <endpoint-name!> --before --sb-connection-string --state --subscription --yes",
        "nb endpoint session:",
        "nb endpoint session delete: <endpoint-name!> <session!> --db-connection-string --sb-connection-string",
        "nb endpoint topics:",
        "nb endpoint topics removeDeprecated: <endpoint-name!> --sb-connection-string --yes",
        "nb infra:",
        "nb infra apply: --alert-mail-from --alert-mail-include-error-text --alert-mail-smtp-host --alert-mail-smtp-port --alert-mail-smtp-use-ssl --alert-mail-smtp-username --alert-mail-webapp-url --alert-webhook-token --allow-public-access --cost-visibility --create-network --create-resource-group --dns-wait --environment! --environment-setting --func-storage-account-name --key-vault --key-vault-id --location --management-plan-sku --monitor-action-group --monitor-alert-email --monitor-alert-threshold --monitor-alerts --monitor-diagnostics --monitor-private-link --monitor-retention-days --monitor-workspace-id --network-mode --private-dns --private-dns-link-vnet-id --private-dns-zone-scope --private-endpoint-subnet-id --repo-root --resolver-always-ready --resolver-max-instances --resolver-max-sessions --resolver-plan --resolver-subnet-id --resource-group! --resource-name-postfix --service-bus-capacity --service-bus-namespace-name --skip-transition --solution-id! --sql-admin-login --sql-entra-admin --sql-entra-only --sql-mode --sql-server-name --sql-sku --storage-provider --vnet-address-prefix --webapp-subnet-id --webapp-version",
        "nb init: <name> --ci --force --mode --nimbus-version --output",
        "nb setup: --admin-group-oid --admin-user-oid --alert-mail-from --alert-mail-include-error-text --alert-mail-smtp-host --alert-mail-smtp-port --alert-mail-smtp-use-ssl --alert-mail-smtp-username --alert-mail-webapp-url --alert-webhook-token --allow-public-access --assembly --auth --configuration --cost-visibility --create-network --create-resource-group --dns-wait --environment --environment-setting --from-source --func-storage-account-name --identity-admin-email --interactive --key-vault --key-vault-id --location --management-plan-sku --monitor-action-group --monitor-alert-email --monitor-alert-threshold --monitor-alerts --monitor-diagnostics --monitor-private-link --monitor-retention-days --monitor-workspace-id --network-mode --platform --platform-feed --platform-package --private-dns --private-dns-link-vnet-id --private-dns-zone-scope --private-endpoint-subnet-id --repo-root --resolver-always-ready --resolver-max-instances --resolver-max-sessions --resolver-plan --resolver-subnet-id --resource-group --resource-name-postfix --service-bus-capacity --service-bus-namespace-name --skip-transition --solution-id --sql-admin-login --sql-entra-admin --sql-entra-only --sql-mode --sql-server-name --sql-sku --storage-provider --use-built-in-catalog --vnet-address-prefix --webapp-subnet-id --webapp-version --yes",
        "nb topology:",
        "nb topology apply: --assembly --dns-wait --environment --platform --platform-feed --platform-package --recreate-subscription --resource-group --resource-name-postfix --sb-connection-string --service-bus-namespace-name --solution-id --storage-provider",
        "nb topology export: --assembly --output --platform --platform-feed --platform-package",
    ];
}
