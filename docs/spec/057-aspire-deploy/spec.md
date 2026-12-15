# Spec 057 — Real `aspire deploy` Support for NimBus (Aspire 17)

Status: **implemented** (2026-12-15). Target: a 5.x minor.
Baseline: `feat/aspire-deploy` (branched from PR #614 / Spec 056).
Related: [Spec 054](../054-aspire-add-nimbus/spec.md) (`AddNimBus()` for Aspire), [Spec 056](../056-frictionless-onboarding/spec.md) (`nb init`, starter VNet `--create-network`, secretless Entra `--auth entra-auto`, `--create-resource-group`), [ADR-015](../../adr/015-customer-deployment-distribution.md).
Scope: `src/NimBus.AspireHosting`, `src/NimBus.CommandLine` (`nb setup --assembly` WebApp staging and `nb init` starter AppHost), `tests/NimBus.AspireHosting.Tests`, `tests/NimBus.CommandLine.Tests`, and deployment/adapter documentation.
Unchanged: `NimBus.Core`, `NimBus.SDK`, `NimBus.Resolver`, `NimBus.WebApp`, local `aspire run` behavior of `AddNimBus<T>()`, low-level `AddNimBusWebApp` / `AddNimBusResolver` / `AddNimBusTopology`, and all Bicep templates.

Let one AppHost run locally with `aspire run` and deploy both the NimBus platform and every user endpoint/adapter to Azure Container Apps with `aspire deploy`:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

builder.AddAzureContainerAppEnvironment("aca");

var nimbus = builder.AddNimBus<AcmePlatform>("nimbus")
    .WithMcp();

nimbus.AddEndpoint("publisher", "../Acme.Publisher/Acme.Publisher.csproj")
    .WithExternalHttpEndpoints();
nimbus.AddEndpoint("subscriber", "../Acme.Subscriber/Acme.Subscriber.csproj");

builder.Build().Run();
```

## 1. Problem

Spec 054 (`AddNimBus<T>()`) made local development a three-line AppHost, and Spec 056 (`nb init`, `nb setup --create-network --create-resource-group --auth entra-auto`) made Azure platform deployment zero-friction. However, the two halves are still disconnected:

1. **Local-only resources break publish/deploy.** In publish/deploy mode (`builder.ExecutionContext.IsPublishMode`), `AddNimBus<T>()` still adds the local Service Bus emulator, a Docker SQL Server container, and three `dotnet tool exec` executables (`nimbus-topology`, `nimbus-resolver`, `nimbus-webapp`). Running `aspire publish` or `aspire deploy` against an AppHost that calls `AddNimBus<T>()` fails or emits unusable local-only resources.
2. **Two separate deployment workflows.** Even after running `nb setup` to deploy the NimBus platform (Azure Service Bus, Azure SQL + starter VNet, Flex Consumption Resolver, App Service WebApp with secretless Entra ID), a developer still has to manually wire an `AddAzureServiceBus(...).PublishAsExisting(...)` resource, grant RBAC roles, and deploy their own endpoints/adapters separately.
3. **`nb setup --assembly` does not stage the catalog on the WebApp.** `nb setup --assembly <path>` provisions the Service Bus topology from a local contracts assembly, but `AppDeploymentService` only stages `--platform-package` into the WebApp zip and clears `NimBus__PlatformType` / `NimBus__PlatformAssembly` when `--platform-package` is absent. An `aspire deploy` from a developer's solution has `typeof(TPlatform).Assembly.Location` on disk before any NuGet package is published.

## 2. Goals and non-goals

### Goals

1. **Single AppHost for run and deploy.** The exact same `AddNimBus<T>()` + `AddEndpoint(...)` / `.WithReference(nimbus)` AppHost runs locally with `aspire run` (emulator, SQL container, tool runtimes, local MCP) and deploys to Azure with `aspire deploy`.
2. **Zero local-only artifacts in publish/deploy mode.** When `builder.ExecutionContext.IsPublishMode` is `true`, `AddNimBus<T>()` adds no emulator, no SQL Server container, no Mailpit container, and no `dotnet tool exec` executables. Local-only fluent calls (`WithMcp()`, `WithWebAppPorts()`, `WithAlertMail()`, `WithServiceBusEmulator()`, `WithWebApp(Action)`, `WithResolver(Action)`) remain safe no-ops in publish mode.
3. **First-class Aspire 17 deployment pipeline integration.** In publish/deploy mode, `AddNimBus<T>()` registers a `deploy-{name}-platform` pipeline step (`PipelineStepAnnotation` + `PipelineConfigurationAnnotation`) that runs during `aspire deploy` (never during `aspire publish`), after Aspire resolves Azure subscription/location/resource group (`create-provisioning-context`) and before Aspire binds the Service Bus resource (`provision-{name}-servicebus`).
4. **Full NimBus platform deployment via `nb setup`.** The pipeline step invokes `nb setup` with `--create-resource-group`, `--storage-provider sqlserver`, `--create-network`, `--auth entra-auto`, `--yes`, and the platform catalog (`--assembly` + `--platform`, or `--platform-package` when configured), reporting structured progress via `IPipelineActivityReporter` / `IReportingStep` and writing the deployed WebApp URL, Resolver name, and Service Bus namespace to `PipelineSummary`.
5. **Seamless Azure Container Apps endpoint wiring with Managed Identity RBAC.** `AddNimBus<T>()` adds an `AzureServiceBusResource` marked `PublishAsExisting` targeting the namespace `nb setup` provisions (`sb-{solutionId}-{env}[-{postfix}]`). `AddEndpoint(...)` and `.WithReference(nimbus)` wire every endpoint with `WithReference(azureServiceBus, connectionName: "servicebus")`, least-privilege RBAC (`AzureServiceBusDataSender` + `AzureServiceBusDataReceiver`), and `AzureWebJobsServiceBus__fullyQualifiedNamespace` (for Azure Functions adapters).
6. **Configurable Azure deployment options.** `.WithAzureDeployment(Action<NimBusAzureDeploymentOptions>)` lets teams customize solution ID, environment, resource group, location, storage provider, starter network, auth mode (`entra-auto`, `identity`, `none`), admin OIDs, `--platform-package`, plans/SKUs, additional `nb setup` flags, or `SkipPlatformDeploy` (for teams deploying the platform in a separate CI job while still using `aspire deploy` for endpoints).
7. **Local catalog staging in `nb setup --assembly`.** `nb setup --assembly <path> --platform <type>` stages the local contracts assembly into the WebApp zip and sets `NimBus__PlatformType` / `NimBus__PlatformAssembly` on the deployed WebApp, matching `--platform-package`.
8. **Deploy-ready `nb init` starter.** `nb init` includes `Aspire.Hosting.Azure.AppContainers` (`builder.AddAzureContainerAppEnvironment("aca")`) and `.WithExternalHttpEndpoints()` on the sample publisher, so `nb init` -> `aspire run` -> `aspire deploy` works out of the box.

### Non-goals

- Replacing `nb setup`'s Bicep templates (`deploy.core.bicep`, `deploy.webapp.bicep`, `deploy.network.bicep`) with raw Aspire Bicep for the NimBus Resolver/WebApp. `nb setup` remains the single, tested, battle-hardened platform deployer (including Flex Consumption Resolver, App Service WebApp, SQL subnet-only firewall + NAT Gateway, and secretless Entra FIC).
- Automatically running `AddAzureContainerAppEnvironment` inside `AddNimBus<T>()`. The AppHost owns its compute environment target (ACA, AKS, App Service, or customized ACA), following Aspire 17's single-compute-environment convention.
- Implementing `aspire destroy` teardown of `nb setup` resources in v1 (Aspire's resource-group destroy or `az group delete` handles teardown).
- Changing any local run-mode behavior of `AddNimBus<T>()` or the low-level `AddNimBus*` methods.

## 3. Design

### 3.1 Mode Split in `AddNimBus`

`AddNimBus` checks `builder.ExecutionContext.IsPublishMode`:

- **Run mode (`IsPublishMode == false`):** Identical to Spec 054. Adds emulator, SQL Server container, topology tool, Resolver tool, WebApp tool, and `FollowChildrenAsync`.
- **Publish / Deploy mode (`IsPublishMode == true`):**
  1. Adds `NimBusResource` (excluded from manifest, `IsPublishMode = true`).
  2. Skips emulator, SQL Server container, topology tool, Resolver tool, WebApp tool, and `FollowChildrenAsync`.
  3. Initializes `AzureDeployment` (`NimBusAzureDeploymentOptions`) with zero-config defaults derived from `PlatformType`, `builder.Environment.EnvironmentName`, and `NimBus:Deployment:*` configuration.
  4. Adds an `AzureServiceBusResource` named `$"{name}-servicebus"`, marked with `PublishAsExisting(serviceBusNamespace, azureDeployment.ResourceGroup)`. Stores it on `resource.ServiceBus` and `resource.AzureServiceBus` (recorded in `DefaultServiceBusResources` so `WithServiceBus(...)` can still replace it cleanly).
  5. Attaches the Aspire 17 deployment pipeline annotations (`WithPipelineStepFactory` and `WithPipelineConfiguration`) to `NimBusResource`.

### 3.2 Aspire 17 Pipeline Integration

`NimBusResource` contributes one deployment step and one pipeline configuration callback:

- **Step name:** `deploy-{name}-platform` (e.g., `deploy-nimbus-platform`)
- **Tags:** `[WellKnownPipelineTags.ProvisionInfrastructure]`
- **Dependencies:**
  - `DependsOn`: `WellKnownPipelineSteps.DeployPrereq`
  - `RequiredBy`: `WellKnownPipelineSteps.Deploy`
- **Pipeline configuration (`WithPipelineConfiguration`):**
  1. Finds the Azure provisioning context step (`create-provisioning-context`, on `AzureEnvironmentResource` or by name) and adds `platformStep.DependsOn(provisioningContextStep)`. This guarantees Aspire completes `validate-azure-login` and resolves subscription, resource group, and location before `nb setup` runs.
  2. When the stack still uses its default `AzureServiceBusResource`, finds every `ProvisionInfrastructure` step associated with that resource (e.g., `provision-nimbus-servicebus`) and adds `sbStep.DependsOn(platformStep)`. This guarantees `nb setup` has already created the Service Bus namespace and topology before Aspire's Bicep binds it via `existing` and executes role-assignment deployments for Container App managed identities.
  3. Because `WellKnownPipelineSteps.Publish` does not depend on `WellKnownPipelineSteps.Deploy` or `provision-*`, `aspire publish` emits Bicep/manifest artifacts cleanly without executing `nb setup`.

Resulting `aspire deploy` execution order:

```
process-parameters
  -> deploy-prereq
  -> validate-azure-login
  -> create-provisioning-context          (resolves Subscription, Resource Group, Location)
  -> deploy-nimbus-platform               (runs `nb setup`: RG, VNet/NAT, SQL, Service Bus, topology, Resolver, WebApp, Entra FIC)
  -> provision-nimbus-servicebus          (Bicep `existing` binding + outputs hostname/endpoint)
  -> provision-nimbus-servicebus-roles    (grants DataSender + DataReceiver RBAC to endpoint Managed Identities)
  -> provision-aca-acr / provision-aca    (parallel with platform/SB once provisioning context is ready)
  -> build-* / push-* / deploy-*          (builds, pushes, and deploys user endpoints to Azure Container Apps)
  -> deploy
```

### 3.3 Azure Deployment Configuration (`WithAzureDeployment`)

```csharp
public enum NimBusAzureAuthMode
{
    /// <summary>Secretless Entra ID app registration with Managed Identity FIC (<c>--auth entra-auto</c>).</summary>
    EntraAuto,

    /// <summary>SQL Server username/password sign-in (<c>--auth identity</c>).</summary>
    Identity,

    /// <summary>Do not configure WebApp sign-in during setup (<c>--auth none</c>).</summary>
    None,
}

public sealed class NimBusAzureDeploymentOptions
{
    public string? SolutionId { get; set; }
    public string? Environment { get; set; }
    public string? ResourceGroup { get; set; }
    public string? Location { get; set; }
    public string? ResourceNamePostfix { get; set; }
    public string? ServiceBusNamespaceName { get; set; }
    public NimBusStoreProvider? StorageProvider { get; set; }
    public bool? CreateNetwork { get; set; }
    public string? VnetAddressPrefix { get; set; }
    public bool CreateResourceGroup { get; set; } = true;
    public NimBusAzureAuthMode Auth { get; set; } = NimBusAzureAuthMode.EntraAuto;
    public IList<string> AdminUserObjectIds { get; } = [];
    public IList<string> AdminGroupObjectIds { get; } = [];
    public string? IdentityAdminEmail { get; set; }
    public IResourceBuilder<ParameterResource>? IdentityAdminPassword { get; set; }
    public string? PlatformPackage { get; set; }
    public string? PlatformFeed { get; set; }
    public string? ResolverPlan { get; set; }
    public string? ManagementPlanSku { get; set; }
    public bool FromSource { get; set; }
    public string? RepoRoot { get; set; }
    public bool SkipPlatformDeploy { get; set; }
    public IList<string> AdditionalArguments { get; } = [];
}

public static IResourceBuilder<NimBusResource> WithAzureDeployment(
    this IResourceBuilder<NimBusResource> nimbus,
    Action<NimBusAzureDeploymentOptions> configure);
```

#### Resolution & Defaults

1. **`SolutionId`**: Explicit `options.SolutionId` -> `NimBus:Deployment:SolutionId` config -> derived from `PlatformType` (first dot-separated segment when qualified, else type name stripped of `PlatformConfiguration`/`Platform`, normalized to lowercase ASCII letters/digits; fallback `"nimbus"`).
2. **`Environment`**: Explicit `options.Environment` -> `NimBus:Deployment:Environment` config -> normalized `builder.Environment.EnvironmentName` (`"Production"` -> `"prod"`, `"Development"` -> `"dev"`, `"Staging"` -> `"staging"`, else normalized lowercase alphanumeric).
3. **`ServiceBusNamespaceName`**: Explicit `options.ServiceBusNamespaceName` -> `NimBus:Deployment:ServiceBusNamespaceName` -> `sb-{solutionId}-{environment}` (plus `-{postfix}` when `ResourceNamePostfix` is set), matching `NamingConventions.Build` in `NimBus.CommandLine`.
4. **`ResourceGroup`**: Explicit `options.ResourceGroup` -> `NimBus:Deployment:ResourceGroup` -> at deploy-step time, resolved from `AzureEnvironmentResource.ResourceGroupName`, `IDeploymentStateManager` (`Azure:ResourceGroup`), or `Azure:ResourceGroup` config. When `options.ResourceGroup` is `null`, `PublishAsExisting` uses `resourceGroup: null` so Aspire binds the namespace in the same resource group as the ACA environment. When `options.ResourceGroup` is set, `PublishAsExisting` targets that resource group explicitly.
5. **`Location`**: Explicit `options.Location` -> `NimBus:Deployment:Location` -> at deploy-step time, resolved from `AzureEnvironmentResource.Location`, `IDeploymentStateManager` (`Azure:Location`), or `Azure:Location` config.
6. **`StorageProvider`**: Explicit `options.StorageProvider` -> `NimBus:Deployment:StorageProvider` -> `resource.StoreProvider` (defaults to `SqlServer`; switches to `CosmosDb` if `.WithCosmosStore(...)` was called).
7. **`CreateNetwork`**: Explicit `options.CreateNetwork` -> `true` when effective storage provider is `SqlServer`, `false` when `CosmosDb`.
8. **`Auth`**: Defaults to `NimBusAzureAuthMode.EntraAuto` (`--auth entra-auto`). When `Identity`, requires `IdentityAdminEmail` and `IdentityAdminPassword` (which is passed exclusively via `NIMBUS_IDENTITY_ADMIN_PASSWORD` environment variable to the child `nb` process, never on the command line or in logs).
9. **Platform catalog**: When `PlatformPackage` is configured (or `NimBus:Deployment:PlatformPackage`), passes `--platform-package <id@version>` (plus optional `--platform-feed <url>`) and `--platform <PlatformType>`. Otherwise passes `--assembly <PlatformAssemblyPath> --platform <PlatformType>`.
10. **Validation**: `WithAzureDeployment` validates conflicting options eagerly (e.g. `Auth == Identity` without SQL Server or email/password; `AdminUserObjectIds`/`AdminGroupObjectIds` without `EntraAuto`; `CreateNetwork == true` with `CosmosDb`; `VnetAddressPrefix` without `CreateNetwork`). Updating `SolutionId`, `Environment`, `ResourceNamePostfix`, `ServiceBusNamespaceName`, or `ResourceGroup` automatically refreshes the `ExistingAzureResourceAnnotation` on the default `AzureServiceBusResource`.

#### Invoking `nb setup`

The pipeline step executes `nb setup` via `dotnet tool exec Akaule.NimBus.CommandLine[@<version>] -- setup ...` (matching `NimBusTools` version resolution: explicit `version` -> `NIMBUS_TOOL_VERSION` -> package version), or an explicit CLI path via `NIMBUS_CLI_PATH` configuration (useful for local/CI overrides). Output lines are streamed to the step logger (`context.Logger`), task progress is updated via `context.ReportingStep.CreateTaskAsync(...)`, and on success `context.Summary` receives:

- `NimBus WebApp`: `https://webapp-{solutionId}-{env}-management[-{postfix}].azurewebsites.net`
- `NimBus Service Bus`: `{serviceBusNamespace}.servicebus.windows.net`
- `NimBus Resolver`: `func-{solutionId}-{env}-resolver[-{postfix}]`

When `SkipPlatformDeploy` is `true`, the step reports a succeeded skipped task and leaves the existing Service Bus binding and endpoint RBAC intact.

### 3.4 Endpoint Wiring in Publish / Deploy Mode

When `AddEndpoint(...)` or `.WithReference(nimbus, configure)` is called in publish mode:

- **Default `AzureServiceBusResource`:**
  - Calls `endpoint.WithReference(azureServiceBus, connectionName: "servicebus")` (sets `ConnectionStrings__servicebus` to the Azure Service Bus endpoint for Managed Identity auth via `AddAzureServiceBusClient("servicebus")` and registers the Azure reference).
  - Calls `endpoint.WithRoleAssignments(azureServiceBus, ServiceBusBuiltInRole.AzureServiceBusDataSender, ServiceBusBuiltInRole.AzureServiceBusDataReceiver)` so Aspire assigns least-privilege Managed Identity RBAC roles on the Service Bus namespace for every Container App endpoint.
  - Sets `AzureWebJobsServiceBus__fullyQualifiedNamespace` to `azureServiceBus.Resource.HostName` so Azure Functions endpoints authenticate with Managed Identity as well.
  - Does not add `WaitForCompletion(topology)` because topology is provisioned by `deploy-{name}-platform` before endpoints deploy.
- **User-supplied `WithServiceBus(custom)`:**
  - Sets `ConnectionStrings__servicebus` and `AzureWebJobsServiceBus` from the custom resource (no `WaitForCompletion(topology)`).
- **`o.Database()` in publish mode:**
  - When the user explicitly supplied a SQL database resource via `WithSqlServerStore(db)`, wires `ConnectionStrings__nimbus` to `db` and waits for it.
  - Otherwise throws `InvalidOperationException` explaining that NimBus's Azure SQL database is locked to the NimBus platform VNet and endpoints needing a database in Azure should reference their own Azure SQL database.

### 3.5 Local Assembly Staging in `nb setup --assembly`

In `src/NimBus.CommandLine/`:

- Add `PlatformPackage.FromAssembly(string assemblyPath, string? platformTypeName)` which validates the file, resolves the `IPlatform` type via `PlatformLoader.Load`, and wraps the assembly path and resolved type name in a `PlatformPackage`.
- In `SetupCommand.cs`:
  - Reject passing both `--assembly` and `--platform-package` simultaneously (`CommandException`).
  - When `--assembly` is provided (and `--platform-package` is not), resolve `PlatformPackage.FromAssembly(setupAssembly.Value()!, setupPlatform.Value())` and pass it to both `ServiceBusTopologyProvisioner` (via `CreateFactory()`) and `AppDeploymentService` so the WebApp zip carries the contracts assembly and `NimBus__PlatformType` / `NimBus__PlatformAssembly` are configured on App Service.
  - When neither `--assembly` nor `--platform-package` is provided, behavior is unchanged (built-in platform, stale settings cleared on WebApp).

### 3.6 `nb init` Starter AppHost Update

In `ProjectScaffolder.cs` (`starter` mode):

- Add `<PackageReference Include="Aspire.Hosting.Azure.AppContainers" Version="17.0.0" />` to `<Name>.AppHost.csproj`.
- Add `builder.AddAzureContainerAppEnvironment("aca");` to `<Name>.AppHost/Program.cs`.
- Add `.WithExternalHttpEndpoints()` to the `publisher` endpoint so its `/publish/order` routes are reachable after `aspire deploy`.
- Document `aspire deploy` in the scaffolded `README.md` alongside `nb setup`.

## 4. Security Considerations

- **Zero Service Bus SAS keys in Azure:** Endpoints connect via `DefaultAzureCredential` / User-Assigned Managed Identity with least-privilege RBAC (`Azure Service Bus Data Sender` + `Azure Service Bus Data Receiver`) assigned by Aspire Bicep on the existing Service Bus namespace.
- **Secretless Entra ID by default:** `deploy-{name}-platform` defaults to `--auth entra-auto` (Managed Identity Federated Identity Credential, zero client secrets).
- **No secret leakage:** `IdentityAdminPassword` (when `Auth == Identity`) is resolved asynchronously and passed only via child-process environment variable `NIMBUS_IDENTITY_ADMIN_PASSWORD`, never in command-line arguments, logs, or pipeline summaries.
- **Strict SQL firewall preserved:** `--storage-provider sqlserver --create-network` provisions delegated subnets with `Microsoft.Sql` service endpoints and a NAT Gateway; `AllowAllWindowsAzureIps` is never used.
- **`aspire publish` is side-effect-free:** `nb setup` never executes during `aspire publish`.

## 5. Verification Plan

1. **`tests/NimBus.AspireHosting.Tests/`**:
   - Update `AppModel.cs` so existing run-mode tests run in run mode (`IsRunMode == true`) and new publish-mode tests run in publish mode (`IsPublishMode == true`).
   - Add `NimBusPublishDeployTests.cs` covering mode separation, `PublishAsExisting`, `WithAzureDeployment` validation and option overrides, endpoint Managed Identity / RBAC wiring, `Database()` behavior, local-only method safety in publish mode, Aspire 17 pipeline step & DAG configuration (`deploy` vs `publish`), `nb setup` argument & secret-env construction, and pipeline execution via a fake process runner.
2. **`tests/NimBus.CommandLine.Tests/`**:
   - Add tests for `PlatformPackage.FromAssembly` and WebApp zip staging + app settings with `nb setup --assembly`, mutual exclusion with `--platform-package`, and updated `InitCommandTests.cs`.
3. **Build, tests & docs**:
   - `dotnet build src/NimBus.slnx -c Release`
   - `dotnet test src/NimBus.slnx -c Release --no-build`
   - `npm --prefix website run build`
   - Smoke-check `aspire deploy --list-steps` against a starter AppHost using `AddNimBus<T>()` + `AddAzureContainerAppEnvironment("aca")` to verify the real Aspire 17 CLI resolves the exact step graph cleanly.
