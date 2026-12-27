using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace NimBus.AspireHosting;

/// <summary>The message store a <see cref="NimBusResource"/> gives its Resolver and WebApp.</summary>
public enum NimBusStoreProvider
{
    /// <summary>SQL Server, the NimBus default provider.</summary>
    SqlServer,

    /// <summary>Azure Cosmos DB.</summary>
    CosmosDb,
}

/// <summary>
/// A complete NimBus stack, added with <c>AddNimBus</c>.
/// In local run mode (<c>aspire run</c>) it groups the Service Bus emulator, SQL Server container,
/// topology provisioning, Resolver and WebApp under one parent resource.
/// In publish/deploy mode (<c>aspire publish</c> / <c>aspire deploy</c>) it skips local-only
/// resources, binds the Azure Service Bus namespace as an existing resource for Managed Identity
/// RBAC, and contributes a deployment pipeline step that provisions the NimBus platform via
/// <c>nb setup</c>.
/// </summary>
/// <remarks>
/// Every setting that depends on the stack's configuration is written when a child's environment
/// is built, from the state held here. A later <c>With…</c> call only changes that state, so the
/// order of the calls does not matter.
/// </remarks>
public sealed class NimBusResource : Resource
{
    internal NimBusResource(
        string name,
        IDistributedApplicationBuilder builder,
        string platformAssemblyPath,
        string platformType,
        string? version,
        bool isPublishMode = false)
        : base(name)
    {
        Builder = builder;
        PlatformAssemblyPath = platformAssemblyPath;
        PlatformType = platformType;
        Version = version;
        IsPublishMode = isPublishMode;
    }

    /// <summary>The absolute path of the assembly that holds the platform catalog.</summary>
    public string PlatformAssemblyPath { get; }

    /// <summary>The full name of the platform catalog type.</summary>
    public string PlatformType { get; }

    /// <summary>
    /// <c>true</c> when the AppHost is running in publish or deploy mode (<c>aspire publish</c> /
    /// <c>aspire deploy</c>); <c>false</c> in local run mode (<c>aspire run</c>).
    /// </summary>
    public bool IsPublishMode { get; }

    /// <summary>
    /// Azure deployment options used by the <c>deploy-{name}-platform</c> pipeline step during
    /// <c>aspire deploy</c>, configured through <c>WithAzureDeployment</c>.
    /// </summary>
    public NimBusAzureDeploymentOptions AzureDeployment { get; internal set; } = new();

    /// <summary>The Service Bus (emulator in run mode, or Azure Service Bus in publish/deploy mode) every NimBus process and endpoint uses.</summary>
    public IResourceBuilder<IResourceWithConnectionString> ServiceBus { get; internal set; } = null!;

    /// <summary>
    /// The message store's connection string in run mode (a SQL Server database or Cosmos DB account),
    /// or an explicitly provided store resource in publish mode. <c>null</c> in publish mode when the
    /// NimBus platform's own Azure SQL / Cosmos store is provisioned by <c>nb setup</c>.
    /// </summary>
    public IResourceBuilder<IResourceWithConnectionString> Store { get; internal set; } = null!;

    /// <summary>Which provider <see cref="Store"/> (or the Azure deployment) uses.</summary>
    public NimBusStoreProvider StoreProvider { get; internal set; }

    /// <summary>
    /// Topology provisioning in run mode (<c>nb topology apply</c>, or the resource given to
    /// <c>WithTopology</c>). <c>null</c> in publish/deploy mode, where <c>nb setup</c> provisions
    /// topology as part of the platform deployment step.
    /// </summary>
    public IResourceBuilder<IResourceWithEnvironment> Topology { get; internal set; } = null!;

    /// <summary>
    /// The Resolver in run mode (the tool, or the resource given to <c>WithResolver</c>).
    /// <c>null</c> in publish/deploy mode, where <c>nb setup</c> deploys the Azure Functions Resolver.
    /// </summary>
    public IResourceBuilder<IResourceWithEnvironment> Resolver { get; internal set; } = null!;

    /// <summary>
    /// The WebApp in run mode (the tool, or the resource given to <c>WithWebApp</c>).
    /// <c>null</c> in publish/deploy mode, where <c>nb setup</c> deploys the App Service WebApp.
    /// </summary>
    public IResourceBuilder<IResourceWithEnvironment> WebApp { get; internal set; } = null!;

