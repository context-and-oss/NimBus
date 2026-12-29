#pragma warning disable CA1707, CA2007

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// A provisioned SQL deployment as the Azure CLI sees it: the server, its Entra
/// administrator and SQL-authentication state, firewall and virtual network rules, the
/// resource group's tags, the apps' VNet integration and the customer subnets. Deployments,
/// tag updates and firewall changes the deployer issues change this state, so a test can
/// interrupt a run at any command and rerun against what the first run left behind.
/// </summary>
internal sealed class SqlDeploymentFake
{
    public const string ResourceGroup = "rg-nimbus-dev";
    public const string ServerName = "sql-nimbus-dev";
    public const string DatabaseName = "MessageDatabase";
    public const string ResolverApp = "func-nimbus-dev-resolver";
    public const string WebApp = "webapp-nimbus-dev-management";
    public const string Vnet = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-net/providers/Microsoft.Network/virtualNetworks/vnet-nimbus";
    public const string ResolverSubnet = Vnet + "/subnets/snet-resolver";
    public const string WebAppSubnet = Vnet + "/subnets/snet-management";
    public const string EndpointVnet = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-net/providers/Microsoft.Network/virtualNetworks/vnet-endpoints";
    public const string PeSubnet = EndpointVnet + "/subnets/snet-private-endpoints";
    public const string SqlAuthTag = "nimbus-sql-auth";

    public static readonly Guid ResolverClientId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    public static readonly Guid WebAppClientId = Guid.Parse("66666666-7777-8888-9999-000000000000");
    public static readonly Guid CallerObjectId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    public static readonly Guid TenantId = Guid.Parse("12345678-1234-1234-1234-123456789012");

    /// <summary>
    /// What 'az sql server ad-only-auth get' answers, with a non-zero exit code, for a server that
    /// has no Entra administrator: the setting does not exist until an administrator does.
    /// </summary>
    public const string EntraOnlyNotFoundError =
        "ERROR: (ResourceNotFound) The requested resource of type 'Microsoft.Sql/servers/azureADOnlyAuthentication' with name 'Default' was not found.";

    public const string ParentServerNotFoundError =
        "ERROR: (ParentResourceNotFound) Can not perform requested operation on nested resource. Parent resource 'sql-nimbus-dev' not found.";

    public SqlDeploymentFake()
    {
        Cli = new RecordingAzureCliRunner
        {
            Responder = Respond,
            FailWhen = arguments => FailWhen?.Invoke(arguments) == true
                || ReadsEntraOnlyWithoutAdministrator(arguments)
                || ReadsDatabasesWithoutServer(arguments),
            ErrorFor = arguments => ReadsEntraOnlyWithoutAdministrator(arguments) ? EntraOnlyNotFoundError
                : ReadsDatabasesWithoutServer(arguments) ? ParentServerNotFoundError
                : null,
            OnCommand = Apply,
        };
        AccessToken = UserToken(CallerObjectId, "operator@contoso.example");
        Subnets[ResolverSubnet] = new FakeSubnet("snet-resolver", "Microsoft.App/environments", new[] { "Microsoft.Sql" }, "westeurope");
        Subnets[WebAppSubnet] = new FakeSubnet("snet-management", "Microsoft.Web/serverFarms", new[] { "Microsoft.Sql" }, "westeurope");
        Subnets[PeSubnet] = new FakeSubnet("snet-private-endpoints", null, Array.Empty<string>(), "westeurope");
        Database = new FakeSqlDatabase(this);
    }

    public RecordingAzureCliRunner Cli { get; }

    public FakeSqlDatabase Database { get; }

    public bool ServerExists { get; set; }

    /// <summary>True when the MessageDatabase already exists on the SQL server.</summary>
    public bool DatabaseExists { get; set; }

    /// <summary>The database's currentServiceObjectiveName as Azure reports it (null simulates a missing value).</summary>
    public string? DatabaseServiceObjective { get; set; } = "S0";

    /// <summary>True when the server accepts Entra authentication only.</summary>
    public bool EntraOnly { get; set; }

    public string ServerLocation { get; set; } = "westeurope";

    public List<(string Sid, string Login)> Administrators { get; } = new();

    /// <summary>
    /// The principal type Azure holds for the Entra administrator. A deployment that names none
    /// makes Azure store "Group", whatever the principal is.
    /// </summary>
    public string AdministratorPrincipalType { get; set; } = "User";

