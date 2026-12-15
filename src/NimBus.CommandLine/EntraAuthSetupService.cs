using System.Text.Json;
using McMaster.Extensions.CommandLineUtils;

namespace NimBus.CommandLine;

internal enum SetupAuthMode
{
    None,
    EntraAuto,
    Identity,
}

/// <summary>
/// Shared <c>--admin-user-oid</c> and <c>--admin-group-oid</c> options registered by both
/// <c>nb auth entra</c> and <c>nb setup</c>.
/// </summary>
internal sealed class EntraAdminCommandOptions
{
    private readonly CommandOption _adminUserOid;
    private readonly CommandOption _adminGroupOid;

    private EntraAdminCommandOptions(CommandLineApplication command, string? prefix)
    {
        var qualifier = string.IsNullOrWhiteSpace(prefix) ? string.Empty : $"{prefix}: ";
        _adminUserOid = command.Option(
            "--admin-user-oid <OID>",
            $"{qualifier}Entra user object ID to grant initial Site Owner access. Repeatable. Defaults to the signed-in user.",
            CommandOptionType.MultipleValue);
        _adminGroupOid = command.Option(
            "--admin-group-oid <OID>",
            $"{qualifier}Entra group object ID whose members become initial Site Owners. Repeatable.",
            CommandOptionType.MultipleValue);
    }

    public static EntraAdminCommandOptions Register(CommandLineApplication command, string? descriptionPrefix = null) =>
        new(command, descriptionPrefix);

    public bool HasAny => _adminUserOid.HasValue() || _adminGroupOid.HasValue();

    public IReadOnlyList<string> AdminUserObjectIds =>
        _adminUserOid.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList();

    public IReadOnlyList<string> AdminGroupObjectIds =>
        _adminGroupOid.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToList();
}

internal sealed record EntraAuthSetupOptions(
    string SolutionId,
    string Environment,
    string ResourceGroupName,
    string? ResourceNamePostfix = null,
    string? DisplayName = null,
    IReadOnlyList<string>? AdminUserObjectIds = null,
    IReadOnlyList<string>? AdminGroupObjectIds = null,
    bool Force = false);

internal sealed record EntraAuthSetupResult(
    bool Skipped,
    string WebAppName,
    string WebAppUrl,
    string ClientId,
    string TenantId,
    string Domain,
    string RedirectUri,
    IReadOnlyList<string> AdminUserObjectIds,
    IReadOnlyList<string> AdminGroupObjectIds,
    bool FederatedCredentialCreated,
    bool ReusedExistingApp = false);

/// <summary>
/// Configures secretless Microsoft Entra ID sign-in on a deployed NimBus WebApp using
/// Workload Identity Federation (<c>SignedAssertionFromManagedIdentity</c>) bound to the
/// WebApp's System-Assigned Managed Identity. No client secret is created or stored.
/// </summary>
internal sealed class EntraAuthSetupService
{
    internal const string CallbackPath = "/.auth/login/aad/callback";
    internal const string FederatedCredentialName = "nimbus-webapp-msi";
    internal const string ManagedIdentitySourceType = "SignedAssertionFromManagedIdentity";
    internal const string TokenExchangeAudience = "api://AzureADTokenExchange";

    private readonly IAzureCliRunner _az;

    public EntraAuthSetupService(IAzureCliRunner az)
    {
        _az = az ?? throw new ArgumentNullException(nameof(az));
    }

