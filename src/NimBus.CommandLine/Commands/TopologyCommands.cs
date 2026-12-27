using Azure.Messaging.ServiceBus.Administration;
using McMaster.Extensions.CommandLineUtils;
using NimBus.Core.Events;
using NimBus.Core;
using NimBus.MessageStore;
using Spectre.Console;
using CoreAsyncApiFormat = NimBus.Core.Events.AsyncApiFormat;
using static NimBus.CommandLine.CliHelpers;

namespace NimBus.CommandLine.Commands;

/// <summary>Registers the <c>nb topology</c> command group.</summary>
internal static class TopologyCommands
{
    internal static void Register(CommandLineApplication app, CommandOption sbConnectionString, TopologyApplyDependencies? dependencies = null)
    {
        var deps = dependencies ?? TopologyApplyDependencies.Default;

        app.Command("topology", topologyCommand =>
        {
            topologyCommand.Description = "Export or apply the NimBus Service Bus topology.";
            topologyCommand.HelpOption(inherited: true);

            topologyCommand.Command("export", exportCommand =>
            {
                exportCommand.Description = "Export the current PlatformConfiguration to JSON.";
                exportCommand.HelpOption(inherited: true);

                var output = exportCommand.Option("-o|--output <PATH>", "Output path. Defaults to platform-config.json in the current directory.", CommandOptionType.SingleValue);
                var exportAssembly = exportCommand.Option("-a|--assembly <PATH>",
                    "Host assembly exposing a public parameterless IPlatform; default is the built-in platform.",
                    CommandOptionType.SingleValue);
                var exportPackage = exportCommand.Option("--platform-package <ID@VERSION>",
                    "NuGet package containing your IPlatform catalog, e.g. Acme.Contracts@1.4.0.",
                    CommandOptionType.SingleValue);
                var exportFeed = exportCommand.Option("--platform-feed <URL>",
                    $"Feed serving --platform-package (default: {PlatformPackage.FeedEnvironmentVariable}, else the artifact feed, else nuget.org).",
                    CommandOptionType.SingleValue);
                var exportPlatformType = exportCommand.Option("--platform <TYPE>",
                    "IPlatform type name when the assembly or package exposes more than one",
                    CommandOptionType.SingleValue);

                exportCommand.OnExecuteAsync(async cancellationToken =>
                {
                    var outputPath = output.HasValue() ? output.Value()! : Path.Combine(Environment.CurrentDirectory, "platform-config.json");
                    var factory = await ResolvePlatformFactoryAsync(
                        exportAssembly.Value(), exportPackage.Value(), exportFeed.Value(), exportPlatformType.Value(), cancellationToken).ConfigureAwait(false);
                    await PlatformConfigExporter.ExportAsync(outputPath, cancellationToken, factory).ConfigureAwait(false);
                    return 0;
                });
            });

            topologyCommand.Command("apply", applyCommand =>
            {
                applyCommand.Description = "Provision the Service Bus topology for the current PlatformConfiguration.";
                applyCommand.HelpOption(inherited: true);
                applyCommand.AddOption(sbConnectionString);

                var solutionId = applyCommand.Option("--solution-id <ID>", "Solution identifier used in Azure resource names (required without --sb-connection-string).", CommandOptionType.SingleValue);
                var environment = applyCommand.Option("--environment <NAME>", "Environment name used in Azure resource names (required without --sb-connection-string).", CommandOptionType.SingleValue);
                var resourceGroup = applyCommand.Option("--resource-group <NAME>", "Azure resource group containing the Service Bus namespace (required without --sb-connection-string).", CommandOptionType.SingleValue);
                var storageProvider = applyCommand.Option("--storage-provider <PROVIDER>", "Storage provider for NimBus message persistence: cosmos | sqlserver. Controls whether the per-endpoint Cosmos containers are provisioned. Defaults to 'cosmos'.", CommandOptionType.SingleValue);
                var topologyAssembly = applyCommand.Option("-a|--assembly <PATH>",
                    "Host assembly exposing a public parameterless IPlatform; default is the built-in platform. Required to provision a catalog that is not compiled into this CLI.",
                    CommandOptionType.SingleValue);
                var topologyPackage = applyCommand.Option("--platform-package <ID@VERSION>",
                    "NuGet package containing your IPlatform catalog, e.g. Acme.Contracts@1.4.0. Resolved from --platform-feed; use this instead of --assembly to provision without a local build.",
                    CommandOptionType.SingleValue);
                var topologyFeed = applyCommand.Option("--platform-feed <URL>",
                    $"Feed serving --platform-package (default: {PlatformPackage.FeedEnvironmentVariable}, else the artifact feed, else nuget.org).",
                    CommandOptionType.SingleValue);
                var topologyPlatform = applyCommand.Option("--platform <TYPE>",
                    "IPlatform type name when the assembly or package exposes more than one",
                    CommandOptionType.SingleValue);
                var topologyNamespaceName = applyCommand.Option("--service-bus-namespace-name <NAME>",
                    "Override the Service Bus namespace name (default: 'sb-{solution-id}-{environment}'). Use the value passed to 'nb infra apply'.",
                    CommandOptionType.SingleValue);
                var topologyPostfix = applyCommand.Option(ResourceNaming.PostfixOptionTemplate, ResourceNaming.PostfixLookupOptionDescription, CommandOptionType.SingleValue);
                var topologyDnsWait = applyCommand.Option(NetworkSelection.DnsWaitOptionTemplate, NetworkSelection.DnsWaitOptionDescription, CommandOptionType.SingleValue);
                var recreateSubscriptions = applyCommand.Option("--recreate-subscription <TOPIC>/<SUBSCRIPTION>",
                    "Authorise deleting and recreating this existing subscription when its session setting differs from the topology. " +
                    "This discards its queued, deferred and dead-lettered messages and its session state. Repeatable. " +
                    "Without it, a session mismatch makes the command fail before anything changes.",
                    CommandOptionType.MultipleValue);

                applyCommand.OnExecuteAsync(async cancellationToken =>
                {
                    var target = TopologyTargetSelection.Resolve(
                        hasConnectionOption: sbConnectionString.HasValue(),
                        connectionOptionValue: sbConnectionString.Value(),
                        environmentConnectionString: deps.GetEnvironmentVariable(CommandRunner.SbConnectionStringEnvName),
                        hasSolutionId: solutionId.HasValue(),
                        solutionId: solutionId.Value(),
                        hasEnvironment: environment.HasValue(),
                        environment: environment.Value(),
                        hasResourceGroup: resourceGroup.HasValue(),
                        resourceGroup: resourceGroup.Value(),
                        hasServiceBusNamespaceName: topologyNamespaceName.HasValue(),
                        hasResourceNamePostfix: topologyPostfix.HasValue());

                    if (!string.IsNullOrWhiteSpace(topologyNamespaceName.Value()))
                    {
                        NetworkSelection.ValidateServiceBusNamespaceName(topologyNamespaceName.Value()!.Trim());
                    }

                    _ = ResourceNaming.NormalizePostfix(topologyPostfix.Value());
                    var recreate = recreateSubscriptions.Values.Select(value => value ?? string.Empty).ToList();
                    ServiceBusTopologyProvisioner.ValidateRecreateSubscriptions(recreate);
                    var dnsWait = NetworkSelection.ParseDnsWaitOption(topologyDnsWait.Value());
                    var providerChoice = target.UsesResourceGroup
                        ? ParseStorageProvider(storageProvider.Value())
                        : StorageProviderChoice.Cosmos;
                    var az = deps.CreateAzureCli();
                    var platformFactory = await ResolvePlatformFactoryAsync(
                        topologyAssembly.Value(), topologyPackage.Value(), topologyFeed.Value(), topologyPlatform.Value(), cancellationToken).ConfigureAwait(false);
                    ServiceBusTopologyProvisioner provisioner;
                    TopologyOptions options;
                    if (!target.UsesResourceGroup)
                    {
                        provisioner = new ServiceBusTopologyProvisioner(
                            az,
                            target.ConnectionString!,
                            platformFactory,
                            deps.CreateAdminClient,
                            deps.Log,
                            target.SourceDescription);
                        options = new TopologyOptions(string.Empty, string.Empty, string.Empty, RecreateSubscriptions: recreate);
                    }
                    else
                    {
                        provisioner = new ServiceBusTopologyProvisioner(az, platformFactory, deps.CreateAdminClient, deps.Log);
                        options = new TopologyOptions(solutionId.Value()!, environment.Value()!, resourceGroup.Value()!, topologyNamespaceName.Value(), dnsWait, topologyPostfix.Value(), recreate);
                    }

                    await provisioner.ApplyAsync(options, cancellationToken).ConfigureAwait(false);

                    // Per-endpoint Cosmos containers go through the control plane here
                    // because the deployed apps' Entra data-plane tokens cannot create
                    // containers lazily. Connection-string runs have no resource group
                    // to target, and the SQL provider has no per-endpoint containers.
                    if (target.UsesResourceGroup && providerChoice == StorageProviderChoice.Cosmos)
                    {
                        await new EndpointContainerProvisioner(az, platformFactory).ApplyAsync(options, cancellationToken).ConfigureAwait(false);
                    }

                    return 0;
                });
            });
        });
    }
}

/// <summary>Dependencies injected into <c>nb topology apply</c> so tests can run against fakes.</summary>
internal sealed record TopologyApplyDependencies(
    Func<IAzureCliRunner> CreateAzureCli,
    Func<string, ServiceBusAdministrationClient> CreateAdminClient,
    Func<string, string?> GetEnvironmentVariable,
    Action<string> Log)
{
    public static TopologyApplyDependencies Default { get; } = new(
        static () => new AzureCliRunner(),
        static connectionString => new ServiceBusAdministrationClient(connectionString),
        Environment.GetEnvironmentVariable,
        CliOutput.WriteLine);
}
