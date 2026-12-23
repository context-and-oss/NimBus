using System.Text.RegularExpressions;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace NimBus.CommandLine;

/// <summary>Where a direct Service Bus connection string came from for <c>nb topology apply</c>.</summary>
internal enum TopologyConnectionSource
{
    Option,
    EnvironmentVariable,
}

/// <summary>Resolved target mode for <c>nb topology apply</c>.</summary>
internal sealed record TopologyTarget(
    string? ConnectionString,
    TopologyConnectionSource? ConnectionSource,
    bool UsesResourceGroup,
    string SourceDescription);

/// <summary>
/// Resolves how <c>nb topology apply</c> chooses its target Service Bus namespace and formats
/// the host name for logs and error messages without ever printing keys or raw connection strings.
/// </summary>
internal static partial class TopologyTargetSelection
{
    private const string OptionLabel = "--sb-connection-string";
    private const string UnreadableTarget = "target could not be read";

    internal static TopologyTarget Resolve(
        bool hasConnectionOption,
        string? connectionOptionValue,
        string? environmentConnectionString,
        bool hasSolutionId,
        string? solutionId,
        bool hasEnvironment,
        string? environment,
        bool hasResourceGroup,
        string? resourceGroup,
        bool hasServiceBusNamespaceName,
        bool hasResourceNamePostfix)
    {
        var trimmedOption = string.IsNullOrWhiteSpace(connectionOptionValue) ? null : connectionOptionValue.Trim();
        var trimmedEnv = string.IsNullOrWhiteSpace(environmentConnectionString) ? null : environmentConnectionString.Trim();
        string? connectionString = null;
        TopologyConnectionSource? source = null;

        if (hasConnectionOption)
        {
            if (trimmedOption is null)
            {
                if (trimmedEnv is not null)
                {
                    var envHost = TryExtractTargetHost(trimmedEnv);
                    var envTarget = envHost is not null
                        ? $"(target '{envHost}')"
                        : $"({UnreadableTarget})";
                    throw new CommandException(
                        $"{OptionLabel} is empty while environment variable '{CommandRunner.SbConnectionStringEnvName}' {envTarget} is set. " +
                        $"Pass a non-empty {OptionLabel}, omit it to use {CommandRunner.SbConnectionStringEnvName}, " +
                        $"or unset {CommandRunner.SbConnectionStringEnvName} to target a resource group.");
                }

                if (string.IsNullOrWhiteSpace(solutionId) ||
                    string.IsNullOrWhiteSpace(environment) ||
                    string.IsNullOrWhiteSpace(resourceGroup))
                {
                    throw new CommandException(
                        $"{OptionLabel} is empty. Pass a non-empty connection string, or provide all of --solution-id, --environment, and --resource-group.");
                }

                return new TopologyTarget(
                    ConnectionString: null,
                    ConnectionSource: null,
                    UsesResourceGroup: true,
                    SourceDescription: FormatResourceGroupSource(resourceGroup));
            }

            connectionString = trimmedOption;
            source = TopologyConnectionSource.Option;
        }
        else if (trimmedEnv is not null)
        {
            connectionString = trimmedEnv;
            source = TopologyConnectionSource.EnvironmentVariable;
        }

        if (source is { } connectionSource)
        {
            var conflictingOptions = CollectTargetOptions(
                hasSolutionId,
                hasEnvironment,
                hasResourceGroup,
                hasServiceBusNamespaceName,
                hasResourceNamePostfix);

            if (conflictingOptions.Count > 0)
            {
                throw BuildConflictException(connectionSource, connectionString!, conflictingOptions);
            }

            var sourceDescription = connectionSource == TopologyConnectionSource.Option
                ? $"from {OptionLabel}"
                : $"from {CommandRunner.SbConnectionStringEnvName}";

            return new TopologyTarget(connectionString, connectionSource, UsesResourceGroup: false, sourceDescription);
        }

        if (string.IsNullOrWhiteSpace(solutionId) ||
            string.IsNullOrWhiteSpace(environment) ||
            string.IsNullOrWhiteSpace(resourceGroup))
        {
            throw new CommandException(
                $"Provide {OptionLabel} (or {CommandRunner.SbConnectionStringEnvName}), or all of --solution-id, --environment, and --resource-group.");
        }

        return new TopologyTarget(
            ConnectionString: null,
            ConnectionSource: null,
            UsesResourceGroup: true,
            SourceDescription: FormatResourceGroupSource(resourceGroup));
    }

