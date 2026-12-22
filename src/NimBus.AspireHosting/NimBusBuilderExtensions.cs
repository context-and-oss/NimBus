using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NimBus.AspireHosting;

namespace Aspire.Hosting;

/// <summary>
/// Adds a complete NimBus stack to an AppHost with one call, and connects endpoints to it for both
/// local development (<c>aspire run</c>) and Azure deployment (<c>aspire deploy</c>).
/// </summary>
/// <example>
/// <code>
/// builder.AddAzureContainerAppEnvironment("aca");
///
/// var nimbus = builder.AddNimBus&lt;AcmePlatform&gt;("nimbus")
///     .WithMcp();
///
/// nimbus.AddEndpoint("billing", "../Acme.Billing/Acme.Billing.csproj", o =&gt; o.Endpoint(nameof(BillingEndpoint)));
/// </code>
/// </example>
/// <remarks>
/// In local run mode the stack runs from the NimBus tool packages, like the lower-level methods in
/// <see cref="NimBusHostingExtensions"/> it is built from. Defaults: the Service Bus emulator and a
/// SQL Server container; each can be replaced with <see cref="WithServiceBus"/>,
/// <see cref="WithSqlServerStore"/> or <see cref="WithCosmosStore"/>. The operator MCP endpoint is off
/// until <see cref="WithMcp"/>.
/// In publish/deploy mode (<c>builder.ExecutionContext.IsPublishMode</c>), local-only emulator,
/// SQL container and tool-exec resources are skipped; instead <c>AddNimBus</c> hooks into Aspire 17's
/// deployment pipeline to deploy the NimBus platform via <c>nb setup</c> and binds the platform's
/// Azure Service Bus namespace as an existing resource so endpoints deploy to Azure Container Apps
/// with Managed Identity and Service Bus roles on their own topic and subscriptions only.
/// </remarks>
public static partial class NimBusBuilderExtensions
{
    /// <summary>The Mailpit image <see cref="WithAlertMail"/> runs.</summary>
    internal const string MailpitImage = "axllent/mailpit";

    /// <summary>The Mailpit image tag.</summary>
    internal const string MailpitTag = "v1.33.0";

    /// <summary>
    /// Adds a local NimBus stack for the platform catalog <typeparamref name="TPlatform"/>: the Service
    /// Bus emulator, a SQL Server store, topology provisioning, the Resolver and the WebApp, wired to
    /// each other.
    /// </summary>
    /// <typeparam name="TPlatform">The platform catalog type, from a contracts project the AppHost references.</typeparam>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The stack's name; its children are named <c>{name}-webapp</c>, <c>{name}-resolver</c>, and so on.</param>
    /// <param name="version">
    /// The NimBus tool version for every child. Defaults to the <c>NIMBUS_TOOL_VERSION</c> configuration
    /// value, then to this package's own version.
    /// </param>
    /// <returns>The stack resource.</returns>
    public static IResourceBuilder<NimBusResource> AddNimBus<TPlatform>(
        this IDistributedApplicationBuilder builder,
        string name = "nimbus",
        string? version = null)
        where TPlatform : class
    {
        var platform = typeof(TPlatform);
        return builder.AddNimBus(name, platform.Assembly.Location, platform.FullName!, version);
    }

    /// <summary>
    /// Adds a local NimBus stack for the platform catalog in <paramref name="platformAssemblyPath"/>.
    /// See <see cref="AddNimBus{TPlatform}"/>.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The stack's name.</param>
    /// <param name="platformAssemblyPath">The absolute path of the assembly that contains the platform catalog.</param>
    /// <param name="platformType">The full name of the catalog type.</param>
    /// <param name="version">The NimBus tool version for every child; see <see cref="AddNimBus{TPlatform}"/>.</param>
    /// <returns>The stack resource.</returns>
    public static IResourceBuilder<NimBusResource> AddNimBus(
        this IDistributedApplicationBuilder builder,
        string name,
        string platformAssemblyPath,
        string platformType,
        string? version = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformAssemblyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformType);