    internal IDistributedApplicationBuilder Builder { get; }

    internal string? Version { get; }

    /// <summary>The emulator executable, while the Service Bus is the default emulator (run mode only).</summary>
    internal IResourceBuilder<ExecutableResource>? Emulator { get; set; }

    /// <summary>The existing Azure Service Bus resource added in publish/deploy mode, while it is the active Service Bus.</summary>
    internal IResourceBuilder<AzureServiceBusResource>? AzureServiceBus { get; set; }

    /// <summary>Optional test hook overriding how the deployment pipeline step invokes <c>nb setup</c>.</summary>
    internal INimBusCliRunner? CliRunner { get; set; }

    /// <summary>Optional test hook overriding how the deployment pipeline reads resource group tags.</summary>
    internal IResourceGroupTagReader? ResourceGroupTagReader { get; set; }

    internal bool OwnsDefaultServiceBus =>
        AzureServiceBus is { } azureServiceBus && DefaultServiceBusResources.Contains(azureServiceBus.Resource);

    /// <summary>
    /// Service Bus annotations attached to publish-mode endpoints, so a subsequent <c>WithServiceBus</c>
    /// swap can replace them cleanly.
    /// </summary>
    internal Dictionary<IResource, List<IResourceAnnotation>> PublishEndpointServiceBusAnnotations { get; } = [];

    /// <summary>
    /// The NimBus endpoints each publish-mode app hosts, named with <see cref="NimBusReferenceOptions.Endpoint"/>;
    /// they decide which topics and subscriptions its identity gets roles on.
    /// </summary>
    internal Dictionary<IResource, List<string>> EndpointIds { get; } = [];

    /// <summary>The resources <c>AddNimBus</c> created for the current Service Bus; empty when the developer supplied it.</summary>
    internal List<IResource> DefaultServiceBusResources { get; set; } = [];

    /// <summary>The resources <c>AddNimBus</c> created for the current store; empty when the developer supplied it.</summary>
    internal List<IResource> DefaultStoreResources { get; set; } = [];

    /// <summary>
    /// The default SQL Server store a swap kept because Identity keeps its users in it;
    /// <c>WithSqlServerStore()</c> makes it the store again instead of adding a second one.
    /// </summary>
    internal (IResourceBuilder<IResourceWithConnectionString> Store, List<IResource> Created)? RetainedStore { get; set; }

    /// <summary>The tool children <c>AddNimBus</c> created; a child given with <c>With…(resource)</c> is not one.</summary>
    internal HashSet<IResource> OwnedChildren { get; } = [];

    /// <summary>
    /// What the stack added to each child the developer gave it, so a later swap can take it off
    /// again instead of removing the developer's resource.
    /// </summary>
    internal Dictionary<IResource, List<IResourceAnnotation>> AttachedAnnotations { get; } = [];

    /// <summary>The WebApp's fixed ports from <c>WithWebAppPorts</c>; <c>null</c> until it is called.</summary>
    internal (int? Https, int? Http)? WebAppPorts { get; set; }

