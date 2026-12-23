using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NimBus.Manager;
using NimBus.Management.ServiceBus;
using NimBus.MessageStore.Abstractions;
using NimBus.Testing.Conformance;
using NimBus.WebApp;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.ApplicationInsights;
using NimBus.WebApp.Services.Heartbeat;
using NimBus.WebApp.Services.IntegrationIntelligence;

namespace NimBus.PictureHost;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var sourceDir = GetArg(args, "--nimbus-source")
            ?? throw new ArgumentException("Missing required --nimbus-source <path> argument.");
        var contentRoot = Path.Combine(sourceDir, "src", "NimBus.WebApp");
        if (!Directory.Exists(Path.Combine(contentRoot, "ClientApp", "build", "public")))
            throw new DirectoryNotFoundException($"Built ClientApp not found under '{contentRoot}'.");

        var clock = new SettableTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryMessageStore();
        var seeded = await DemoSeeder.SeedAsync(store, clock);

        var config = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Environment"] = "Production",
            ["EnableLocalDevAuthentication"] = "true",
            ["NimBus:StorageProvider"] = "sqlserver",
            ["SqlConnection"] = "Server=localhost;Database=unused;",
            ["ServiceBusNamespace"] = "unused-local-picture-host",
            ["NimBus:PlatformType"] = typeof(CrmErpDemo.Contracts.CrmErpPlatformConfiguration).AssemblyQualifiedName,
            ["NimBus:Simulation:Enabled"] = "false",
            ["NimBus:Mcp:Mode"] = "Off",
        };

        var host = Host.CreateDefaultBuilder(args)
            .UseEnvironment(Environments.Development)
            .UseContentRoot(contentRoot)
            .ConfigureAppConfiguration(cfg => { cfg.Sources.Clear(); cfg.AddInMemoryCollection(config); })
            .ConfigureLogging(l => { l.ClearProviders(); l.AddSimpleConsole(o => o.SingleLine = true); l.SetMinimumLevel(LogLevel.Warning); })
            .ConfigureWebHostDefaults(web =>
            {
                web.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
                web.UseStartup<Startup>();
                web.ConfigureServices(s => OverrideExternalServices(s, store, clock, seeded));
            })
            .Build();

        await host.StartAsync();
        var baseUrl = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("Kestrel bound no listening address.");

        Console.WriteLine($"READY {baseUrl} {seeded.PrimaryEventId} {seeded.PrimaryFailedMessageId} {seeded.PrimarySessionId}");
        Console.Out.Flush();
        await host.WaitForShutdownAsync();
        return 0;
    }

    private static void OverrideExternalServices(
        IServiceCollection services, InMemoryMessageStore store, SettableTimeProvider clock, SeededDemoInfo seeded)
    {
        services.Replace(ServiceDescriptor.Singleton<INimBusMessageStore>(store));
        services.Replace(ServiceDescriptor.Singleton<IStorageProviderRegistration>(new InMemoryStorageProviderRegistration()));
        services.Replace(ServiceDescriptor.Singleton<IStorageProviderCapabilities>(new InMemoryStorageProviderCapabilities()));
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));

        services.Configure<AuthenticationOptions>(options =>
        {
            var scheme = options.Schemes.FirstOrDefault(s => s.Name == LocalDevAuthHandler.SchemeName);
            if (scheme is not null) scheme.HandlerType = typeof(PictureUserAuthHandler);
        });
        services.AddTransient<PictureUserAuthHandler>();

        services.Replace(ServiceDescriptor.Singleton<IManagerClient>(_ => new ForwardingManagerClient(store, clock, seeded)));
        services.Replace(ServiceDescriptor.Singleton<IServiceBusManagement>(new NoopServiceBusManagement()));
        services.Replace(ServiceDescriptor.Singleton<IHeartbeatMessageSender>(new NoopHeartbeatMessageSender()));
        services.Replace(ServiceDescriptor.Singleton<IResolverDeadLetterClient>(new NoopResolverDeadLetterClient()));
        services.Replace(ServiceDescriptor.Singleton<IApplicationInsightsService>(new NoopApplicationInsightsService()));
        services.Replace(ServiceDescriptor.Singleton<IIntelligenceSettingsStore>(new NoopIntelligenceSettingsStore()));

        for (var i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType != typeof(IHostedService)) continue;
            var impl = d.ImplementationType?.FullName ?? d.ImplementationFactory?.Method.DeclaringType?.FullName ?? string.Empty;
            if (impl.StartsWith("NimBus.", StringComparison.Ordinal)) services.RemoveAt(i);
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }
}