    /// <summary>
    /// True when the Resolver runs on Flex Consumption. az then answers 'functionapp show' with
    /// the site as ARM returns it, its fields under 'properties'. Otherwise the fields are at the
    /// top level, as they always are for 'webapp show'.
    /// </summary>
    public bool ResolverOnFlexConsumption { get; set; } = true;

    public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Firewall rules by name, with their single start address.</summary>
    public Dictionary<string, string> FirewallRules { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Name, string SubnetId, string State)> VnetRules { get; } = new();

    public string NewVnetRuleState { get; set; } = "Ready";

    public Dictionary<string, string> SiteSubnets { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, FakeSubnet> Subnets { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A Service Bus namespace exists, so the deployment counts as existing.</summary>
    public string? ExistingServiceBus { get; set; }

    public string AccessToken { get; set; }

    /// <summary>The WebApp's Environment app setting. Null: the site does not exist yet.</summary>
    public string? WebAppEnvironment { get; set; }

    public Func<IReadOnlyList<string>, bool>? FailWhen { get; set; }

    /// <summary>Throws at the first command it matches, before the command takes effect.</summary>
    public Func<IReadOnlyList<string>, bool>? InterruptWhen { get; set; }

    public List<IReadOnlyList<string>> Commands => Cli.Commands;

    public List<RecordedDeployment> Deployments => Cli.Deployments;

    public IEnumerable<RecordedDeployment> CoreDeployments => Deployments.Where(d => d.Arguments.Any(a => a.EndsWith("deploy.core.bicep", StringComparison.Ordinal)));

    public IEnumerable<RecordedDeployment> WebAppDeployments => Deployments.Where(d => d.Arguments.Any(a => a.EndsWith("deploy.webapp.bicep", StringComparison.Ordinal)));

    /// <summary>An existing public password deployment, as the released nb leaves it.</summary>
    public SqlDeploymentFake WithPasswordServer()
    {
        ServerExists = true;
        EntraOnly = false;
        FirewallRules["AllowAllWindowsAzureIps"] = "0.0.0.0";
        ExistingServiceBus = """{"tier":"Standard","capacity":1,"publicNetworkAccess":"Enabled"}""";
        return this;
    }

    /// <summary>
    /// A server that accepts Entra authentication only, with the operator as its administrator:
    /// Azure does not turn SQL authentication off on a server without one.
    /// </summary>
    public SqlDeploymentFake WithEntraOnlyServer()
    {
        ServerExists = true;
        EntraOnly = true;
        Administrators.Add((CallerObjectId.ToString(), "operator@contoso.example"));
        return this;
    }

    public SqlDeploymentFake WithExistingDatabase(string? serviceObjective = "S3")
    {
        DatabaseExists = true;
        DatabaseServiceObjective = serviceObjective;
        return this;
    }

    public SqlDeploymentFake WithPublicSubnetsRecorded()
    {
        Tags["nimbus-network-mode"] = "public";
        Tags["nimbus-network-resolver-subnet"] = ResolverSubnet;
        Tags["nimbus-network-webapp-subnet"] = WebAppSubnet;
        return this;
    }

    public static string UserToken(Guid objectId, string upn) =>
        Jwt(new Dictionary<string, object> { ["oid"] = objectId.ToString(), ["tid"] = TenantId.ToString(), ["idtyp"] = "user", ["upn"] = upn });

    public static string ServicePrincipalToken(Guid objectId, Guid appId) =>
        Jwt(new Dictionary<string, object> { ["oid"] = objectId.ToString(), ["tid"] = TenantId.ToString(), ["idtyp"] = "app", ["appid"] = appId.ToString() });

    public static InfrastructureOptions Options(NetworkOptions? network = null) =>
        new(
            "nimbus",
            "dev",
            ResourceGroup,
            ResourceNamePostFix: null,
            Location: "westeurope",
            WebAppVersion: "test",
            StorageProvider: StorageProviderChoice.SqlServer,
            SqlMode: SqlProvisioningMode.Provision,
            ResolverPlan: ResolverPlanChoice.FlexConsumption,
            Network: network ?? PublicSubnets);

    public static InfrastructureOptions PasswordOptions(NetworkOptions? network = null) =>
        Options(network) with { SqlAdminLogin = "nimbusadmin", SqlAdminPassword = "sql-password-marker" };

    public static NetworkOptions PublicSubnets { get; } = new(ResolverSubnetId: ResolverSubnet, WebAppSubnetId: WebAppSubnet);

    private static readonly Lazy<string> TestTemplateRoot = new(CreateTestTemplateRoot, LazyThreadSafetyMode.ExecutionAndPublication);

    public InfrastructureDeployer Deployer(TimeProvider? time = null) =>
        new(
            new CommandContext(TestTemplateRoot.Value),
            Cli,
            new PrivateEndpointDnsCheck(
                Cli,
                (host, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse(host.Contains("database", StringComparison.Ordinal) ? "10.20.0.7" : "10.20.0.6") }),
                (_, _) => Task.CompletedTask),
            Database,
            time ?? TimeProvider.System);

    private static string CreateTestTemplateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "nimbus-sql-fake-templates", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var corePath = Path.Combine(root, "deploy", "bicep", "deploy.core.bicep");
        Directory.CreateDirectory(Path.GetDirectoryName(corePath)!);
        var assembly = typeof(InfrastructureDeployer).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .Single(name => name.Replace('\\', '/').Equals("deploy/bicep/deploy.core.bicep", StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var file = File.Create(corePath);
        stream.CopyTo(file);
        return root;
    }

    public static string? ValueOf(IReadOnlyList<string> arguments, string option)
    {
        var index = arguments.ToList().IndexOf(option);
        return index >= 0 && index + 1 < arguments.Count ? arguments[index + 1] : null;
    }

    public static string? Parameter(RecordedDeployment deployment, string name) =>
        deployment.Arguments.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];

    private bool ReadsEntraOnlyWithoutAdministrator(IReadOnlyList<string> arguments) =>
        Has(arguments, "ad-only-auth", "get") && Administrators.Count == 0;

    private bool ReadsDatabasesWithoutServer(IReadOnlyList<string> arguments) =>
        arguments is ["sql", "db", "list", ..] && !ServerExists;

    private static bool Has(IReadOnlyList<string> arguments, params string[] words) =>
        words.All(word => arguments.Contains(word, StringComparer.Ordinal));

    private static string Jwt(Dictionary<string, object> claims)
    {
        static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Encode("""{"alg":"RS256","typ":"JWT"}""")}.{Encode(JsonSerializer.Serialize(claims))}.signature-not-checked";
    }