    /// <summary>The ports a WebApp the developer gave had before the stack fixed them, to give back on a swap.</summary>
    internal Dictionary<EndpointAnnotation, int?> OriginalWebAppPorts { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The children and endpoints whose waits follow a swapped Service Bus or store.</summary>
    internal HashSet<IResource> Dependents { get; } = [];

    /// <summary>The operator MCP settings; <c>null</c> while MCP is off.</summary>
    internal NimBusMcpOptions? Mcp { get; set; }

    /// <summary>NimBus Identity sign-in; <c>null</c> while the local sign-in bypass is used.</summary>
    internal NimBusIdentitySettings? Identity { get; set; }

    /// <summary>The Mailpit container alert mail goes to; <c>null</c> while alert mail is off.</summary>
    internal IResourceBuilder<ContainerResource>? Mailpit { get; set; }

    /// <summary>How many endpoints asked for the NimBus database with <see cref="NimBusReferenceOptions.Database"/>.</summary>
    internal int DatabaseConsumers { get; set; }

    internal void WriteServiceBus(EnvironmentCallbackContext context)
    {
        var connection = ServiceBus.Resource;
        context.EnvironmentVariables["ConnectionStrings__servicebus"] = connection;
        context.EnvironmentVariables["AzureWebJobsServiceBus"] = connection;
    }

    internal void WriteStore(EnvironmentCallbackContext context)
    {
        // The provider is set explicitly: auto-detection prefers Cosmos when any Cosmos setting is present.
        if (StoreProvider == NimBusStoreProvider.SqlServer)
        {
            context.EnvironmentVariables["NimBus__StorageProvider"] = "sqlserver";
            context.EnvironmentVariables["ConnectionStrings__sqlserver"] = Store.Resource;
        }
        else
        {
            context.EnvironmentVariables["NimBus__StorageProvider"] = "cosmos";
            context.EnvironmentVariables["ConnectionStrings__cosmos"] = Store.Resource;
        }
    }

    internal void WriteAlertMail(EnvironmentCallbackContext context)
    {
        if (Mailpit is null)
            return;

        var smtp = Mailpit.GetEndpoint("smtp");
        context.EnvironmentVariables["NimBus__Alerts__Mail__Smtp__Host"] = smtp.Property(EndpointProperty.Host);
        context.EnvironmentVariables["NimBus__Alerts__Mail__Smtp__Port"] = smtp.Property(EndpointProperty.Port);
        context.EnvironmentVariables["NimBus__Alerts__Mail__Smtp__UseSsl"] = "false";
        context.EnvironmentVariables["NimBus__Alerts__Mail__From"] = "nimbus-alerts@nimbus.example";
        context.EnvironmentVariables["NimBus__Alerts__Mail__WebAppUrl"] = WebAppEndpoint("https");
    }

    internal void WriteResolverEnvironment(EnvironmentCallbackContext context)
    {
        WriteServiceBus(context);
        WriteStore(context);
        WriteAlertMail(context);
        // Live pages update through the WebApp's storage hook, for stores without a change feed.
        context.EnvironmentVariables["NimBus__Flow__WebAppUrl"] = WebAppEndpoint("http");
    }

    internal void WriteTopologyEnvironment(EnvironmentCallbackContext context)
    {
        // nb topology apply reads AzureServiceBus_ConnectionString; a provisioner of the developer's
        // own usually reads the servicebus connection string.
        WriteServiceBus(context);
        context.EnvironmentVariables["AzureServiceBus_ConnectionString"] = ServiceBus.Resource;
    }

    /// <summary>Makes <paramref name="webApp"/> wait for the database Identity was given, if any.</summary>
    internal void WaitForIdentityDatabase(IResource webApp)
    {
        if (Identity?.Database is not { } database)
            return;

        var alreadyWaits = webApp.Annotations.OfType<WaitAnnotation>()
            .Any(wait => ReferenceEquals(wait.Resource, database.Resource));
        if (!alreadyWaits)
            AddStackAnnotation(webApp, new WaitAnnotation(database.Resource, WaitType.WaitUntilHealthy));
    }

    /// <summary>Gives <paramref name="webApp"/> the ports <c>WithWebAppPorts</c> fixed, if it was called.</summary>
    internal void ApplyWebAppPorts(IResource webApp)
    {
        if (WebAppPorts is not { } ports)
            return;

        foreach (var (name, port) in new[] { ("https", ports.Https), ("http", ports.Http) })
        {
            var endpoint = webApp.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == name);
            if (AttachedAnnotations.ContainsKey(webApp))
                OriginalWebAppPorts.TryAdd(endpoint, endpoint.Port);
            endpoint.Port = port;
        }
    }

    /// <summary>
    /// Adds an annotation the stack owns; on a child the developer gave, it is recorded so a later
    /// swap takes it off again.
    /// </summary>
    private void AddStackAnnotation(IResource resource, IResourceAnnotation annotation)
    {
        resource.Annotations.Add(annotation);
        if (AttachedAnnotations.TryGetValue(resource, out var attached))
            attached.Add(annotation);
    }

    /// <summary>An endpoint of the current WebApp.</summary>
    internal EndpointReference WebAppEndpoint(string name) =>
        new((IResourceWithEndpoints)WebApp.Resource, name);

