# Plan — Spec 057: Real `aspire deploy` Support for NimBus (Aspire 17)

Date: 2026-12-15
Spec: [docs/spec/057-aspire-deploy/spec.md](../spec/057-aspire-deploy/spec.md)
Branch: `feat/aspire-deploy` (PR targeting `master`)

## Implementation Steps

### 1. Local Assembly WebApp Staging in `NimBus.CommandLine`
- Update `src/NimBus.CommandLine/PlatformPackage.cs`:
  - Add `PlatformPackage.FromAssembly(string assemblyPath, string? platformTypeName)` that loads/validates the assembly via `PlatformLoader.Load`, derives display metadata (`PackageId` = assembly file name without extension, `Version` = assembly version or `"local"`), and returns a `PlatformPackage` with `[fullPath]`, `fullPath`, and the resolved `FullName`.
- Update `src/NimBus.CommandLine/Commands/SetupCommand.cs`:
  - Reject specifying both `--assembly` and `--platform-package` with a clear `CommandException`.
  - When `--assembly` is specified (without `--platform-package`), build `setupPlatformPackage = PlatformPackage.FromAssembly(setupAssembly.Value()!, setupPlatform.Value())` so both `ServiceBusTopologyProvisioner` and `AppDeploymentService` receive the customer's catalog.

### 2. Publish/Deploy Mode in `NimBus.AspireHosting`
- Add `Aspire.Hosting.Azure.ServiceBus` (`17.0.0`) to `src/NimBus.AspireHosting/NimBus.AspireHosting.csproj` and update package description.
- Add new files in `src/NimBus.AspireHosting/`:
  - `NimBusAzureDeploymentOptions.cs`: `NimBusAzureAuthMode` enum, `NimBusAzureDeploymentOptions` class, validation, naming normalization helpers (`DeriveSolutionId`, `NormalizeEnvironmentName`, `BuildServiceBusNamespace`, `BuildWebAppUrl`, `BuildResolverName`), and `nb setup` argument & environment builder.
  - `NimBusDeploymentPipeline.cs`: Aspire 17 `PipelineStep` factory + `PipelineConfiguration` wiring (`deploy-{name}-platform` depending on `deploy-prereq` and `create-provisioning-context`, required by `WellKnownPipelineSteps.Deploy` and the default `AzureServiceBusResource` provisioning steps), Azure context resolution (`AzureEnvironmentResource`, `IDeploymentStateManager`, `IConfiguration`), process runner abstraction (`INimBusCliRunner` / default `Process` runner with live log streaming and secret-safe env vars), `IReportingStep` task updates, and `PipelineSummary` entries.
- Update `src/NimBus.AspireHosting/NimBusResource.cs`:
  - Track `IsPublishMode`, `AzureServiceBus` (`IResourceBuilder<AzureServiceBusResource>?`), `AzureDeployment` (`NimBusAzureDeploymentOptions`), `ExplicitStoreInPublishMode`, and optional testable `CliRunner` hook.
  - Guard run-mode-only operations (`ApplyWebAppPorts`, `WaitForIdentityDatabase`, `Swap` against `WebApp`) when `IsPublishMode` is true.
  - Add `RefreshExistingServiceBusAnnotation()` so `WithAzureDeployment(...)` updates `ExistingAzureResourceAnnotation` cleanly regardless of call order.
  - Update `EnsureValid` to allow local-only run-mode combinations without breaking publish mode and validate publish-mode `Database()` requests cleanly.
- Update `src/NimBus.AspireHosting/NimBusBuilderExtensions.cs`:
  - Split `AddNimBus(...)` cleanly on `builder.ExecutionContext.IsPublishMode`:
    - Run mode: unchanged.
    - Publish mode: skip local emulator/SQL/topology/resolver/webapp/dashboard-watcher; add `AzureServiceBusResource` with `PublishAsExisting(...)`; attach `WithPipelineStepFactory` and `WithPipelineConfiguration`.
  - Add `WithAzureDeployment(this IResourceBuilder<NimBusResource>, Action<NimBusAzureDeploymentOptions>)`.
  - Make local-only methods (`WithMcp`, `WithWebAppPorts`, `WithAlertMail`, `WithServiceBusEmulator`, `WithWebApp(Action)`, `WithResolver(Action)`, `WithSqlServerStore(null)`) publish-mode safe.
  - Update `Connect<T>` (`AddEndpoint` / `WithReference(nimbus)`):
    - In publish mode with `AzureServiceBusResource`: call `WithReference(azureServiceBus, connectionName: "servicebus")`, `WithRoleAssignments(azureServiceBus, ServiceBusBuiltInRole.AzureServiceBusDataSender, ServiceBusBuiltInRole.AzureServiceBusDataReceiver)`, and set `AzureWebJobsServiceBus__fullyQualifiedNamespace` to `azureServiceBus.Resource.HostName`; omit `WaitForCompletion(topology)`.
    - Handle `WithReference(nimbus, o => o.Database())` cleanly in publish mode (works if user supplied explicit SQL store; throws actionable error otherwise).

### 3. `nb init` Starter AppHost Update
- Update `src/NimBus.CommandLine/ProjectScaffolder.cs`:
  - Add `Aspire.Hosting.Azure.AppContainers` (`17.0.0`) to `<Name>.AppHost.csproj`.
  - Add `builder.AddAzureContainerAppEnvironment("aca");` and `.WithExternalHttpEndpoints()` on `publisher` in `<Name>.AppHost/Program.cs`.
  - Add an `aspire deploy` section to the scaffolded `README.md`.

### 4. Unit Tests
- Update `tests/NimBus.AspireHosting.Tests/AppModel.cs`:
  - Use run-mode builder for run-mode tests (`CreateBuilder` / `CreateRunBuilder`) and add `CreatePublishBuilder` for publish/deploy tests.
- Add `tests/NimBus.AspireHosting.Tests/NimBusPublishDeployTests.cs`:
  - Verify publish-mode model shape, `PublishAsExisting` annotation & updates, `WithAzureDeployment` options & validation, endpoint Managed Identity & RBAC wiring, `Database()` behavior, local-only no-ops, `WithServiceBus` / `WithCosmosStore` in publish mode, pipeline DAG (`deploy` vs `publish`), `nb setup` command & secret-env construction, and full pipeline step execution with a fake CLI runner.
- Update `tests/NimBus.CommandLine.Tests/`:
  - Add tests in `PlatformPackageTests.cs` / `PlatformAppSettingsTests.cs` for `PlatformPackage.FromAssembly` and WebApp zip staging + app settings.
  - Update `InitCommandTests.cs` for the updated AppHost & README.

### 5. Documentation & Verification
- Update `docs/building-adapters.md` and `docs/getting-started.md` (and `docs/features.md` if applicable) to document `aspire deploy` with `AddNimBus<T>()` and `WithAzureDeployment(...)`.
- Run:
  - `dotnet build src/NimBus.slnx -c Release`
  - `dotnet test src/NimBus.slnx -c Release --no-build`
  - `npm --prefix website run build`
  - `aspire deploy --list-steps` smoke verification on a real starter AppHost.
- Commit and open PR against `master`.
