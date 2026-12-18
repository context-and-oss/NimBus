using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;
using Azure.Provisioning;
using Azure.Provisioning.AppContainers;
using Azure.Provisioning.ApplicationInsights;
using Azure.Provisioning.Authorization;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.OperationalInsights;
using Azure.Provisioning.Roles;
using Azure.Provisioning.Sql;
using CrmErpDemo.AppHost;
using Microsoft.Extensions.Configuration;
using NimBus.AspireHosting;

var builder = DistributedApplication.CreateBuilder(args);

// `aspire publish` / `aspire deploy` target Azure Container Apps (see the README's
// "Deploy to Azure" section). Run mode (`aspire run`) is unchanged: emulator, SQL
// container, Vite dev servers and the local-dev auth bypass.
var isPublish = builder.ExecutionContext.IsPublishMode;

// Stamp the images this deploy builds with the checked-out release tag, so the nimbus-ops
// footer shows the NimBus version instead of the repository's 0.0.0 placeholder.
if (isPublish)
{
    DemoBuildVersion.Apply(builder.AppHostDirectory);
}

// NimBus storage provider toggle. Accepts the same flag names as the slim
// src/NimBus.AppHost so muscle memory carries between the two sample apphosts:
//   --NIMBUS_STORAGE_PROVIDER sqlserver  (env or arg)
//   --StorageProvider sqlserver          (legacy synonym, kept for backwards compat)
//   NIMBUS_STORAGE_PROVIDER env var
// Default is sqlserver, which runs entirely locally on the Aspire-managed SQL
// Server container. The Azure deployment always uses SQL Server (Azure SQL).
var storageProvider = (
        Environment.GetEnvironmentVariable("NIMBUS_STORAGE_PROVIDER")
        ?? builder.Configuration["NIMBUS_STORAGE_PROVIDER"]
        ?? builder.Configuration["StorageProvider"]
        ?? "sqlserver")
    .ToLowerInvariant();

if (storageProvider is not ("sqlserver" or "cosmos"))
{
    throw new InvalidOperationException(
        $"Unknown StorageProvider '{storageProvider}'. Use 'sqlserver' (default) or 'cosmos'.");
}

if (isPublish && storageProvider != "sqlserver")
{
    throw new InvalidOperationException("The Azure deployment provisions Azure SQL; publish with StorageProvider 'sqlserver'.");
}

// Load-test switch: NIMBUS_LOADTEST=true applies a preset of receiver and outbox settings
// (NIMBUS_LOADTEST_PRESET=shipped|tuned) and maps the load-test routes the
// CrmErpDemo.LoadTest tool reads. Off by default; off, nothing below changes. See
// LoadTestProfile.cs and samples/CrmErpDemo/docs/load-testing.md. On `aspire deploy` it makes a
// load-test deployment, which belongs in a resource group of its own: its catalog, settings and
// database tiers are not the demo's.
var loadTest = LoadTestProfile.Read(builder.Configuration);
if (loadTest is not null && builder.Configuration.GetValue<bool>("E2E:Enabled"))
{
    throw new InvalidOperationException("NIMBUS_LOADTEST and E2E:Enabled cannot be combined: the E2E profile changes receiver settings a load test would then measure.");
}

// What a load-test deployment provisions differently in Azure. Null for the demo's own deployment.
var loadTestAzure = isPublish ? loadTest?.Azure : null;

// Optional: enable NimBus.Extensions.Identity (username/password sign-in) on the
// nimbus-ops WebApp. Off by default locally — the demo's e2e Playwright suite relies on
// the LocalDev auth bypass below. Same flag shape as the slim NimBus.AppHost.
// Always on in the Azure deployment, where the LocalDev bypass refuses to start.
var identityEnabled = isPublish || string.Equals(
    Environment.GetEnvironmentVariable("NIMBUS_IDENTITY") ?? builder.Configuration["NIMBUS_IDENTITY"],
    "true",
    StringComparison.OrdinalIgnoreCase);

// Application Insights for the Azure deployment: every .NET service exports its logs, traces
// and metrics to it (APPLICATIONINSIGHTS_CONNECTION_STRING, wired at the end of this file), and
// nimbus-ops queries it for an event's log entries and the latency percentiles. A local run
// keeps the Aspire dashboard.
IResourceBuilder<AzureApplicationInsightsResource>? appInsights = null;
if (isPublish)
{
    // Cap daily ingestion on both Log Analytics workspaces so a log loop or misconfigured agent
    // cannot run up unbounded Pay-As-You-Go charges. Past the cap the workspace drops telemetry
    // until the next day; no Service Bus message is lost. A load-test deployment raises the
    // Application Insights cap via LoadTest:Telemetry:DailyCapGb.
    var acaLogsDailyCapGb = ReadDailyCapGb("Telemetry:AcaLogsDailyCapGb", 0.1);
    var appInsightsDailyCapGb = loadTestAzure?.TelemetryDailyCapGb
        ?? ReadDailyCapGb("Telemetry:AppInsightsDailyCapGb", 0.25);

    // Provisions the Container Apps environment, a container registry and the managed
    // identities. No Aspire dashboard: it is a development tool, nothing exports OTLP to it
    // in Azure, and Application Insights below holds the deployed telemetry.
    //
    // Note on ACA log table plan (Basic vs Analytics): Aspire links ACA via
    // appLogsConfiguration.destination = 'log-analytics', where ACA creates
    // ContainerAppConsoleLogs_CL and ContainerAppSystemLogs_CL lazily on first log write.
    // Declaring OperationalInsightsTable with Plan = Basic in aca.bicep fails on a fresh
    // workspace (PUT without schema is rejected for non-existent custom _CL tables, while
    // supplying a schema creates an incompatible DCR-based table). Switch those tables to
    // Basic post-deploy with `az monitor log-analytics workspace table update --plan Basic`
    // once the apps have emitted initial logs.
    builder.AddAzureContainerAppEnvironment("aca")
        .WithDashboard(false)
        .ConfigureInfrastructure(infra =>
        {
            var workspace = infra.GetProvisionableResources().OfType<OperationalInsightsWorkspace>().Single();
            workspace.WorkspaceCapping = new OperationalInsightsWorkspaceCapping { DailyQuotaInGB = acaLogsDailyCapGb };
        });

    appInsights = builder.AddAzureApplicationInsights("appinsights")
        // The WebApp's query API takes the component's application ID (AppInsights:ApplicationId).
        .ConfigureInfrastructure(infra =>
        {
            var component = infra.GetProvisionableResources().OfType<ApplicationInsightsComponent>().Single();
            infra.Add(new ProvisioningOutput("appId", typeof(string)) { Value = component.AppId });

            var workspace = infra.GetProvisionableResources().OfType<OperationalInsightsWorkspace>().Single();
            workspace.WorkspaceCapping = new OperationalInsightsWorkspaceCapping { DailyQuotaInGB = appInsightsDailyCapGb };
        });
}