    internal void WriteWebAppEnvironment(EnvironmentCallbackContext context)
    {
        WriteServiceBus(context);
        WriteStore(context);
        WriteAlertMail(context);
        context.EnvironmentVariables["NimBus__PlatformType"] = PlatformType;
        context.EnvironmentVariables["NimBus__PlatformAssembly"] = PlatformAssemblyPath;

        if (Identity is { } identity)
        {
            context.EnvironmentVariables["NimBusIdentity__ConnectionString"] =
                (identity.Database ?? Store).Resource;
            context.EnvironmentVariables["NimBusIdentity__RequireEmailConfirmation"] = "false";
            context.EnvironmentVariables["NimBusIdentity__Bootstrap__Email"] = identity.AdminEmail;
            context.EnvironmentVariables["NimBusIdentity__Bootstrap__Password"] = identity.AdminPassword.Resource;
            // Explicitly off: a bypass left on by other configuration would win over Identity and Entra MCP.
            context.EnvironmentVariables["EnableLocalDevAuthentication"] = "false";
        }
        else
        {
            // Local sign-in bypass; the WebApp refuses it outside Development.
            context.EnvironmentVariables["EnableLocalDevAuthentication"] = "true";
        }

        Mcp?.Write(context);
    }

    /// <summary>
    /// Updates the <see cref="ExistingAzureResourceAnnotation"/> on the publish-mode Service Bus
    /// resource <c>AddNimBus</c> created so it always matches <see cref="AzureDeployment"/>. A Service
    /// Bus the developer passed in keeps the namespace they gave it.
    /// </summary>
    internal void RefreshExistingServiceBusAnnotation()
    {
        if (AzureServiceBus is not { } azureServiceBus || !DefaultServiceBusResources.Contains(azureServiceBus.Resource))
            return;

        var serviceBusName = AzureDeployment.ResolveEffectiveServiceBusNamespace(
            Builder.Configuration,
            PlatformType,
            Name,
            Builder.Environment.EnvironmentName);
        var resourceGroup = AzureDeployment.ResolveExplicitResourceGroup(Builder.Configuration);

        foreach (var existing in azureServiceBus.Resource.Annotations.OfType<ExistingAzureResourceAnnotation>().ToList())
            azureServiceBus.Resource.Annotations.Remove(existing);

        azureServiceBus.PublishAsExisting(serviceBusName, resourceGroup);
    }

    /// <summary>
    /// Wires a publish-mode endpoint to the stack's current Service Bus resource, recording the
    /// added annotations so a later <c>WithServiceBus</c> swap can replace them cleanly.
    /// </summary>
    internal void WirePublishEndpointServiceBus(IResource endpointResource)
    {
        if (PublishEndpointServiceBusAnnotations.Remove(endpointResource, out var previous))
        {
            foreach (var annotation in previous)
                endpointResource.Annotations.Remove(annotation);
        }

        var before = endpointResource.Annotations.ToHashSet(ReferenceEqualityComparer.Instance);
        if (AzureServiceBus is { } azureServiceBus)
        {
            var envBuilder = Builder.CreateResourceBuilder((IResourceWithEnvironment)endpointResource);
            envBuilder
                .WithReference(azureServiceBus, connectionName: "servicebus")
                // No role on the namespace. Without this, Aspire assigns its default there, Data Owner.
                // NimBusEndpointRoles adds the roles on the app's own topics and subscriptions.
                .WithRoleAssignments(azureServiceBus, Array.Empty<ServiceBusBuiltInRole>())
                .WithEnvironment("AzureWebJobsServiceBus__fullyQualifiedNamespace", azureServiceBus.Resource.HostName);
        }
        else
        {
            var envBuilder = Builder.CreateResourceBuilder((IResourceWithEnvironment)endpointResource);
            envBuilder.WithEnvironment(WriteServiceBus);
        }

        PublishEndpointServiceBusAnnotations[endpointResource] =
            endpointResource.Annotations.Where(a => !before.Contains(a)).ToList();
    }