    internal static string FormatResourceGroupSource(string resourceGroupName) =>
        $"resource group '{resourceGroupName}'";

    /// <summary>
    /// Formats the target line printed before <c>nb topology apply</c> (and the topology step of
    /// <c>nb setup</c>) changes the topology. Only ever prints the parsed host name for a value
    /// accepted by <see cref="ServiceBusAdministrationClient"/> (or a matching bare namespace);
    /// every other value becomes <c>target could not be read</c>.
    /// </summary>
    internal static string FormatTargetLine(string? connectionString, string sourceDescription)
    {
        var host = TryExtractTargetHost(connectionString);
        return host is not null
            ? $"Applying Service Bus topology to '{host}' ({sourceDescription})."
            : $"Applying Service Bus topology: {UnreadableTarget} ({sourceDescription}).";
    }

    /// <summary>
    /// Extracts the host name from a trimmed Service Bus connection string accepted by
    /// <see cref="ServiceBusAdministrationClient"/> (endpoint plus shared access key name and key),
    /// or a bare Azure Service Bus namespace matching <see cref="ServiceBusNamespacePattern"/>
    /// (the one stated exception, named in its own bare-namespace error and conflict refusal).
    /// Every other value the client rejects returns <see langword="null"/> so callers report
    /// <c>target could not be read</c> without echoing keys, raw connection strings, or fragments.
    /// </summary>
    internal static string? TryExtractTargetHost(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        if (TryAcceptByAdministrationClient(connectionString, out var host))
        {
            return host;
        }

        return IsBareNamespace(connectionString) ? connectionString : null;
    }

    internal static bool IsBareNamespace(string? value) =>
        !string.IsNullOrWhiteSpace(value) && ServiceBusNamespacePattern().IsMatch(value);

    private static bool TryAcceptByAdministrationClient(string connectionString, out string? host)
    {
        host = null;
        try
        {
            // ServiceBusAdministrationClient's constructor validates the connection string
            // synchronously in memory without opening a connection or contacting Azure.
            _ = new ServiceBusAdministrationClient(connectionString);
            var properties = ServiceBusConnectionStringProperties.Parse(connectionString);
            var hasSharedAccessKey = !string.IsNullOrWhiteSpace(properties.SharedAccessKeyName)
                && !string.IsNullOrWhiteSpace(properties.SharedAccessKey);
            var parsedHost = properties.Endpoint?.Host;
            if (hasSharedAccessKey && !string.IsNullOrWhiteSpace(parsedHost))
            {
                host = parsedHost;
                return true;
            }
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or IndexOutOfRangeException)
        {
        }

        return false;
    }

    private static List<string> CollectTargetOptions(
        bool hasSolutionId,
        bool hasEnvironment,
        bool hasResourceGroup,
        bool hasServiceBusNamespaceName,
        bool hasResourceNamePostfix)
    {
        var options = new List<string>(5);
        if (hasSolutionId) options.Add("--solution-id");
        if (hasEnvironment) options.Add("--environment");
        if (hasResourceGroup) options.Add("--resource-group");
        if (hasServiceBusNamespaceName) options.Add("--service-bus-namespace-name");
        if (hasResourceNamePostfix) options.Add("--resource-name-postfix");
        return options;
    }

    private static CommandException BuildConflictException(
        TopologyConnectionSource source,
        string connectionString,
        IReadOnlyList<string> conflictingOptions)
    {
        var host = TryExtractTargetHost(connectionString);
        var targetSummary = host is not null
            ? $"(target '{host}')"
            : $"({UnreadableTarget})";
        var optionsList = string.Join(", ", conflictingOptions);

        return source == TopologyConnectionSource.EnvironmentVariable
            ? new CommandException(
                $"Cannot combine environment variable '{CommandRunner.SbConnectionStringEnvName}' {targetSummary} with {optionsList}. " +
                $"Unset {CommandRunner.SbConnectionStringEnvName} to target the resource group (which also creates Cosmos DB containers when the storage provider is Cosmos DB), " +
                "or drop the target options to use the connection string.")
            : new CommandException(
                $"Cannot combine {OptionLabel} {targetSummary} with {optionsList}. " +
                $"Pass either {OptionLabel} or the resource-group options, not both.");
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,48}[a-z0-9]\.servicebus\.(?:windows\.net|usgovcloudapi\.net|chinacloudapi\.cn|cloudapi\.de)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceBusNamespacePattern();
}
