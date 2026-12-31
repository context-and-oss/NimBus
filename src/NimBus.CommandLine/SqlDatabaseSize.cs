using System.Text.Json;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine;

/// <summary>
/// Live state of the provisioned Azure SQL database before deploying.
/// </summary>
internal sealed record SqlDatabaseState(bool Exists, string? CurrentServiceObjective);

/// <summary>
/// Resolved deployment and post-deployment resize actions for a provisioned Azure SQL database.
/// </summary>
internal sealed record SqlDatabaseSizePlan(
    bool DeployDatabase,
    string? CreateSku,
    string? ResizeToSku,
    string? FromServiceObjective,
    string? BeforeDeployMessage,
    string? BeforeResizeMessage);

/// <summary>
/// Option validation, strict live-size discovery, and deployment planning for <c>--sql-sku</c>.
/// An existing database is left out of incremental Bicep deployments so its SKU and non-SKU
/// settings stay intact, and is resized only when <c>--sql-sku</c> requests a different tier.
/// </summary>
internal static class SqlDatabaseSize
{
    public const string Option = "--sql-sku";
    public const string OptionTemplate = "--sql-sku <SKU>";
    public const string OptionDescription =
        "With --storage-provider sqlserver --sql-mode provision: Azure SQL database tier (Basic, S0, S1, S2, S3 or S4). " +
        "New databases default to S0; an existing database keeps its current size unless a different tier is requested here.";

    public const string DefaultSku = "S0";

    private static readonly string[] AllowedSkus = ["Basic", "S0", "S1", "S2", "S3", "S4"];

    /// <summary>
    /// Validates and canonicalizes <c>--sql-sku</c> syntax (case-insensitive). Returns null only when
    /// the option was omitted (<paramref name="value"/> is null); explicit empty or whitespace values fail.
    /// </summary>
    public static string? ParseOption(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw new CommandException(
                $"Invalid {Option} value: SKU cannot be empty. Allowed values: {string.Join(", ", AllowedSkus)}.");
        }

        foreach (var allowed in AllowedSkus)
        {
            if (string.Equals(trimmed, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return allowed;
            }
        }

        throw new CommandException(
            $"Invalid {Option} '{trimmed}'. Allowed values: {string.Join(", ", AllowedSkus)}.");
    }

    /// <summary>
    /// Validates both compatibility with the storage mode and the SKU syntax. Returns null only when
    /// the option was omitted (<paramref name="value"/> is null); explicit empty or whitespace values fail.
    /// </summary>
    public static string? ValidateAndParse(string? value, StorageProviderChoice storageProvider, SqlProvisioningMode sqlMode)
    {
        if (value is null)
        {
            return null;
        }

        if (storageProvider != StorageProviderChoice.SqlServer || sqlMode != SqlProvisioningMode.Provision)
        {
            throw new CommandException($"{Option} applies only with --storage-provider sqlserver --sql-mode provision.");
        }

        return ParseOption(value);
    }

