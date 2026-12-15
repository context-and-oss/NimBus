using System.Text.Json;
using System.Text.Json.Serialization;
using McMaster.Extensions.CommandLineUtils;
using Spectre.Console;
using static NimBus.CommandLine.CliHelpers;

namespace NimBus.CommandLine.Commands;

/// <summary>Registers the <c>nb doctor</c> preflight check command.</summary>
internal static class DoctorCommand
{
    /// <summary>Factory for <see cref="DoctorService"/>; tests replace it to exercise CLI output and exit codes.</summary>
    internal static Func<DoctorService> ServiceFactory { get; set; } = static () => new DoctorService();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    internal static void Register(CommandLineApplication app)
    {
        app.Command("doctor", doctorCommand =>
        {
            doctorCommand.Description = "Check local developer tooling and Azure deployment prerequisites before running or deploying NimBus.";
            doctorCommand.HelpOption(inherited: true);

            var localOnly = doctorCommand.Option("--local", "Run only local development checks (.NET SDK, Docker/Podman, Aspire CLI, HTTPS dev cert, Node.js, Azure Functions Core Tools).", CommandOptionType.NoValue);
            var azureOnly = doctorCommand.Option("--azure", "Run only Azure deployment checks (Azure CLI, Bicep, login, providers, RBAC).", CommandOptionType.NoValue);
            var resourceGroup = doctorCommand.Option("--resource-group <NAME>", "Optional Azure resource group to verify existence and RBAC.", CommandOptionType.SingleValue);
            var solutionId = doctorCommand.Option("--solution-id <ID>", "Optional solution id to validate derived Azure resource names.", CommandOptionType.SingleValue);
            var environment = doctorCommand.Option("--environment <NAME>", "Optional environment name to validate derived Azure resource names.", CommandOptionType.SingleValue);
            var storageProvider = doctorCommand.Option("--storage-provider <PROVIDER>", "Optional storage provider filter for provider checks: cosmos | sqlserver.", CommandOptionType.SingleValue);
            var json = doctorCommand.Option("--json", "Emit machine-readable JSON output.", CommandOptionType.NoValue);

            doctorCommand.OnExecuteAsync(async cancellationToken =>
            {
                var checkLocal = localOnly.HasValue() || !azureOnly.HasValue();
                var checkAzure = azureOnly.HasValue() || !localOnly.HasValue();

                StorageProviderChoice? providerChoice = storageProvider.HasValue()
                    ? ParseStorageProvider(storageProvider.Value())
                    : null;

                var service = ServiceFactory();
                var report = await service.RunAsync(
                    new DoctorOptions(
                        checkLocal,
                        checkAzure,
                        resourceGroup.Value(),
                        solutionId.Value(),
                        environment.Value(),
                        providerChoice),
                    cancellationToken).ConfigureAwait(false);

                if (json.HasValue())
                {
                    CliOutput.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
                }
                else
                {
                    RenderReport(report);
                }

                return report.HasFailures ? 1 : 0;
            });
        });
    }

    internal static void RenderReport(DoctorReport report)
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Scope")
            .AddColumn("Check")
            .AddColumn("Status")
            .AddColumn("Details");

        foreach (var check in report.Checks)
        {
            var statusMarkup = check.Status switch
            {
                DoctorCheckStatus.Pass => "[green]PASS[/]",
                DoctorCheckStatus.Warn => "[yellow]WARN[/]",
                DoctorCheckStatus.Fail => "[red]FAIL[/]",
                _ => check.Status.ToString(),
            };

            var detailText = string.IsNullOrWhiteSpace(check.Remediation)
                ? Markup.Escape(check.Detail)
                : $"{Markup.Escape(check.Detail)}\n[dim]{Markup.Escape(check.Remediation)}[/]";

            table.AddRow(
                Markup.Escape(check.Category),
                Markup.Escape(check.Name),
                statusMarkup,
                detailText);
        }

        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine(
            $"Summary: [green]{report.PassCount} passed[/], [yellow]{report.WarnCount} warning(s)[/], [red]{report.FailCount} failed[/].");
    }
}