    private void Apply(IReadOnlyList<string> arguments)
    {
        if (InterruptWhen?.Invoke(arguments) == true)
        {
            throw new CommandException("Simulated interruption at: az " + string.Join(' ', arguments.Take(4)));
        }

        if (Has(arguments, "deployment", "group", "create"))
        {
            var isCore = arguments.Any(a => a.EndsWith("deploy.core.bicep", StringComparison.Ordinal));
            string? Param(string name) => arguments.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
            if (isCore)
            {
                if (!ServerExists)
                {
                    ServerExists = true;
                    EntraOnly = Param("sqlEntraOnly") == "true";
                }

                if (!string.Equals(Param("deploySqlDatabase"), "false", StringComparison.OrdinalIgnoreCase))
                {
                    DatabaseExists = true;
                    DatabaseServiceObjective = Param("sqlDatabaseSku") ?? "S0";
                }

                if (Param("sqlEntraAdminObjectId") is { Length: > 0 } admin)
                {
                    Administrators.Clear();
                    Administrators.Add((admin, Param("sqlEntraAdminLogin") ?? admin));
                    AdministratorPrincipalType = Param("sqlEntraAdminPrincipalType") is { Length: > 0 } principalType ? principalType : "Group";
                }

                var isPrivate = Param("networkMode") == "private";
                if (Param("resolverSubnetId") is { Length: > 0 } resolverSubnet)
                {
                    if (!isPrivate)
                    {
                        AddVnetRule("nimbus-resolver", resolverSubnet);
                        if (Param("managementSubnetId") is { Length: > 0 } managementSubnet)
                        {
                            AddVnetRule("nimbus-management", managementSubnet);
                        }
                    }

                    SiteSubnets[ResolverApp] = resolverSubnet;
                }
            }
            else if (Param("managementSubnetId") is { Length: > 0 } webAppSubnet)
            {
                SiteSubnets[WebApp] = webAppSubnet;
            }

            return;
        }

        if (Has(arguments, "tag", "update"))
        {
            var operation = ValueOf(arguments, "--operation");
            var tagIndex = arguments.ToList().IndexOf("--tags");
            foreach (var tag in arguments.Skip(tagIndex + 1))
            {
                var separator = tag.IndexOf('=', StringComparison.Ordinal);
                var key = tag[..separator];
                if (operation == "Merge")
                {
                    Tags[key] = tag[(separator + 1)..];
                }
                else
                {
                    Tags.Remove(key);
                }
            }

            return;
        }

        if (Has(arguments, "firewall-rule", "create"))
        {
            FirewallRules[ValueOf(arguments, "--name")!] = ValueOf(arguments, "--start-ip-address")!;
            return;
        }

        if (Has(arguments, "firewall-rule", "delete"))
        {
            FirewallRules.Remove(ValueOf(arguments, "--name")!);
            return;
        }

        if (Has(arguments, "ad-only-auth", "enable"))
        {
            EntraOnly = true;
            return;
        }

        if (arguments is ["sql", "db", "update", ..] && ValueOf(arguments, "--service-objective") is { Length: > 0 } objective)
        {
            DatabaseServiceObjective = objective;
        }
    }

