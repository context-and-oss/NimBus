using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace NimBus.CommandLine;

/// <summary>The database the user step connects to.</summary>
internal sealed record SqlConnectionTarget(string ServerFqdn, string DatabaseName);

/// <summary>Why the server refused the user step's connection.</summary>
internal enum SqlRefusal
{
    /// <summary>The server's firewall does not admit the client's address (SQL error 40615).</summary>
    ClientAddress,

    /// <summary>The server refused the caller's identity (SQL error 18456 and its relatives).</summary>
    Authentication,

    /// <summary>The server could not be reached at all.</summary>
    Unreachable,
}

/// <summary>A connection the server refused, classified for the user step.</summary>
internal sealed class SqlConnectionRefusedException : Exception
{
    public SqlConnectionRefusedException(SqlRefusal kind, string? clientAddress, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ClientAddress = clientAddress;
    }

    public SqlRefusal Kind { get; }

    /// <summary>The client address the server named, for <see cref="SqlRefusal.ClientAddress"/>.</summary>
    public string? ClientAddress { get; }
}

/// <summary>The seam between the user step and a real database, so no test needs one.</summary>
internal interface ISqlDatabaseConnector
{
    /// <summary>Opens a connection with an Entra access token, or throws <see cref="SqlConnectionRefusedException"/>.</summary>
    Task<ISqlDatabaseSession> OpenAsync(SqlConnectionTarget target, string accessToken, CancellationToken cancellationToken);
}

/// <summary>The statements the user step needs on an open connection.</summary>
internal interface ISqlDatabaseSession : IAsyncDisposable
{
    /// <summary>The SID of the database principal with this name, or null when there is none.</summary>
    Task<byte[]?> FindUserSidAsync(string userName, CancellationToken cancellationToken);

    Task ExecuteAsync(string statement, CancellationToken cancellationToken);
}

/// <summary>An app whose managed identity becomes a contained database user.</summary>
internal sealed record SqlAppIdentity(string AppName, string SiteId);

/// <summary>
/// The user step of Spec 048 §5.3. After both apps exist, nb connects to the database as the
/// signed-in identity and creates a contained user per app from its managed identity's client
/// id (<c>CREATE USER … WITH SID = …, TYPE = E</c>), so no Microsoft Graph lookup and no Graph
/// permission is needed. Each user gets <c>db_datareader</c>, <c>db_datawriter</c> and
/// <c>db_ddladmin</c> (the apps run their schema migrations) and nothing else, and is then
/// verified in <c>sys.database_principals</c>. Every statement is idempotent.
/// </summary>
internal sealed class SqlUserStep
{
    public const string TemporaryRulePrefix = "nimbus-nb-";
    private const string RuleTimestampFormat = "yyyyMMddHHmmss";

    private static readonly string[] Roles = { "db_datareader", "db_datawriter", "db_ddladmin" };

    private readonly IAzureCliRunner _az;
    private readonly ISqlDatabaseConnector _connector;
    private readonly TimeProvider _time;

    public SqlUserStep(IAzureCliRunner az, ISqlDatabaseConnector connector, TimeProvider time)
    {
        _az = az;
        _connector = connector;
        _time = time;
    }

    /// <summary>The client id as the binary SID SQL Server stores: <c>Guid.ToByteArray()</c> order.</summary>
    public static string SidLiteral(Guid clientId) => "0x" + Convert.ToHexString(clientId.ToByteArray());

    /// <summary>
    /// Deletes <c>nimbus-nb-*</c> rules older than an hour, left by a run that died before its
    /// <c>finally</c>. No other rule is touched.
    /// </summary>
    public async Task DeleteStaleFirewallRulesAsync(string resourceGroupName, string serverName, CancellationToken cancellationToken)
    {
        var result = await _az.TryRunAsync(
            new[]
            {
                "sql", "server", "firewall-rule", "list",
                "--resource-group", resourceGroupName,
                "--server", serverName,
                "--query", $"[?starts_with(name, '{TemporaryRulePrefix}')].name",
                "--output", "json",
            },
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            return;
        }

        List<string> names;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            names = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : new List<string>();
        }
        catch (JsonException)
        {
            return;
        }

