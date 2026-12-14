using System.Text.Json;

namespace NimBus.CommandLine;

internal enum SetupAuthMode
{
    None,
    EntraAuto,
    Identity,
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
    bool FederatedCredentialCreated);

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
                $"WebApp '{webAppName}' already has Entra ID sign-in configured (ClientId '{existingClientId}'). Pass --force to recreate and overwrite.");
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

        // Service principal creation is idempotent; tolerate "already exists" if the tenant auto-created it.
        var spResult = await _az.TryRunAsync(["ad", "sp", "create", "--id", appId], cancellationToken).ConfigureAwait(false);
        if (!spResult.Succeeded && !spResult.StandardError.Contains("already in use", StringComparison.OrdinalIgnoreCase))
        {
            CliOutput.WriteLine($"Warning: could not create service principal for '{appId}': {spResult.StandardError.Trim()}");
        }

        var ficPayload = JsonSerializer.Serialize(new
        {
            name = FederatedCredentialName,
            issuer = $"https://login.microsoftonline.com/{tenantId}/v2.0",
            subject = webAppPrincipalId,
            description = $"Secretless OIDC trust for NimBus management WebApp '{webAppName}'",
            audiences = new[] { TokenExchangeAudience },
        });

        CliOutput.WriteLine($"Binding secretless Managed Identity Federated Credential '{FederatedCredentialName}' to WebApp '{webAppName}'...");
        await _az.EnsureSuccessAsync(
            [
                "ad", "app", "federated-credential", "create",
                "--id", string.IsNullOrWhiteSpace(appObjectId) ? appId : appObjectId,
                "--parameters", ficPayload,
            ],
            cancellationToken,
            $"Failed to attach Managed Identity Federated Identity Credential to Entra app '{appId}'.").ConfigureAwait(false);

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
            FederatedCredentialCreated: true);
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
        using var accountDoc = await _az.CaptureJsonAsync(
            ["account", "show", "--output", "json"],
            cancellationToken,
            "Could not read the active Azure CLI account.").ConfigureAwait(false);

        var root = accountDoc.RootElement;
        var tenantId = root.TryGetProperty("tenantId", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new CommandException("Active Azure CLI account did not report a tenantId.");
        }

        var domain = root.TryGetProperty("tenantDefaultDomain", out var d) ? d.GetString() : null;
        if (!string.IsNullOrWhiteSpace(domain))
        {
            return (tenantId, domain);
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
                            return (tenantId, id);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(firstDomain))
                    {
                        return (tenantId, firstDomain);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        var userName = root.TryGetProperty("user", out var u) && u.TryGetProperty("name", out var un) ? un.GetString() : null;
        if (!string.IsNullOrWhiteSpace(userName) && userName.Contains('@', StringComparison.Ordinal))
        {
            var at = userName.IndexOf('@', StringComparison.Ordinal);
            var derived = userName[(at + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(derived))
            {
                return (tenantId, derived);
            }
        }

        return (tenantId, $"{tenantId}.onmicrosoft.com");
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
}
