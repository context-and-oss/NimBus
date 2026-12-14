using McMaster.Extensions.CommandLineUtils;
using Spectre.Console;

namespace NimBus.CommandLine.Commands;

/// <summary>Registers the <c>nb auth</c> command group.</summary>
internal static class AuthCommands
{
    internal static void Register(CommandLineApplication app)
    {
        app.Command("auth", authCommand =>
        {
            authCommand.Description = "Configure authentication for a deployed NimBus management WebApp.";
            authCommand.HelpOption(inherited: true);

            authCommand.Command("entra", entraCommand =>
            {
                entraCommand.Description =
                    "Create a single-tenant Entra ID app registration, bind a secretless Managed Identity Federated Credential " +
                    "(SignedAssertionFromManagedIdentity), and configure AzureAd__* and Site Owner settings on the WebApp.";
                entraCommand.HelpOption(inherited: true);

                var solutionId = entraCommand.Option("--solution-id <ID>", "Solution identifier used in Azure resource names.", CommandOptionType.SingleValue).IsRequired();
                var environment = entraCommand.Option("--environment <NAME>", "Environment name used in Azure resource names.", CommandOptionType.SingleValue).IsRequired();
                var resourceGroup = entraCommand.Option("--resource-group <NAME>", "Azure resource group name.", CommandOptionType.SingleValue).IsRequired();
                var resourceNamePostfix = entraCommand.Option(ResourceNaming.PostfixOptionTemplate, ResourceNaming.PostfixOptionDescription, CommandOptionType.SingleValue);
                var displayName = entraCommand.Option("--display-name <NAME>", "Display name for the Entra ID app registration (default: 'NimBus (<solution-id>-<env>)').", CommandOptionType.SingleValue);
                var adminUserOid = entraCommand.Option("--admin-user-oid <OID>", "Entra user object ID to grant initial Site Owner access. Repeatable. Defaults to the signed-in user.", CommandOptionType.MultipleValue);
                var adminGroupOid = entraCommand.Option("--admin-group-oid <OID>", "Entra group object ID whose members become initial Site Owners. Repeatable.", CommandOptionType.MultipleValue);
                var force = entraCommand.Option("--force", "Create a new app registration and overwrite existing AzureAd__* settings even if Entra ID is already configured.", CommandOptionType.NoValue);

                entraCommand.OnExecuteAsync(async cancellationToken =>
                {
                    var az = new AzureCliRunner();
                    var service = new EntraAuthSetupService(az);
                    var result = await service.ConfigureAsync(
                        new EntraAuthSetupOptions(
                            solutionId.Value()!,
                            environment.Value()!,
                            resourceGroup.Value()!,
                            resourceNamePostfix.Value(),
                            displayName.Value(),
                            adminUserOid.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList(),
                            adminGroupOid.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).ToList(),
                            force.HasValue()),
                        cancellationToken).ConfigureAwait(false);

                    RenderSummary(result);
                    return 0;
                });
            });

            authCommand.OnExecute(() =>
            {
                AnsiConsole.MarkupLine("[yellow]Specify an auth subcommand (e.g. 'nb auth entra').[/]");
                authCommand.ShowHelp();
                return 1;
            });
        });
    }

    internal static void RenderSummary(EntraAuthSetupResult result)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Setting")
            .AddColumn("Value");

        table.AddRow("WebApp", Markup.Escape(result.WebAppName));
        table.AddRow("URL", Markup.Escape(result.WebAppUrl));
        table.AddRow("Entra ClientId", Markup.Escape(result.ClientId));
        table.AddRow("Entra TenantId", Markup.Escape(result.TenantId));
        table.AddRow("Entra Domain", Markup.Escape(result.Domain));
        table.AddRow("Redirect URI", Markup.Escape(result.RedirectUri));
        table.AddRow("Credential mode", result.Skipped ? "Existing configuration kept" : "Secretless Managed Identity FIC (no client secret)");
        if (result.AdminUserObjectIds.Count > 0)
        {
            table.AddRow("Admin user OID(s)", Markup.Escape(string.Join(", ", result.AdminUserObjectIds)));
        }

        if (result.AdminGroupObjectIds.Count > 0)
        {
            table.AddRow("Admin group OID(s)", Markup.Escape(string.Join(", ", result.AdminGroupObjectIds)));
        }

        AnsiConsole.Write(table);
    }
}