    private void AddVnetRule(string name, string subnetId)
    {
        if (!VnetRules.Any(rule => string.Equals(rule.SubnetId, subnetId, StringComparison.OrdinalIgnoreCase)))
        {
            VnetRules.Add((name, subnetId, NewVnetRuleState));
        }
    }

    private string? Respond(IReadOnlyList<string> arguments)
    {
        if (Has(arguments, "group", "show"))
        {
            return JsonSerializer.Serialize(new
            {
                id = RecordingAzureCliRunner.ResourceGroupIdPrefix + ResourceGroup,
                location = "westeurope",
                tags = Tags,
            });
        }

        if (arguments.Count > 2 && arguments[0] == "sql" && arguments[1] == "server" && arguments[2] == "list")
        {
            // The answer to the state query. The administrators block exists only on a server that
            // has an Entra administrator, and az reports its Entra-only value as true or not at all:
            // a server with an administrator that still accepts SQL logins answers null, not false.
            // The principal type is answered only to a query that asks for it.
            var hasAdministrator = Administrators.Count > 0;
            var asksForPrincipalType = ValueOf(arguments, "--query")?.Contains("principalType:administrators.principalType", StringComparison.Ordinal) == true;
            return ServerExists
                ? JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        name = ServerName,
                        location = ServerLocation,
                        entraOnly = hasAdministrator && EntraOnly ? true : (bool?)null,
                        principalType = hasAdministrator && asksForPrincipalType ? AdministratorPrincipalType : null,
                    },
                })
                : "[]";
        }

        if (arguments is ["sql", "db", "list", ..])
        {
            return FormatDatabaseList(ValueOf(arguments, "--query"));
        }

        if (WebAppEnvironment is not null && arguments is ["webapp", "list", ..])
        {
            return arguments.Contains("map(&name, @)")
                ? JsonSerializer.Serialize(new[] { WebApp })
                : JsonSerializer.Serialize(new[] { new { name = WebApp } });
        }

        if (WebAppEnvironment is not null && arguments is ["webapp", "config", "appsettings", "list", ..])
        {
            return (arguments.Contains("map(&name, @)") || arguments.Contains("[].name"))
                ? """["Environment"]"""
                : JsonSerializer.Serialize(new[] { new { name = "Environment", value = WebAppEnvironment } });
        }

        if (Has(arguments, "ad-only-auth", "get"))
        {
            return JsonSerializer.Serialize(new { azureAdOnlyAuthentication = EntraOnly });
        }

        if (Has(arguments, "ad-admin", "list"))
        {
            return JsonSerializer.Serialize(Administrators.Select(admin => new { sid = admin.Sid, login = admin.Login, tenantId = TenantId.ToString() }));
        }

        if (Has(arguments, "firewall-rule", "show"))
        {
            var name = ValueOf(arguments, "--name")!;
            return FirewallRules.ContainsKey(name) ? JsonSerializer.Serialize(new { name }) : "[]";
        }

        if (Has(arguments, "firewall-rule", "list"))
        {
            return JsonSerializer.Serialize(FirewallRules.Keys.Where(name => name.StartsWith("nimbus-nb-", StringComparison.Ordinal)));
        }

        if (Has(arguments, "vnet-rule", "list"))
        {
            return JsonSerializer.Serialize(VnetRules.Select(rule => new { subnet = rule.SubnetId, state = rule.State }));
        }

        if ((Has(arguments, "functionapp", "show") || Has(arguments, "webapp", "show"))
            && ValueOf(arguments, "--query") is { } siteQuery && siteQuery.Contains("virtualNetworkSubnetId", StringComparison.Ordinal))
        {
            // The subnet is at one path only, depending on the shape az answers with; a query for
            // the other path gets nothing. A query may name alternatives with '||'.
            var path = Has(arguments, "functionapp", "show") && ResolverOnFlexConsumption
                ? "properties.virtualNetworkSubnetId"
                : "virtualNetworkSubnetId";
            return siteQuery.Split("||", StringSplitOptions.TrimEntries).Contains(path, StringComparer.Ordinal)
                && SiteSubnets.TryGetValue(ValueOf(arguments, "--name")!, out var subnet)
                    ? subnet
                    : string.Empty;
        }

        if (Has(arguments, "resource", "show") && ValueOf(arguments, "--ids") is { } identityId
            && identityId.EndsWith("/providers/Microsoft.ManagedIdentity/identities/default", StringComparison.Ordinal))
        {
            return identityId.Contains($"/sites/{ResolverApp}/", StringComparison.Ordinal) ? ResolverClientId.ToString()
                : identityId.Contains($"/sites/{WebApp}/", StringComparison.Ordinal) ? WebAppClientId.ToString()
                : null;
        }

        if (Has(arguments, "account", "get-access-token"))
        {
            return AccessToken;
        }

        if (Has(arguments, "subnet", "show"))
        {
            var id = ValueOf(arguments, "--ids")!;
            return Subnets.TryGetValue(id, out var subnet)
                ? JsonSerializer.Serialize(new
                {
                    name = subnet.Name,
                    delegations = subnet.Delegation is null ? Array.Empty<string>() : new[] { subnet.Delegation },
                    serviceEndpoints = subnet.ServiceEndpoints,
                })
                : null;
        }

        if (Has(arguments, "vnet", "show"))
        {
            var vnetId = ValueOf(arguments, "--ids")!;
            return Subnets.FirstOrDefault(s => s.Key.StartsWith(vnetId + "/", StringComparison.OrdinalIgnoreCase)).Value?.Location ?? "westeurope";
        }

        if (Has(arguments, "servicebus", "namespace", "show"))
        {
            return ExistingServiceBus ?? string.Empty;
        }

        if (Has(arguments, "provider", "show"))
        {
            return "Registered";
        }

        if (Has(arguments, "private-endpoint", "show"))
        {
            return $"/subscriptions/x/resourceGroups/{ResourceGroup}/providers/Microsoft.Network/networkInterfaces/{ValueOf(arguments, "--name")}.nic";
        }

        if (Has(arguments, "nic", "show"))
        {
            var nic = ValueOf(arguments, "--ids") ?? string.Empty;
            return nic.Contains("pe-sql-", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new[] { new { ip = "10.20.0.7", fqdns = new[] { $"{ServerName}.database.windows.net" } } })
                : JsonSerializer.Serialize(new[] { new { ip = "10.20.0.6", fqdns = new[] { "webapp-nimbus-dev-management.azurewebsites.net" } } });
        }

        return null;
    }

    private string FormatDatabaseList(string? query)
    {
        var filtersToMessageDatabase = query is not null
            && Regex.IsMatch(query, @"name\s*==\s*'MessageDatabase'", RegexOptions.CultureInvariant);
        var hasProjection = query is not null && query.Contains('{', StringComparison.Ordinal);
        var objectiveAlias = query is null
            ? null
            : Regex.Match(query, @"(?<alias>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*currentServiceObjectiveName\b", RegexOptions.CultureInvariant) is { Success: true } match
                ? match.Groups["alias"].Value
                : null;

        Dictionary<string, object?> Entry(string name, string? serviceObjective)
        {
            var entry = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = name };
            if (!hasProjection)
            {
                entry["currentServiceObjectiveName"] = serviceObjective;
            }
            else if (objectiveAlias is not null)
            {
                entry[objectiveAlias] = serviceObjective;
            }

            return entry;
        }

        var databases = new List<Dictionary<string, object?>>();
        if (!filtersToMessageDatabase)
        {
            databases.Add(Entry("master", "System0"));
        }

        if (DatabaseExists)
        {
            databases.Add(Entry(DatabaseName, DatabaseServiceObjective));
        }

        return JsonSerializer.Serialize(databases);
    }
}