// Service Bus source. The in-process NimBus Service Bus emulator is
// the default, so local/CI demos need neither Azure nor another container. Set
// `UseEmulator=false` (CLI flag) or `NIMBUS_SB_EMULATOR=false` (env var) to use
// a real Azure namespace via the connection string in the AppHost's user-secrets.
// The emulator multiplexes AMQP and the ATOM admin API on one port, so the
// regular runtime provisioner works against it without pre-declared UserConfig.
// The Azure deployment provisions its own namespace with local (SAS) auth disabled,
// so every service connects with its managed identity.
var useEmulator = string.Equals(
    Environment.GetEnvironmentVariable("NIMBUS_SB_EMULATOR")
        ?? builder.Configuration["UseEmulator"]
        ?? "true",
    "true",
    StringComparison.OrdinalIgnoreCase);

IResourceBuilder<IResourceWithConnectionString> servicebus;
IResourceBuilder<DotnetProjectResource>? serviceBusEmulatorProject = null;
// Fully qualified namespace (host name) of the Azure deployment's Service Bus. Null in run mode.
ReferenceExpression? serviceBusNamespace = null;
if (isPublish)
{
    var azureServiceBus = builder.AddAzureServiceBus("servicebus");
    servicebus = azureServiceBus;
    serviceBusNamespace = azureServiceBus.Resource.HostName;
}
else if (useEmulator)
{
    // Under the load-test switch the emulator gets a fixed port, so the tool's local profile can
    // read its queues, and a larger in-memory budget for backlogs.
    var emulator = builder.AddNimBusServiceBusEmulatorProject(
        "servicebus", "../../../src/NimBus.ServiceBusEmulator/NimBus.ServiceBusEmulator.csproj", loadTest?.EmulatorPort);
    servicebus = emulator.ConnectionString;
    serviceBusEmulatorProject = emulator.Project;
    if (loadTest is not null)
    {
        serviceBusEmulatorProject.WithEnvironment(
            "NIMBUS_SBEMULATOR_MAX_STORED_BYTES",
            LoadTestProfile.EmulatorMaxStoredBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
else
{
    servicebus = builder.AddConnectionString("servicebus");
}

// SQL Server — locally Aspire spins up a container; in Azure it is an Azure SQL server
// with Entra-only auth (managed identities). CRM, ERP and the order process manager always get
// their own databases. NimBus's message store and Identity live in the nimbus database.
IResourceBuilder<IResourceWithConnectionString> crmDb;
IResourceBuilder<IResourceWithConnectionString> erpDb;
IResourceBuilder<IResourceWithConnectionString> ordersDb;
IResourceBuilder<IResourceWithConnectionString>? nimbusDb = null;
if (isPublish)
{
    // Fixed-price Basic (5 DTU) databases instead of Aspire's default serverless free
    // offer. The Resolver, the WebApp heartbeat sweep and erp-api's outbox dispatcher
    // query SQL continuously, so serverless never auto-pauses and the free allowance
    // runs out within days, pausing every database until the next month.
    // WithDefaultAzureSku drops the free-offer settings; the callback sets the SKU.
    // A load-test deployment can name a larger tier: on Basic the database, not Service Bus,
    // is what a run measures. The orders database stays Basic: a load test places no orders.
    var azureSql = builder.AddAzureSqlServer("sql")
        .ConfigureInfrastructure(infra =>
        {
            foreach (var database in infra.GetProvisionableResources().OfType<SqlDatabase>())
            {
                var objective = loadTestAzure is null || database.BicepIdentifier == "orders"
                    ? LoadTestProfile.AzureSettings.Basic
                    : database.BicepIdentifier == "nimbus" ? loadTestAzure.NimbusSqlSku : loadTestAzure.SqlSku;
                database.Sku = new SqlSku { Name = objective, Tier = LoadTestProfile.AzureSettings.SqlTier(objective) };
            }
        });
    crmDb = azureSql.AddDatabase("crm").WithDefaultAzureSku();
    erpDb = azureSql.AddDatabase("erp").WithDefaultAzureSku();
    ordersDb = azureSql.AddDatabase("orders").WithDefaultAzureSku();
    nimbusDb = azureSql.AddDatabase("nimbus").WithDefaultAzureSku();
}
else
{
    var sql = builder.AddSqlServer("sql")
        .WithLifetime(ContainerLifetime.Persistent)
        .WithDataVolume();
    crmDb = sql.AddDatabase("crm");
    erpDb = sql.AddDatabase("erp");
    ordersDb = sql.AddDatabase("orders");
    // nimbusDb is provisioned when the message store needs it OR when Identity
    // needs it. Identity always requires SQL even if the message store is Cosmos.
    if (storageProvider == "sqlserver" || identityEnabled)
    {
        // "nimbus" names the NimBus stack below, which also reserves nimbus-db and nimbus-sql for
        // the defaults it replaces with this database; the database in the container is still "nimbus".
        nimbusDb = sql.AddDatabase("nimbus-store", databaseName: "nimbus");
    }

    // DbGate — web SQL UI for browsing the Aspire-managed SQL Server, including
    // the ERP [nimbus].[OutboxMessages] table. Wired manually because the
    // CommunityToolkit DbGate package does not ship a WithDbGate() extension for
    // SqlServerServerResource (only Postgres/Mongo/MySQL/Redis).
    builder.AddDbGate("dbgate")
        .WaitFor(sql)
        .WithEnvironment(ctx =>
        {
            ctx.EnvironmentVariables["CONNECTIONS"] = "sql";
            ctx.EnvironmentVariables["LABEL_sql"] = "Aspire SQL Server";
            ctx.EnvironmentVariables["ENGINE_sql"] = "mssql@dbgate-plugin-mssql";
            ctx.EnvironmentVariables["USER_sql"] = "sa";
            ctx.EnvironmentVariables["SERVER_sql"] = sql.Resource.PrimaryEndpoint.Property(EndpointProperty.Host);
            ctx.EnvironmentVariables["PORT_sql"] = sql.Resource.PrimaryEndpoint.Property(EndpointProperty.Port);
            ctx.EnvironmentVariables["PASSWORD_sql"] = sql.Resource.PasswordParameter;
        });
}

// Provision topics/subscriptions for CrmEndpoint + ErpEndpoint at runtime.
// Runs in both modes — the NimBus emulator serves the ATOM admin API, so
// ServiceBusTopologyProvisioner works against it exactly like real Azure.
// In Azure, WaitForCompletion has no effect, so the provisioner becomes a manually
// triggered Container Apps job that is started once after each deploy.
var provisioner = builder.AddDotnetProject("provisioner", "../CrmErpDemo.Provisioner/CrmErpDemo.Provisioner.csproj")
    .WithReference(servicebus);
if (serviceBusEmulatorProject is not null)
{
    provisioner.WaitFor(serviceBusEmulatorProject);
}
if (isPublish)
{
    provisioner.PublishAsAzureContainerAppJob();
}

// Reused operator surface — the same Resolver + WebApp used in the main NimBus.AppHost, run from
// this repository's source. The demo keeps the Functions-hosted Resolver on purpose.
//
// Endpoint ports for crm-api / erp-api / nimbus-ops are pinned locally to the values
// in each project's launchSettings.json so the e2e Playwright suite (under
// samples/CrmErpDemo/e2e/) can target deterministic URLs without scraping the
// Aspire dashboard for DCP-assigned ports.
var resolver = builder.AddAzureFunctionsProject<Projects.NimBus_Resolver>("resolver")
    .WithEnvironment("ResolverId", "Resolver");

// Point nimbus-ops at the CRM/ERP platform catalog instead of the default
// Storefront/Billing/Warehouse one, so Endpoints/EventTypes show Crm & Erp.
// Locally the WebApp loads the catalog from the AppHost's build output. The Azure image
// carries a copy of the assembly next to the WebApp (NimBusPlatformAssemblyPath below),
// so the setting is just its file name — the same mechanism `nb deploy apps
// --platform-package` uses.
var crmErpContractsPath = typeof(CrmErpDemo.Contracts.CrmErpPlatformConfiguration).Assembly.Location;
var nimbusOps = builder.AddDotnetProject("nimbus-ops", "../../../src/NimBus.WebApp/NimBus.WebApp.csproj")
    // Failure classification by agents: an agent connected to /mcp reads a
    // failure's evidence and records its classification. NimBus calls no model.
    // Classifications are stored with the message store (SQL).
    .WithEnvironment("NimBus__IntegrationIntelligence__Enabled", "true")
    .WithEnvironment("NimBus__IntegrationIntelligence__FailureClassification__Enabled", "true")
    // Ensure Application Insights attributes WebApp telemetry to nimbus-ops instead of
    // unknown_service:dotnet when the Aspire dashboard/OTLP env is absent in Azure.
    .WithEnvironment("OTEL_SERVICE_NAME", "nimbus-ops")
    .WithExternalHttpEndpoints();

// A local run hands the NimBus stack to AddNimBus (docs/building-adapters.md): it wires the
// Service Bus, the store, the sign-in mode, the operator MCP endpoint, alert mail and the
// Resolver's live-update URL into the demo's own resolver, nimbus-ops and provisioner, groups them
// under "nimbus" in the dashboard, and connects every endpoint with WithReference(nimbus).
// The Azure deployment keeps its explicit wiring below: managed identities instead of
// connection strings, and Identity sign-in always on.
IResourceBuilder<NimBusResource>? nimbus = null;
if (isPublish)
{
    resolver.WithReference(servicebus);
    WithFunctionsServiceBus(resolver);

    // Read by NimBus.WebApp.csproj when the container image is built: copies the catalog
    // assembly into the publish output. Container builds run as child processes of this
    // AppHost and MSBuild picks environment variables up as properties.
    Environment.SetEnvironmentVariable("NimBusPlatformAssemblyPath", crmErpContractsPath);

    nimbusOps
        .WithReference(servicebus)
        .WithEnvironment("NimBus__PlatformType", typeof(CrmErpDemo.Contracts.CrmErpPlatformConfiguration).FullName!)
        .WithEnvironment("NimBus__PlatformAssembly", Path.GetFileName(crmErpContractsPath))
        // The WebApp keeps SignalR connections, simulation state and the agent registry
        // in memory, so it must not scale out. Also wire Azure Cost Management
        // visibility on the demo's own resource group (Site Owner only, 6h cache).
        .PublishAsAzureContainerApp((infra, app) =>
        {
            PinToOneReplica(app, LoadTestProfile.NimbusOps);
            WireAzureCostVisibility(infra, app);
        })
        // Container Apps ingress forwards the client IP; the login rate limiter needs it.
        .WithEnvironment("RateLimiting__TrustForwardedForHeader", "true")
        // The event log view and latency metrics: the WebApp queries the component by its
        // application ID with its managed identity, which needs Reader on the component.
        .WithEnvironment("AppInsights__ApplicationId", new BicepOutputReference("appId", appInsights!.Resource))
        .WithAnnotation(new RoleAssignmentAnnotation(
            appInsights.Resource,
            new HashSet<RoleDefinition> { new("acdd72a7-3385-48ef-bd42-f606fba81ae7", "Reader") }));
    WithFunctionsServiceBus(nimbusOps);

    // NimBus Identity sign-in, always on in Azure, where the LocalDev bypass refuses to start.
    // Deploy-time inputs (Parameters__ops_admin_email / Parameters__ops_admin_password).
    // The bootstrap admin is created on the first start against an empty user store.
    nimbusOps
        .WithReference(nimbusDb!)
        .WithEnvironment("NimBusIdentity__ConnectionString", nimbusDb!.Resource.ConnectionStringExpression)
        .WithEnvironment("NimBusIdentity__RequireEmailConfirmation", "false")
        .WithEnvironment("NimBusIdentity__Bootstrap__Email", builder.AddParameter("ops-admin-email"))
        .WithEnvironment("NimBusIdentity__Bootstrap__Password", builder.AddParameter("ops-admin-password", secret: true))
        .WaitFor(nimbusDb);

    // The message store: Azure SQL. NimBus__StorageProvider is set explicitly so it wins over the
    // runtime's auto-detect fallback, and the SQL Server provider reads ConnectionStrings:sqlserver.
    foreach (var runtime in new IResourceBuilder<IResourceWithEnvironment>[] { resolver, nimbusOps })
    {
        runtime.WithReference(nimbusDb!)
               .WithEnvironment("NimBus__StorageProvider", "sqlserver")
               .WithEnvironment("ConnectionStrings__sqlserver", nimbusDb!.Resource.ConnectionStringExpression);
    }
    resolver.WaitFor(nimbusDb);

    // Live Flow / Monitor realtime push. SQL storage has no Cosmos Change Feed, so point the
    // Resolver's write-path notifier at the WebApp's storage-hook webhook. Outside Development the
    // WebApp only accepts storage-hook calls that carry the shared webhook key, generated on the
    // first deploy and kept in the deployment state.
    var flowWebhookKey = builder.AddParameter(
        "flow-webhook-key",
        new GenerateParameterDefault { MinLength = 32, Special = false },
        secret: true,
        persist: true);
    resolver
        .WithEnvironment("NimBus__Flow__WebAppUrl", nimbusOps.GetEndpoint("http"))
        .WithEnvironment("EventGrid__WebhookKey", flowWebhookKey);
    nimbusOps.WithEnvironment("EventGrid__WebhookKey", flowWebhookKey);

    // Endpoint alert webhooks. Each subscription's signing secret is derived from this key, so the
    // Resolver (which signs deliveries) and nimbus-ops (which shows the secret) share one value,
    // generated on the first deploy and kept in the deployment state: a new key would change every
    // subscription's secret.
    var alertWebhookSigningKey = builder.AddParameter(
        "alert-webhook-signing-key",
        new GenerateParameterDefault { MinLength = 64, Special = false },
        secret: true,
        persist: true);
    foreach (var runtime in new IResourceBuilder<IResourceWithEnvironment>[] { resolver, nimbusOps })
        runtime.WithEnvironment("NimBus__Alerts__Webhook__SigningKey", alertWebhookSigningKey);

    // Alert webhooks that also carry NimBus's Entra token (docs/notifications.md): requests to a URL
    // at or below alert-webhook-token-url-prefix get a managed-identity token for
    // alert-webhook-token-audience, from the Resolver for subscription deliveries and from nimbus-ops
    // for rule notices. Only when the deploy supplies both; the signature is sent either way.
    if (HasParameter("alert-webhook-token-url-prefix") && HasParameter("alert-webhook-token-audience"))
    {
        var tokenUrlPrefix = builder.AddParameter("alert-webhook-token-url-prefix");
        var tokenAudience = builder.AddParameter("alert-webhook-token-audience");
        foreach (var runtime in new IResourceBuilder<IResourceWithEnvironment>[] { resolver, nimbusOps })
        {
            runtime
                .WithEnvironment("NimBus__Alerts__Webhook__BearerTokens__0__UrlPrefix", tokenUrlPrefix)
                .WithEnvironment("NimBus__Alerts__Webhook__BearerTokens__0__Audience", tokenAudience);
        }
    }

    // The operator MCP endpoint at nimbus-ops /mcp (docs/mcp-server.md): agents sign in through the
    // deployment's Entra MCP app registration or present an agent API key. Served only when the
    // deploy supplies the registration (ops-mcp-tenant-id, ops-mcp-client-id); without it /mcp is
    // not mapped.
    if (HasParameter("ops-mcp-tenant-id") && HasParameter("ops-mcp-client-id"))
    {
        nimbusOps
            .WithEnvironment("NimBus__Mcp__Enabled", "true")
            .WithEnvironment("NimBus__Mcp__Entra__TenantId", builder.AddParameter("ops-mcp-tenant-id"))
            .WithEnvironment("NimBus__Mcp__Entra__ClientId", builder.AddParameter("ops-mcp-client-id"))
            .WithEnvironment("NimBus__Mcp__AgentKeys__Enabled", "true");
    }
}
else
{
    nimbusOps.WithHttpHealthCheck("/health");

    // Alert mail goes to Mailpit (nimbus-mailpit), which catches every message and shows it in its
    // web UI, so subscribing any address works without a real mail server.
    nimbus = builder.AddNimBus<CrmErpDemo.Contracts.CrmErpPlatformConfiguration>("nimbus")
        .WithServiceBus(servicebus)
        .WithTopology(provisioner)
        .WithResolver(resolver)
        .WithWebApp(nimbusOps)
        .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
        .WithAlertMail();

    // The message store. Cosmos takes its connection string from the AppHost user-secret
    // ConnectionStrings:cosmos.
    if (storageProvider == "sqlserver")
        nimbus.WithSqlServerStore(nimbusDb!);
    else
        nimbus.WithCosmosStore(builder.AddConnectionString("cosmos"));

    if (identityEnabled)
    {
        // NIMBUS_IDENTITY: username/password sign-in on nimbus-ops, in the nimbus database even
        // with a Cosmos message store. It turns the sign-in bypass off, and with it the local
        // operator MCP endpoint.
        var adminEmail = Environment.GetEnvironmentVariable("NIMBUS_IDENTITY_ADMIN_EMAIL")
            ?? builder.Configuration["NIMBUS_IDENTITY_ADMIN_EMAIL"]
            ?? "admin@local";
        var adminPassword = Environment.GetEnvironmentVariable("NIMBUS_IDENTITY_ADMIN_PASSWORD")
            ?? builder.Configuration["NIMBUS_IDENTITY_ADMIN_PASSWORD"]
            ?? "Local!Admin123";
        nimbus.WithIdentity(adminEmail, builder.AddParameter("nimbus-admin-password", adminPassword, secret: true), nimbusDb);

        Console.WriteLine(
            $"Local Identity: enabled. Sign in at /account/login as {adminEmail} " +
            "(override with NIMBUS_IDENTITY_ADMIN_EMAIL / NIMBUS_IDENTITY_ADMIN_PASSWORD).");
    }
    else
    {
        // The local-dev sign-in bypass (the e2e Playwright suite relies on it) and the operator MCP
        // endpoint at nimbus-ops /mcp, which agents use to classify failures.
        nimbus.WithMcp();
    }

    // Endpoint alert webhooks (a webhook subscription on the same Alerts tab). A local run
    // switches them on with a key that is only good for development, and lets the Resolver
    // call an http receiver on this machine. The Azure deployment generates its own key and
    // calls https receivers only.
    const string localAlertWebhookSigningKey = "nimbus-local-development-only-signing-key";
    foreach (var runtime in new IResourceBuilder<IResourceWithEnvironment>[] { resolver, nimbusOps })
    {
        runtime
            .WithEnvironment("NimBus__Alerts__Webhook__SigningKey", localAlertWebhookSigningKey)
            .WithEnvironment("NimBus__Alerts__Webhook__AllowInsecureHttp", "true")
            .WithEnvironment("NimBus__Alerts__Webhook__AllowPrivateNetworks", "true");
    }
}

// The WebApp's appsettings.json logs at Debug, so each agent poll logs its sign-in. The sample
// runs it at Information, with the same filters as the sample's own services.
nimbusOps
    .WithEnvironment("Logging__LogLevel__Default", "Information")
    .WithEnvironment("Logging__LogLevel__ModelContextProtocol", "Warning");
WithQuietLogging(nimbusOps);
WithQuietLogging(resolver);

// CRM side.
var crmApi = ConnectToNimBus(builder.AddDotnetProject("crm-api", "../Crm.Api/Crm.Api.csproj"))
    .WithReference(crmDb)
    .WithExternalHttpEndpoints()
    .WaitFor(crmDb);

var crmAdapter = ConnectToNimBus(builder.AddDotnetProject("crm-adapter", "../Crm.Adapter/Crm.Adapter.csproj"))
    .WithReference(crmApi)
    // The crm business DB doubles as the inbox deduplication store
    // ([nimbus].[InboxMessages]) — see the inbox showcase in the README.
    .WithReference(crmDb)
    .WaitFor(crmDb)
    .WaitFor(crmApi)
    // Operations agents connect to the adapter's read-only MCP server at /mcp directly.
    .WithHttpEndpoint(name: "http")
    .WithExternalHttpEndpoints();

var crmWeb = builder.AddViteApp("crm-web", "../Crm.Web")
    .WithNpm()
    .WithReference(crmApi)
    .WaitFor(crmApi);

// ERP side.
var erpApi = ConnectToNimBus(builder.AddDotnetProject("erp-api", "../Erp.Api/Erp.Api.csproj"))
    .WithReference(erpDb)
    .WithExternalHttpEndpoints()
    .WaitFor(erpDb);

var erpAdapter = ConnectToNimBus(builder.AddAzureFunctionsProject<Projects.Erp_Adapter_Functions>("erp-adapter"))
    .WithReference(erpApi)
    .WithEnvironment("TopicName", "ErpEndpoint")
    .WithEnvironment("SubscriptionName", "ErpEndpoint")
    .WaitFor(erpApi)
    // Operations agents connect to the adapter's read-only MCP server at /api/mcp directly.
    .WithExternalHttpEndpoints();
WithFunctionsServiceBus(erpAdapter);

// The adapter MCP servers (docs/adapter-mcp.md), erp-adapter's at /api/mcp and
// crm-adapter's at /mcp, accept tokens for the deployment's one Entra adapter registration. Given
// only when the deploy supplies its tenant and client id (adapter-tenant-id, adapter-audience);
// without them the adapters serve no MCP server, so a local run needs neither. adapter-app-id-uri is
// needed only when the App ID URI is not api://<client id>.
if (HasParameter("adapter-tenant-id") && HasParameter("adapter-audience"))
{
    var adapterTenant = builder.AddParameter("adapter-tenant-id");
    var adapterAudience = builder.AddParameter("adapter-audience");
    var adapterAppIdUri = HasParameter("adapter-app-id-uri") ? builder.AddParameter("adapter-app-id-uri") : null;
    foreach (var adapter in new IResourceBuilder<IResourceWithEnvironment>[] { erpAdapter, crmAdapter })
    {
        adapter
            .WithEnvironment("AdapterMcp__TenantId", adapterTenant)
            .WithEnvironment("AdapterMcp__Audience", adapterAudience);
        if (adapterAppIdUri is not null)
            adapter.WithEnvironment("AdapterMcp__ApplicationIdUri", adapterAppIdUri);
    }
}

var erpWeb = builder.AddViteApp("erp-web", "../Erp.Web")
    .WithNpm()
    .WithReference(erpApi)
    .WaitFor(erpApi);

// Order process manager — the orchestration showcase (docs/orchestration.md). A worker with its
// own endpoint and its own database: the state of every sales order, and the outbox its commands
// to ERP leave through. It calls no API; everything it does is a message.
var orderProcess = ConnectToNimBus(builder.AddDotnetProject("order-process", "../OrderProcess/OrderProcess.csproj"))
    .WithReference(ordersDb)
    .WaitFor(ordersDb);

IResourceBuilder<ParameterResource>? demoServiceKey = null;
if (isPublish)
{
    // The Vite dev-server proxy does not exist in Azure: each API serves its built UI
    // from wwwroot, so the UI's relative /api calls stay same-origin. The APIs keep
    // demo toggles and handoff jobs in memory, so they (and the long-running
    // subscribers) run exactly one replica.
    crmApi.PublishWithContainerFiles(crmWeb, "./wwwroot")
          .PublishAsAzureContainerApp((_, app) => PinToOneReplica(app, LoadTestProfile.CrmApi));
    erpApi.PublishWithContainerFiles(erpWeb, "./wwwroot")
          .PublishAsAzureContainerApp((_, app) => PinToOneReplica(app, LoadTestProfile.ErpApi));
    crmAdapter.PublishAsAzureContainerApp((_, app) => PinToOneReplica(app, LoadTestProfile.CrmAdapter));
    orderProcess.PublishAsAzureContainerApp((_, app) => PinToOneReplica(app));

    // The CRM and ERP apps are public, so they require sign-in with the nimbus-ops accounts:
    // both APIs read the same NimBus Identity user store (nimbus-ops creates the schema and the
    // admin). The adapters call the APIs over the same URLs and present a shared service key,
    // generated on the first deploy and kept in the deployment state.
    demoServiceKey = builder.AddParameter(
        "demo-service-key",
        new GenerateParameterDefault { MinLength = 32, Special = false },
        secret: true,
        persist: true);
    foreach (var api in new[] { crmApi, erpApi })
    {
        api.WithReference(nimbusDb!)
           .WithEnvironment("NimBusIdentity__ConnectionString", nimbusDb!.Resource.ConnectionStringExpression)
           .WithEnvironment("NimBusIdentity__RequireEmailConfirmation", "false")
           .WithEnvironment("Demo__ServiceKey", demoServiceKey)
           .WaitFor(nimbusDb);
    }
    crmAdapter.WithEnvironment("Demo__ServiceKey", demoServiceKey);
    erpAdapter.WithEnvironment("Demo__ServiceKey", demoServiceKey);

    if (loadTest is null)
    {
        // Slow down idle SQL outbox polling in the Azure demo (1 s default -> 10 s) to cut
        // Azure SQL and dependency telemetry volume; load tests keep their own outbox settings.
        erpApi.WithEnvironment("Outbox__PollingInterval", "00:00:10");
        // The same for the order process manager's outbox. An order crosses the two outboxes
        // five times, so in Azure it takes up to a minute from placed to invoiced.
        orderProcess.WithEnvironment("Outbox__PollingInterval", "00:00:10");
    }
}
else
{
    crmApi.WithEndpoint("http", e => e.Port = 5080)
          .WithHttpHealthCheck("/health");
    erpApi.WithEndpoint("http", e => e.Port = 5090)
          .WithHttpHealthCheck("/health");
    crmWeb.WithExternalHttpEndpoints();
    erpWeb.WithExternalHttpEndpoints();
}

// DataPlatform sink. Pure terminal subscriber for ErpCustomerCreated —
// mirrors the Erp adapter's Functions hosting model. No Api / Web companion
// projects (the handler logs the inbound event; a real sink would write to
// a lake / warehouse here).
var dataPlatformAdapter = ConnectToNimBus(builder
    .AddAzureFunctionsProject<Projects.DataPlatform_Adapter_Functions>("dataplatform-adapter"))
    .WithEnvironment("TopicName", "DataPlatformEndpoint")
    .WithEnvironment("SubscriptionName", "DataPlatformEndpoint");
WithFunctionsServiceBus(dataPlatformAdapter);

// PartnerPortal — simulated EXTERNAL partner for the CloudEvents interop showcase.
// Deliberately references only Azure.Messaging.ServiceBus (zero NimBus): it publishes
// raw CloudEvents leads to the PartnerInbound topic (drained by crm-adapter's second
// receiver in AutoDetect mode) and reads ERP CloudEvents from the plain
// ErpEndpoint/PartnerPortalCapture subscription. Waits for crm-adapter so leads
// don't pile up before the subscriber is listening.
// The reference to crm-api is only for the "Partner leads" switch in crm-web: the portal asks
// crm-api's flag before each lead (plain HTTP, still no NimBus).
var partnerPortal = builder.AddDotnetProject("partner-portal", "../PartnerPortal/PartnerPortal.csproj")
    .WithReference(servicebus)
    .WithReference(crmApi)
    .WaitFor(crmAdapter)
    .WaitForCompletion(provisioner);
// PARTNER_PUBLISH_LEADS=false on the AppHost (or on `aspire deploy`) starts the demo with the
// recurring leads off: crm-api's switch starts off, and the portal stays quiet until it is
// flipped in crm-web. The portal keeps listening for ERP events either way.
if (builder.Configuration["PARTNER_PUBLISH_LEADS"] is { Length: > 0 } publishPartnerLeads)
{
    partnerPortal.WithEnvironment("PARTNER_PUBLISH_LEADS", publishPartnerLeads);
    crmApi.WithEnvironment("PARTNER_PUBLISH_LEADS", publishPartnerLeads);
}
if (isPublish)
{
    // crm-api requires sign-in in Azure, so the portal presents the demo service key.
    partnerPortal.WithEnvironment("Demo__ServiceKey", demoServiceKey!)
                 .PublishAsAzureContainerApp((_, app) => PinToOneReplica(app));
}

// Agent Zone. The park host subscribes to AgentZoneEndpoint and parks
// every inbound CrmContactCreated as Pending+Handoff. Wired exactly like the
// Crm.Adapter worker subscriber (ConnectToNimBus: the Service Bus + gate on the
// provisioner): the AgentZoneEndpoint topology is created by the provisioner —
// the same topology gate the other subscribers rely on.
var agentZone = ConnectToNimBus(builder.AddDotnetProject("agent-zone", "../CrmErpDemo.AgentZone/CrmErpDemo.AgentZone.csproj"));

// EnrichmentAgent. Runs the receive->classify->define->publish->settle
// loop against the agent REST API on nimbus-ops. nimbus-ops is registered
// unconditionally above, so the agent binds to it directly — service discovery
// rewrites "https+http://nimbus-ops" to the resolved endpoint. Without an
// Anthropic API key the agent uses its deterministic classifier.
var enrichmentAgent = builder.AddDotnetProject("enrichment-agent", "../EnrichmentAgent/EnrichmentAgent.csproj")
    .WithReference(nimbusOps)
    .WaitFor(nimbusOps);

// Regional hubs — the routing-keys showcase. One adapter project, started once per
// hub: each instance serves its own endpoint and receives only the CRM accounts whose country
// (the routing key) that endpoint claims. The unrouted hub is the unmatched consumer: accounts
// in a country no hub claims are dead-lettered there with a reason naming the country.
var regionalHubs = new[]
{
    (Name: "hub-nordic", Endpoint: nameof(CrmErpDemo.Contracts.Endpoints.NordicHubEndpoint)),
    (Name: "hub-dach", Endpoint: nameof(CrmErpDemo.Contracts.Endpoints.DachHubEndpoint)),
    (Name: "hub-unrouted", Endpoint: nameof(CrmErpDemo.Contracts.Endpoints.UnroutedHubEndpoint)),
}
.Select(hub => ConnectToNimBus(builder.AddDotnetProject(hub.Name, "../RegionalHub/RegionalHub.csproj"))
    .WithEnvironment("RegionalHub__Endpoint", hub.Endpoint))
.ToList();

if (isPublish)
{
    agentZone.PublishAsAzureContainerApp((_, app) => PinToOneReplica(app));
    foreach (var regionalHub in regionalHubs)
    {
        regionalHub.PublishAsAzureContainerApp((_, app) => PinToOneReplica(app, LoadTestProfile.Hubs));
    }
    enrichmentAgent.PublishAsAzureContainerApp((_, app) => PinToOneReplica(app));

    // nimbus-ops requires sign-in in Azure, so the agent needs an agent API key.
    // An Owner issues it in the deployed nimbus-ops (Settings → Agent keys), so the first
    // deploy has none: the agent then gets 401 and the Agent Zone holds contacts as Pending
    // until a redeploy passes Parameters__enrichment_agent_key. Container Apps refuses empty
    // secrets, so each optional secret is only declared once it has a value.
    WithOptionalSecret(enrichmentAgent, "enrichment-agent-key", "NimBus__Agent__ApiKey");
    WithOptionalSecret(enrichmentAgent, "anthropic-api-key", "ANTHROPIC_API_KEY");
}
else
{
    // Locally the development sign-in bypass admits the agent without a key.
    enrichmentAgent.WithEnvironment("ANTHROPIC_API_KEY", builder.Configuration["ANTHROPIC_API_KEY"] ?? "");
}

if (loadTest is not null)
{
    // The load-test routes on both APIs, and what the tool copies into every report.
    foreach (var api in new[] { crmApi, erpApi })
    {
        api.WithEnvironment("LoadTest__Enabled", "true")
           .WithEnvironment("LoadTest__Preset", loadTest.Preset)
           .WithEnvironment("LoadTest__Settings", loadTestAzure is null ? loadTest.Describe() : loadTest.Describe() + "\n" + loadTestAzure.Describe())
           .WithEnvironment("LoadTest__Broker", isPublish || !useEmulator ? "azure" : "emulator")
           .WithEnvironment("LoadTest__StoreProvider", storageProvider);
    }

    // The pipeline path's two endpoints: the provisioner creates their topics, and nimbus-ops
    // lists them. Both otherwise use the demo catalog, which the load-test catalog extends.
    provisioner.WithEnvironment("LoadTest__Enabled", "true");
    nimbusOps.WithEnvironment(
        "NimBus__PlatformType", typeof(CrmErpDemo.Contracts.LoadTest.CrmErpLoadTestPlatformConfiguration).FullName!);

    // Recurring partner leads would add traffic the tool did not send.
    partnerPortal.WithEnvironment("PARTNER_PUBLISH_LEADS", "false");
    crmApi.WithEnvironment("PARTNER_PUBLISH_LEADS", "false");

    WithEnvironment(erpAdapter, loadTest.FunctionsEnvironment(LoadTestProfile.ErpAdapter));
    WithEnvironment(dataPlatformAdapter, loadTest.FunctionsEnvironment(LoadTestProfile.DataPlatformAdapter));
    WithEnvironment(resolver, loadTest.FunctionsEnvironment(LoadTestProfile.Resolver));
    WithEnvironment(crmAdapter, loadTest.WorkerEnvironment(LoadTestProfile.CrmAdapter));
    foreach (var regionalHub in regionalHubs)
        WithEnvironment(regionalHub, loadTest.WorkerEnvironment(LoadTestProfile.Hubs));
    WithEnvironment(erpApi, loadTest.OutboxEnvironment());

    if (loadTestAzure is not null)
    {
        // The name the Monitor feed reports and every load-test report shows.
        nimbusOps.WithEnvironment("Environment", "loadtest");

        // The demo leaves the Functions apps to Container Apps, which scales them between 1 and
        // 10 replicas by itself. A run can pin them, so that it does not measure a moving target.
        foreach (var (functionsApp, name) in new[]
        {
            (resolver, LoadTestProfile.Resolver),
            (erpAdapter, LoadTestProfile.ErpAdapter),
            (dataPlatformAdapter, LoadTestProfile.DataPlatformAdapter),
        })
        {
            if (!loadTestAzure.ShapeOf(name).IsEmpty)
                functionsApp.PublishAsAzureContainerApp((_, app) => ApplyShape(app, loadTestAzure.ShapeOf(name)));
        }
    }
}

// Explicit test profile. Normal demo runs never expose E2E controls.
if (builder.Configuration.GetValue<bool>("E2E:Enabled"))
{
    if (isPublish)
        throw new InvalidOperationException("E2E:Enabled is a local test profile and cannot be published.");

    var e2eKey = builder.Configuration["E2E:Key"];
    if (e2eKey is not { Length: >= 32 })
        throw new InvalidOperationException("E2E:Key must contain at least 32 characters for the test profile.");
    crmApi.WithEnvironment("E2E__Enabled", "true").WithEnvironment("E2E__Key", e2eKey);
    erpApi.WithEnvironment("E2E__Enabled", "true").WithEnvironment("E2E__Key", e2eKey);
    crmAdapter.WithEnvironment("E2E__Enabled", "true").WithEnvironment("E2E__Key", e2eKey);
    crmAdapter.WithEnvironment("DOTNET_ENVIRONMENT", "Development");
    erpAdapter.WithEnvironment("E2E__Enabled", "true").WithEnvironment("E2E__Key", e2eKey);
    erpAdapter.WithEnvironment("AzureFunctionsJobHost__extensions__serviceBus__maxAutoLockRenewalDuration", "00:00:00");
    provisioner.WithEnvironment("E2E__Enabled", "true").WithEnvironment("E2E__Key", e2eKey);
    dataPlatformAdapter.WithEnvironment("AzureFunctionsJobHost__extensions__serviceBus__maxConcurrentSessions", "64")
        .WithEnvironment("AzureFunctionsJobHost__extensions__serviceBus__sessionIdleTimeout", "00:00:01");
    enrichmentAgent.WithEnvironment("ANTHROPIC_API_KEY", "");
}

// The Functions hosts log two or three lines for every invocation (Executing, trigger details,
// Executed). Failed invocations are logged at Error, so they still show.
foreach (var functionsApp in new[] { resolver, erpAdapter, dataPlatformAdapter })
{
    functionsApp.WithEnvironment("AzureFunctionsJobHost__logging__logLevel__Function", "Warning");
}

if (appInsights is not null)
{
    // Every service that logs through Microsoft.Extensions.Logging. partner-portal (a simulated
    // external system without NimBus) and the provisioner job write to the console only.
    foreach (var service in new IResourceBuilder<IResourceWithEnvironment>[]
    {
        nimbusOps, resolver, crmApi, crmAdapter, erpApi, erpAdapter, orderProcess, dataPlatformAdapter, agentZone, enrichmentAgent,
    }.Concat(regionalHubs))
    {
        service.WithReference(appInsights);
    }
}

builder.Build().Run();

// The same filters as the sample services' appsettings.json, for the NimBus projects the sample
// runs unchanged: the Azure SDK, HttpClient and Polly log every poll and request at Information.
static void WithQuietLogging<T>(IResourceBuilder<T> resource) where T : IResourceWithEnvironment
{
    foreach (var category in new[] { "Azure", "System.Net.Http.HttpClient", "Polly" })
    {
        resource.WithEnvironment($"Logging__LogLevel__{category}", "Warning");
    }
}

// An endpoint's Service Bus connection, and its wait for the topology. Locally WithReference(nimbus)
// gives it the connection string as ConnectionStrings__servicebus and AzureWebJobsServiceBus (what
// Functions triggers bind) and waits for the provisioner. The Azure deployment references the
// namespace instead; its Functions apps also call WithFunctionsServiceBus.
IResourceBuilder<T> ConnectToNimBus<T>(IResourceBuilder<T> endpoint) where T : IResourceWithEnvironment, IResourceWithWaitSupport =>
    nimbus is not null
        ? endpoint.WithReference(nimbus)
        : endpoint.WithReference(servicebus).WaitForCompletion(provisioner);

// Azure deployment: Functions triggers bind Connection = "AzureWebJobsServiceBus", and the Resolver
// and WebApp switch to managed identity when AzureWebJobsServiceBus__fullyQualifiedNamespace is set.
void WithFunctionsServiceBus<T>(IResourceBuilder<T> resource) where T : IResourceWithEnvironment
{
    if (serviceBusNamespace is not null)
        resource.WithEnvironment("AzureWebJobsServiceBus__fullyQualifiedNamespace", serviceBusNamespace);
}

static void WithEnvironment<T>(IResourceBuilder<T> resource, IReadOnlyDictionary<string, string> environment) where T : IResourceWithEnvironment
{
    foreach (var (name, value) in environment)
        resource.WithEnvironment(name, value);
}

// A secret deploy-time input the deployment works without: declared (as Parameters__<name>,
// dashes as underscores) only when the deploy process supplies a value.
void WithOptionalSecret<T>(IResourceBuilder<T> resource, string parameterName, string variable) where T : IResourceWithEnvironment
{
    if (HasParameter(parameterName))
        resource.WithEnvironment(variable, builder.AddParameter(parameterName, secret: true));
}

// Whether the deploy process supplies a value for an optional parameter. An environment variable
// can't carry the dashes, so look for both spellings, as Aspire does.
bool HasParameter(string parameterName) =>
    !string.IsNullOrEmpty(builder.Configuration[$"Parameters:{parameterName}"]
        ?? builder.Configuration[$"Parameters:{parameterName.Replace('-', '_')}"]);

// Reads a positive daily ingestion cap (in GB) from configuration, falling back to defaultGb.
double ReadDailyCapGb(string key, double defaultGb)
{
    var raw = builder.Configuration[key];
    if (string.IsNullOrEmpty(raw))
        return defaultGb;

    if (!double.TryParse(
            raw,
            System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture,
            out var cap) || !double.IsFinite(cap) || cap <= 0)
    {
        throw new InvalidOperationException($"{key} '{raw}' is not a positive number of gigabytes.");
    }

    return cap;
}

// One replica. A load-test deployment can give the app another size, and the apps that keep no
// state in memory more replicas (LoadTest:<App>:Cpu and LoadTest:<App>:Replicas).
void PinToOneReplica(ContainerApp app, string? loadTestApp = null)
{
    app.Template.Scale.MinReplicas = 1;
    app.Template.Scale.MaxReplicas = 1;
    if (loadTestAzure is not null && loadTestApp is not null)
        ApplyShape(app, loadTestAzure.ShapeOf(loadTestApp));
}

static void ApplyShape(ContainerApp app, LoadTestProfile.AppShape shape)
{
    if (shape.MinReplicas is { } min)
    {
        app.Template.Scale.MinReplicas = min;
        app.Template.Scale.MaxReplicas = shape.MaxReplicas ?? min;
    }

    if (shape.Cpu is { } cpu)
    {
        foreach (var container in app.Template.Containers)
            container.Value!.Resources = new AppContainerResources { Cpu = cpu, Memory = shape.Memory! };
    }
}

// Wires Azure Cost Management visibility for nimbus-ops in Azure Container Apps:
// sets NimBus__AzureCost__* using ARM's subscription()/resourceGroup() functions and grants
// resource-group-scoped Cost Management Reader to nimbus-ops's user-assigned identity.
static void WireAzureCostVisibility(AzureResourceInfrastructure infra, ContainerApp app)
{
    const string costManagementReaderRoleId = "72fafb9e-0641-4937-9268-a91bfd8191a3";

    foreach (var container in app.Template.Containers)
    {
        container.Value!.Env.Add(new ContainerAppEnvironmentVariable
        {
            Name = "NimBus__AzureCost__Enabled",
            Value = "true",
        });
        container.Value.Env.Add(new ContainerAppEnvironmentVariable
        {
            Name = "NimBus__AzureCost__SubscriptionId",
            Value = BicepFunction.GetSubscription().SubscriptionId,
        });
        container.Value.Env.Add(new ContainerAppEnvironmentVariable
        {
            Name = "NimBus__AzureCost__ResourceGroupName",
            Value = BicepFunction.GetResourceGroup().Name,
        });
    }

    var identityIdParam = infra.GetProvisionableResources()
        .OfType<ProvisioningParameter>()
        .FirstOrDefault(p => string.Equals(p.BicepIdentifier, "nimbus_ops_identity_outputs_id", StringComparison.OrdinalIgnoreCase));

    if (identityIdParam is not null)
    {
        var existingIdentity = UserAssignedIdentity.FromExisting("nimbus_ops_identity_existing");
        existingIdentity.Name = new FunctionCallExpression(
            new IdentifierExpression("last"),
            new FunctionCallExpression(
                new IdentifierExpression("split"),
                new IdentifierExpression(identityIdParam.BicepIdentifier),
                new StringLiteralExpression("/")));
        infra.Add(existingIdentity);

        var roleDefId = BicepFunction.GetSubscriptionResourceId(
            "Microsoft.Authorization/roleDefinitions",
            costManagementReaderRoleId);

        infra.Add(new RoleAssignment("nimbus_ops_cost_reader")
        {
            Name = BicepFunction.CreateGuid(BicepFunction.GetResourceGroup().Id, existingIdentity.Id, roleDefId),
            RoleDefinitionId = roleDefId,
            PrincipalId = existingIdentity.PrincipalId,
            PrincipalType = RoleManagementPrincipalType.ServicePrincipal,
        });
    }
}
