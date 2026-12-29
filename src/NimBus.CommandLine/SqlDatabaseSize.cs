using System.Text.Json;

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
    /// Validates and canonicalizes <c>--sql-sku</c> syntax (case-insensitive). Returns null when omitted.
    /// </summary>
    public static string? ParseOption(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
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
    /// Validates both compatibility with the storage mode and the SKU syntax. Returns null when omitted.
    /// </summary>
    public static string? ValidateAndParse(string? value, StorageProviderChoice storageProvider, SqlProvisioningMode sqlMode)
    {
        if (string.IsNullOrWhiteSpace(value))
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
    /// Reads the target database from an existing Azure SQL server strictly. An empty list means the
    /// database does not exist yet; any CLI failure or unexpected JSON stops before anything deploys.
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
                "--query", $"[?name=='{databaseName}'].{{name:name, currentServiceObjectiveName:currentServiceObjectiveName}}",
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

            if (document.RootElement.GetArrayLength() == 0)
            {
                return new SqlDatabaseState(Exists: false, CurrentServiceObjective: null);
            }

            var entry = document.RootElement[0];
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw new CommandException(
                    $"Could not read SQL database '{databaseName}' on '{serverName}': 'az sql db list' returned an unexpected answer, so nothing was deployed.");
            }

            string? objective = null;
            if (entry.TryGetProperty("currentServiceObjectiveName", out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String)
                {
                    var trimmed = prop.GetString()?.Trim();
                    objective = string.IsNullOrEmpty(trimmed) ? null : trimmed;
                }
                else if (prop.ValueKind != JsonValueKind.Null)
                {
                    throw new CommandException(
                        $"Could not read SQL database '{databaseName}' on '{serverName}': 'az sql db list' returned an unexpected answer, so nothing was deployed.");
                }
            }

            return new SqlDatabaseState(Exists: true, CurrentServiceObjective: objective);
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
}