    /// <summary>
    /// Throws when an app that deploys against Azure Service Bus names no endpoint: there is then no
    /// topic to scope its roles to, and a role on the namespace would reach every other endpoint.
    /// </summary>
    internal static void EnsureNamesEndpoint(string appName, IReadOnlyCollection<string> endpointIds)
    {
        if (endpointIds.Count > 0)
            return;

        throw new InvalidOperationException(
            $"'{appName}' does not say which NimBus endpoint it hosts, so its managed identity cannot be given Service Bus " +
            "roles on that endpoint's topic only. Name it by its id in the platform catalog: " +
            $"AddEndpoint(\"{appName}\", projectPath, o => o.Endpoint(\"BillingEndpoint\")), or " +
            "WithReference(nimbus, o => o.Endpoint(\"BillingEndpoint\")).");
    }

    /// <summary>
    /// Throws when <paramref name="serviceBus"/> is not an Azure Service Bus but leads to one: a topic,
    /// queue or subscription, or a connection string built from it. Aspire follows such a reference to
    /// the namespace and would assign every app its default role there, Data Owner.
    /// </summary>
    internal void EnsureNotIndirectAzureServiceBus(IResource serviceBus)
    {
        if (serviceBus is AzureServiceBusResource || FindAzureServiceBus(serviceBus, []) is not { } azure)
            return;

        throw new InvalidOperationException(
            $"'{serviceBus.Name}' refers to the Azure Service Bus '{azure.Name}'. " +
            $"Give '{Name}' the Service Bus itself, the resource AddAzureServiceBus(\"{azure.Name}\") returned.");
    }

    private static AzureServiceBusResource? FindAzureServiceBus(object value, HashSet<object> visited)
    {
        if (value is AzureServiceBusResource serviceBus)
            return serviceBus;
        if (!visited.Add(value))
            return null;

        // The same steps Aspire takes to find the Azure resources an app depends on.
        var references = new List<object>();
        if (value is IResourceBuilder<IResource> builder)
            references.Add(builder.Resource);
        if (value is IResourceWithParent { Parent: { } parent })
            references.Add(parent);
        if (value is IResourceWithConnectionString { ConnectionStringExpression: { } expression })
            references.Add(expression);
        if (value is IValueWithReferences withReferences)
            references.AddRange(withReferences.References);

        return references.Select(reference => FindAzureServiceBus(reference, visited)).FirstOrDefault(found => found is not null);
    }

    /// <summary>
    /// Makes <paramref name="replacement"/> the Service Bus, removing the default emulator (run mode)
    /// or default existing Azure Service Bus (publish mode) if <c>AddNimBus</c> created it.
    /// </summary>
    internal void SwapServiceBus(
        IResourceBuilder<IResourceWithConnectionString> replacement,
        List<IResource> replacementDefaults,
        IResourceBuilder<ExecutableResource>? emulator)
    {
        // Already the Service Bus: keep the resources AddNimBus owns for it.
        if (ReferenceEquals(ServiceBus.Resource, replacement.Resource))
            return;

        var azureServiceBus = replacement.Resource is AzureServiceBusResource azure ? Builder.CreateResourceBuilder(azure) : null;
        if (IsPublishMode)
        {
            EnsureNotIndirectAzureServiceBus(replacement.Resource);
            if (azureServiceBus is not null)
            {
                foreach (var app in PublishEndpointServiceBusAnnotations.Keys)
                    EnsureNamesEndpoint(app.Name, EndpointIds.GetValueOrDefault(app, []));
            }
        }

        Swap(ServiceBus.Resource, DefaultServiceBusResources, replacement.Resource);
        ServiceBus = replacement;
        DefaultServiceBusResources = replacementDefaults;
        Emulator = emulator;
        AzureServiceBus = azureServiceBus;

        if (IsPublishMode && PublishEndpointServiceBusAnnotations.Count > 0)
        {
            foreach (var endpoint in PublishEndpointServiceBusAnnotations.Keys.ToList())
                WirePublishEndpointServiceBus(endpoint);
        }
    }

    /// <summary>
    /// Makes <paramref name="replacement"/> the store, removing the default SQL Server container if
    /// <c>AddNimBus</c> created it.
    /// </summary>
    internal void SwapStore(
        IResourceBuilder<IResourceWithConnectionString>? replacement,
        NimBusStoreProvider provider,
        List<IResource> replacementDefaults)
    {
        if (Store is not null && replacement is not null && ReferenceEquals(Store.Resource, replacement.Resource))
        {
            // Already the store: keep the resources AddNimBus owns for it.
            StoreProvider = provider;
            return;
        }

        if (Store is not null && replacement is not null && Swap(Store.Resource, DefaultStoreResources, replacement.Resource))
            RetainedStore = (Store, DefaultStoreResources);

        Store = replacement!;
        StoreProvider = provider;
        DefaultStoreResources = replacementDefaults;
    }