internal sealed record FakeSubnet(string Name, string? Delegation, IReadOnlyList<string> ServiceEndpoints, string Location);

/// <summary>
/// The MessageDatabase as the user step sees it. It accepts a connection only with the
/// fake's access token, refuses an address no firewall rule admits when
/// <see cref="RefusedClientAddress"/> is set, and applies CREATE USER and ALTER ROLE.
/// </summary>
internal sealed partial class FakeSqlDatabase : ISqlDatabaseConnector
{
    private readonly SqlDeploymentFake? _azure;

    public FakeSqlDatabase(SqlDeploymentFake? azure = null)
    {
        _azure = azure;
    }

    public Dictionary<string, byte[]> Users { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, HashSet<string>> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Statements { get; } = new();

    public List<string> TokensUsed { get; } = new();

    public int Connections { get; private set; }

    /// <summary>How many az commands had run when the user step first connected; -1 before.</summary>
    public int CommandCountAtFirstConnect { get; private set; } = -1;

    /// <summary>Makes CREATE USER a no-op, so a user is missing after the step.</summary>
    public bool IgnoreCreateUser { get; set; }

    /// <summary>When set, a connection is refused unless a firewall rule admits this address.</summary>
    public string? RefusedClientAddress { get; set; }

    public bool RefuseAuthentication { get; set; }

    public bool Unreachable { get; set; }

    /// <summary>Throws while executing a statement that matches, to simulate a failed step.</summary>
    public Func<string, bool>? FailStatement { get; set; }

    /// <summary>The fake firewall rules present at each connection attempt.</summary>
    public List<IReadOnlyList<string>> FirewallRulesAtConnect { get; } = new();

    public Task<ISqlDatabaseSession> OpenAsync(SqlConnectionTarget target, string accessToken, CancellationToken cancellationToken)
    {
        Connections++;
        if (CommandCountAtFirstConnect < 0)
        {
            CommandCountAtFirstConnect = _azure?.Commands.Count ?? 0;
        }

        TokensUsed.Add(accessToken);
        FirewallRulesAtConnect.Add(_azure?.FirewallRules.Keys.ToList() ?? new List<string>());

        if (Unreachable)
        {
            throw new SqlConnectionRefusedException(SqlRefusal.Unreachable, null, "A network-related error occurred while establishing a connection to SQL Server.");
        }

        if (RefusedClientAddress is { } address && _azure?.FirewallRules.ContainsValue(address) != true)
        {
            throw new SqlConnectionRefusedException(
                SqlRefusal.ClientAddress,
                address,
                $"Cannot open server '{SqlDeploymentFake.ServerName}' requested by the login. Client with IP address '{address}' is not allowed to access the server.");
        }

        if (RefuseAuthentication)
        {
            throw new SqlConnectionRefusedException(SqlRefusal.Authentication, null, "Login failed for user '<token-identified principal>'.");
        }

        return Task.FromResult<ISqlDatabaseSession>(new Session(this));
    }

    [GeneratedRegex(@"^CREATE USER \[(?<name>[^\]]+)\] WITH SID = 0x(?<sid>[0-9A-F]{32}), TYPE = E;$")]
    private static partial Regex CreateUser();

    [GeneratedRegex(@"^ALTER ROLE (?<role>\w+) ADD MEMBER \[(?<name>[^\]]+)\];$")]
    private static partial Regex AlterRole();

    private sealed class Session : ISqlDatabaseSession
    {
        private readonly FakeSqlDatabase _database;

        public Session(FakeSqlDatabase database)
        {
            _database = database;
        }

        public Task<byte[]?> FindUserSidAsync(string userName, CancellationToken cancellationToken) =>
            Task.FromResult(_database.Users.TryGetValue(userName, out var sid) ? sid : null);

        public Task ExecuteAsync(string statement, CancellationToken cancellationToken)
        {
            _database.Statements.Add(statement);
            if (_database.FailStatement?.Invoke(statement) == true)
            {
                throw new InvalidOperationException("Simulated SQL failure.");
            }

            if (CreateUser().Match(statement) is { Success: true } create)
            {
                if (_database.IgnoreCreateUser)
                {
                    return Task.CompletedTask;
                }

                _database.Users.Add(create.Groups["name"].Value, Convert.FromHexString(create.Groups["sid"].Value));
            }
            else if (AlterRole().Match(statement) is { Success: true } alter)
            {
                var name = alter.Groups["name"].Value;
                if (!_database.Users.ContainsKey(name))
                {
                    throw new InvalidOperationException($"Cannot add '{name}' to a role: no such user.");
                }

                if (!_database.Roles.TryGetValue(name, out var roles))
                {
                    _database.Roles[name] = roles = new HashSet<string>(StringComparer.Ordinal);
                }

                roles.Add(alter.Groups["role"].Value);
            }
            else
            {
                throw new InvalidOperationException($"Unexpected statement: {statement}");
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
