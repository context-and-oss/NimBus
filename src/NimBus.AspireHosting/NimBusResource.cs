using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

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
/// A complete local NimBus stack, added with <c>AddNimBus</c>: the Service Bus (emulator by
/// default), the message store (a SQL Server container by default), topology provisioning, the
/// Resolver and the WebApp. The resource runs nothing itself; it groups those children in the
/// dashboard and keeps them wired to each other.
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
        string? version)
        : base(name)
    {
        Builder = builder;
        PlatformAssemblyPath = platformAssemblyPath;
        PlatformType = platformType;
        Version = version;
    }

    /// <summary>The absolute path of the assembly that holds the platform catalog.</summary>
    public string PlatformAssemblyPath { get; }

    /// <summary>The full name of the platform catalog type.</summary>
    public string PlatformType { get; }

    /// <summary>The Service Bus (or emulator) connection string every NimBus process and endpoint uses.</summary>
    public IResourceBuilder<IResourceWithConnectionString> ServiceBus { get; internal set; } = null!;

    /// <summary>The message store's connection string: a SQL Server database or a Cosmos DB account.</summary>
    public IResourceBuilder<IResourceWithConnectionString> Store { get; internal set; } = null!;

    /// <summary>Which provider <see cref="Store"/> is.</summary>
    public NimBusStoreProvider StoreProvider { get; internal set; }

    /// <summary>Topology provisioning (<c>nb topology apply</c>), which runs once and exits.</summary>
    public IResourceBuilder<ExecutableResource> Topology { get; internal set; } = null!;

    /// <summary>The Resolver.</summary>
    public IResourceBuilder<ExecutableResource> Resolver { get; internal set; } = null!;

    /// <summary>The WebApp, with external <c>https</c> (the UI) and <c>http</c> endpoints.</summary>
    public IResourceBuilder<ExecutableResource> WebApp { get; internal set; } = null!;

    internal IDistributedApplicationBuilder Builder { get; }

    internal string? Version { get; }

    /// <summary>The emulator executable, while the Service Bus is the default emulator.</summary>
    internal IResourceBuilder<ExecutableResource>? Emulator { get; set; }

    /// <summary>The resources <c>AddNimBus</c> created for the current Service Bus; empty when the developer supplied it.</summary>
    internal List<IResource> DefaultServiceBusResources { get; set; } = [];

    /// <summary>The resources <c>AddNimBus</c> created for the current store; empty when the developer supplied it.</summary>
    internal List<IResource> DefaultStoreResources { get; set; } = [];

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
        context.EnvironmentVariables["NimBus__Alerts__Mail__WebAppUrl"] = WebApp.GetEndpoint("https");
    }

    internal void WriteResolverEnvironment(EnvironmentCallbackContext context)
    {
        WriteServiceBus(context);
        WriteStore(context);
        WriteAlertMail(context);
        // Live pages update through the WebApp's storage hook, for stores without a change feed.
        context.EnvironmentVariables["NimBus__Flow__WebAppUrl"] = WebApp.GetEndpoint("http");
    }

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
        }
        else
        {
            // Local sign-in bypass; the WebApp refuses it outside Development.
            context.EnvironmentVariables["EnableLocalDevAuthentication"] = "true";
        }

        Mcp?.Write(context);
    }

    /// <summary>
    /// Makes <paramref name="replacement"/> the Service Bus, removing the default emulator if
    /// <c>AddNimBus</c> created it.
    /// </summary>
    internal void SwapServiceBus(
        IResourceBuilder<IResourceWithConnectionString> replacement,
        List<IResource> replacementDefaults,
        IResourceBuilder<ExecutableResource>? emulator)
    {
        Swap(ServiceBus.Resource, DefaultServiceBusResources, replacement.Resource);
        ServiceBus = replacement;
        DefaultServiceBusResources = replacementDefaults;
        Emulator = emulator;
    }

    /// <summary>
    /// Makes <paramref name="replacement"/> the store, removing the default SQL Server container if
    /// <c>AddNimBus</c> created it.
    /// </summary>
    internal void SwapStore(
        IResourceBuilder<IResourceWithConnectionString> replacement,
        NimBusStoreProvider provider,
        List<IResource> replacementDefaults)
    {
        Swap(Store.Resource, DefaultStoreResources, replacement.Resource);
        Store = replacement;
        StoreProvider = provider;
        DefaultStoreResources = replacementDefaults;
    }

    private void Swap(IResource current, List<IResource> currentDefaults, IResource replacement)
    {
        if (ReferenceEquals(current, replacement))
            return;

        var removed = currentDefaults.Where(resource => !ReferenceEquals(resource, replacement)).ToHashSet();
        foreach (var resource in Builder.Resources)
        {
            if (removed.Contains(resource))
                continue;

            // A NimBus child or endpoint follows the swap. Any other resource that waited on a default
            // being removed follows it too, rather than waiting on a resource that no longer exists.
            var follows = Dependents.Contains(resource) || removed.Contains(current);
            var waits = resource.Annotations.OfType<WaitAnnotation>()
                .Where(wait => removed.Contains(wait.Resource) || (follows && ReferenceEquals(wait.Resource, current)))
                .ToList();
            foreach (var wait in waits)
            {
                resource.Annotations.Remove(wait);
                var movesToReplacement = ReferenceEquals(wait.Resource, current);
                var alreadyWaits = resource.Annotations.OfType<WaitAnnotation>()
                    .Any(existing => ReferenceEquals(existing.Resource, replacement));
                if (movesToReplacement && !alreadyWaits)
                    resource.Annotations.Add(new WaitAnnotation(replacement, wait.WaitType, wait.ExitCode));
            }
        }

        foreach (var resource in removed)
            Builder.Resources.Remove(resource);
    }

    /// <summary>Throws when the stack's settings cannot work together.</summary>
    internal void Validate()
    {
        if (DatabaseConsumers > 0 && StoreProvider == NimBusStoreProvider.CosmosDb)
        {
            throw new InvalidOperationException(
                $"An endpoint references the NimBus database of '{Name}' (WithReference(nimbus, o => o.Database())), " +
                "but its store is Cosmos DB. Give that endpoint its own SQL Server database instead.");
        }

        if (Identity is { Database: null } && StoreProvider == NimBusStoreProvider.CosmosDb)
        {
            throw new InvalidOperationException(
                $"NimBus Identity on '{Name}' needs a SQL Server database, and its store is Cosmos DB. " +
                "Pass one: WithIdentity(adminEmail, adminPassword, database).");
        }

        if (Mcp is { } mcp)
        {
            if (!mcp.UsesEntra && Identity is not null)
            {
                throw new InvalidOperationException(
                    $"WithMcp() on '{Name}' uses the local sign-in bypass, which WithIdentity() turns off, so the WebApp " +
                    "would start without /mcp. Use WithMcp(o => o.Entra(tenantId, clientId)) with Identity, or drop WithIdentity().");
            }

            if (mcp.UsesEntra && Identity is null)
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