    /// <summary>
    /// Makes <paramref name="replacement"/> a child in place of <paramref name="current"/>: removes
    /// <paramref name="current"/> when <c>AddNimBus</c> created it, or takes off what the stack added
    /// to it when the developer gave it, and points every wait on it at the replacement.
    /// </summary>
    internal void SwapChild(IResource current, IResource replacement)
    {
        var owned = OwnedChildren.Remove(current);
        if (!owned && AttachedAnnotations.Remove(current, out var attached))
        {
            foreach (var annotation in attached)
                current.Annotations.Remove(annotation);

            foreach (var endpoint in current.Annotations.OfType<EndpointAnnotation>())
            {
                if (OriginalWebAppPorts.Remove(endpoint, out var port))
                    endpoint.Port = port;
            }
        }

        Dependents.Remove(current);
        Dependents.Add(replacement);
        Swap(current, owned ? [current] : [], replacement);
    }

    /// <summary>
    /// Points every wait on <paramref name="current"/> (and on the defaults it removes) at
    /// <paramref name="replacement"/>, and removes the defaults <c>AddNimBus</c> created for
    /// <paramref name="current"/>.
    /// </summary>
    /// <returns><c>true</c> when the defaults stay because Identity keeps its users in them.</returns>
    private bool Swap(IResource current, List<IResource> currentDefaults, IResource replacement)
    {
        var identityDatabase = Identity?.Database?.Resource;
        var keepsDefaults = identityDatabase is not null && currentDefaults.Contains(identityDatabase);
        HashSet<IResource> removed = keepsDefaults
            ? []
            : currentDefaults.Where(resource => !ReferenceEquals(resource, replacement)).ToHashSet();

        foreach (var resource in Builder.Resources)
        {
            if (removed.Contains(resource))
                continue;

            // A NimBus child or endpoint follows the swap. Any other resource that waited on a default
            // being removed follows it too, rather than waiting on a resource that no longer exists.
            var follows = Dependents.Contains(resource) || removed.Contains(current);
            // The WebApp still needs the database Identity keeps its users in, alongside the new store.
            var keepsCurrentWait = WebApp is not null && ReferenceEquals(resource, WebApp.Resource) && ReferenceEquals(identityDatabase, current);
            var waits = resource.Annotations.OfType<WaitAnnotation>()
                .Where(wait => removed.Contains(wait.Resource) || (follows && ReferenceEquals(wait.Resource, current)))
                .ToList();
            AttachedAnnotations.TryGetValue(resource, out var attached);
            foreach (var wait in waits)
            {
                // A wait the stack added to a child the developer gave stays the stack's after the move.
                var stackOwned = attached?.Contains(wait) == true;
                if (!(keepsCurrentWait && ReferenceEquals(wait.Resource, current)))
                {
                    resource.Annotations.Remove(wait);
                    attached?.Remove(wait);
                }

                var alreadyWaits = resource.Annotations.OfType<WaitAnnotation>()
                    .Any(existing => ReferenceEquals(existing.Resource, replacement));
                if (alreadyWaits)
                    continue;

                var moved = new WaitAnnotation(replacement, wait.WaitType, wait.ExitCode);
                if (stackOwned)
                    AddStackAnnotation(resource, moved);
                else
                    resource.Annotations.Add(moved);
            }
        }

        foreach (var resource in removed)
            Builder.Resources.Remove(resource);
        UnregisterHealthChecks(removed);

        return keepsDefaults;
    }

    /// <summary>
    /// Removes the health checks of resources taken out of the model, so bringing a default back
    /// (which registers the same names again) does not fail with duplicate registrations.
    /// </summary>
    private void UnregisterHealthChecks(HashSet<IResource> removed)
    {
        var names = removed.SelectMany(resource => resource.Annotations.OfType<HealthCheckAnnotation>())
            .Select(check => check.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0)
            return;

        // Options callbacks run in registration order: after the checks being removed, before any
        // registered again later.
        Builder.Services.Configure<HealthCheckServiceOptions>(options =>
        {
            foreach (var registration in options.Registrations.Where(r => names.Contains(r.Name)).ToList())
                options.Registrations.Remove(registration);
        });
    }