        var isPublishMode = builder.ExecutionContext.IsPublishMode;
        var resource = new NimBusResource(name, builder, platformAssemblyPath, platformType, version, isPublishMode);
        var nimbus = builder.AddResource(resource)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "NimBus",
                State = KnownResourceStates.NotStarted,
                Properties = [],
            })
            .ExcludeFromManifest();

        if (isPublishMode)
        {
            resource.StoreProvider = NimBusStoreProvider.SqlServer;
            var (azureServiceBus, publishServiceBusDefaults) = AddPublishServiceBus(nimbus);
            resource.AzureServiceBus = azureServiceBus;
            resource.ServiceBus = azureServiceBus;
            resource.DefaultServiceBusResources = publishServiceBusDefaults;
            resource.RefreshExistingServiceBusAnnotation();

            NimBusDeploymentPipeline.Attach(nimbus);
            NimBusEndpointRoles.Attach(resource);
            return nimbus;
        }

        var (emulator, serviceBus, serviceBusDefaults) = AddDefaultEmulator(nimbus, port: null);
        resource.Emulator = emulator;
        resource.ServiceBus = serviceBus;
        resource.DefaultServiceBusResources = serviceBusDefaults;

        var (store, storeDefaults) = AddDefaultSqlStore(nimbus);
        resource.Store = store;
        resource.StoreProvider = NimBusStoreProvider.SqlServer;
        resource.DefaultStoreResources = storeDefaults;

        // Topology first: the WebApp and the Resolver wait for it to complete.
        resource.Topology = AttachTopology(nimbus, NimBusHostingExtensions
            .AddTopologyTool(builder, $"{name}-topology", platformAssemblyPath, platformType, version));
        resource.WebApp = AttachWebApp(nimbus, NimBusHostingExtensions
            .AddWebAppTool(builder, $"{name}-webapp", httpsPort: null, httpPort: null, version));
        resource.Resolver = AttachResolver(nimbus, NimBusHostingExtensions
            .AddResolverTool(builder, $"{name}-resolver", version));
        foreach (var child in new IResource[] { resource.Topology.Resource, resource.WebApp.Resource, resource.Resolver.Resource })
        {
            resource.OwnedChildren.Add(child);
            resource.Dependents.Add(child);
        }

        nimbus.OnInitializeResource((_, initializeEvent, _) =>
        {
            var stopping = initializeEvent.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            _ = FollowChildrenAsync(resource, initializeEvent.Notifications, stopping);
            return Task.CompletedTask;
        });

        return nimbus;
    }

    /// <summary>
    /// Serves the operator MCP endpoint at <c>/mcp</c> on the WebApp, shows its URL in the dashboard
    /// as <c>MCP</c>, and logs the command that connects Claude Code once the WebApp is ready.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="configure">
    /// Optional settings. Without them the endpoint runs in local-development mode: no sign-in, every
    /// call runs as the local developer, loopback callers only.
    /// </param>
    /// <returns>The stack, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// The settings cannot work with the rest of the stack: local mode with <see cref="WithIdentity"/>,
    /// Entra mode without it, or agent keys without Entra.
    /// </exception>
    public static IResourceBuilder<NimBusResource> WithMcp(
        this IResourceBuilder<NimBusResource> nimbus,
        Action<NimBusMcpOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(nimbus);

        var options = new NimBusMcpOptions();
        configure?.Invoke(options);
        nimbus.Resource.EnsureValid(mcp: options);
        nimbus.Resource.Mcp = options;
        return nimbus;
    }

    /// <summary>Uses this Service Bus instead of the emulator, which is removed from the app model.</summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="serviceBus">A Service Bus connection string, such as <c>builder.AddConnectionString("servicebus")</c>.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithServiceBus(
        this IResourceBuilder<NimBusResource> nimbus,
        IResourceBuilder<IResourceWithConnectionString> serviceBus)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(serviceBus);

        nimbus.Resource.SwapServiceBus(serviceBus, replacementDefaults: [], emulator: null);
        return nimbus;
    }

    /// <summary>
    /// Configures how <c>aspire deploy</c> deploys the NimBus platform via <c>nb setup</c> and binds
    /// its Azure Service Bus namespace for endpoints.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="configure">Changes to the Azure deployment options.</param>
    /// <returns>The stack, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The configured options conflict with each other or with the stack's store provider.</exception>
    public static IResourceBuilder<NimBusResource> WithAzureDeployment(
        this IResourceBuilder<NimBusResource> nimbus,
        Action<NimBusAzureDeploymentOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(configure);

        var resource = nimbus.Resource;
        var proposed = resource.AzureDeployment.Clone();
        configure(proposed);
        proposed.Validate(resource.Builder.Configuration, resource.StoreProvider, resource.Name);

        resource.AzureDeployment = proposed;
        if (resource.IsPublishMode)
        {
            resource.RefreshExistingServiceBusAnnotation();
        }

        return nimbus;
    }

    /// <summary>
    /// Uses the Service Bus emulator (the default) and pins its port. Brings the emulator back after
    /// <see cref="WithServiceBus"/>. No-op in publish/deploy mode.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="port">A fixed host port, or <c>null</c> for a dynamic one.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithServiceBusEmulator(
        this IResourceBuilder<NimBusResource> nimbus,
        int? port = null)
    {
        ArgumentNullException.ThrowIfNull(nimbus);

        var resource = nimbus.Resource;
        if (resource.IsPublishMode)
            return nimbus;

        if (resource.Emulator is { } emulator)
        {
            emulator.Resource.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == "tcp").Port = port;
            return nimbus;
        }

        var (added, serviceBus, defaults) = AddDefaultEmulator(nimbus, port);
        resource.SwapServiceBus(serviceBus, defaults, added);
        return nimbus;
    }

    /// <summary>
    /// Uses SQL Server as the message store: <paramref name="database"/>, or a SQL Server container
    /// (the default in run mode) when it is <c>null</c>. In publish/deploy mode, <c>null</c> selects
    /// Azure SQL Server for <c>nb setup</c> without adding a local container.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="database">The NimBus database, or <c>null</c> for the default.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithSqlServerStore(
        this IResourceBuilder<NimBusResource> nimbus,
        IResourceBuilder<IResourceWithConnectionString>? database = null)
    {
        ArgumentNullException.ThrowIfNull(nimbus);

        var resource = nimbus.Resource;
        resource.EnsureValid(
            storeProvider: NimBusStoreProvider.SqlServer,
            hasStore: database is not null || !resource.IsPublishMode);
        resource.AzureDeployment.Validate(resource.Builder.Configuration, NimBusStoreProvider.SqlServer, resource.Name);

        if (resource.IsPublishMode)
        {
            resource.SwapStore(database, NimBusStoreProvider.SqlServer, replacementDefaults: []);
            return nimbus;
        }

        if (database is not null)
        {
            resource.SwapStore(database, NimBusStoreProvider.SqlServer, replacementDefaults: []);
        }
        else if (resource.RetainedStore is { } retained)
        {
            // The default store a swap kept for Identity becomes the store again.
            resource.RetainedStore = null;
            resource.SwapStore(retained.Store, NimBusStoreProvider.SqlServer, retained.Created);
        }
        else if (resource.StoreProvider != NimBusStoreProvider.SqlServer || resource.DefaultStoreResources.Count == 0)
        {
            var (store, defaults) = AddDefaultSqlStore(nimbus);
            resource.SwapStore(store, NimBusStoreProvider.SqlServer, defaults);
        }

        return nimbus;
    }

    /// <summary>
    /// Uses Cosmos DB as the message store instead of SQL Server. In run mode, the SQL Server
    /// container is removed unless Identity keeps its users in it. In publish/deploy mode, selects
    /// Cosmos DB for <c>nb setup</c> unless overridden in <see cref="WithAzureDeployment"/>.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="cosmos">The Cosmos DB connection string.</param>
    /// <returns>The stack, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// An endpoint references the NimBus database, Identity uses the store's database without
    /// having been given it explicitly, or Azure deployment options require SQL Server.
    /// </exception>
    public static IResourceBuilder<NimBusResource> WithCosmosStore(
        this IResourceBuilder<NimBusResource> nimbus,
        IResourceBuilder<IResourceWithConnectionString> cosmos)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(cosmos);

        nimbus.Resource.EnsureValid(storeProvider: NimBusStoreProvider.CosmosDb);
        nimbus.Resource.AzureDeployment.Validate(nimbus.Resource.Builder.Configuration, NimBusStoreProvider.CosmosDb, nimbus.Resource.Name);
        nimbus.Resource.SwapStore(cosmos, NimBusStoreProvider.CosmosDb, replacementDefaults: []);
        return nimbus;
    }

    /// <summary>
    /// Gives the WebApp fixed host ports, so bookmarks and MCP client configuration survive a restart.
    /// No-op in publish/deploy mode.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="httpsPort">The UI (and <c>/mcp</c>) port, or <c>null</c> for a dynamic one.</param>
    /// <param name="httpPort">The plain-HTTP port, or <c>null</c> for a dynamic one.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithWebAppPorts(
        this IResourceBuilder<NimBusResource> nimbus,
        int? httpsPort,
        int? httpPort = null)
    {
        ArgumentNullException.ThrowIfNull(nimbus);

        // Kept on the stack, so a WebApp given later with WithWebApp(resource) gets them too.
        nimbus.Resource.WebAppPorts = (httpsPort, httpPort);
        if (!nimbus.Resource.IsPublishMode)
            nimbus.Resource.ApplyWebAppPorts(nimbus.Resource.WebApp.Resource);
        return nimbus;
    }

    /// <summary>
    /// Signs in to the WebApp with NimBus Identity instead of the local sign-in bypass, bootstrapping
    /// an administrator. In publish/deploy mode, Azure sign-in defaults to secretless Entra ID unless
    /// configured via <see cref="WithAzureDeployment"/>.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="adminEmail">The bootstrapped administrator's email address.</param>
    /// <param name="adminPassword">The administrator's password, as a secret parameter.</param>
    /// <param name="database">
    /// The SQL Server database Identity keeps its users in, or <c>null</c> for whichever SQL Server
    /// database is the store. Pass <c>nimbus.Resource.Store</c> to keep the current store's database
    /// for Identity even after a later <see cref="WithCosmosStore"/>.
    /// </param>
    /// <returns>The stack, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// No database is given and the store is Cosmos DB, or MCP runs in local-development mode.
    /// </exception>
    public static IResourceBuilder<NimBusResource> WithIdentity(
        this IResourceBuilder<NimBusResource> nimbus,
        string adminEmail,
        IResourceBuilder<ParameterResource> adminPassword,
        IResourceBuilder<IResourceWithConnectionString>? database = null)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminEmail);
        ArgumentNullException.ThrowIfNull(adminPassword);

        var identity = new NimBusIdentitySettings(adminEmail, adminPassword, database);
        nimbus.Resource.EnsureValid(identity: identity);
        nimbus.Resource.Identity = identity;
        if (!nimbus.Resource.IsPublishMode)
            nimbus.Resource.WaitForIdentityDatabase(nimbus.Resource.WebApp.Resource);

        return nimbus;
    }

    /// <summary>
    /// Adds Mailpit, which catches every mail, and sends the Resolver's and WebApp's alert mail to it.
    /// Its web UI shows what was sent. No-op in publish/deploy mode.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithAlertMail(this IResourceBuilder<NimBusResource> nimbus)
    {
        ArgumentNullException.ThrowIfNull(nimbus);

        var resource = nimbus.Resource;
        if (resource.IsPublishMode)
            return nimbus;

        resource.Mailpit ??= nimbus.ApplicationBuilder
            .AddContainer($"{resource.Name}-mailpit", MailpitImage, MailpitTag)
            .WithHttpEndpoint(targetPort: 8025, name: "http")
            .WithEndpoint(targetPort: 1025, name: "smtp", scheme: "tcp")
            .WithParentRelationship(nimbus);
        return nimbus;
    }

    /// <summary>
    /// Uses <paramref name="topology"/> to provision the topology instead of <c>nb topology apply</c>,
    /// for example a provisioner of your own that also creates entities outside the platform
    /// catalog. The WebApp, the Resolver and every endpoint wait for it to complete.
    /// </summary>
    /// <typeparam name="T">The provisioner's resource type, such as a project.</typeparam>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="topology">A resource that provisions the topology, then exits.</param>
    /// <returns>The stack, for chaining.</returns>
    /// <remarks>
    /// The stack groups it under itself, waits it for the Service Bus, and gives it the Service Bus as
    /// <c>ConnectionStrings__servicebus</c>, <c>AzureWebJobsServiceBus</c> and
    /// <c>AzureServiceBus_ConnectionString</c>. Its name and everything else stay yours.
    /// </remarks>
    public static IResourceBuilder<NimBusResource> WithTopology<T>(
        this IResourceBuilder<NimBusResource> nimbus,
        IResourceBuilder<T> topology)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(topology);

        var resource = nimbus.Resource;
        if (resource.IsPublishMode)
        {
            throw new InvalidOperationException(
                $"WithTopology(resource) on '{resource.Name}' is for local run mode only. " +
                "In publish/deploy mode, AddNimBus deploys topology via nb setup (configure with WithAzureDeployment).");
        }

        if (ReferenceEquals(resource.Topology.Resource, topology.Resource))
            return nimbus;

        var current = resource.Topology.Resource;
        resource.Topology = Adopt(resource, topology, () => AttachTopology(nimbus, topology));
        resource.SwapChild(current, topology.Resource);
        return nimbus;
    }

    /// <summary>
    /// Uses <paramref name="resolver"/> as the Resolver instead of the tool, for example the Resolver
    /// project run from source, or its Azure Functions host.
    /// </summary>
    /// <typeparam name="T">The Resolver's resource type, such as a project or an Azure Functions project.</typeparam>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="resolver">The Resolver resource.</param>
    /// <returns>The stack, for chaining.</returns>
    /// <remarks>
    /// The stack groups it under itself, waits it for the Service Bus, the store and the topology,
    /// and writes the same settings the tool gets: the Service Bus, the store, alert mail and the
    /// WebApp's URL. Its name, its <c>ResolverId</c> and everything else stay yours.
    /// </remarks>
    public static IResourceBuilder<NimBusResource> WithResolver<T>(
        this IResourceBuilder<NimBusResource> nimbus,
        IResourceBuilder<T> resolver)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(resolver);

        var resource = nimbus.Resource;
        if (resource.IsPublishMode)
        {
            throw new InvalidOperationException(
                $"WithResolver(resource) on '{resource.Name}' is for local run mode only. " +
                "In publish/deploy mode, AddNimBus deploys the Azure Functions Resolver via nb setup (configure with WithAzureDeployment).");
        }

        if (ReferenceEquals(resource.Resolver.Resource, resolver.Resource))
            return nimbus;

        var current = resource.Resolver.Resource;
        resource.Resolver = Adopt(resource, resolver, () => AttachResolver(nimbus, resolver));
        resource.SwapChild(current, resolver.Resource);
        return nimbus;
    }

    /// <summary>
    /// Uses <paramref name="webApp"/> as the WebApp instead of the tool, for example the WebApp
    /// project run from source.
    /// </summary>
    /// <typeparam name="T">The WebApp's resource type, such as a project.</typeparam>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="webApp">The WebApp resource. It needs endpoints named <c>https</c> and <c>http</c>.</param>
    /// <returns>The stack, for chaining.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="webApp"/> has no <c>https</c> or no <c>http</c> endpoint.</exception>
    /// <remarks>
    /// The stack groups it under itself, waits it for the Service Bus, the store and the topology,
    /// and writes the same settings the tool gets: the platform, the Service Bus, the store, the
    /// sign-in mode, MCP and alert mail. Its name and everything else stay yours.
    /// </remarks>
    public static IResourceBuilder<NimBusResource> WithWebApp<T>(
        this IResourceBuilder<NimBusResource> nimbus,
        IResourceBuilder<T> webApp)
        where T : IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(webApp);

        var resource = nimbus.Resource;
        if (resource.IsPublishMode)
        {
            throw new InvalidOperationException(
                $"WithWebApp(resource) on '{resource.Name}' is for local run mode only. " +
                "In publish/deploy mode, AddNimBus deploys the management WebApp via nb setup (configure with WithAzureDeployment).");
        }

        if (ReferenceEquals(resource.WebApp.Resource, webApp.Resource))
            return nimbus;

        var endpoints = webApp.Resource.Annotations.OfType<EndpointAnnotation>().Select(e => e.Name).ToHashSet();
        if (!endpoints.Contains("https") || !endpoints.Contains("http"))
        {
            throw new InvalidOperationException(
                $"The WebApp '{webApp.Resource.Name}' needs endpoints named 'https' and 'http' (the UI and /mcp, and the " +
                "Resolver's live-update calls). Add them with WithHttpsEndpoint(name: \"https\") and WithHttpEndpoint(name: \"http\").");
        }

        var current = resource.WebApp.Resource;
        resource.WebApp = Adopt(resource, webApp, () => AttachWebApp(nimbus, webApp));
        resource.SwapChild(current, webApp.Resource);
        resource.ApplyWebAppPorts(webApp.Resource);
        return nimbus;
    }

    /// <summary>Configures the WebApp further, for anything the stack has no method for. No-op in publish/deploy mode.</summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="configure">Changes to the WebApp resource.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithWebApp(
        this IResourceBuilder<NimBusResource> nimbus,
        Action<IResourceBuilder<IResourceWithEnvironment>> configure)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(configure);

        if (!nimbus.Resource.IsPublishMode)
            configure(nimbus.Resource.WebApp);
        return nimbus;
    }

    /// <summary>Configures the Resolver further, for anything the stack has no method for. No-op in publish/deploy mode.</summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="configure">Changes to the Resolver resource.</param>
    /// <returns>The stack, for chaining.</returns>
    public static IResourceBuilder<NimBusResource> WithResolver(
        this IResourceBuilder<NimBusResource> nimbus,
        Action<IResourceBuilder<IResourceWithEnvironment>> configure)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentNullException.ThrowIfNull(configure);

        if (!nimbus.Resource.IsPublishMode)
            configure(nimbus.Resource.Resolver);
        return nimbus;
    }

    /// <summary>
    /// Adds an endpoint project (a worker or web app that publishes or subscribes) and connects it to
    /// the stack with <see cref="WithReference{T}(IResourceBuilder{T}, IResourceBuilder{NimBusResource}, Action{NimBusReferenceOptions}?)"/>.
    /// </summary>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="name">The resource name.</param>
    /// <param name="projectPath">The project file, absolute or relative to the AppHost directory.</param>
    /// <param name="configure">
    /// The endpoint the project hosts (<see cref="NimBusReferenceOptions.Endpoint"/>), which a deployment
    /// to Azure Service Bus needs, and extras such as <see cref="NimBusReferenceOptions.Database"/>.
    /// </param>
    /// <returns>The endpoint project.</returns>
    /// <exception cref="InvalidOperationException">
    /// The endpoint asks for the database and the store is Cosmos DB, or in publish/deploy mode it names
    /// no endpoint while the stack uses Azure Service Bus.
    /// </exception>
    public static IResourceBuilder<DotnetProjectResource> AddEndpoint(
        this IResourceBuilder<NimBusResource> nimbus,
        string name,
        string projectPath,
        Action<NimBusReferenceOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(nimbus);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);

        // Check before the project is added, so a rejected endpoint leaves nothing behind.
        var options = ReferenceOptions(nimbus.Resource, name, hosted: [], configure);
        return Connect(nimbus.ApplicationBuilder.AddDotnetProject(name, projectPath), nimbus.Resource, options);
    }

    /// <summary>
    /// Connects an endpoint to the stack: passes the Service Bus as the <c>servicebus</c> connection
    /// string (read by <c>AddAzureServiceBusClient("servicebus")</c> and the SDK) and as
    /// <c>AzureWebJobsServiceBus</c> (read by <c>[ServiceBusTrigger]</c> functions), and waits until the
    /// topology is provisioned.
    /// </summary>
    /// <typeparam name="T">The endpoint's resource type: a project, Functions project, container or executable.</typeparam>
    /// <param name="builder">The endpoint.</param>
    /// <param name="nimbus">The NimBus stack.</param>
    /// <param name="configure">
    /// The endpoint the app hosts (<see cref="NimBusReferenceOptions.Endpoint"/>), which a deployment to
    /// Azure Service Bus needs, and extras such as <see cref="NimBusReferenceOptions.Database"/>.
    /// </param>
    /// <returns>The endpoint, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// The endpoint asks for the database and the store is Cosmos DB, or in publish/deploy mode it names
    /// no endpoint while the stack uses Azure Service Bus.
    /// </exception>
    public static IResourceBuilder<T> WithReference<T>(
        this IResourceBuilder<T> builder,
        IResourceBuilder<NimBusResource> nimbus,
        Action<NimBusReferenceOptions>? configure = null)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(nimbus);

        var hosted = nimbus.Resource.EndpointIds.GetValueOrDefault(builder.Resource, []);
        return Connect(builder, nimbus.Resource, ReferenceOptions(nimbus.Resource, builder.Resource.Name, hosted, configure));
    }

    /// <summary>Builds an endpoint's options and checks the stack can give it what they ask for.</summary>
    private static NimBusReferenceOptions ReferenceOptions(
        NimBusResource resource,
        string appName,
        IReadOnlyList<string> hosted,
        Action<NimBusReferenceOptions>? configure)
    {
        var options = new NimBusReferenceOptions();
        configure?.Invoke(options);
        if (options.IncludesDatabase)
            resource.EnsureValid(databaseConsumers: resource.DatabaseConsumers + 1);
        if (resource is { IsPublishMode: true, AzureServiceBus: not null })
            NimBusResource.EnsureNamesEndpoint(appName, [.. hosted, .. options.EndpointIds]);

        return options;
    }

    private static IResourceBuilder<T> Connect<T>(IResourceBuilder<T> builder, NimBusResource resource, NimBusReferenceOptions options)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        if (resource.IsPublishMode)
        {
            resource.EndpointIds[builder.Resource] = resource.EndpointIds.GetValueOrDefault(builder.Resource, [])
                .Union(options.EndpointIds, StringComparer.OrdinalIgnoreCase)
                .ToList();
            resource.WirePublishEndpointServiceBus(builder.Resource);
            builder.WithReferenceRelationship(resource);
            resource.Dependents.Add(builder.Resource);

            if (options.IncludesDatabase)
            {
                builder
                    .WithEnvironment(context => context.EnvironmentVariables["ConnectionStrings__nimbus"] = resource.Store.Resource)
                    .WaitFor(resource.Store);
                resource.DatabaseConsumers++;
            }

            return builder;
        }

        builder
            .WithEnvironment(context =>
            {
                resource.WriteServiceBus(context);
                if (options.IncludesDatabase)
                    context.EnvironmentVariables["ConnectionStrings__nimbus"] = resource.Store.Resource;
            })
            .WithReferenceRelationship(resource)
            .WaitForCompletion(resource.Topology);
        resource.Dependents.Add(builder.Resource);

        if (options.IncludesDatabase)
        {
            builder.WaitFor(resource.Store);
            resource.DatabaseConsumers++;
        }

        return builder;
    }

    /// <summary>The parent's dashboard state, from the Resolver's and the WebApp's.</summary>
    internal static ResourceStateSnapshot ParentState(string? resolverState, string? webAppState)
    {
        static bool Failed(string? state) =>
            state == KnownResourceStates.FailedToStart
            || state == KnownResourceStates.Exited
            || state == KnownResourceStates.Finished
            || state == KnownResourceStates.RuntimeUnhealthy;

        if (Failed(resolverState) || Failed(webAppState))
            return new ResourceStateSnapshot("Failed", KnownResourceStateStyles.Error);

        if (resolverState == KnownResourceStates.Running && webAppState == KnownResourceStates.Running)
            return new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success);

        return new ResourceStateSnapshot(KnownResourceStates.Starting, KnownResourceStateStyles.Info);
    }

    /// <summary>The console line <see cref="WithMcp"/> logs once the WebApp is ready.</summary>
    internal static string McpHint(string mcpUrl, bool fixedPort)
    {
        var hint = $"NimBus MCP: claude mcp add --transport http nimbus {mcpUrl}";
        return fixedPort
            ? hint
            : hint + " (the port changes every run; give the WebApp a fixed one with WithWebAppPorts(httpsPort: …) to keep this URL)";
    }

    private static void AddMcpUrl(NimBusResource resource, ResourceUrlsCallbackContext context)
    {
        if (resource.Mcp is null || context.GetEndpoint("https") is not { } https)
            return;

        context.Urls.Add(new ResourceUrlAnnotation { Url = $"{https.Url}/mcp", DisplayText = "MCP", Endpoint = https });
    }

    private static Task LogMcpHint(NimBusResource resource, ResourceReadyEvent readyEvent)
    {
        // The handler stays subscribed after WithWebApp(resource) replaces this WebApp; only the
        // current WebApp's readiness logs the hint.
        if (resource.Mcp is null || !ReferenceEquals(readyEvent.Resource, resource.WebApp.Resource))
            return Task.CompletedTask;

        var services = readyEvent.Services;
        var https = resource.WebAppEndpoint("https");
        var fixedPort = resource.WebApp.Resource.Annotations.OfType<EndpointAnnotation>()
            .Single(e => e.Name == "https").Port is not null;
        var hint = McpHint($"{https.Url}/mcp", fixedPort);

        var dashboardLog = services.GetRequiredService<ResourceLoggerService>().GetLogger(resource);
        var appHostLog = services.GetRequiredService<ILoggerFactory>().CreateLogger("NimBus.AspireHosting");
        LogHint(dashboardLog, hint);
        LogHint(appHostLog, hint);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{McpHint}")]
    private static partial void LogHint(ILogger logger, string mcpHint);

    private static async Task FollowChildrenAsync(
        NimBusResource resource,
        ResourceNotificationService notifications,
        CancellationToken cancellationToken)
    {
        string? resolverState = null;
        string? webAppState = null;
        try
        {
            await notifications.PublishUpdateAsync(resource, s => s with { State = ParentState(null, null) }).ConfigureAwait(false);
            await foreach (var update in notifications.WatchAsync(cancellationToken).ConfigureAwait(false))
            {
                if (ReferenceEquals(update.Resource, resource.Resolver.Resource))
                    resolverState = update.Snapshot.State?.Text;
                else if (ReferenceEquals(update.Resource, resource.WebApp.Resource))
                    webAppState = update.Snapshot.State?.Text;
                else
                    continue;

                var state = ParentState(resolverState, webAppState);
                await notifications.PublishUpdateAsync(resource, s => s with { State = state }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The AppHost is stopping.
        }
    }

    private static IResourceBuilder<T> AttachTopology<T>(IResourceBuilder<NimBusResource> nimbus, IResourceBuilder<T> topology)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        var resource = nimbus.Resource;
        return topology
            .WithParentRelationship(nimbus)
            .WithEnvironment(resource.WriteTopologyEnvironment)
            .WaitFor(resource.ServiceBus);
    }

    private static IResourceBuilder<T> AttachResolver<T>(IResourceBuilder<NimBusResource> nimbus, IResourceBuilder<T> resolver)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        var resource = nimbus.Resource;
        return resolver
            .WithParentRelationship(nimbus)
            .WithEnvironment(resource.WriteResolverEnvironment)
            .WaitFor(resource.ServiceBus)
            .WaitFor(resource.Store)
            .WaitForCompletion(resource.Topology);
    }

    private static IResourceBuilder<T> AttachWebApp<T>(IResourceBuilder<NimBusResource> nimbus, IResourceBuilder<T> webApp)
        where T : IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithWaitSupport
    {
        var resource = nimbus.Resource;
        var attached = webApp
            .WithParentRelationship(nimbus)
            .WithEnvironment(resource.WriteWebAppEnvironment)
            .WithUrls(context => AddMcpUrl(resource, context))
            .WaitFor(resource.ServiceBus)
            .WaitFor(resource.Store)
            .WaitForCompletion(resource.Topology)
            .OnResourceReady((_, readyEvent, _) => LogMcpHint(resource, readyEvent));
        // Identity's own database, when WithIdentity came first.
        resource.WaitForIdentityDatabase(webApp.Resource);
        return attached;
    }

    /// <summary>Attaches a child the developer gave, recording what the stack added to it.</summary>
    private static IResourceBuilder<IResourceWithEnvironment> Adopt<T>(
        NimBusResource resource,
        IResourceBuilder<T> child,
        Func<IResourceBuilder<T>> attach)
        where T : IResourceWithEnvironment
    {
        var before = child.Resource.Annotations.ToHashSet(ReferenceEqualityComparer.Instance);
        // Resources are classes, so the builder converts to the common child type.
        var attached = (IResourceBuilder<IResourceWithEnvironment>)attach();
        resource.AttachedAnnotations[child.Resource] =
            child.Resource.Annotations.Where(annotation => !before.Contains(annotation)).ToList();
        return attached;
    }

    private static (IResourceBuilder<AzureServiceBusResource> ServiceBus, List<IResource> Created)
        AddPublishServiceBus(IResourceBuilder<NimBusResource> nimbus)
    {
        var resource = nimbus.Resource;
        var created = Capture(resource.Builder, () =>
            resource.Builder.AddAzureServiceBus($"{resource.Name}-servicebus"),
            out var serviceBus);
        // Only treat the Service Bus resource itself as owned by the stack; AddAzureServiceBus may
        // also register the shared AzureEnvironmentResource, which belongs to the AppHost.
        var owned = created.Where(r => ReferenceEquals(r, serviceBus.Resource)).ToList();
        return (serviceBus, owned);
    }

    private static (IResourceBuilder<ExecutableResource> Emulator, IResourceBuilder<IResourceWithConnectionString> ConnectionString, List<IResource> Created)
        AddDefaultEmulator(IResourceBuilder<NimBusResource> nimbus, int? port)
    {
        var resource = nimbus.Resource;
        var created = Capture(resource.Builder, () =>
            resource.Builder.AddNimBusServiceBusEmulator($"{resource.Name}-servicebus", port, resource.Version),
            out var emulator);
        emulator.Emulator.WithParentRelationship(nimbus);
        emulator.ConnectionString.WithParentRelationship(nimbus);
        return (emulator.Emulator, emulator.ConnectionString, created);
    }

    private static (IResourceBuilder<IResourceWithConnectionString> Database, List<IResource> Created)
        AddDefaultSqlStore(IResourceBuilder<NimBusResource> nimbus)
    {
        var resource = nimbus.Resource;
        var created = Capture(resource.Builder, () =>
        {
            var server = resource.Builder.AddSqlServer($"{resource.Name}-sql").WithParentRelationship(nimbus);
            return server.AddDatabase($"{resource.Name}-db", databaseName: "nimbus");
        }, out var database);
        return (database, created);
    }

    /// <summary>Runs <paramref name="add"/> and returns every resource it added to the model.</summary>
    private static List<IResource> Capture<TResult>(IDistributedApplicationBuilder builder, Func<TResult> add, out TResult result)
    {
        var before = builder.Resources.ToHashSet();
        result = add();
        return builder.Resources.Where(resource => !before.Contains(resource)).ToList();
    }
}
