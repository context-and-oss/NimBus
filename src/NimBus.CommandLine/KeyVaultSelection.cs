using System.Text.RegularExpressions;
using McMaster.Extensions.CommandLineUtils;

namespace NimBus.CommandLine;

/// <summary>Whether NimBus keeps deployment secrets in Key Vault (<c>--key-vault</c>).</summary>
internal enum KeyVaultModeChoice
{
    Create,
    None,
}

/// <summary>
/// The Key Vault options (production hardening part 3). Null values leave the template default:
/// NimBus creates kv-{solution-id}-{environment}.
/// </summary>
internal sealed record KeyVaultDeployment(KeyVaultModeChoice? Mode = null, string? VaultId = null)
{
    public static KeyVaultDeployment None { get; } = new();

    /// <summary>True when the apps' secrets go to a vault: NimBus's own or the one named by --key-vault-id.</summary>
    public bool UsesVault => VaultId is not null || Mode != KeyVaultModeChoice.None;

    /// <summary>True when this deployment creates (or keeps) the NimBus vault.</summary>
    public bool CreatesVault => VaultId is null && Mode != KeyVaultModeChoice.None;
}

/// <summary>Parses <c>--key-vault</c> and <c>--key-vault-id</c>. Malformed values fail before any Azure call.</summary>
internal static partial class KeyVaultSelection
{
    internal const string ModeOption = "--key-vault";
    internal const string IdOption = "--key-vault-id";

    /// <summary>Azure's limit on a vault name.</summary>
    internal const int MaxVaultNameLength = 24;

    public static KeyVaultDeployment Parse(string? mode, string? vaultId)
    {
        var parsedMode = Trimmed(mode)?.ToLowerInvariant() switch
        {
            null => (KeyVaultModeChoice?)null,
            "create" => KeyVaultModeChoice.Create,
            "none" => KeyVaultModeChoice.None,
            _ => throw new CommandException($"Unknown {ModeOption} value '{mode}'. Expected 'create' or 'none'."),
        };

        var id = Trimmed(vaultId)?.TrimEnd('/');
        if (id is not null)
        {
            if (!VaultIdPattern().IsMatch(id))
            {
                throw new CommandException(
                    $"Invalid {IdOption} value '{vaultId}'. Expected a Key Vault resource id: /subscriptions/<id>/resourceGroups/<name>/providers/Microsoft.KeyVault/vaults/<name>.");
            }

            if (parsedMode is not null)
            {
                throw new CommandException($"Pass either {ModeOption} or {IdOption}, not both: {IdOption} already chooses the vault.");
            }
        }

        return new KeyVaultDeployment(parsedMode, id);
    }

    /// <summary>
    /// A vault NimBus creates must fit Azure's 24-character limit, checked before anything deploys. An explicit
    /// <c>--key-vault create</c> with a longer name fails. The default falls back to plain app settings with a
    /// warning instead, so an existing deployment with long names keeps deploying as before.
    /// </summary>
    public static KeyVaultDeployment ResolveVaultName(KeyVaultDeployment keyVault, DeploymentNames names)
    {
        if (!keyVault.CreatesVault || names.KeyVaultName.Length <= MaxVaultNameLength)
        {
            return keyVault;
        }

        var advice = $"Use a shorter solution id or environment, or name a vault of your own with {IdOption}.";
        if (keyVault.Mode == KeyVaultModeChoice.Create)
        {
            throw new CommandException($"The Key Vault name '{names.KeyVaultName}' is longer than {MaxVaultNameLength} characters. {advice}");
        }

        CliOutput.WriteLine(
            $"Warning: the Key Vault name '{names.KeyVaultName}' is longer than {MaxVaultNameLength} characters, so the deployment secrets stay plain app settings. {advice}");
        return keyVault with { Mode = KeyVaultModeChoice.None };
    }

    public static string ToParameterValue(KeyVaultModeChoice mode) => mode == KeyVaultModeChoice.None ? "none" : "create";

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.KeyVault/vaults/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex VaultIdPattern();
}

/// <summary>The Key Vault options shared by <c>nb infra apply</c> and <c>nb setup</c>.</summary>
internal sealed class KeyVaultCommandOptions
{
    private readonly CommandOption _mode;
    private readonly CommandOption _id;

    private KeyVaultCommandOptions(CommandLineApplication command)
    {
        _mode = command.Option($"{KeyVaultSelection.ModeOption} <MODE>",
            "create | none. 'create' (default): NimBus keeps the deployment secrets (SQL connection string, bootstrap admin, SMTP and webhook secrets) in kv-{solution-id}-{environment} " +
            "and the apps read them through Key Vault references. An existing deployment moves on its next run. 'none' keeps them as plain app settings.",
            CommandOptionType.SingleValue);
        _id = command.Option($"{KeyVaultSelection.IdOption} <RESOURCE-ID>",
            "Keep the deployment secrets in this existing vault instead (RBAC authorization required). The deploying identity must be able to write secrets and role assignments there.",
            CommandOptionType.SingleValue);
    }

    public static KeyVaultCommandOptions Register(CommandLineApplication command) => new(command);

    public KeyVaultDeployment Build() => KeyVaultSelection.Parse(_mode.Value(), _id.Value());
}