    /// <summary>
    /// Reads all databases on an existing Azure SQL server, validates every returned entry, and
    /// matches <paramref name="databaseName"/> case-insensitively in code. An empty list (or a list
    /// with only <c>master</c> and other databases) means the target database does not exist yet;
    /// any CLI failure, non-JSON, non-array, or malformed entry stops before anything deploys.
    /// </summary>
    public static async Task<SqlDatabaseState> ReadDatabaseStateAsync(
        IAzureCliRunner az,
        string resourceGroupName,
        string serverName,
        string databaseName,
        CancellationToken cancellationToken)
    {
        var result = await az.TryRunAsync(
            new[]
            {
                "sql", "db", "list",
                "--resource-group", resourceGroupName,
                "--server", serverName,
                // map keeps null entries intact so incomplete/malformed answers fail instead of being dropped.
                "--query", "map(&{name:name, currentServiceObjectiveName:currentServiceObjectiveName}, @)",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            throw new CommandException(
                $"Could not read SQL database '{databaseName}' on '{serverName}' ('az sql db list'), so nothing was deployed.{Environment.NewLine}{result.StandardError}".TrimEnd());
        }

        if (string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            throw new CommandException(
                $"Could not read SQL database '{databaseName}' on '{serverName}': 'az sql db list' returned an empty answer, so nothing was deployed.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(result.StandardOutput);
        }
        catch (JsonException)
        {
            throw new CommandException(
                $"Could not read SQL database '{databaseName}' on '{serverName}': 'az sql db list' returned an unexpected answer, so nothing was deployed.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new CommandException(
                    $"Could not read SQL database '{databaseName}' on '{serverName}': 'az sql db list' returned an unexpected answer, so nothing was deployed.");
            }

            var matched = false;
            string? objective = null;

            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    throw UnexpectedDatabaseList(databaseName, serverName);
                }

                if (!entry.TryGetProperty("name", out var nameProperty)
                    || nameProperty.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(nameProperty.GetString()))
                {
                    throw UnexpectedDatabaseList(databaseName, serverName);
                }

                string? entryObjective = null;
                if (entry.TryGetProperty("currentServiceObjectiveName", out var objectiveProperty))
                {
                    if (objectiveProperty.ValueKind == JsonValueKind.String)
                    {
                        var trimmed = objectiveProperty.GetString()?.Trim();
                        entryObjective = string.IsNullOrEmpty(trimmed) ? null : trimmed;
                    }
                    else if (objectiveProperty.ValueKind != JsonValueKind.Null)
                    {
                        throw UnexpectedDatabaseList(databaseName, serverName);
                    }
                }

                if (string.Equals(nameProperty.GetString()!, databaseName, StringComparison.OrdinalIgnoreCase))
                {
                    if (matched)
                    {
                        throw UnexpectedDatabaseList(databaseName, serverName);
                    }

                    matched = true;
                    objective = entryObjective;
                }
            }

            return matched
                ? new SqlDatabaseState(Exists: true, CurrentServiceObjective: objective)
                : new SqlDatabaseState(Exists: false, CurrentServiceObjective: null);
        }
    }

    /// <summary>
    /// Verifies that the selected <c>deploy.core.bicep</c> file declares the parameter this plan will
    /// pass (catching an older repository checkout passed via <c>--repo-root</c> or current directory
    /// before tags are recorded).
    /// </summary>
    public static void EnsureCoreTemplateSupports(string coreBicepPath, SqlDatabaseSizePlan plan)
    {
        var requiredParameter = !plan.DeployDatabase
            ? "deploySqlDatabase"
            : plan.CreateSku is not null
                ? "sqlDatabaseSku"
                : null;
        if (requiredParameter is null)
        {
            return;
        }

        if (!File.Exists(coreBicepPath))
        {
            throw new CommandException(
                $"The core deployment template '{coreBicepPath}' was not found, so nothing was deployed. " +
                "Check --repo-root or run outside a partial checkout so nb uses its built-in templates.");
        }

        var template = File.ReadAllText(coreBicepPath);
        if (!Regex.IsMatch(template, $@"(?m)^\s*param\s+{Regex.Escape(requiredParameter)}\b", RegexOptions.CultureInvariant))
        {
            throw new CommandException(
                $"The template '{coreBicepPath}' does not declare parameter '{requiredParameter}', so nothing was deployed. " +
                "It appears to come from an older checkout that does not match this nb CLI: update your repository checkout (or --repo-root), " +
                "or run outside an older checkout so nb uses its built-in templates.");
        }
    }

    /// <summary>
    /// Decides whether Bicep creates the database, leaves it untouched, or schedules a post-deployment resize.
    /// </summary>
    public static SqlDatabaseSizePlan Resolve(
        string databaseName,
        string serverName,
        SqlDatabaseState state,
        string? requestedSku)
    {
        if (!state.Exists)
        {
            var effectiveSku = requestedSku ?? DefaultSku;
            return new SqlDatabaseSizePlan(
                DeployDatabase: true,
                CreateSku: requestedSku,
                ResizeToSku: null,
                FromServiceObjective: null,
                BeforeDeployMessage: $"Creating SQL database '{databaseName}' (size {effectiveSku}).",
                BeforeResizeMessage: null);
        }

        if (requestedSku is null)
        {
            var message = state.CurrentServiceObjective is { } current
                ? $"Keeping the size of '{databaseName}' ({current})."
                : $"Keeping the size of '{databaseName}'.";
            return new SqlDatabaseSizePlan(
                DeployDatabase: false,
                CreateSku: null,
                ResizeToSku: null,
                FromServiceObjective: state.CurrentServiceObjective,
                BeforeDeployMessage: message,
                BeforeResizeMessage: null);
        }

        if (state.CurrentServiceObjective is null)
        {
            throw new CommandException(
                $"Could not read the current size of SQL database '{databaseName}' on '{serverName}', so nothing was deployed.");
        }

        if (string.Equals(state.CurrentServiceObjective, requestedSku, StringComparison.OrdinalIgnoreCase))
        {
            return new SqlDatabaseSizePlan(
                DeployDatabase: false,
                CreateSku: null,
                ResizeToSku: null,
                FromServiceObjective: state.CurrentServiceObjective,
                BeforeDeployMessage: $"Keeping the size of '{databaseName}' ({state.CurrentServiceObjective}).",
                BeforeResizeMessage: null);
        }

        return new SqlDatabaseSizePlan(
            DeployDatabase: false,
            CreateSku: null,
            ResizeToSku: requestedSku,
            FromServiceObjective: state.CurrentServiceObjective,
            BeforeDeployMessage: null,
            BeforeResizeMessage: $"Changing the size of '{databaseName}' from {state.CurrentServiceObjective} to {requestedSku}.");
    }

    private static CommandException UnexpectedDatabaseList(string databaseName, string serverName) =>
        new($"Could not read SQL database '{databaseName}' on '{serverName}': 'az sql db list' returned an unexpected answer, so nothing was deployed.");
}