    /// <summary>
    /// Throws when the stack's settings, with the proposed changes, cannot work together. The
    /// <c>With…</c> methods call it before changing anything, so a rejected call leaves the stack as
    /// it was.
    /// </summary>
    /// <param name="storeProvider">The proposed store provider, or <c>null</c> for the current one.</param>
    /// <param name="databaseConsumers">The proposed number of <c>Database()</c> endpoints, or <c>null</c> for the current one.</param>
    /// <param name="mcp">The proposed MCP settings, or <c>null</c> for the current ones.</param>
    /// <param name="identity">The proposed Identity settings, or <c>null</c> for the current ones.</param>
    internal void EnsureValid(
        NimBusStoreProvider? storeProvider = null,
        int? databaseConsumers = null,
        NimBusMcpOptions? mcp = null,
        NimBusIdentitySettings? identity = null,
        bool? hasStore = null)
    {
        var provider = storeProvider ?? StoreProvider;
        var consumers = databaseConsumers ?? DatabaseConsumers;
        var storePresent = hasStore ?? (Store is not null);
        mcp ??= Mcp;
        identity ??= Identity;

        if (consumers > 0 && provider == NimBusStoreProvider.CosmosDb)
        {
            throw new InvalidOperationException(
                $"An endpoint references the NimBus database of '{Name}' (WithReference(nimbus, o => o.Database())), " +
                "but its store is Cosmos DB. Give that endpoint its own SQL Server database instead.");
        }

        if (IsPublishMode && consumers > 0 && !storePresent)
        {
            throw new InvalidOperationException(
                $"An endpoint references the NimBus database of '{Name}' (WithReference(nimbus, o => o.Database())), " +
                "but in publish/deploy mode NimBus's Azure SQL database is private to the NimBus platform VNet. " +
                "Give that endpoint its own Azure SQL database, or pass an explicit database to WithSqlServerStore(database).");
        }

        if (identity is { Database: null } && provider == NimBusStoreProvider.CosmosDb)
        {
            throw new InvalidOperationException(
                $"NimBus Identity on '{Name}' needs a SQL Server database, and its store is Cosmos DB. " +
                "Pass one: WithIdentity(adminEmail, adminPassword, database).");
        }

        if (identity is { Database: { } database } && !Builder.Resources.Contains(database.Resource))
        {
            throw new InvalidOperationException(
                $"The Identity database '{database.Resource.Name}' of '{Name}' is no longer in the app model; " +
                "a store swap removed it. Call WithIdentity(...) before swapping the store, or pass a database you added yourself.");
        }

        if (mcp is not null)
        {
            if (!mcp.UsesEntra && identity is not null)
            {
                throw new InvalidOperationException(
                    $"WithMcp() on '{Name}' uses the local sign-in bypass, which WithIdentity() turns off, so the WebApp " +
                    "would start without /mcp. Use WithMcp(o => o.Entra(tenantId, clientId)) with Identity, or drop WithIdentity().");
            }

            if (mcp.UsesEntra && identity is null)
            {
                throw new InvalidOperationException(
                    $"WithMcp(o => o.Entra(...)) on '{Name}' has no effect under the local sign-in bypass, which the WebApp " +
                    "prefers whenever it is on. Add WithIdentity(...) to sign in with Identity and serve /mcp through Entra, or use WithMcp().");
            }

            if (mcp.AgentKeysAllowed && !mcp.UsesEntra)
            {
                throw new InvalidOperationException(
                    $"AllowAgentKeys() on '{Name}' needs Entra MCP: the WebApp accepts agent keys on /mcp only in Entra mode.");
            }
        }
    }
}

/// <summary>NimBus Identity sign-in settings for the WebApp.</summary>
internal sealed record NimBusIdentitySettings(
    string AdminEmail,
    IResourceBuilder<ParameterResource> AdminPassword,
    IResourceBuilder<IResourceWithConnectionString>? Database);