    internal static SetupAuthMode ParseAuthMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return SetupAuthMode.None;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "none" => SetupAuthMode.None,
            "entra-auto" or "entra" => SetupAuthMode.EntraAuto,
            "identity" => SetupAuthMode.Identity,
            _ => throw new CommandException($"Unknown --auth value '{value}'. Expected 'none', 'entra-auto', or 'identity'."),
        };
    }

    public async Task<EntraAuthSetupResult> ConfigureAsync(EntraAuthSetupOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _az.EnsureLoggedInAsync(cancellationToken).ConfigureAwait(false);

        var names = await ResourceNaming.ResolveDeployedNamesAsync(
            _az,
            options.SolutionId,
            options.Environment,
            options.ResourceGroupName,
            explicitServiceBusNamespaceName: null,
            options.ResourceNamePostfix,
            cancellationToken).ConfigureAwait(false);

        var webAppName = names.WebAppName;
        var webAppUrl = $"https://{webAppName}.azurewebsites.net";
        var redirectUri = $"{webAppUrl}{CallbackPath}";

        var existingSettings = await ReadWebAppSettingsAsync(options.ResourceGroupName, webAppName, cancellationToken).ConfigureAwait(false);
        if (!options.Force
            && existingSettings.TryGetValue("AzureAd__ClientId", out var existingClientId)
            && !string.IsNullOrWhiteSpace(existingClientId))
        {
            existingSettings.TryGetValue("AzureAd__TenantId", out var existingTenantId);
            existingSettings.TryGetValue("AzureAd__Domain", out var existingDomain);
            CliOutput.WriteLine(
                $"WebApp '{webAppName}' already has Entra ID sign-in configured (ClientId '{existingClientId}'). Pass --force to reconfigure.");
            if ((options.AdminUserObjectIds is { Count: > 0 }) || (options.AdminGroupObjectIds is { Count: > 0 }))
            {
                CliOutput.WriteLine(
                    "Warning: --admin-user-oid / --admin-group-oid were not applied because existing Entra ID settings were kept. " +
                    "Pass --force or update Authorization__AdminUserObjectIds / Authorization__AdminGroupObjectIds directly.");
            }

            return new EntraAuthSetupResult(
                Skipped: true,
                WebAppName: webAppName,
                WebAppUrl: webAppUrl,
                ClientId: existingClientId,
                TenantId: existingTenantId ?? string.Empty,
                Domain: existingDomain ?? string.Empty,
                RedirectUri: redirectUri,
                AdminUserObjectIds: SplitCsv(existingSettings.GetValueOrDefault("Authorization__AdminUserObjectIds")),
                AdminGroupObjectIds: SplitCsv(existingSettings.GetValueOrDefault("Authorization__AdminGroupObjectIds")),
                FederatedCredentialCreated: false);
        }

        var (tenantId, domain) = await ResolveTenantAsync(cancellationToken).ConfigureAwait(false);

        var webAppPrincipalId = await _az.CaptureValueAsync(
            [
                "webapp", "identity", "show",
                "--resource-group", options.ResourceGroupName,
                "--name", webAppName,
                "--query", "principalId",
                "--output", "tsv",
            ],
            cancellationToken,
            $"Could not read the System-Assigned Managed Identity of WebApp '{webAppName}'. Ensure the WebApp is deployed first.").ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(webAppPrincipalId))
        {
            throw new CommandException(
                $"WebApp '{webAppName}' does not have a System-Assigned Managed Identity enabled. Deploy infrastructure first with 'nb infra apply'.");
        }

        var adminUsers = NormalizeIds(options.AdminUserObjectIds);
        var adminGroups = NormalizeIds(options.AdminGroupObjectIds);
        if (adminUsers.Count == 0 && adminGroups.Count == 0)
        {
            var signedInOid = await TryResolveSignedInUserObjectIdAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(signedInOid))
            {
                adminUsers.Add(signedInOid);
            }
            else
            {
                CliOutput.WriteLine(
                    "Warning: could not determine the signed-in user's Entra object ID (for example when running as a service principal). " +
                    "Pass --admin-user-oid or --admin-group-oid to grant initial Site Owner access.");
            }
        }

        var displayName = string.IsNullOrWhiteSpace(options.DisplayName)
            ? $"NimBus ({names.SolutionId}-{names.Environment})"
            : options.DisplayName.Trim();

        var (appId, appObjectId, reusedApp) = await EnsureAppRegistrationAsync(displayName, redirectUri, options.Force, cancellationToken).ConfigureAwait(false);

        // Service principal creation is idempotent; tolerate "already in use" if it already exists.
        var spResult = await _az.TryRunAsync(["ad", "sp", "create", "--id", appId], cancellationToken).ConfigureAwait(false);
        if (!spResult.Succeeded && !spResult.StandardError.Contains("already in use", StringComparison.OrdinalIgnoreCase))
        {
            CliOutput.WriteLine($"Warning: could not create service principal for '{appId}': {spResult.StandardError.Trim()}");
        }

        var appIdentifier = string.IsNullOrWhiteSpace(appObjectId) ? appId : appObjectId;
        var issuer = $"https://login.microsoftonline.com/{tenantId}/v2.0";
        var ficCreated = await EnsureFederatedCredentialAsync(appIdentifier, issuer, webAppPrincipalId, webAppName, cancellationToken).ConfigureAwait(false);

        var settingsArgs = new List<string>
        {
            "webapp", "config", "appsettings", "set",
            "--resource-group", options.ResourceGroupName,
            "--name", webAppName,
            "--settings",
            "AzureAd__Instance=https://login.microsoftonline.com/",
            $"AzureAd__TenantId={tenantId}",
            $"AzureAd__ClientId={appId}",
            $"AzureAd__Domain={domain}",
            $"AzureAd__CallbackPath={CallbackPath}",
            $"AzureAd__ClientCredentials__0__SourceType={ManagedIdentitySourceType}",
        };

        if (adminUsers.Count > 0)
        {
            settingsArgs.Add($"Authorization__AdminUserObjectIds={string.Join(",", adminUsers)}");
        }

        if (adminGroups.Count > 0)
        {
            settingsArgs.Add($"Authorization__AdminGroupObjectIds={string.Join(",", adminGroups)}");
        }

        CliOutput.WriteLine($"Applying secretless Entra ID app settings to WebApp '{webAppName}'...");
        await _az.EnsureSuccessAsync(
            settingsArgs,
            cancellationToken,
            $"Failed to update Entra ID app settings on WebApp '{webAppName}'.").ConfigureAwait(false);

        return new EntraAuthSetupResult(
            Skipped: false,
            WebAppName: webAppName,
            WebAppUrl: webAppUrl,
            ClientId: appId,
            TenantId: tenantId,
            Domain: domain,
            RedirectUri: redirectUri,
            AdminUserObjectIds: adminUsers,
            AdminGroupObjectIds: adminGroups,
            FederatedCredentialCreated: ficCreated,
            ReusedExistingApp: reusedApp);
    }

    private async Task<(string AppId, string? ObjectId, bool Reused)> EnsureAppRegistrationAsync(
        string displayName,
        string redirectUri,
        bool forceNew,
        CancellationToken cancellationToken)
    {
        if (!forceNew)
        {
            var existing = await TryFindExistingAppAsync(displayName, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                CliOutput.WriteLine($"Reusing existing Entra ID app registration '{displayName}' (ClientId '{existing.AppId}').");
                if (!existing.RedirectUris.Contains(redirectUri, StringComparer.OrdinalIgnoreCase))
                {
                    var updatedUris = existing.RedirectUris.Append(redirectUri).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var updateArgs = new List<string>
                    {
                        "ad", "app", "update",
                        "--id", existing.ObjectId ?? existing.AppId,
                        "--enable-id-token-issuance", "true",
                        "--web-redirect-uris",
                    };
                    updateArgs.AddRange(updatedUris);
                    await _az.EnsureSuccessAsync(
                        updateArgs,
                        cancellationToken,
                        $"Failed to add redirect URI '{redirectUri}' to existing Entra app '{existing.AppId}'.").ConfigureAwait(false);
                }

                return (existing.AppId, existing.ObjectId, Reused: true);
            }
        }

        CliOutput.WriteLine($"Creating single-tenant Entra ID app registration '{displayName}'...");
        using var appDoc = await _az.CaptureJsonAsync(
            [
                "ad", "app", "create",
                "--display-name", displayName,
                "--sign-in-audience", "AzureADMyOrg",
                "--web-redirect-uris", redirectUri,
                "--enable-id-token-issuance", "true",
                "--output", "json",
            ],
            cancellationToken,
            $"Failed to create Entra ID app registration '{displayName}'. Ensure your Entra account can register applications, or configure AzureAd__* settings manually.").ConfigureAwait(false);

        var appId = appDoc.RootElement.TryGetProperty("appId", out var appIdProp) ? appIdProp.GetString() : null;
        var appObjectId = appDoc.RootElement.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(appId))
        {
            throw new CommandException("Entra ID app registration did not return an appId.");
        }

        return (appId, appObjectId, Reused: false);
    }

    private async Task<ExistingEntraApp?> TryFindExistingAppAsync(string displayName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            ["ad", "app", "list", "--display-name", displayName, "--output", "json"],
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var app in doc.RootElement.EnumerateArray())
            {
                var name = app.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
                if (!string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var appId = app.TryGetProperty("appId", out var aid) ? aid.GetString() : null;
                if (string.IsNullOrWhiteSpace(appId))
                {
                    continue;
                }

                var objectId = app.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                var redirectUris = new List<string>();
                if (app.TryGetProperty("web", out var web)
                    && web.TryGetProperty("redirectUris", out var uris)
                    && uris.ValueKind == JsonValueKind.Array)
                {
                    foreach (var uri in uris.EnumerateArray())
                    {
                        var val = uri.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            redirectUris.Add(val);
                        }
                    }
                }

                return new ExistingEntraApp(appId, objectId, redirectUris);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private async Task<bool> EnsureFederatedCredentialAsync(
        string appIdentifier,
        string issuer,
        string webAppPrincipalId,
        string webAppName,
        CancellationToken cancellationToken)
    {
        var existingList = await _az.TryRunAsync(
            ["ad", "app", "federated-credential", "list", "--id", appIdentifier, "--output", "json"],
            cancellationToken).ConfigureAwait(false);

        if (existingList.Succeeded)
        {
            try
            {
                using var doc = JsonDocument.Parse(existingList.StandardOutput);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cred in doc.RootElement.EnumerateArray())
                    {
                        var name = cred.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (!string.Equals(name, FederatedCredentialName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var existingIssuer = cred.TryGetProperty("issuer", out var i) ? i.GetString() : null;
                        var existingSubject = cred.TryGetProperty("subject", out var s) ? s.GetString() : null;
                        if (string.Equals(existingIssuer, issuer, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(existingSubject, webAppPrincipalId, StringComparison.OrdinalIgnoreCase))
                        {
                            CliOutput.WriteLine($"Federated Identity Credential '{FederatedCredentialName}' is already bound to WebApp '{webAppName}'.");
                            return false;
                        }

                        // Subject changed (e.g., WebApp recreated with a new managed identity) — replace cleanly.
                        var credId = cred.TryGetProperty("id", out var cid) ? cid.GetString() : FederatedCredentialName;
                        await _az.EnsureSuccessAsync(
                            ["ad", "app", "federated-credential", "delete", "--id", appIdentifier, "--federated-credential-id", credId ?? FederatedCredentialName],
                            cancellationToken,
                            $"Failed to replace stale Federated Identity Credential '{FederatedCredentialName}'.").ConfigureAwait(false);
                        break;
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        var ficPayload = JsonSerializer.Serialize(new
        {
            name = FederatedCredentialName,
            issuer,
            subject = webAppPrincipalId,
            description = $"Secretless OIDC trust for NimBus management WebApp '{webAppName}'",
            audiences = new[] { TokenExchangeAudience },
        });

        CliOutput.WriteLine($"Binding secretless Managed Identity Federated Credential '{FederatedCredentialName}' to WebApp '{webAppName}'...");
        await _az.EnsureSuccessAsync(
            [
                "ad", "app", "federated-credential", "create",
                "--id", appIdentifier,
                "--parameters", ficPayload,
            ],
            cancellationToken,
            $"Failed to attach Managed Identity Federated Identity Credential to Entra app '{appIdentifier}'.").ConfigureAwait(false);
        return true;
    }

    private async Task<Dictionary<string, string>> ReadWebAppSettingsAsync(string resourceGroupName, string webAppName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            ["webapp", "config", "appsettings", "list", "--resource-group", resourceGroupName, "--name", webAppName, "--output", "json"],
            cancellationToken).ConfigureAwait(false);

        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!result.Succeeded)
        {
            return settings;
        }

        try
        {
            using var doc = JsonDocument.Parse(result.StandardOutput);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var nameProp) && item.TryGetProperty("value", out var valueProp))
                    {
                        var name = nameProp.GetString();
                        var val = valueProp.GetString();
                        if (!string.IsNullOrWhiteSpace(name) && val is not null)
                        {
                            settings[name] = val;
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return settings;
    }

    private async Task<(string TenantId, string Domain)> ResolveTenantAsync(CancellationToken cancellationToken)
    {
        var (succeeded, account) = await AzureBootstrapService.TryReadAccountInfoAsync(_az, cancellationToken).ConfigureAwait(false);
        if (!succeeded || account is null || string.IsNullOrWhiteSpace(account.TenantId))
        {
            throw new CommandException("Could not read tenantId from the active Azure CLI account.");
        }

        if (!string.IsNullOrWhiteSpace(account.TenantDefaultDomain))
        {
            return (account.TenantId, account.TenantDefaultDomain);
        }

        var domainsResult = await _az.TryRunAsync(
            ["rest", "--method", "GET", "--url", "https://graph.microsoft.com/v1.0/domains?$select=id,isDefault", "--output", "json"],
            cancellationToken).ConfigureAwait(false);
        if (domainsResult.Succeeded)
        {
            try
            {
                using var domainsDoc = JsonDocument.Parse(domainsResult.StandardOutput);
                if (domainsDoc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    string? firstDomain = null;
                    foreach (var entry in arr.EnumerateArray())
                    {
                        var id = entry.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                        firstDomain ??= id;
                        if (entry.TryGetProperty("isDefault", out var isDef) && isDef.ValueKind == JsonValueKind.True && !string.IsNullOrWhiteSpace(id))
                        {
                            return (account.TenantId, id);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(firstDomain))
                    {
                        return (account.TenantId, firstDomain);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(account.UserName) && account.UserName.Contains('@', StringComparison.Ordinal))
        {
            var at = account.UserName.IndexOf('@', StringComparison.Ordinal);
            var derived = account.UserName[(at + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(derived))
            {
                return (account.TenantId, derived);
            }
        }

        return (account.TenantId, $"{account.TenantId}.onmicrosoft.com");
    }

    private async Task<string?> TryResolveSignedInUserObjectIdAsync(CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(["ad", "signed-in-user", "show", "--query", "id", "--output", "tsv"], cancellationToken).ConfigureAwait(false);
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return result.StandardOutput.Trim();
        }

        return null;
    }

    private static List<string> NormalizeIds(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return [];
        }

        return values
            .SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string[] SplitCsv(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed record ExistingEntraApp(string AppId, string? ObjectId, IReadOnlyList<string> RedirectUris);
}