        var cutoff = _time.GetUtcNow().AddHours(-1);
        foreach (var name in names)
        {
            if (!name.StartsWith(TemporaryRulePrefix, StringComparison.Ordinal)
                || !DateTimeOffset.TryParseExact(name[TemporaryRulePrefix.Length..], RuleTimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)
                || created >= cutoff)
            {
                continue;
            }

            CliOutput.WriteLine($"Deleting the firewall rule '{name}' a previous nb run left on '{serverName}'.");
            await DeleteRuleAsync(resourceGroupName, serverName, name, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Creates and verifies the users. With <paramref name="allowTemporaryFirewallRule"/>
    /// (public and private-transition states) a refused client address gets a single-address
    /// rule for the duration of the step; in the private state the connection goes through the
    /// private endpoint and a refusal stops the run.
    /// </summary>
    public async Task RunAsync(
        string resourceGroupName,
        string serverName,
        SqlConnectionTarget target,
        IReadOnlyList<SqlAppIdentity> apps,
        bool allowTemporaryFirewallRule,
        CancellationToken cancellationToken)
    {
        CliOutput.WriteLine($"Creating the database users for {string.Join(" and ", apps.Select(app => $"'{app.AppName}'"))} on '{serverName}'...");

        var clientIds = new List<(SqlAppIdentity App, Guid ClientId)>();
        foreach (var app in apps)
        {
            clientIds.Add((app, await ReadClientIdAsync(app, cancellationToken).ConfigureAwait(false)));
        }

        var token = await SqlEntraAdministrator.GetAccessTokenAsync(_az, cancellationToken).ConfigureAwait(false);

        ISqlDatabaseSession session;
        try
        {
            session = await _connector.OpenAsync(target, token, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlConnectionRefusedException refused) when (refused.Kind == SqlRefusal.ClientAddress && allowTemporaryFirewallRule && refused.ClientAddress is { } address)
        {
            var ruleName = TemporaryRulePrefix + _time.GetUtcNow().UtcDateTime.ToString(RuleTimestampFormat, CultureInfo.InvariantCulture);
            CliOutput.WriteLine($"The server refused this machine's address {address}; adding the temporary firewall rule '{ruleName}' for it.");
            await _az.EnsureSuccessAsync(
                new[]
                {
                    "sql", "server", "firewall-rule", "create",
                    "--resource-group", resourceGroupName,
                    "--server", serverName,
                    "--name", ruleName,
                    "--start-ip-address", address,
                    "--end-ip-address", address,
                },
                cancellationToken,
                $"Could not add the temporary firewall rule '{ruleName}' for {address} on '{serverName}'.").ConfigureAwait(false);
            try
            {
                var throughRule = await OpenAsync(target, token, allowTemporaryFirewallRule, cancellationToken).ConfigureAwait(false);
                await using (throughRule.ConfigureAwait(false))
                {
                    await ProvisionUsersAsync(throughRule, clientIds, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                CliOutput.WriteLine($"Removing the temporary firewall rule '{ruleName}'.");
                await DeleteRuleAsync(resourceGroupName, serverName, ruleName, CancellationToken.None).ConfigureAwait(false);
            }

            return;
        }
        catch (SqlConnectionRefusedException refused)
        {
            throw Explain(refused, allowTemporaryFirewallRule);
        }

        await using (session.ConfigureAwait(false))
        {
            await ProvisionUsersAsync(session, clientIds, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ISqlDatabaseSession> OpenAsync(SqlConnectionTarget target, string token, bool publicPath, CancellationToken cancellationToken)
    {
        try
        {
            return await _connector.OpenAsync(target, token, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlConnectionRefusedException refused)
        {
            throw Explain(refused, publicPath);
        }
    }

    private static CommandException Explain(SqlConnectionRefusedException refused, bool publicPath) => refused.Kind switch
    {
        SqlRefusal.Authentication => new CommandException(
            "The SQL server refused the identity running nb. It must be the server's Entra administrator or a member of the administrator group " +
            $"(see --sql-entra-admin).{Environment.NewLine}{refused.Message}"),
        _ when !publicPath => new CommandException(
            "Could not connect to the SQL server through its private endpoint. Run nb from a machine inside the network that resolves and reaches " +
            $"the private endpoints (the in-network runner).{Environment.NewLine}{refused.Message}"),
        _ => new CommandException($"Could not connect to the SQL server to create the database users.{Environment.NewLine}{refused.Message}"),
    };

    private static async Task ProvisionUsersAsync(ISqlDatabaseSession session, IReadOnlyList<(SqlAppIdentity App, Guid ClientId)> users, CancellationToken cancellationToken)
    {
        foreach (var (app, clientId) in users)
        {
            var sid = clientId.ToByteArray();
            var name = QuoteName(app.AppName);
            var existing = await session.FindUserSidAsync(app.AppName, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                await session.ExecuteAsync($"CREATE USER {name} WITH SID = {SidLiteral(clientId)}, TYPE = E;", cancellationToken).ConfigureAwait(false);
                if (await session.FindUserSidAsync(app.AppName, cancellationToken).ConfigureAwait(false) is null)
                {
                    throw MissingUser(app);
                }
            }
            else if (!existing.AsSpan().SequenceEqual(sid))
            {
                throw MismatchedSid(app, clientId);
            }

            foreach (var role in Roles)
            {
                await session.ExecuteAsync($"ALTER ROLE {role} ADD MEMBER {name};", cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var (app, clientId) in users)
        {
            var verified = await session.FindUserSidAsync(app.AppName, cancellationToken).ConfigureAwait(false);
            if (verified is null)
            {
                throw MissingUser(app);
            }

            if (!verified.AsSpan().SequenceEqual(clientId.ToByteArray()))
            {
                throw MismatchedSid(app, clientId);
            }
        }

        CliOutput.WriteLine($"Verified the database users {string.Join(" and ", users.Select(u => $"'{u.App.AppName}'"))}.");
    }

    private static CommandException MissingUser(SqlAppIdentity app) =>
        new($"The database user '{app.AppName}' does not exist after the user step, so its app cannot sign in to the database. Rerun the same command.");

    private static CommandException MismatchedSid(SqlAppIdentity app, Guid clientId) => new(
        $"The database user '{app.AppName}' exists with a different SID than its app's managed identity (client id {clientId}). " +
        $"The identity was probably recreated. Drop the user (DROP USER [{app.AppName}]) and rerun so nb creates it for the current identity.");

    private async Task<Guid> ReadClientIdAsync(SqlAppIdentity app, CancellationToken cancellationToken)
    {
        // ARM, not Microsoft Graph: the system-assigned identity's resource carries its client id.
        var value = await _az.CaptureValueAsync(
            new[]
            {
                "resource", "show",
                "--ids", $"{app.SiteId}/providers/Microsoft.ManagedIdentity/identities/default",
                "--query", "properties.clientId",
                "--output", "tsv",
            },
            cancellationToken,
            $"Could not read the client id of the managed identity of '{app.AppName}'.").ConfigureAwait(false);

        return Guid.TryParse(value.Trim(), out var clientId)
            ? clientId
            : throw new CommandException($"Could not read the client id of the managed identity of '{app.AppName}': ARM returned '{value.Trim()}'.");
    }

    private Task DeleteRuleAsync(string resourceGroupName, string serverName, string ruleName, CancellationToken cancellationToken) =>
        _az.EnsureSuccessAsync(
            new[] { "sql", "server", "firewall-rule", "delete", "--resource-group", resourceGroupName, "--server", serverName, "--name", ruleName },
            cancellationToken,
            $"Could not delete the firewall rule '{ruleName}' from '{serverName}'. Delete it manually; the next nb run deletes it once it is an hour old.");

    private static string QuoteName(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
}

/// <summary>The real connector: Microsoft.Data.SqlClient with an Entra access token.</summary>
internal sealed partial class SqlClientDatabaseConnector : ISqlDatabaseConnector
{
    // SQL Server error numbers.
    private const int ClientAddressNotAllowed = 40615;
    private static readonly int[] AuthenticationFailures = { 18456, 18452, 33155, 40532 };

    public async Task<ISqlDatabaseSession> OpenAsync(SqlConnectionTarget target, string accessToken, CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:{target.ServerFqdn},1433",
            InitialCatalog = target.DatabaseName,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            ConnectTimeout = 30,
        };
        var connection = new SqlConnection(builder.ConnectionString) { AccessToken = accessToken };
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return new Session(connection);
        }
        catch (SqlException exception)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            var numbers = exception.Errors.Cast<SqlError>().Select(error => error.Number).Append(exception.Number).ToList();
            if (numbers.Contains(ClientAddressNotAllowed))
            {
                var match = ClientAddressPattern().Match(exception.Message);
                throw new SqlConnectionRefusedException(SqlRefusal.ClientAddress, match.Success ? match.Groups["address"].Value : null, exception.Message, exception);
            }

            if (numbers.Any(number => AuthenticationFailures.Contains(number)))
            {
                throw new SqlConnectionRefusedException(SqlRefusal.Authentication, null, exception.Message, exception);
            }

            throw new SqlConnectionRefusedException(SqlRefusal.Unreachable, null, exception.Message, exception);
        }
    }

    [GeneratedRegex(@"IP address '(?<address>[0-9a-fA-F:.]+)'", RegexOptions.CultureInvariant)]
    private static partial Regex ClientAddressPattern();

    private sealed class Session : ISqlDatabaseSession
    {
        private readonly SqlConnection _connection;

        public Session(SqlConnection connection)
        {
            _connection = connection;
        }

        public async Task<byte[]?> FindUserSidAsync(string userName, CancellationToken cancellationToken)
        {
            var command = _connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT sid FROM sys.database_principals WHERE name = @name";
                command.Parameters.Add(new SqlParameter("@name", System.Data.SqlDbType.NVarChar, 128) { Value = userName });
                var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return value as byte[];
            }
        }

        public async Task ExecuteAsync(string statement, CancellationToken cancellationToken)
        {
            var command = _connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
#pragma warning disable CA2100 // Statements are built from app names quoted with QuoteName and GUID literals only.
                command.CommandText = statement;
#pragma warning restore CA2100
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
