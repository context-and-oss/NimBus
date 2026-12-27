using System.Globalization;
using System.Text.RegularExpressions;

namespace NimBus.CommandLine;

internal enum InitMode
{
    Starter,
    Platform,
}

internal enum InitCiProvider
{
    None,
    GitHub,
    AzDo,
}

internal sealed record InitOptions(
    string SolutionName,
    string OutputDirectory,
    InitMode Mode = InitMode.Starter,
    InitCiProvider CiProvider = InitCiProvider.None,
    string? NimBusVersion = null,
    bool Force = false);

internal sealed record InitResult(
    string OutputDirectory,
    string SolutionName,
    string NimBusVersion,
    IReadOnlyList<string> CreatedFiles);

/// <summary>
/// Scaffolds a minimal, runnable NimBus starter solution built on <c>AddNimBus&lt;T&gt;()</c>
/// and optional CI/CD pipelines using packaged deployments (ADR-015).
/// </summary>
internal sealed class ProjectScaffolder
{
    internal const string DefaultAspireVersion = "17.0.0";
    internal const string DefaultExtensionsHostingVersion = "10.0.14";

    private static readonly Regex IdentifierSegmentPattern = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static InitMode ParseMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return InitMode.Starter;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "starter" => InitMode.Starter,
            "platform" => InitMode.Platform,
            _ => throw new CommandException($"Unknown --mode value '{value}'. Expected 'starter' or 'platform'."),
        };
    }

    internal static InitCiProvider ParseCiProvider(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return InitCiProvider.None;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "none" => InitCiProvider.None,
            "github" or "gh" => InitCiProvider.GitHub,
            "azdo" or "azure-devops" or "azuredevops" => InitCiProvider.AzDo,
            _ => throw new CommandException($"Unknown --ci value '{value}'. Expected 'none', 'github', or 'azdo'."),
        };
    }

    internal static string ValidateSolutionName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new CommandException("Solution name cannot be empty.");
        }

        var trimmed = name.Trim();
        var segments = trimmed.Split('.');
        if (segments.Any(s => !IdentifierSegmentPattern.IsMatch(s)))
        {
            throw new CommandException(
                $"Invalid solution name '{name}'. Use valid C# namespace identifier segments separated by dots (for example 'Acme.Integration' or 'Acme').");
        }

        return trimmed;
    }

    public static InitResult Scaffold(InitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var name = ValidateSolutionName(options.SolutionName);
        var outputDir = Path.GetFullPath(options.OutputDirectory);

        var nimbusVersion = ResolveNimBusVersion(options.NimBusVersion);
        var segments = name.Split('.');
        var solutionId = NamingConventions.NormalizePart(segments[0]);
        var lastSegment = segments[^1];
        var platformClassName = lastSegment.EndsWith("Platform", StringComparison.OrdinalIgnoreCase)
            ? (segments.Length > 1 ? $"{segments[^2]}Platform" : "IntegrationPlatform")
            : $"{lastSegment}Platform";

        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        AddContractsProject(files, name, platformClassName, nimbusVersion);
        if (options.Mode == InitMode.Starter)
        {
            AddPublisherProject(files, name, nimbusVersion);
            AddSubscriberProject(files, name, nimbusVersion);
            AddAppHostProject(files, name, platformClassName, nimbusVersion);
            files["aspire.config.json"] = BuildAspireConfig(name);
        }

        files[$"{name}.slnx"] = BuildSlnx(name, options.Mode);
        files["README.md"] = BuildReadme(name, solutionId, options.Mode, nimbusVersion);

        if (options.CiProvider == InitCiProvider.GitHub)
        {
            files[Path.Combine(".github", "workflows", "deploy-nimbus.yml")] = BuildGitHubWorkflow(name, solutionId, nimbusVersion);
        }
        else if (options.CiProvider == InitCiProvider.AzDo)
        {
            files["azure-pipelines.yml"] = BuildAzureDevOpsPipeline(name, solutionId, nimbusVersion);
        }

        if (!options.Force)
        {
            var collisions = files.Keys
                .Select(rel => Path.Combine(outputDir, rel))
                .Where(File.Exists)
                .ToList();
            if (collisions.Count > 0)
            {
                throw new CommandException(
                    $"Target directory '{outputDir}' already contains files that would be overwritten (e.g. '{Path.GetRelativePath(outputDir, collisions[0])}'). Pass --force to overwrite.");
            }
        }

        var created = new List<string>(files.Count);
        foreach (var (relativePath, content) in files.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            var fullPath = Path.Combine(outputDir, relativePath);
            var parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(fullPath, content);
            created.Add(relativePath);
        }

        return new InitResult(outputDir, name, nimbusVersion, created);
    }

    internal static string ResolveNimBusVersion(string? explicitVersion)
    {
        if (!string.IsNullOrWhiteSpace(explicitVersion))
        {
            return explicitVersion.Trim();
        }

        var cliVersion = BicepTemplateProvider.ResolveVersion();
        if (string.IsNullOrWhiteSpace(cliVersion) || cliVersion == "0.0.0")
        {
            throw new CommandException(
                "Could not determine a released NimBus version from this unversioned development build. Pass --nimbus-version <VERSION> (for example --nimbus-version 5.13.0).");
        }

        return cliVersion;
    }

    private static void AddContractsProject(Dictionary<string, string> files, string name, string platformClassName, string nimbusVersion)
    {
        var projDir = Path.Combine("src", $"{name}.Contracts");
        files[Path.Combine(projDir, $"{name}.Contracts.csproj")] = $$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <PackageId>{{name}}.Contracts</PackageId>
                <Version>1.0.0</Version>
                <Description>NimBus event catalog and platform topology for {{name}}.</Description>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Akaule.NimBus.Core" Version="{{nimbusVersion}}" />
              </ItemGroup>

            </Project>
            """;

        files[Path.Combine(projDir, "Events", "OrderPlaced.cs")] = $$"""
            using System.ComponentModel;
            using System.ComponentModel.DataAnnotations;
            using NimBus.Core.Events;

            namespace {{name}}.Contracts.Events;

            [Description("Published when a new order is placed.")]
            [SessionKey(nameof(OrderId))]
            public sealed class OrderPlaced : Event
            {
                [Required]
                [Description("Unique order identifier and Service Bus session key.")]
                public Guid OrderId { get; set; }

                [Required]
                [Description("Customer identifier.")]
                public Guid CustomerId { get; set; }

                [Required]
                [Description("ISO currency code.")]
                public string CurrencyCode { get; set; } = "EUR";

                [Range(0.01, 1_000_000)]
                [Description("Order total amount.")]
                public decimal TotalAmount { get; set; }

                [Description("Set true to trigger a simulated handler failure and inspect recovery in the NimBus WebApp.")]
                public bool SimulateFailure { get; set; }
            }
            """;

        files[Path.Combine(projDir, "Endpoints", "StorefrontEndpoint.cs")] = $$"""
            using {{name}}.Contracts.Events;
            using NimBus.Core.Endpoints;

            namespace {{name}}.Contracts.Endpoints;

            public sealed class StorefrontEndpoint : Endpoint
            {
                public StorefrontEndpoint()
                {
                    Produces<OrderPlaced>();
                }

                public override ISystem System => new StorefrontSystem();

                public override string Description => "Publishes order events from the storefront.";

                private sealed class StorefrontSystem : ISystem
                {
                    public string SystemId => "Storefront";
                }
            }
            """;

        files[Path.Combine(projDir, "Endpoints", "BillingEndpoint.cs")] = $$"""
            using {{name}}.Contracts.Events;
            using NimBus.Core.Endpoints;

            namespace {{name}}.Contracts.Endpoints;

            public sealed class BillingEndpoint : Endpoint
            {
                public BillingEndpoint()
                {
                    Consumes<OrderPlaced>();
                }

                public override ISystem System => new BillingSystem();

                public override string Description => "Processes placed orders for billing.";

                private sealed class BillingSystem : ISystem
                {
                    public string SystemId => "Billing";
                }
            }
            """;

        files[Path.Combine(projDir, $"{platformClassName}.cs")] = $$"""
            using {{name}}.Contracts.Endpoints;

            namespace {{name}}.Contracts;

            public sealed class {{platformClassName}} : NimBus.Core.Platform
            {
                public {{platformClassName}}()
                {
                    AddEndpoint(new StorefrontEndpoint());
                    AddEndpoint(new BillingEndpoint());
                }
            }
            """;
    }

    private static void AddPublisherProject(Dictionary<string, string> files, string name, string nimbusVersion)
    {
        var projDir = Path.Combine("src", $"{name}.Publisher");
        files[Path.Combine(projDir, $"{name}.Publisher.csproj")] = $$"""
            <Project Sdk="Microsoft.NET.Sdk.Web">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Aspire.Azure.Messaging.ServiceBus" Version="{{DefaultAspireVersion}}" />
                <PackageReference Include="Akaule.NimBus.SDK" Version="{{nimbusVersion}}" />
              </ItemGroup>

              <ItemGroup>
                <ProjectReference Include="..\{{name}}.Contracts\{{name}}.Contracts.csproj" />
              </ItemGroup>

            </Project>
            """;

        files[Path.Combine(projDir, "Program.cs")] = $$"""
            using {{name}}.Contracts.Events;
            using NimBus.SDK;
            using NimBus.SDK.Extensions;

            var builder = WebApplication.CreateBuilder(args);

            builder.AddAzureServiceBusClient("servicebus");
            builder.Services.AddNimBusPublisher("StorefrontEndpoint");

            var app = builder.Build();

            app.MapGet("/health", () => Results.Ok(new { Status = "Healthy" }));

            app.MapPost("/publish/order", async (IPublisherClient publisher) =>
            {
                var order = new OrderPlaced
                {
                    OrderId = Guid.NewGuid(),
                    CustomerId = Guid.NewGuid(),
                    CurrencyCode = "EUR",
                    TotalAmount = 42.50m,
                };

                await publisher.Publish(order);
                return Results.Ok(new { order.OrderId, Status = "Published" });
            });

            app.MapPost("/publish/order-failed", async (IPublisherClient publisher) =>
            {
                var order = new OrderPlaced
                {
                    OrderId = Guid.NewGuid(),
                    CustomerId = Guid.NewGuid(),
                    CurrencyCode = "EUR",
                    TotalAmount = 42.50m,
                    SimulateFailure = true,
                };

                await publisher.Publish(order);
                return Results.Ok(new { order.OrderId, Status = "Published (will fail)" });
            });

            app.Run();
            """;
    }

    private static void AddSubscriberProject(Dictionary<string, string> files, string name, string nimbusVersion)
    {
        var projDir = Path.Combine("src", $"{name}.Subscriber");
        files[Path.Combine(projDir, $"{name}.Subscriber.csproj")] = $$"""
            <Project Sdk="Microsoft.NET.Sdk.Worker">

              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Aspire.Azure.Messaging.ServiceBus" Version="{{DefaultAspireVersion}}" />
                <PackageReference Include="Microsoft.Extensions.Hosting" Version="{{DefaultExtensionsHostingVersion}}" />
                <PackageReference Include="Akaule.NimBus.SDK" Version="{{nimbusVersion}}" />
              </ItemGroup>

              <ItemGroup>
                <ProjectReference Include="..\{{name}}.Contracts\{{name}}.Contracts.csproj" />
              </ItemGroup>

            </Project>
            """;

        files[Path.Combine(projDir, "Handlers", "OrderPlacedHandler.cs")] = $$"""
            using {{name}}.Contracts.Events;
            using Microsoft.Extensions.Logging;
            using NimBus.SDK.EventHandlers;

            namespace {{name}}.Subscriber.Handlers;

            public sealed partial class OrderPlacedHandler : IEventHandler<OrderPlaced>
            {
                private readonly ILogger<OrderPlacedHandler> _logger;

                public OrderPlacedHandler(ILogger<OrderPlacedHandler> logger)
                {
                    _logger = logger;
                }

                public Task Handle(OrderPlaced message, IEventHandlerContext context, CancellationToken cancellationToken = default)
                {
                    if (message.SimulateFailure)
                    {
                        throw new InvalidOperationException($"Simulated failure for order {message.OrderId}");
                    }

                    LogOrderPlaced(_logger, message.OrderId, message.CustomerId, message.TotalAmount, message.CurrencyCode);
                    return Task.CompletedTask;
                }

                [LoggerMessage(Level = LogLevel.Information, Message = "Handled OrderPlaced: OrderId={OrderId}, CustomerId={CustomerId}, Amount={Amount} {Currency}")]
                private static partial void LogOrderPlaced(ILogger logger, Guid orderId, Guid customerId, decimal amount, string currency);
            }
            """;

        files[Path.Combine(projDir, "Program.cs")] = $$"""
            using {{name}}.Subscriber.Handlers;
            using NimBus.Core.Extensions;
            using NimBus.Core.Pipeline;
            using NimBus.SDK.Extensions;

            var builder = Host.CreateApplicationBuilder(args);

            builder.AddAzureServiceBusClient("servicebus");

            builder.Services.AddNimBus(nimbus =>
            {
                nimbus.AddPipelineBehavior<LoggingMiddleware>();
                nimbus.AddPipelineBehavior<ValidationMiddleware>();
            });

            builder.Services.AddNimBusSubscriber("BillingEndpoint", sub =>
            {
                sub.AddHandlersFromAssemblyContaining<OrderPlacedHandler>();
            });

            builder.Services.AddNimBusReceiver(opts =>
            {
                opts.TopicName = "BillingEndpoint";
                opts.SubscriptionName = "BillingEndpoint";
            });

            builder.Services.AddNimBusDeferredProcessorHostedService("BillingEndpoint");

            var host = builder.Build();
            host.Run();
            """;
    }

    private static void AddAppHostProject(Dictionary<string, string> files, string name, string platformClassName, string nimbusVersion)
    {
        var projDir = Path.Combine("src", $"{name}.AppHost");
        var namesEndpoints = CanNameEndpoints(nimbusVersion);
        files[Path.Combine(projDir, $"{name}.AppHost.csproj")] = $$"""
            <Project Sdk="Microsoft.NET.Sdk">

              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Aspire.Hosting.AppHost" Version="{{DefaultAspireVersion}}" />
                <PackageReference Include="Aspire.Hosting.Azure.AppContainers" Version="{{DefaultAspireVersion}}" />
                <PackageReference Include="Aspire.Hosting.Dotnet" Version="{{DefaultAspireVersion}}" />
                <PackageReference Include="Akaule.NimBus.AspireHosting" Version="{{nimbusVersion}}" />
              </ItemGroup>

              <ItemGroup>
                <ProjectReference Include="..\{{name}}.Contracts\{{name}}.Contracts.csproj" />
              </ItemGroup>

            </Project>
            """;

        files[Path.Combine(projDir, "Program.cs")] = $$"""
            using Aspire.Hosting;
            using {{name}}.Contracts;
            using NimBus.AspireHosting;

            var builder = DistributedApplication.CreateBuilder(args);

            builder.AddAzureContainerAppEnvironment("aca");

            var nimbus = builder.AddNimBus<{{platformClassName}}>("nimbus")
                .WithMcp();

            nimbus.AddEndpoint("publisher", "../{{name}}.Publisher/{{name}}.Publisher.csproj"{{HostedEndpoint("StorefrontEndpoint")}})
                .WithExternalHttpEndpoints();
            nimbus.AddEndpoint("subscriber", "../{{name}}.Subscriber/{{name}}.Subscriber.csproj"{{HostedEndpoint("BillingEndpoint")}});

            builder.Build().Run();
            """;

        string HostedEndpoint(string endpoint) => namesEndpoints ? $", o => o.Endpoint(\"{endpoint}\")" : string.Empty;
    }

    // NimBusReferenceOptions.Endpoint, which aspire deploy needs to scope an app's Service Bus roles,
    // was added in 6.0.0 (including its prereleases), and --nimbus-version can pin older 5.x packages
    // including floating or bracketed NuGet versions (e.g. 5.*, 5.15.*, [5.15.1], [5.15.1,7.0.0), (,5.15.1]).
    private static bool CanNameEndpoints(string nimbusVersion)
    {
        var span = nimbusVersion.AsSpan().TrimStart();
        if (span.Length > 0 && span[0] is '[' or '(')
        {
            span = span[1..].TrimStart();
            if (span.Length > 0 && span[0] == ',')
            {
                return false;
            }
        }

        var end = span.IndexOfAnyExceptInRange('0', '9');
        var majorDigits = end >= 0 ? span[..end] : span;
        return !int.TryParse(majorDigits, CultureInfo.InvariantCulture, out var major) || major >= 6;
    }

    private static string BuildAspireConfig(string name) => $$"""
        {
          "appHost": {
            "path": "src/{{name}}.AppHost/{{name}}.AppHost.csproj"
          }
        }
        """;

    private static string BuildSlnx(string name, InitMode mode)
    {
        if (mode == InitMode.Platform)
        {
            return $$"""
                <Solution>
                  <Project Path="src/{{name}}.Contracts/{{name}}.Contracts.csproj" />
                </Solution>
                """;
        }

        return $$"""
            <Solution>
              <Project Path="src/{{name}}.Contracts/{{name}}.Contracts.csproj" />
              <Project Path="src/{{name}}.Publisher/{{name}}.Publisher.csproj" />
              <Project Path="src/{{name}}.Subscriber/{{name}}.Subscriber.csproj" />
              <Project Path="src/{{name}}.AppHost/{{name}}.AppHost.csproj" />
            </Solution>
            """;
    }

    private static string BuildReadme(string name, string solutionId, InitMode mode, string nimbusVersion)
    {
        var localSection = mode == InitMode.Starter
            ? $$"""
                ## Run locally with Aspire

                1. Verify local prerequisites:

                   ```bash
                   dnx Akaule.NimBus.CommandLine -- doctor --local
                   ```

                2. Start the full local stack (Service Bus emulator, SQL Server, topology provisioner, Resolver, WebApp, Publisher, and Subscriber):

                   ```bash
                   aspire run
                   # Or without the Aspire CLI:
                   dotnet run --project src/{{name}}.AppHost
                   ```

                3. Open the Aspire dashboard to find the `publisher` and `nimbus-webapp` URLs, then publish a test order:

                   ```bash
                   curl -X POST https://localhost:<publisher-port>/publish/order
                   curl -X POST https://localhost:<publisher-port>/publish/order-failed
                   ```
                """
            : """
                ## Platform catalog

                This repository defines your NimBus event catalog and Service Bus topology in `src/*.Contracts`.
                Pack and publish the contracts package to your NuGet feed, then deploy it to Azure with `nb setup --platform-package`.
                """;

        var aspireDeploySection = mode == InitMode.Starter
            ? """

                ### Option 1: Deploy everything with `aspire deploy`

                `AddNimBus()` hooks into Aspire 17's deployment pipeline: `aspire deploy` provisions the NimBus platform via `nb setup` (Azure SQL, starter VNet, Service Bus, topology, Resolver, WebApp, and secretless Entra ID sign-in) and deploys `publisher` and `subscriber` to Azure Container Apps with Managed Identity and least-privilege Service Bus RBAC:

                ```bash
                aspire deploy --list-steps    # preview the pipeline steps
                aspire deploy                 # deploy NimBus platform + endpoints to Azure
                ```

                Customize platform options in `Program.cs` with `.WithAzureDeployment(o => ...)` (solution ID, environment, resource group, Cosmos vs SQL, Entra admin OIDs, or `--platform-package`).

                ### Option 2: Deploy the NimBus platform directly with `nb setup`
                """
            : string.Empty;

        return $$"""
            # {{name}}

            Scaffolded with NimBus {{nimbusVersion}}.

            {{localSection}}

            ## Deploy NimBus to Azure

            1. Check Azure prerequisites:

               ```bash
               dnx Akaule.NimBus.CommandLine -- doctor --azure
               ```
            {{aspireDeploySection}}
            2. Run the guided interactive setup (creates the resource group, registers providers, optionally provisions a starter VNet for Azure SQL, deploys Resolver + WebApp, and configures secretless Entra ID sign-in):

               ```bash
               dnx Akaule.NimBus.CommandLine -- setup
               ```

            3. Or run non-interactively with your packed contracts catalog:

               ```bash
               dotnet pack src/{{name}}.Contracts/{{name}}.Contracts.csproj -c Release
               # Push {{name}}.Contracts.1.0.0.nupkg to your NuGet feed, then:
               dnx Akaule.NimBus.CommandLine -- setup \
                 --solution-id {{solutionId}} \
                 --environment dev \
                 --resource-group rg-{{solutionId}}-dev \
                 --create-resource-group \
                 --location westeurope \
                 --storage-provider sqlserver \
                 --create-network \
                 --auth entra-auto \
                 --platform-package {{name}}.Contracts@1.0.0
               ```
            """;
    }

    private static string BuildGitHubWorkflow(string name, string solutionId, string nimbusVersion) => $$$"""
        name: Deploy NimBus

        on:
          workflow_dispatch:
            inputs:
              environment:
                description: Target environment (e.g. dev, test, prod)
                required: true
                default: dev
              resource_group:
                description: Target Azure resource group
                required: true
                default: rg-{{{solutionId}}}-dev
              contracts_version:
                description: "{{{name}}}.Contracts NuGet version"
                required: true
                default: 1.0.0

        permissions:
          id-token: write
          contents: read

        jobs:
          deploy:
            runs-on: ubuntu-latest
            environment: ${{ inputs.environment }}
            steps:
              - uses: actions/checkout@v4

              - uses: actions/setup-dotnet@v4
                with:
                  dotnet-version: 10.0.x

              - name: Azure login (OIDC)
                uses: azure/login@v2
                with:
                  client-id: ${{ vars.AZURE_CLIENT_ID }}
                  tenant-id: ${{ vars.AZURE_TENANT_ID }}
                  subscription-id: ${{ vars.AZURE_SUBSCRIPTION_ID }}

              - name: Install nb CLI
                run: dotnet tool install --global Akaule.NimBus.CommandLine --version {{{nimbusVersion}}}

              - name: Upgrade Bicep and run preflight
                run: |
                  az bicep upgrade
                  nb doctor --azure --resource-group "${{ inputs.resource_group }}" --solution-id "{{{solutionId}}}" --environment "${{ inputs.environment }}" --storage-provider sqlserver

              - name: Deploy NimBus platform
                env:
                  NIMBUS_PLATFORM_FEED: ${{ vars.NIMBUS_PLATFORM_FEED }}
                  NIMBUS_PLATFORM_FEED_TOKEN: ${{ secrets.NIMBUS_PLATFORM_FEED_TOKEN }}
                run: |
                  nb setup \
                    --solution-id "{{{solutionId}}}" \
                    --environment "${{ inputs.environment }}" \
                    --resource-group "${{ inputs.resource_group }}" \
                    --storage-provider sqlserver \
                    --create-network \
                    --platform-package "{{{name}}}.Contracts@${{ inputs.contracts_version }}"
        """;

    private static string BuildAzureDevOpsPipeline(string name, string solutionId, string nimbusVersion) => $$$"""
        trigger: none

        parameters:
          - name: environment
            type: string
            default: dev
            values: [dev, test, prod]
          - name: resourceGroup
            type: string
            default: rg-{{{solutionId}}}-dev
          - name: serviceConnection
            type: string
          - name: contractsVersion
            type: string
            default: 1.0.0

        variables:
          nimbusVersion: '{{{nimbusVersion}}}'
          # Set these in a variable group or pipeline variables when using a private NuGet feed.
          nimbusPlatformFeed: ''
          nimbusPlatformFeedToken: ''

        jobs:
          - deployment: NimBusPlatform
            environment: {{{solutionId}}}-${{ parameters.environment }}
            pool:
              vmImage: ubuntu-latest
            strategy:
              runOnce:
                deploy:
                  steps:
                    - checkout: self
                    - task: UseDotNet@2
                      inputs:
                        packageType: sdk
                        version: 10.0.x
                    - script: dotnet tool install --global Akaule.NimBus.CommandLine --version $(nimbusVersion)
                      displayName: Install nb CLI
                    - task: AzureCLI@2
                      displayName: Preflight and deploy NimBus
                      inputs:
                        azureSubscription: ${{ parameters.serviceConnection }}
                        scriptType: bash
                        scriptLocation: inlineScript
                        inlineScript: |
                          az bicep upgrade
                          nb doctor --azure \
                            --resource-group "${{ parameters.resourceGroup }}" \
                            --solution-id "{{{solutionId}}}" \
                            --environment "${{ parameters.environment }}" \
                            --storage-provider sqlserver
                          nb setup \
                            --solution-id "{{{solutionId}}}" \
                            --environment "${{ parameters.environment }}" \
                            --resource-group "${{ parameters.resourceGroup }}" \
                            --storage-provider sqlserver \
                            --create-network \
                            --platform-package "{{{name}}}.Contracts@${{ parameters.contractsVersion }}"
                      env:
                        NIMBUS_PLATFORM_FEED: $(nimbusPlatformFeed)
                        NIMBUS_PLATFORM_FEED_TOKEN: $(nimbusPlatformFeedToken)
        """;
}
