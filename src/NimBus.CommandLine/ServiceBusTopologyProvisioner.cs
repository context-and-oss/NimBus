using Azure.Messaging.ServiceBus.Administration;
using NimBus.Core;
using NimBus.ServiceBus.Provisioning;
using CoreProvisioner = NimBus.ServiceBus.Provisioning.ServiceBusTopologyProvisioner;

namespace NimBus.CommandLine;

/// <summary>
/// CLI-side wrapper for <see cref="CoreProvisioner"/>: resolves the namespace connection
/// string via the Azure CLI for the built-in <see cref="PlatformConfiguration"/> and then
/// delegates the actual topology work to the shared provisioning library.
/// </summary>
internal sealed class ServiceBusTopologyProvisioner
{
    private readonly IAzureCliRunner _az;
    private readonly Func<TopologyOptions, CancellationToken, Task<string>> _connectionStringProvider;
    private readonly Func<string, ServiceBusAdministrationClient> _clientFactory;
    private readonly Func<IPlatform> _platformFactory;
    private readonly Action<string> _log;
    private readonly string? _sourceDescription;

    /// <param name="platformFactory">
    /// Catalog to provision. Null keeps the built-in platform; `nb topology apply --assembly`
    /// supplies a customer's own catalog, which is the only way to provision endpoints that
    /// are not compiled into this CLI.
    /// </param>
    internal ServiceBusTopologyProvisioner(
        IAzureCliRunner az,
        Func<IPlatform>? platformFactory = null,
        Func<string, ServiceBusAdministrationClient>? clientFactory = null,
        Action<string>? log = null)
        : this(
            az,
            static (options, cancellationToken, runner) => ReadConnectionStringAsync(runner, options, cancellationToken),
            clientFactory ?? (static connectionString => new ServiceBusAdministrationClient(connectionString)),
            platformFactory ?? (static () => new PlatformConfiguration()),
            log,
            sourceDescription: null)
    {
    }

    internal ServiceBusTopologyProvisioner(
        IAzureCliRunner az,
        string connectionString,
        Func<IPlatform>? platformFactory = null,
        Func<string, ServiceBusAdministrationClient>? clientFactory = null,
        Action<string>? log = null,
        string? sourceDescription = null)
        : this(
            az,
            (_, _, _) => Task.FromResult(connectionString),
            clientFactory ?? (static value => new ServiceBusAdministrationClient(value)),
            platformFactory ?? (static () => new PlatformConfiguration()),
            log,
            sourceDescription)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    }

    internal ServiceBusTopologyProvisioner(
        IAzureCliRunner az,
        Func<TopologyOptions, CancellationToken, IAzureCliRunner, Task<string>> connectionStringProvider,
        Func<string, ServiceBusAdministrationClient> clientFactory,
        Func<IPlatform> platformFactory,
        Action<string>? log = null,
        string? sourceDescription = null)
    {
        _az = az;
        _connectionStringProvider = (options, cancellationToken) => connectionStringProvider(options, cancellationToken, _az);
        _clientFactory = clientFactory;
        _platformFactory = platformFactory;
        _log = log ?? CliOutput.WriteLine;
        _sourceDescription = sourceDescription;
    }

    internal async Task ApplyAsync(TopologyOptions options, CancellationToken cancellationToken)
    {
        // A malformed value fails before the namespace is contacted.
        ValidateRecreateSubscriptions(options.RecreateSubscriptions);

        var connectionString = (await _connectionStringProvider(options, cancellationToken).ConfigureAwait(false)).Trim();
        var targetSource = ResolveTargetSource(options);

        ServiceBusAdministrationClient client;
        try
        {
            client = _clientFactory(connectionString);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or IndexOutOfRangeException)
        {
            if (TopologyTargetSelection.IsBareNamespace(connectionString))
            {
                throw new CommandException(
                    "nb topology apply needs a Service Bus connection string with a shared access key, " +
                    "or --solution-id, --environment and --resource-group. " +
                    $"The value {targetSource} is only a namespace name ('{connectionString}').");
            }

            throw new CommandException(
                $"The Service Bus connection string ({targetSource}) is not valid: target could not be read. " +
                "Provide a connection string with an endpoint and a shared access key, or --solution-id, --environment, and --resource-group.");
        }

        _log(TopologyTargetSelection.FormatTargetLine(connectionString, targetSource));

        var core = new CoreProvisioner(
            client,
            _platformFactory,
            CoreProvisioner.IsEmulator(connectionString),
            _log);

        try
        {
            await core.ApplyAsync(options.RecreateSubscriptions ?? Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
        }
        catch (TopologySessionMismatchException exception)
        {
            throw new CommandException(exception.Message);
        }
    }

    private string ResolveTargetSource(TopologyOptions options) =>
        _sourceDescription
        ?? (string.IsNullOrWhiteSpace(options.ResourceGroupName)
            ? "connection string"
            : TopologyTargetSelection.FormatResourceGroupSource(options.ResourceGroupName));

    /// <summary>
    /// Fails unless every <c>--recreate-subscription</c> value is one topic name and one
    /// subscription name separated by a single <c>/</c>.
    /// </summary>
    internal static void ValidateRecreateSubscriptions(IEnumerable<string>? values)
    {
        try
        {
            _ = CoreProvisioner.ParseRecreateSubscriptions(values);
        }
        catch (ArgumentException exception)
        {
            throw new CommandException(exception.Message.Split(" (Parameter", 2)[0]);
        }
    }

    private static async Task<string> ReadConnectionStringAsync(IAzureCliRunner az, TopologyOptions options, CancellationToken cancellationToken)
    {
        await az.EnsureLoggedInAsync(cancellationToken).ConfigureAwait(false);

        var names = await ResolveNamesAsync(az, options, cancellationToken).ConfigureAwait(false);

        // Topology goes through the Service Bus data plane, which a private deployment only
        // exposes through its private endpoint.
        await PrivateNetworkPreflight.RunIfPrivateAsync(
            az,
            new PrivateEndpointDnsCheck(az),
            options.ResourceGroupName,
            new[] { PrivateEndpointNames.ServiceBus(names.ServiceBusNamespace) },
            options.DnsWait,
            "provisioning the Service Bus topology",
            cancellationToken).ConfigureAwait(false);

        return await az.CaptureValueAsync(
            new[]
            {
                "servicebus", "namespace", "authorization-rule", "keys", "list",
                "--resource-group", options.ResourceGroupName,
                "--namespace-name", names.ServiceBusNamespace,
                "--name", "RootManageSharedAccessKey",
                "--query", "primaryConnectionString",
                "--output", "tsv",
            },
            cancellationToken,
            $"Failed to read the Service Bus connection string for '{names.ServiceBusNamespace}'.").ConfigureAwait(false);
    }

    /// <summary>
    /// Without --service-bus-namespace-name or --resource-name-postfix, follows the values
    /// 'nb infra apply' recorded on the resource group, so both commands
    /// address the same namespace.
    /// </summary>
    internal static Task<DeploymentNames> ResolveNamesAsync(IAzureCliRunner az, TopologyOptions options, CancellationToken cancellationToken) =>
        ResourceNaming.ResolveDeployedNamesAsync(
            az,
            options.SolutionId,
            options.Environment,
            options.ResourceGroupName,
            options.ServiceBusNamespaceName,
            options.ResourceNamePostfix,
            cancellationToken);
}
