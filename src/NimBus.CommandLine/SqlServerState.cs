using System.Text;
using System.Text.Json;

namespace NimBus.CommandLine;

/// <summary>How the apps of a provisioned SQL deployment sign in to the database.</summary>
internal enum SqlAppAuth
{
    /// <summary>The server admin login and password, as NimBus deployed before managed identity.</summary>
    Password,

    /// <summary>Each app's system-assigned managed identity, as a contained database user.</summary>
    ManagedIdentity,
}

/// <summary>The Entra administrator passed to the server's administrators block.</summary>
/// <param name="ObjectId">The object id (SID) of the user, group or service principal.</param>
/// <param name="Login">The display login; the object id when nothing better is known.</param>
/// <param name="PrincipalType">User, Group or Application; null when not known.</param>
/// <param name="TenantId">The administrator's tenant; null for the subscription's tenant.</param>
internal sealed record SqlEntraAdmin(string ObjectId, string Login, string? PrincipalType, string? TenantId);

/// <summary>
/// A provisioned SQL server as the run finds it before deploying, and the
/// recorded <c>nimbus-sql-auth</c> tag. Every read is strict: anything but a clear "no server"
/// stops the run before a deployment.
/// </summary>
internal sealed record SqlServerState(
    bool Exists,
    bool SqlAuthenticationEnabled,
    string? Location,
    SqlEntraAdmin? ExistingAdmin,
    bool TaggedManagedIdentity)
{
    public const string AuthTag = "nimbus-sql-auth";
    public const string ManagedIdentityTagValue = "managed-identity";

    /// <summary>The server exists and still accepts SQL logins.</summary>
    public bool AcceptsSqlLogins => Exists && SqlAuthenticationEnabled;

    /// <summary>
    /// State B of the plan: an existing password server the move has not finished on. Its apps
    /// keep the password string until their users are verified.
    /// </summary>
    public bool NeedsPasswordPass => AcceptsSqlLogins && !TaggedManagedIdentity;

    public static async Task<SqlServerState> ReadAsync(
        IAzureCliRunner az,
        string resourceGroupName,
        string serverName,
        IReadOnlyDictionary<string, string> resourceGroupTags,
        CancellationToken cancellationToken)
    {
        var tagged = resourceGroupTags.TryGetValue(AuthTag, out var tag)
            && string.Equals(tag, ManagedIdentityTagValue, StringComparison.OrdinalIgnoreCase);

        using var servers = await ReadJsonAsync(
            az,
            new[]
            {
                "sql", "server", "list",
                "--resource-group", resourceGroupName,
                "--query", $"[?name=='{serverName}'].{{name:name, location:location, entraOnly:administrators.azureAdOnlyAuthentication, principalType:administrators.principalType}}",
                "--output", "json",
            },
            $"Could not read the SQL server '{serverName}'",
            cancellationToken).ConfigureAwait(false);
        if (servers.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new CommandException($"Could not read the SQL server '{serverName}': 'az sql server list' returned an unexpected answer. Nothing was deployed.");
        }

        if (servers.RootElement.GetArrayLength() == 0)
        {
            return new SqlServerState(false, false, null, null, tagged);
        }

        var server = servers.RootElement[0];
        var location = server.TryGetProperty("location", out var locationElement) && locationElement.ValueKind == JsonValueKind.String
            ? locationElement.GetString()
            : null;

        // The server's administrators block says whether it refuses SQL logins. A server that
        // never had an Entra administrator has no block, which the query answers with null, and
        // accepts SQL logins: that is every server deployed with the admin login and password,
        // until its first run that adds the administrator. 'az sql server ad-only-auth get' cannot
        // be asked instead, because it fails on such a server with ResourceNotFound. Null is safe
        // to read as "accepts SQL logins": Azure reports true on every server that refuses them.
        var entraOnly = server.ValueKind == JsonValueKind.Object && server.TryGetProperty("entraOnly", out var entraOnlyValue)
            ? entraOnlyValue.ValueKind
            : JsonValueKind.Null;
        if (server.ValueKind != JsonValueKind.Object
            || entraOnly is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
        {
            throw new CommandException(
                $"Could not read whether the SQL server '{serverName}' accepts SQL logins: 'az sql server list' returned an unexpected answer. Nothing was deployed.");
        }

        using var admins = await ReadJsonAsync(
            az,
            new[] { "sql", "server", "ad-admin", "list", "--resource-group", resourceGroupName, "--server", serverName, "--output", "json" },
            $"Could not read the Entra administrator of the SQL server '{serverName}'",
            cancellationToken).ConfigureAwait(false);
        SqlEntraAdmin? existingAdmin = null;
        if (admins.RootElement.ValueKind == JsonValueKind.Array && admins.RootElement.GetArrayLength() > 0)
        {
            var admin = admins.RootElement[0];
            var sid = StringOf(admin, "sid");
            if (!string.IsNullOrWhiteSpace(sid))
            {
                // 'ad-admin list' does not answer the principal type; the server's administrators
                // block does. A deployment that names none makes Azure store "Group", so the type
                // the server has is passed back. One the template does not accept is left out.
                var principalType = StringOf(server, "principalType");
                existingAdmin = new SqlEntraAdmin(
                    sid,
                    StringOf(admin, "login") ?? sid,
                    principalType is "User" or "Group" or "Application" ? principalType : null,
                    StringOf(admin, "tenantId"));
            }
        }

        return new SqlServerState(true, entraOnly != JsonValueKind.True, location, existingAdmin, tagged);
    }

    private static async Task<JsonDocument> ReadJsonAsync(IAzureCliRunner az, IReadOnlyList<string> arguments, string failure, CancellationToken cancellationToken)
    {
        var result = await az.TryRunAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new CommandException($"{failure}, so nothing was deployed.{Environment.NewLine}{result.StandardError}".TrimEnd());
        }

        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(result.StandardOutput) ? "null" : result.StandardOutput);
        }
        catch (JsonException)
        {
            throw new CommandException($"{failure}: the answer was not JSON, so nothing was deployed.");
        }
    }

    private static string? StringOf(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>
/// Picks the server's Entra administrator: the <c>--sql-entra-admin</c> value,
/// else the administrator already on the server, else the identity running nb. The caller's
/// object id is the <c>oid</c> claim of its access token, decoded locally; <c>az account show</c>
/// would give a service principal's application id, which is the wrong id. The token is never
/// written anywhere.
/// </summary>
internal static class SqlEntraAdministrator
{
    public const string DatabaseResource = "https://database.windows.net/";

    public const string EntraAdminOptionTemplate = "--sql-entra-admin <OBJECT-ID>";

    public const string EntraAdminOptionDescription =
        "With --sql-mode provision: object id of the SQL server's Entra administrator (a group is recommended). Defaults to the administrator already on the server, " +
        "otherwise the identity running nb. The identity running nb must be the administrator or a member of the administrator group: it creates the apps' database users.";

    public const string EntraOnlyOptionTemplate = "--sql-entra-only";

    public const string EntraOnlyOptionDescription =
        "With --sql-mode provision: turn SQL authentication off on an existing server once its apps sign in with managed identity (a new server is created without it). " +
        "Refused until a run without the flag has finished the move.";

    public const string AdminLoginOptionDescription =
        "SQL admin login of an existing provisioned server that still accepts SQL logins (with NIMBUS_SQL_ADMIN_PASSWORD). A new server, or one with SQL authentication off, needs neither.";

    public static Guid ParseOption(string value) =>
        Guid.TryParse(value.Trim(), out var objectId)
            ? objectId
            : throw new CommandException($"Invalid --sql-entra-admin '{value}'. Expected the object id (a GUID) of an Entra user, group or service principal.");

    public static async Task<SqlEntraAdmin> ResolveAsync(IAzureCliRunner az, string? option, SqlServerState state, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(option))
        {
            var objectId = ParseOption(option).ToString();
            return state.ExistingAdmin is { } same && string.Equals(same.ObjectId, objectId, StringComparison.OrdinalIgnoreCase)
                ? same
                : new SqlEntraAdmin(objectId, objectId, null, null);
        }

        if (state.ExistingAdmin is { } existing)
        {
            return existing;
        }

        var token = await GetAccessTokenAsync(az, cancellationToken).ConfigureAwait(false);
        return FromAccessToken(token);
    }

    /// <summary>An access token for Azure SQL. Captured without echo; never print or log it.</summary>
    public static Task<string> GetAccessTokenAsync(IAzureCliRunner az, CancellationToken cancellationToken) =>
        az.CaptureValueAsync(
            new[] { "account", "get-access-token", "--resource", DatabaseResource, "--query", "accessToken", "--output", "tsv" },
            cancellationToken,
            "Could not get an access token for Azure SQL from the Azure CLI. Run 'az login' first.");

    /// <summary>The administrator from the claims of the caller's token (signature not checked: it is our own token).</summary>
    public static SqlEntraAdmin FromAccessToken(string token)
    {
        var parts = token.Split('.');
        JsonDocument? claims = null;
        try
        {
            if (parts.Length >= 2)
            {
                claims = JsonDocument.Parse(DecodeBase64Url(parts[1]));
            }
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            claims = null;
        }

        using (claims)
        {
            var root = claims?.RootElement;
            var objectId = root is { } r ? Claim(r, "oid") : null;
            if (root is null || objectId is null || !Guid.TryParse(objectId, out _))
            {
                // The message must not quote the token.
                throw new CommandException(
                    "Could not read the object id (oid) of the identity running nb from its access token. Pass the Entra administrator's object id with --sql-entra-admin.");
            }

            var identityType = Claim(root.Value, "idtyp");
            var userName = Claim(root.Value, "upn") ?? Claim(root.Value, "unique_name") ?? Claim(root.Value, "preferred_username");
            var isApplication = string.Equals(identityType, "app", StringComparison.OrdinalIgnoreCase)
                || (identityType is null && userName is null);
            return new SqlEntraAdmin(
                objectId,
                isApplication ? objectId : userName ?? objectId,
                isApplication ? "Application" : "User",
                Claim(root.Value, "tid"));
        }
    }

    private static string? Claim(JsonElement claims, string name) =>
        claims.ValueKind == JsonValueKind.Object && claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string DecodeBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
    }
}
