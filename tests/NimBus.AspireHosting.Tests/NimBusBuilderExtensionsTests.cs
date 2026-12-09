#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.AspireHosting.Tests;

/// <summary>
/// The app model <c>AddNimBus</c> builds: the children it adds, how they are wired, what
/// <c>WithMcp</c> and the other options change, and what an endpoint gets from it.
/// </summary>
[TestClass]
public sealed class NimBusBuilderExtensionsTests
{
    private const string PlatformAssembly = @"C:\repo\Contracts\bin\Debug\net10.0\Acme.Contracts.dll";
    private const string PlatformType = "Acme.Contracts.AcmePlatform";

    [TestMethod]
    public void AddNimBus_AddsTheStackAsChildrenOfOneParent()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder);

        var names = builder.Resources.Select(r => r.Name).ToHashSet();
        foreach (var expected in new[]
                 {
                     "nimbus", "nimbus-servicebus", "nimbus-servicebus-emulator", "nimbus-sql", "nimbus-db",
                     "nimbus-topology", "nimbus-resolver", "nimbus-webapp",
                 })
        {
            Assert.Contains(expected, names);
        }

        foreach (var child in new[] { "nimbus-servicebus-emulator", "nimbus-sql", "nimbus-topology", "nimbus-resolver", "nimbus-webapp" })
        {
            Assert.IsTrue(IsChildOf(Resource(builder, child), nimbus.Resource), $"{child} should be grouped under nimbus.");
        }

        Assert.IsTrue(
            nimbus.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Any(),
            "The parent runs nothing and must stay out of the manifest.");
    }

    [TestMethod]
    public async Task AddNimBus_GivesTheResolverAndWebAppTheSameServiceBusAndStore()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder);

        foreach (var runtime in new[] { nimbus.Resource.Resolver.Resource, nimbus.Resource.WebApp.Resource })
        {
            var environment = await AppModel.EnvironmentOf(runtime);
            Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["ConnectionStrings__servicebus"]);
            Assert.AreEqual("sqlserver", environment["NimBus__StorageProvider"]);
            Assert.AreEqual("{nimbus-db.connectionString}", environment["ConnectionStrings__sqlserver"]);
            Assert.IsTrue(AppModel.WaitsFor(runtime, "nimbus-servicebus"));
            Assert.IsTrue(AppModel.WaitsFor(runtime, "nimbus-db"));
            Assert.IsTrue(WaitsForCompletion(runtime, "nimbus-topology"));
        }

        var resolver = await AppModel.EnvironmentOf(nimbus.Resource.Resolver.Resource);
        Assert.AreEqual("{nimbus-webapp.bindings.http.url}", resolver["NimBus__Flow__WebAppUrl"]);

        var webApp = await AppModel.EnvironmentOf(nimbus.Resource.WebApp.Resource);
        Assert.AreEqual(PlatformType, webApp["NimBus__PlatformType"]);
        Assert.AreEqual(PlatformAssembly, webApp["NimBus__PlatformAssembly"]);
        Assert.AreEqual("true", webApp["EnableLocalDevAuthentication"]);
    }

    [TestMethod]
    public async Task AddNimBus_RunsEveryToolAtTheGivenVersion_AndProvisionsThePlatform()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType, version: "6.0.0-preview.1");

        CollectionAssert.Contains(await AppModel.ArgsOf(nimbus.Resource.WebApp.Resource), "Akaule.NimBus.WebApp@6.0.0-preview.1");
        CollectionAssert.Contains(await AppModel.ArgsOf(nimbus.Resource.Resolver.Resource), "Akaule.NimBus.Resolver.Host@6.0.0-preview.1");
        CollectionAssert.Contains(await AppModel.ArgsOf(Resource(builder, "nimbus-servicebus-emulator")), "Akaule.NimBus.ServiceBusEmulator@6.0.0-preview.1");
        CollectionAssert.AreEqual(
            new[] { "tool", "exec", "Akaule.NimBus.CommandLine@6.0.0-preview.1", "--", "topology", "apply", "--assembly", PlatformAssembly, "--platform", PlatformType },
            await AppModel.ArgsOf(nimbus.Resource.Topology.Resource));
        var topology = await AppModel.EnvironmentOf(nimbus.Resource.Topology.Resource);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", topology["AzureServiceBus_ConnectionString"]);
    }

    [TestMethod]
    public void AddNimBus_OfAPlatformType_ReadsItsAssemblyAndName()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = builder.AddNimBus<SamplePlatform>();

        Assert.AreEqual("nimbus", nimbus.Resource.Name);
        Assert.AreEqual(typeof(SamplePlatform).FullName, nimbus.Resource.PlatformType);
        Assert.AreEqual(typeof(SamplePlatform).Assembly.Location, nimbus.Resource.PlatformAssemblyPath);
    }

    [TestMethod]
    public async Task WithoutWithMcp_TheWebAppHasNoMcpSettings()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder);

        var environment = await AppModel.EnvironmentOf(nimbus.Resource.WebApp.Resource);
        Assert.IsFalse(environment.Keys.Any(key => key.StartsWith("NimBus__Mcp__", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task WithMcp_TurnsOnLocalDevelopmentMcp_AndShowsItsUrl()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder).WithMcp();

        var environment = await AppModel.EnvironmentOf(nimbus.Resource.WebApp.Resource);
        Assert.AreEqual("true", environment["NimBus__Mcp__EnableForLocalDevelopment"]);
        Assert.IsFalse(environment.ContainsKey("NimBus__Mcp__Enabled"));
        Assert.AreEqual("true", environment["EnableLocalDevAuthentication"]);

        var urls = await UrlsOf(nimbus.Resource.WebApp.Resource, httpsPort: 18443);
        var mcp = urls.Single(url => url.DisplayText == "MCP");
        Assert.AreEqual("https://localhost:18443/mcp", mcp.Url);
    }

    [TestMethod]
    public async Task WithoutWithMcp_TheDashboardShowsNoMcpUrl()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder);

        var urls = await UrlsOf(nimbus.Resource.WebApp.Resource, httpsPort: 18443);
        Assert.IsFalse(urls.Any(url => url.DisplayText == "MCP"));
    }

    [TestMethod]
    public async Task WithMcpEntra_UnderIdentity_ConfiguresEntraInsteadOfLocalMode()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var password = builder.AddParameter("admin-password", secret: true);
        var tenant = builder.AddParameter("mcp-tenant");
        var client = builder.AddParameter("mcp-client");

        var nimbus = AddStack(builder)
            .WithIdentity("admin@local", password)
            .WithMcp(o => o.Entra(tenant, client).Scopes("nimbus.observe").AllowAgentKeys().AllowedOrigins("https://agents.example"));

        var environment = await AppModel.EnvironmentOf(nimbus.Resource.WebApp.Resource);
        Assert.AreEqual("true", environment["NimBus__Mcp__Enabled"]);
        Assert.AreEqual("{mcp-tenant.value}", environment["NimBus__Mcp__Entra__TenantId"]);
        Assert.AreEqual("{mcp-client.value}", environment["NimBus__Mcp__Entra__ClientId"]);
        Assert.AreEqual("nimbus.observe", environment["NimBus__Mcp__Entra__Scopes__0"]);
        Assert.AreEqual("true", environment["NimBus__Mcp__AgentKeys__Enabled"]);
        Assert.AreEqual("https://agents.example", environment["NimBus__Mcp__AllowedOrigins__0"]);
        Assert.IsFalse(environment.ContainsKey("NimBus__Mcp__EnableForLocalDevelopment"));

        // Identity switches the sign-in bypass off explicitly, so no other setting can leave it on, and
        // keeps its users in the stack's SQL database.
        Assert.AreEqual("false", environment["EnableLocalDevAuthentication"]);
        Assert.AreEqual("{nimbus-db.connectionString}", environment["NimBusIdentity__ConnectionString"]);
        Assert.AreEqual("admin@local", environment["NimBusIdentity__Bootstrap__Email"]);
        Assert.AreEqual("{admin-password.value}", environment["NimBusIdentity__Bootstrap__Password"]);
    }

    [TestMethod]
    public void LocalMcp_AndIdentity_CannotBeCombined_InEitherOrder()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var password = builder.AddParameter("admin-password", secret: true);

        var mcpFirst = builder.AddNimBus("first", PlatformAssembly, PlatformType).WithMcp();
        Assert.ThrowsExactly<InvalidOperationException>(() => mcpFirst.WithIdentity("admin@local", password));

        var identityFirst = builder.AddNimBus("second", PlatformAssembly, PlatformType).WithIdentity("admin@local", password);
        Assert.ThrowsExactly<InvalidOperationException>(() => identityFirst.WithMcp());
    }

    [TestMethod]
    public void EntraMcp_NeedsIdentity_AndAgentKeysNeedEntra()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var tenant = builder.AddParameter("mcp-tenant");
        var client = builder.AddParameter("mcp-client");
        var nimbus = AddStack(builder);

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithMcp(o => o.Entra(tenant, client)));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithMcp(o => o.AllowAgentKeys()));
    }

    [TestMethod]
    public async Task WithServiceBus_ReplacesTheEmulator_AndNothingWaitsForIt()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var serviceBus = builder.AddConnectionString("servicebus");

        var nimbus = AddStack(builder).WithServiceBus(serviceBus);

        Assert.IsFalse(builder.Resources.Any(r => r.Name is "nimbus-servicebus" or "nimbus-servicebus-emulator"));
        Assert.IsFalse(builder.Resources.Any(r => r.Annotations.OfType<WaitAnnotation>().Any(w => w.Resource.Name.StartsWith("nimbus-servicebus", StringComparison.Ordinal))));
        foreach (var child in new[] { nimbus.Resource.Topology.Resource, nimbus.Resource.Resolver.Resource, nimbus.Resource.WebApp.Resource })
        {
            Assert.IsTrue(AppModel.WaitsFor(child, "servicebus"), $"{child.Name} should wait for the replacement.");
        }

        var topology = await AppModel.EnvironmentOf(nimbus.Resource.Topology.Resource);
        Assert.AreEqual("{servicebus.connectionString}", topology["AzureServiceBus_ConnectionString"]);
        var resolver = await AppModel.EnvironmentOf(nimbus.Resource.Resolver.Resource);
        Assert.AreEqual("{servicebus.connectionString}", resolver["ConnectionStrings__servicebus"]);
    }

    [TestMethod]
    public void WithServiceBusEmulator_BringsTheEmulatorBack_WithAFixedPort()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var serviceBus = builder.AddConnectionString("servicebus");

        var nimbus = AddStack(builder).WithServiceBus(serviceBus).WithServiceBusEmulator(port: 5672);

        var emulator = Resource(builder, "nimbus-servicebus-emulator");
        Assert.AreEqual(5672, emulator.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == "tcp").Port);
        Assert.IsTrue(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "nimbus-servicebus"));
        Assert.IsFalse(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "servicebus"));
        Assert.IsTrue(builder.Resources.Any(r => r.Name == "servicebus"), "A resource the developer added is never removed.");
    }

    [TestMethod]
    public async Task WithCosmosStore_RemovesTheSqlContainer_AndSwitchesBothRuntimes()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var cosmos = builder.AddConnectionString("cosmos");

        var nimbus = AddStack(builder).WithCosmosStore(cosmos);

        Assert.IsFalse(builder.Resources.Any(r => r.Name.StartsWith("nimbus-sql", StringComparison.Ordinal) || r.Name == "nimbus-db"));
        Assert.AreEqual(NimBusStoreProvider.CosmosDb, nimbus.Resource.StoreProvider);
        foreach (var runtime in new[] { nimbus.Resource.Resolver.Resource, nimbus.Resource.WebApp.Resource })
        {
            var environment = await AppModel.EnvironmentOf(runtime);
            Assert.AreEqual("cosmos", environment["NimBus__StorageProvider"]);
            Assert.AreEqual("{cosmos.connectionString}", environment["ConnectionStrings__cosmos"]);
            Assert.IsFalse(environment.ContainsKey("ConnectionStrings__sqlserver"));
            Assert.IsTrue(AppModel.WaitsFor(runtime, "cosmos"));
            Assert.IsFalse(AppModel.WaitsFor(runtime, "nimbus-db"));
        }
    }

    [TestMethod]
    public void WithSqlServerStore_OfAnExistingDatabase_KeepsTheCosmosResourceItReplaces()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var cosmos = builder.AddConnectionString("cosmos");
        var database = builder.AddConnectionString("shared-db");

        var nimbus = AddStack(builder).WithCosmosStore(cosmos).WithSqlServerStore(database);

        Assert.IsTrue(builder.Resources.Any(r => r.Name == "cosmos"));
        Assert.AreEqual(NimBusStoreProvider.SqlServer, nimbus.Resource.StoreProvider);
        Assert.IsTrue(AppModel.WaitsFor(nimbus.Resource.WebApp.Resource, "shared-db"));
        Assert.IsFalse(AppModel.WaitsFor(nimbus.Resource.WebApp.Resource, "cosmos"));
    }

    [TestMethod]
    public async Task IdentityOnTheDefaultDatabase_KeepsIt_WhenTheStoreMovesToCosmos()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var password = builder.AddParameter("admin-password", secret: true);
        var cosmos = builder.AddConnectionString("cosmos");
        var nimbus = AddStack(builder);

        nimbus.WithIdentity("admin@local", password, nimbus.Resource.Store).WithCosmosStore(cosmos);

        Assert.IsTrue(builder.Resources.Any(r => r.Name == "nimbus-sql"), "Identity's SQL Server stays.");
        Assert.IsTrue(builder.Resources.Any(r => r.Name == "nimbus-db"), "Identity's database stays.");
        var webApp = await AppModel.EnvironmentOf(nimbus.Resource.WebApp.Resource);
        Assert.AreEqual("cosmos", webApp["NimBus__StorageProvider"]);
        Assert.AreEqual("{nimbus-db.connectionString}", webApp["NimBusIdentity__ConnectionString"]);
        Assert.IsTrue(AppModel.WaitsFor(nimbus.Resource.WebApp.Resource, "nimbus-db"), "The WebApp still waits for Identity's database.");
        Assert.IsTrue(AppModel.WaitsFor(nimbus.Resource.WebApp.Resource, "cosmos"));
        Assert.IsFalse(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "nimbus-db"), "The Resolver only needs the store.");

        // Back to the default SQL store: the kept container becomes the store again, not a second one.
        nimbus.WithSqlServerStore();

        Assert.AreEqual(1, builder.Resources.Count(r => r.Name == "nimbus-sql"));
        Assert.AreEqual(NimBusStoreProvider.SqlServer, nimbus.Resource.StoreProvider);
        Assert.IsTrue(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "nimbus-db"));
        Assert.IsFalse(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "cosmos"));
    }

    [TestMethod]
    public async Task ARejectedCall_LeavesTheStackAsItWas()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var password = builder.AddParameter("admin-password", secret: true);
        var tenant = builder.AddParameter("mcp-tenant");
        var client = builder.AddParameter("mcp-client");
        var cosmos = builder.AddConnectionString("cosmos");
        var nimbus = AddStack(builder).WithMcp();
        builder.AddExecutable("billing", "dotnet", ".").WithReference(nimbus, o => o.Database());

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithCosmosStore(cosmos));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithIdentity("admin@local", password));
        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithMcp(o => o.Entra(tenant, client)));

        Assert.AreEqual(NimBusStoreProvider.SqlServer, nimbus.Resource.StoreProvider);
        Assert.IsTrue(builder.Resources.Any(r => r.Name == "nimbus-db"), "The SQL store was not removed.");
        Assert.IsTrue(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "nimbus-db"));
        Assert.IsFalse(AppModel.WaitsFor(nimbus.Resource.Resolver.Resource, "cosmos"));
        var webApp = await AppModel.EnvironmentOf(nimbus.Resource.WebApp.Resource);
        Assert.AreEqual("true", webApp["EnableLocalDevAuthentication"], "Identity was not applied.");
        Assert.AreEqual("true", webApp["NimBus__Mcp__EnableForLocalDevelopment"], "Local MCP was kept.");
        Assert.IsFalse(webApp.ContainsKey("NimBus__Mcp__Entra__TenantId"));
    }

    [TestMethod]
    public void ARejectedEndpoint_IsNotAddedOrConnected()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var cosmos = builder.AddConnectionString("cosmos");
        var nimbus = AddStack(builder).WithCosmosStore(cosmos);
        var executable = builder.AddExecutable("reporting", "dotnet", ".");

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.AddEndpoint("billing", "../Billing/Billing.csproj", o => o.Database()));
        Assert.ThrowsExactly<InvalidOperationException>(() => executable.WithReference(nimbus, o => o.Database()));

        Assert.IsFalse(builder.Resources.Any(r => r.Name == "billing"));
        Assert.IsFalse(executable.Resource.Annotations.OfType<WaitAnnotation>().Any());
        Assert.IsFalse(executable.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>().Any());
        Assert.AreEqual(0, nimbus.Resource.DatabaseConsumers);
    }

    [TestMethod]
    public void ReapplyingTheCurrentServiceBusOrStore_KeepsTheDefaults()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var cosmos = builder.AddConnectionString("cosmos");
        var nimbus = AddStack(builder);

        nimbus.WithServiceBus(nimbus.Resource.ServiceBus).WithServiceBusEmulator(port: 5672);
        nimbus.WithSqlServerStore(nimbus.Resource.Store).WithCosmosStore(cosmos);

        var emulator = builder.Resources.Single(r => r.Name == "nimbus-servicebus-emulator");
        Assert.AreEqual(5672, emulator.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == "tcp").Port);
        Assert.IsFalse(
            builder.Resources.Any(r => r.Name is "nimbus-sql" or "nimbus-db"),
            "The default SQL Server still belonged to the stack, so the Cosmos swap removed it.");
    }

    [TestMethod]
    public void ASwap_MovesAWaitOnTheDefaultServer_ToTheReplacement()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        var server = builder.CreateResourceBuilder(Resource(builder, "nimbus-sql"));
        var reporting = builder.AddExecutable("reporting", "dotnet", ".").WaitForCompletion(server);
        var database = builder.AddConnectionString("shared-db");

        nimbus.WithSqlServerStore(database);

        Assert.IsFalse(AppModel.WaitsFor(reporting.Resource, "nimbus-sql"));
        Assert.IsTrue(WaitsForCompletion(reporting.Resource, "shared-db"), "The wait moves with its wait type.");
    }

    [TestMethod]
    public void TheSpecsFullExample_Builds()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var sbConnection = builder.AddConnectionString("servicebus");
        var cosmos = builder.AddConnectionString("cosmos");

        var nimbus = builder.AddNimBus<SamplePlatform>("nimbus")
            .WithServiceBus(sbConnection)
            .WithCosmosStore(cosmos)
            .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
            .WithAlertMail()
            .WithMcp();

        var adapter = builder.AddExecutable("erp-adapter", "func", ".").WithReference(nimbus);

        Assert.IsTrue(WaitsForCompletion(adapter.Resource, "nimbus-topology"));
        Assert.IsFalse(builder.Resources.Any(r => r.Name is "nimbus-servicebus" or "nimbus-sql" or "nimbus-db"));
    }

    [TestMethod]
    public async Task WithTopology_AdoptsAProvisioner_AndEverythingWaitsForIt()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        var endpoint = builder.AddExecutable("billing", "dotnet", ".").WithReference(nimbus);
        var provisioner = builder.AddExecutable("provisioner", "dotnet", ".");

        nimbus.WithTopology(provisioner);

        Assert.IsFalse(builder.Resources.Any(r => r.Name == "nimbus-topology"), "The tool it replaces is removed.");
        Assert.AreSame(provisioner.Resource, nimbus.Resource.Topology.Resource);
        Assert.IsTrue(IsChildOf(provisioner.Resource, nimbus.Resource));
        Assert.IsTrue(AppModel.WaitsFor(provisioner.Resource, "nimbus-servicebus"));
        foreach (var waiter in new[] { nimbus.Resource.WebApp.Resource, nimbus.Resource.Resolver.Resource, endpoint.Resource })
        {
            Assert.IsTrue(WaitsForCompletion(waiter, "provisioner"), $"{waiter.Name} should wait for the provisioner.");
            Assert.IsFalse(AppModel.WaitsFor(waiter, "nimbus-topology"));
        }

        var environment = await AppModel.EnvironmentOf(provisioner.Resource);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["ConnectionStrings__servicebus"]);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["AzureServiceBus_ConnectionString"]);
    }

    [TestMethod]
    public async Task WithResolver_AdoptsAProject_KeepingItsName()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        // A ProjectResource, like the Azure Functions Resolver, is not an executable.
        var resolver = builder.AddResource(new ProjectResource("resolver"));

        nimbus.WithResolver(resolver);

        Assert.IsFalse(builder.Resources.Any(r => r.Name == "nimbus-resolver"));
        Assert.IsTrue(IsChildOf(resolver.Resource, nimbus.Resource));
        Assert.IsTrue(AppModel.WaitsFor(resolver.Resource, "nimbus-servicebus"));
        Assert.IsTrue(AppModel.WaitsFor(resolver.Resource, "nimbus-db"));
        Assert.IsTrue(WaitsForCompletion(resolver.Resource, "nimbus-topology"));

        var environment = await AppModel.EnvironmentOf(resolver.Resource);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["AzureWebJobsServiceBus"]);
        Assert.AreEqual("{nimbus-db.connectionString}", environment["ConnectionStrings__sqlserver"]);
        Assert.AreEqual("{nimbus-webapp.bindings.http.url}", environment["NimBus__Flow__WebAppUrl"]);
    }

    [TestMethod]
    public async Task WithWebApp_AdoptsAProject_AndTheResolverAndMcpFollowIt()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var webApp = builder.AddResource(new ProjectResource("nimbus-ops"))
            .WithHttpsEndpoint(name: "https")
            .WithHttpEndpoint(name: "http");

        var nimbus = AddStack(builder).WithMcp().WithWebApp(webApp).WithWebAppPorts(httpsPort: 18443, httpPort: 18080);

        Assert.IsFalse(builder.Resources.Any(r => r.Name == "nimbus-webapp"));
        Assert.IsTrue(IsChildOf(webApp.Resource, nimbus.Resource));
        Assert.IsTrue(WaitsForCompletion(webApp.Resource, "nimbus-topology"));
        Assert.AreEqual(18443, webApp.Resource.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == "https").Port);

        var environment = await AppModel.EnvironmentOf(webApp.Resource);
        Assert.AreEqual(PlatformType, environment["NimBus__PlatformType"]);
        Assert.AreEqual("true", environment["NimBus__Mcp__EnableForLocalDevelopment"]);
        Assert.AreEqual("true", environment["EnableLocalDevAuthentication"]);
        var resolver = await AppModel.EnvironmentOf(nimbus.Resource.Resolver.Resource);
        Assert.AreEqual("{nimbus-ops.bindings.http.url}", resolver["NimBus__Flow__WebAppUrl"]);

        var urls = await UrlsOf(webApp.Resource, httpsPort: 18443);
        Assert.IsTrue(urls.Any(url => url.DisplayText == "MCP" && url.Url == "https://localhost:18443/mcp"));
    }

    [TestMethod]
    public void WithWebApp_NeedsHttpsAndHttpEndpoints()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        var webApp = builder.AddExecutable("nimbus-ops", "dotnet", ".").WithHttpEndpoint(name: "http");

        Assert.ThrowsExactly<InvalidOperationException>(() => nimbus.WithWebApp(webApp));

        Assert.IsTrue(builder.Resources.Any(r => r.Name == "nimbus-webapp"), "A rejected WebApp changes nothing.");
        Assert.IsFalse(IsChildOf(webApp.Resource, nimbus.Resource));
    }

    [TestMethod]
    public void ReplacingAnAdoptedChild_TakesTheStackOffIt_AndKeepsIt()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        var first = builder.AddExecutable("resolver-a", "dotnet", ".");
        var annotationsBefore = first.Resource.Annotations.Count;
        var second = builder.AddExecutable("resolver-b", "dotnet", ".");

        nimbus.WithResolver(first).WithResolver(second);

        Assert.IsTrue(builder.Resources.Contains(first.Resource), "A resource the developer added is never removed.");
        Assert.AreEqual(annotationsBefore, first.Resource.Annotations.Count, "Everything the stack added to it is gone.");
        Assert.IsTrue(IsChildOf(second.Resource, nimbus.Resource));
    }

    [TestMethod]
    public void AnAdoptedWebApp_WaitsForIdentitysDatabase()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var password = builder.AddParameter("admin-password", secret: true);
        var identityDb = builder.AddConnectionString("identity-db");
        var webApp = builder.AddResource(new ProjectResource("nimbus-ops"))
            .WithHttpsEndpoint(name: "https")
            .WithHttpEndpoint(name: "http");

        AddStack(builder).WithIdentity("admin@local", password, identityDb).WithWebApp(webApp);

        Assert.IsTrue(AppModel.WaitsFor(webApp.Resource, "identity-db"));
    }

    [TestMethod]
    public void BringingBackTheDefaults_RegistersEachHealthCheckOnce()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var serviceBus = builder.AddConnectionString("servicebus");
        var cosmos = builder.AddConnectionString("cosmos");

        AddStack(builder)
            .WithServiceBus(serviceBus).WithServiceBusEmulator(port: 5672)
            .WithCosmosStore(cosmos).WithSqlServerStore();

        using var app = builder.Build();
        // Resolving the service builds its options, which throws on duplicate names.
        _ = app.Services.GetRequiredService<HealthCheckService>();
        var names = app.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Select(r => r.Name).ToList();
        foreach (var check in new[] { "nimbus-servicebus-emulator-readiness", "nimbus-sql_check", "nimbus-db_check" })
        {
            Assert.AreEqual(1, names.Count(name => name == check), $"{check} should be registered once.");
        }
    }

    [TestMethod]
    public void WithWebAppPorts_FollowsTheWebApp_WhicheverComesFirst()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var first = builder.AddResource(new ProjectResource("ops-a")).WithHttpsEndpoint(name: "https", port: 7001).WithHttpEndpoint(name: "http");
        var second = builder.AddResource(new ProjectResource("ops-b")).WithHttpsEndpoint(name: "https").WithHttpEndpoint(name: "http");

        AddStack(builder).WithWebAppPorts(httpsPort: 18443, httpPort: 18080).WithWebApp(first).WithWebApp(second);

        Assert.AreEqual(18443, Endpoint(second.Resource, "https").Port);
        Assert.AreEqual(18080, Endpoint(second.Resource, "http").Port);
        Assert.AreEqual(7001, Endpoint(first.Resource, "https").Port, "A replaced WebApp gets its own port back.");
        Assert.IsNull(Endpoint(first.Resource, "http").Port);
    }

    [TestMethod]
    public async Task AReplacedWebApp_NoLongerLogsTheMcpHint()
    {
        var builder = DistributedApplication.CreateBuilder();
        var first = builder.AddResource(new ProjectResource("ops-a")).WithHttpsEndpoint(name: "https").WithHttpEndpoint(name: "http");
        var second = builder.AddResource(new ProjectResource("ops-b")).WithHttpsEndpoint(name: "https").WithHttpEndpoint(name: "http");
        builder.AddNimBus("nimbus", PlatformAssembly, PlatformType).WithMcp().WithWebApp(first).WithWebApp(second);
        using var app = builder.Build();

        // ops-b's endpoints are not allocated: a hint for it would throw. ops-a is no longer the WebApp.
        await builder.Eventing.PublishAsync(new ResourceReadyEvent(first.Resource, app.Services));
    }

    [TestMethod]
    public void ReplacingAnAdoptedChild_TakesOffTheWaitsTheStackAddedLater()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var password = builder.AddParameter("admin-password", secret: true);
        var serviceBus = builder.AddConnectionString("servicebus");
        var identityDb = builder.AddConnectionString("identity-db");
        var resolver = builder.AddExecutable("resolver-a", "dotnet", ".");
        var webApp = builder.AddExecutable("ops-a", "dotnet", ".").WithHttpsEndpoint(name: "https").WithHttpEndpoint(name: "http");
        var ownWait = builder.AddConnectionString("own-dependency");
        resolver.WaitFor(ownWait);

        var nimbus = AddStack(builder).WithResolver(resolver).WithWebApp(webApp)
            .WithServiceBus(serviceBus)                          // rewrites the stack's waits on both
            .WithIdentity("admin@local", password, identityDb);  // adds one to the WebApp
        nimbus.WithResolver(builder.AddExecutable("resolver-b", "dotnet", "."))
            .WithWebApp(builder.AddExecutable("ops-b", "dotnet", ".").WithHttpsEndpoint(name: "https").WithHttpEndpoint(name: "http"));

        Assert.IsFalse(resolver.Resource.Annotations.OfType<WaitAnnotation>().Any(w => w.Resource.Name != "own-dependency"),
            "Only the developer's own wait stays on the replaced Resolver.");
        Assert.IsTrue(AppModel.WaitsFor(resolver.Resource, "own-dependency"));
        Assert.IsFalse(webApp.Resource.Annotations.OfType<WaitAnnotation>().Any(), "No stack wait stays on the replaced WebApp.");
    }

    [TestMethod]
    public async Task WithReference_GivesAnEndpointTheServiceBus_AndWaitsForTopology()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);

        var endpoint = builder.AddExecutable("erp-adapter", "func", ".").WithReference(nimbus);

        var environment = await AppModel.EnvironmentOf(endpoint.Resource);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["ConnectionStrings__servicebus"]);
        Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["AzureWebJobsServiceBus"]);
        Assert.IsFalse(environment.ContainsKey("ConnectionStrings__nimbus"));
        Assert.IsTrue(WaitsForCompletion(endpoint.Resource, "nimbus-topology"));
    }

    [TestMethod]
    public async Task WithReferenceDatabase_PassesTheNimBusDatabase_AndFollowsAStoreSwap()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        var endpoint = builder.AddExecutable("billing", "dotnet", ".").WithReference(nimbus, o => o.Database());

        Assert.AreEqual("{nimbus-db.connectionString}", (await AppModel.EnvironmentOf(endpoint.Resource))["ConnectionStrings__nimbus"]);
        Assert.IsTrue(AppModel.WaitsFor(endpoint.Resource, "nimbus-db"));

        var database = builder.AddConnectionString("shared-db");
        nimbus.WithSqlServerStore(database);

        Assert.AreEqual("{shared-db.connectionString}", (await AppModel.EnvironmentOf(endpoint.Resource))["ConnectionStrings__nimbus"]);
        Assert.IsTrue(AppModel.WaitsFor(endpoint.Resource, "shared-db"));
        Assert.IsFalse(AppModel.WaitsFor(endpoint.Resource, "nimbus-db"));
    }

    [TestMethod]
    public void TheNimBusDatabase_IsNotAvailableWithACosmosStore_InEitherOrder()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var cosmos = builder.AddConnectionString("cosmos");

        var cosmosFirst = builder.AddNimBus("first", PlatformAssembly, PlatformType).WithCosmosStore(cosmos);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            builder.AddExecutable("a", "dotnet", ".").WithReference(cosmosFirst, o => o.Database()));

        var endpointFirst = builder.AddNimBus("second", PlatformAssembly, PlatformType);
        builder.AddExecutable("b", "dotnet", ".").WithReference(endpointFirst, o => o.Database());
        Assert.ThrowsExactly<InvalidOperationException>(() => endpointFirst.WithCosmosStore(cosmos));
    }

    [TestMethod]
    public async Task AddEndpoint_AddsTheProject_AndConnectsIt()
    {
        var builder = AppModel.CreateBuilder("5.9.0");
        var nimbus = AddStack(builder);
        var project = Path.Combine(Path.GetTempPath(), $"nimbus-endpoint-{Guid.NewGuid():N}", "Billing.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        try
        {
            var endpoint = nimbus.AddEndpoint("billing", project);

            Assert.AreEqual("billing", endpoint.Resource.Name);
            var environment = await AppModel.EnvironmentOf(endpoint.Resource);
            Assert.AreEqual("{nimbus-servicebus.connectionString}", environment["ConnectionStrings__servicebus"]);
            Assert.IsTrue(WaitsForCompletion(endpoint.Resource, "nimbus-topology"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(project)!, recursive: true);
        }
    }

    [TestMethod]
    public async Task WithAlertMail_AddsMailpit_AndPointsBothRuntimesAtIt()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder).WithAlertMail().WithAlertMail();

        var mailpit = builder.Resources.Single(r => r.Name == "nimbus-mailpit");
        Assert.IsTrue(IsChildOf(mailpit, nimbus.Resource));
        foreach (var runtime in new[] { nimbus.Resource.Resolver.Resource, nimbus.Resource.WebApp.Resource })
        {
            var environment = await AppModel.EnvironmentOf(runtime);
            Assert.AreEqual("{nimbus-mailpit.bindings.smtp.host}", environment["NimBus__Alerts__Mail__Smtp__Host"]);
            Assert.AreEqual("{nimbus-mailpit.bindings.smtp.port}", environment["NimBus__Alerts__Mail__Smtp__Port"]);
            Assert.AreEqual("false", environment["NimBus__Alerts__Mail__Smtp__UseSsl"]);
        }
    }

    [TestMethod]
    public void WithWebAppPorts_PinsBothEndpoints()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var nimbus = AddStack(builder).WithWebAppPorts(httpsPort: 18443, httpPort: 18080);

        var endpoints = nimbus.Resource.WebApp.Resource.Annotations.OfType<EndpointAnnotation>().ToList();
        Assert.AreEqual(18443, endpoints.Single(e => e.Name == "https").Port);
        Assert.AreEqual(18080, endpoints.Single(e => e.Name == "http").Port);
    }

    [TestMethod]
    public async Task AddNimBusWebApp_StillServesMcp_ForExistingAppHosts()
    {
        var builder = AppModel.CreateBuilder("5.9.0");

        var webApp = builder.AddNimBusWebApp("nimbus-ops", PlatformAssembly, PlatformType);

        Assert.AreEqual("true", (await AppModel.EnvironmentOf(webApp.Resource))["NimBus__Mcp__EnableForLocalDevelopment"]);
    }

    [TestMethod]
    public async Task AFullyConfiguredStack_BuildsInRunMode()
    {
        var builder = DistributedApplication.CreateBuilder();
        var password = builder.AddParameter("admin-password", "Local!Admin123", secret: true);
        var cosmos = builder.AddConnectionString("cosmos", ReferenceExpression.Create($"AccountEndpoint=https://localhost:8081/;AccountKey=a2V5"));
        var identityDb = builder.AddConnectionString("identity", ReferenceExpression.Create($"Server=localhost;Database=identity"));

        var nimbus = builder.AddNimBus("nimbus", PlatformAssembly, PlatformType)
            .WithServiceBusEmulator(port: 15672)
            .WithCosmosStore(cosmos)
            .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
            .WithAlertMail()
            .WithIdentity("admin@local", password, identityDb);
        builder.AddExecutable("billing", "dotnet", ".").WithReference(nimbus);

        await using var app = builder.Build();

        Assert.IsNotNull(app.Services);
    }

    [TestMethod]
    [DataRow(null, null, "Starting", DisplayName = "Nothing reported yet")]
    [DataRow("Running", "Starting", "Starting", DisplayName = "WebApp still starting")]
    [DataRow("Running", "Running", "Running", DisplayName = "Both running")]
    [DataRow("Running", "FailedToStart", "Failed", DisplayName = "WebApp failed to start")]
    [DataRow("Exited", "Running", "Failed", DisplayName = "Resolver exited")]
    [DataRow("Running", "RuntimeUnhealthy", "Failed", DisplayName = "Runtime unhealthy")]
    public void ParentState_FollowsTheResolverAndTheWebApp(string? resolver, string? webApp, string expected)
    {
        Assert.AreEqual(expected, NimBusBuilderExtensions.ParentState(resolver, webApp).Text);
    }

    [TestMethod]
    public void McpHint_GivesTheClaudeCodeCommand_AndWarnsAboutADynamicPort()
    {
        const string url = "https://localhost:18443/mcp";

        Assert.AreEqual(
            "NimBus MCP: claude mcp add --transport http nimbus https://localhost:18443/mcp",
            NimBusBuilderExtensions.McpHint(url, fixedPort: true));
        StringAssert.Contains(NimBusBuilderExtensions.McpHint(url, fixedPort: false), "WithWebAppPorts", StringComparison.Ordinal);
    }

    private static IResourceBuilder<NimBusResource> AddStack(IDistributedApplicationBuilder builder) =>
        builder.AddNimBus("nimbus", PlatformAssembly, PlatformType);

    private static EndpointAnnotation Endpoint(IResource resource, string name) =>
        resource.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == name);

    private static IResource Resource(IDistributedApplicationBuilder builder, string name) =>
        builder.Resources.Single(r => r.Name == name);

    private static bool IsChildOf(IResource child, IResource parent) =>
        child.Annotations.OfType<ResourceRelationshipAnnotation>()
            .Any(r => r.Type == "Parent" && ReferenceEquals(r.Resource, parent));

    private static bool WaitsForCompletion(IResource resource, string dependency) =>
        resource.Annotations.OfType<WaitAnnotation>()
            .Any(w => w.Resource.Name == dependency && w.WaitType == WaitType.WaitForCompletion);

    // Runs the resource's URL callbacks with its https endpoint allocated on localhost.
    private static async Task<List<ResourceUrlAnnotation>> UrlsOf(IResource resource, int httpsPort)
    {
        var https = resource.Annotations.OfType<EndpointAnnotation>().Single(e => e.Name == "https");
        https.AllocatedEndpoint = new AllocatedEndpoint(https, "localhost", httpsPort);

        var urls = new List<ResourceUrlAnnotation>();
        var context = new ResourceUrlsCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            resource,
            urls);
        foreach (var annotation in resource.Annotations.OfType<ResourceUrlsCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        return urls;
    }

    /// <summary>A stand-in platform catalog type.</summary>
    private sealed class SamplePlatform;
}
