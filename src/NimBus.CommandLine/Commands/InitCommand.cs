using McMaster.Extensions.CommandLineUtils;
using Spectre.Console;

namespace NimBus.CommandLine.Commands;

/// <summary>Registers the <c>nb init</c> project and pipeline scaffolding command.</summary>
internal static class InitCommand
{
    internal static void Register(CommandLineApplication app)
    {
        app.Command("init", initCommand =>
        {
            initCommand.Description = "Scaffold a new NimBus solution (Contracts, Aspire AddNimBus() AppHost, optional Publisher/Subscriber, and optional CI/CD pipeline).";
            initCommand.HelpOption(inherited: true);

            var nameArg = initCommand.Argument("name", "Solution and root namespace name (e.g. Acme.Integration).");
            var output = initCommand.Option("-o|--output <DIR>", "Target directory (defaults to ./<name>).", CommandOptionType.SingleValue);
            var mode = initCommand.Option("--mode <MODE>", "starter (Contracts + Publisher + Subscriber + Aspire AppHost, default) | platform (Contracts + pipeline only).", CommandOptionType.SingleValue);
            var ci = initCommand.Option("--ci <PROVIDER>", "Optional CI/CD deployment pipeline to generate: none (default) | github | azdo.", CommandOptionType.SingleValue);
            var nimbusVersion = initCommand.Option("--nimbus-version <VERSION>", "NimBus NuGet package version to pin (defaults to this CLI's version).", CommandOptionType.SingleValue);
            var force = initCommand.Option("--force", "Overwrite existing files in the target directory.", CommandOptionType.NoValue);

            initCommand.OnExecute(() =>
            {
                var solutionName = nameArg.Value;
                var initMode = mode.HasValue() ? ProjectScaffolder.ParseMode(mode.Value()) : (InitMode?)null;
                var ciProvider = ci.HasValue() ? ProjectScaffolder.ParseCiProvider(ci.Value()) : (InitCiProvider?)null;

                if (string.IsNullOrWhiteSpace(solutionName))
                {
                    if (!Confirmation.IsInteractive())
                    {
                        throw new CommandException("Missing required argument <name>. Pass a solution name (e.g. 'nb init Acme.Integration') or run interactively.");
                    }

                    var prompter = new SpectreSetupPrompter();
                    solutionName = prompter.AskText(
                        "Solution / root namespace name:",
                        "Acme.Integration",
                        v =>
                        {
                            try
                            {
                                _ = ProjectScaffolder.ValidateSolutionName(v);
                                return null;
                            }
                            catch (CommandException ex)
                            {
                                return ex.Message;
                            }
                        });

                    initMode ??= prompter.Choose(
                        "Scaffolding mode:",
                        [
                            (InitMode.Starter, "starter — Contracts + Publisher + Subscriber + Aspire AddNimBus() AppHost"),
                            (InitMode.Platform, "platform — Contracts catalog + Azure deployment pipeline only"),
                        ]);

                    ciProvider ??= prompter.Choose(
                        "Generate an Azure deployment pipeline?",
                        [
                            (InitCiProvider.GitHub, "GitHub Actions (.github/workflows/deploy-nimbus.yml)"),
                            (InitCiProvider.AzDo, "Azure DevOps (azure-pipelines.yml)"),
                            (InitCiProvider.None, "None"),
                        ]);
                }

                var effectiveMode = initMode ?? InitMode.Starter;
                var effectiveCi = ciProvider ?? InitCiProvider.None;
                var targetDir = string.IsNullOrWhiteSpace(output.Value())
                    ? Path.Combine(Environment.CurrentDirectory, solutionName!)
                    : output.Value()!;

                var result = ProjectScaffolder.Scaffold(new InitOptions(
                    solutionName!,
                    targetDir,
                    effectiveMode,
                    effectiveCi,
                    nimbusVersion.Value(),
                    force.HasValue()));

                CliOutput.WriteLine($"Created NimBus {effectiveMode.ToString().ToLowerInvariant()} solution '{result.SolutionName}' (NimBus {result.NimBusVersion}) in '{result.OutputDirectory}':");
                foreach (var file in result.CreatedFiles)
                {
                    CliOutput.WriteLine($"  + {file}");
                }

                CliOutput.WriteLine(string.Empty);
                CliOutput.WriteLine("Next steps:");
                if (effectiveMode == InitMode.Starter)
                {
                    CliOutput.WriteLine("  1. nb doctor --local");
                    CliOutput.WriteLine($"  2. dotnet run --project \"{Path.Combine(result.OutputDirectory, "src", $"{result.SolutionName}.AppHost")}\"");
                    CliOutput.WriteLine("  3. nb setup              # guided Azure deployment");
                }
                else
                {
                    CliOutput.WriteLine($"  1. dotnet pack \"{Path.Combine(result.OutputDirectory, "src", $"{result.SolutionName}.Contracts")}\" -c Release");
                    CliOutput.WriteLine("  2. nb doctor --azure");
                    CliOutput.WriteLine("  3. nb setup              # guided Azure deployment");
                }

                return 0;
            });
        });
    }
}
