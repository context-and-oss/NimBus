# Housekeeping: dependency alignment and audit report

This report backs the AF-297 housekeeping change. It records the dependency audit, the version alignment, the compile-property cleanup, solution membership and the unused-reference check. Outdated and vulnerable packages listed here are findings for later tasks: apart from the alignment in section 2, this change upgrades nothing.

## 1. Run details

- **Commit:** `5c682490daf2fd5d2bc6577dc33108a2af887a2f` (`master`, the base of this change). The audit commands ran against this commit before any edit, so the outdated list shows the pre-alignment versions; section 2 lists what the change itself moved.
- **Date:** 2026-12-15 (22:08 UTC)
- **Tooling:** .NET SDK 10.0.4xx (pinned by `global.json`), Node.js 26, npm against `https://registry.npmjs.org`, NuGet against `https://api.nuget.org/v3/index.json`.
- **Commands:**
  - `dotnet list src/NimBus.slnx package --outdated`
  - `dotnet list src/NimBus.slnx package --vulnerable --include-transitive`
  - `npm audit` in `src/NimBus.WebApp/ClientApp`
  - `npm audit` in `website`

The base solution had 78 projects; the five CloudEventsInterop projects added by this change (section 5) were not in it when the commands ran. They reference only packages that already appear below (`Aspire.Azure.Messaging.ServiceBus`, `Azure.Messaging.ServiceBus`, `Microsoft.SourceLink.GitHub`).

## 2. Version alignment made by this change

Direct `<PackageReference>` versions only; no transitive pins were added and central package management stays off (`Directory.Packages.props` is unchanged).

| Package | Before | After | Why |
| --- | --- | --- | --- |
| `Azure.Core` | 1.62.0 (`NimBus.Alerts`), 1.64.0 (`NimBus.Extensions.Http`) | 1.64.0 | Requested alignment (the one permitted minor bump). |
| `Microsoft.Extensions.DependencyInjection` | 10.0.14 (10 refs), 10.0.16 (1 ref) | 10.0.16 | Requested alignment. |
| `Microsoft.Extensions.Hosting` | 10.0.14 (11 refs), 10.0.16 (1 ref) | 10.0.16 | Requested alignment. |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.14 (8 refs), 10.0.16 (1 ref) | 10.0.16 | Requested alignment. |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.14 | 10.0.16 | NU1605 after the bump (e.g. `NimBus.Core -> Microsoft.Extensions.Logging.Abstractions 10.0.16 -> Microsoft.Extensions.DependencyInjection.Abstractions (>= 10.0.16)`). |
| `Microsoft.Extensions.Options` | 10.0.14 | 10.0.16 | NU1605 (`NimBus.MessageStore.SqlServer.Tests -> Microsoft.Extensions.Hosting 10.0.16 -> Microsoft.Extensions.Options (>= 10.0.16)`). |
| `Microsoft.Extensions.Configuration.Binder` | 10.0.14 | 10.0.16 | NU1605 (`CrmErpDemo.LoadTest -> Microsoft.Extensions.Hosting 10.0.16 -> Microsoft.Extensions.Configuration.Binder (>= 10.0.16)`). |
| `Microsoft.Extensions.Configuration.EnvironmentVariables` | 10.0.14 | 10.0.16 | NU1605 via `Microsoft.Extensions.Hosting` 10.0.16 (`CrmErpDemo.LoadTest`). |
| `Microsoft.Extensions.Configuration.UserSecrets` | 10.0.14 | 10.0.16 | NU1605 via `Microsoft.Extensions.Hosting` 10.0.16 (`CrmErpDemo.LoadTest`). |
| `Microsoft.Extensions.Configuration` | 10.0.14 | 10.0.16 | NU1605 on the second restore, after `Configuration.Binder` moved to 10.0.16 (`NimBus.MessageStore.CosmosDb`). |
| `Microsoft.Extensions.Configuration.Abstractions` | 10.0.14 | 10.0.16 | NU1605 on the second restore, same chain. |

Each sibling was bumped in every project that references it directly, so every `Microsoft.Extensions.*` package ID is now declared at one version across all tracked `.csproj` files. The third restore reported no NU1605. `Microsoft.Extensions.Configuration.CommandLine`, `Configuration.Json`, `Diagnostics.HealthChecks`, `Hosting.Abstractions`, `Http`, `Logging` and `Options.ConfigurationExtensions` raised no downgrade and stay at 10.0.14 (each at a single version).

**Changes outside the `Microsoft.Extensions.*` 10.0.x family to make restore succeed: none.** `Microsoft.AspNetCore.*`, EF Core, `System.*`, `Microsoft.Extensions.TimeProvider.Testing` 9.0.0, `Microsoft.Extensions.Http.Resilience` and `Microsoft.Extensions.ServiceDiscovery` 10.11.0 are unchanged.

## 3. Compile properties

`Directory.Build.props` sets `TargetFramework=net10.0`, `Nullable=enable`, `ImplicitUsings=enable` and `LangVersion=latest` for every project. The change removed the identical re-declarations from 82 project files: 79 `TargetFramework`, 34 `ImplicitUsings`, 13 `Nullable`, 4 `LangVersion`, plus the single-value `<TargetFrameworks>net10.0</TargetFrameworks>` in `src/NimBus/NimBus.csproj` and `src/NimBus.Abstractions/NimBus.Abstractions.csproj`. One `<PropertyGroup>` left empty (`samples/AspirePubSub/AspirePubSub.Subscriber`) was deleted. No project declared a different value.

Pack parity: `dotnet pack src/NimBus.slnx -c Release --no-build` produced the same 28 `Akaule.NimBus.*` package IDs before and after, with the same layout: 24 libraries under `lib/net10.0/` and the four tool packages (`CommandLine`, `Resolver.Host`, `ServiceBusEmulator`, `WebApp`) under `tools/net10.0/`, as at the base commit. The Azure Functions projects (`NimBus.Resolver`, `Erp.Adapter.Functions`, `DataPlatform.Adapter.Functions`) build in Release and still emit `functions.metadata` and `worker.config.json`, so the `_ToolingSuffix` workaround in `src/Directory.Build.targets` (keyed on `TargetFrameworkVersion`) still applies.

## 4. Audit results

### 4.1 NuGet vulnerabilities

`dotnet list src/NimBus.slnx package --vulnerable --include-transitive` reported, for all 78 projects: "has no vulnerable packages given the current sources". No advisories.

### 4.2 npm vulnerabilities

- `src/NimBus.WebApp/ClientApp`: `found 0 vulnerabilities`.
- `website`: **30 moderate** vulnerabilities, all from one root:

| Package | Current range | Fixed version | Advisories | Severity | Path |
| --- | --- | --- | --- | --- | --- |
| `css-what` | 2.0.0 - 8.0.0 | none available | GHSA-4x64-245j-54h4 (CSS injection via re-emitted delimiters), GHSA-2xp8-p559-r942 and GHSA-9j36-46c5-8qff (stack exhaustion on deeply nested selectors) | moderate | `css-select`, `cheerio-select` / `cheerio`, `renderkid` / `pretty-error` / `html-webpack-plugin`, `svgo` / `postcss-svgo` / `cssnano*`, which pull in all of `@docusaurus/*` 3.10.2 and `@easyops-cn/docusaurus-search-local` 0.55.3 |

npm offers only `npm audit fix --force`, which would move Docusaurus to a 4.0 canary. The affected code runs at build time on trusted Markdown and CSS, not in the published site.

### 4.3 Outdated NuGet packages

Consolidated from `dotnet list src/NimBus.slnx package --outdated` at the base commit (one row per package and resolved version). "Kind" compares the resolved version with the latest available. Rows for packages the change aligned show the base version.

| Package | Resolved | Latest | Kind | Projects | Affected projects |
| --- | --- | --- | --- | --- | --- |
| `Anthropic` | 13.5.0 | 13.21.0 | minor | 1 | EnrichmentAgent |
| `Aspire.Azure.Messaging.ServiceBus` | 17.0.0 | 17.0.1 | patch | 9 | AspirePubSub.Publisher, AspirePubSub.ResolverWorker, AspirePubSub.Subscriber, AspirePubSub.WarehouseSubscriber, Crm.Adapter, Crm.Api, CrmErpDemo.AgentZone, Erp.Api, RegionalHub |
| `Aspire.Hosting` | 17.0.0 | 17.0.1 | patch | 2 | NimBus.AspireHosting, NimBus.ServiceBusEmulator.AspireHosting |
| `Aspire.Hosting.AppHost` | 17.0.0 | 17.0.1 | patch | 2 | CrmErpDemo.AppHost, NimBus.AppHost |
| `Aspire.Hosting.Azure.AppContainers` | 17.0.0 | 17.0.1 | patch | 1 | CrmErpDemo.AppHost |
| `Aspire.Hosting.Azure.ApplicationInsights` | 17.0.0 | 17.0.1 | patch | 1 | CrmErpDemo.AppHost |
| `Aspire.Hosting.Azure.Functions` | 17.0.0 | 17.0.1 | patch | 1 | CrmErpDemo.AppHost |
| `Aspire.Hosting.Azure.ServiceBus` | 17.0.0 | 17.0.1 | patch | 2 | CrmErpDemo.AppHost, NimBus.AspireHosting |
| `Aspire.Hosting.Azure.Sql` | 17.0.0 | 17.0.1 | patch | 1 | CrmErpDemo.AppHost |
| `Aspire.Hosting.Dotnet` | 17.0.0 | 17.0.1 | patch | 4 | CrmErpDemo.AppHost, NimBus.AppHost, NimBus.AspireHosting, NimBus.ServiceBusEmulator.AspireHosting |
| `Aspire.Hosting.JavaScript` | 17.0.0 | 17.0.1 | patch | 1 | CrmErpDemo.AppHost |
| `Aspire.Hosting.SqlServer` | 17.0.0 | 17.0.1 | patch | 3 | CrmErpDemo.AppHost, NimBus.AppHost, NimBus.AspireHosting |
| `Aspire.Hosting.Testing` | 17.0.0 | 17.0.1 | patch | 1 | CrmErpDemo.AppHost.Tests |
| `Azure.Core` | 1.62.0 | 1.65.1 | minor | 1 | NimBus.Alerts |
| `Azure.Core` | 1.64.0 | 1.65.1 | minor | 1 | NimBus.Extensions.Http |
| `Dapper` | 2.1.89 | 2.1.100 | patch | 1 | NimBus.MessageStore.SqlServer |
| `Grpc.Net.ClientFactory` | 2.64.0 | 2.85.0 | minor | 2 | NimBus.ServiceDefaults, NimBus.WebApp |
| `MSTest.TestAdapter` | 4.5.2 | 4.5.3 | patch | 28 | CrmErpDemo.AppHost.Tests, CrmErpDemo.LoadTest.Tests, EnrichmentAgent.Tests, FailureAgent.Runner.Tests, NimBus.Adapter.Mcp.Tests, NimBus.Agents.Tests, NimBus.Alerts.Tests, NimBus.AspireHosting.Tests, NimBus.CommandLine.Tests, NimBus.Core.Tests, NimBus.EndToEnd.Tests, NimBus.Extensions.Http.Tests, Nim |
| `MSTest.TestFramework` | 4.5.2 | 4.5.3 | patch | 29 | CrmErpDemo.AppHost.Tests, CrmErpDemo.LoadTest.Tests, EnrichmentAgent.Tests, FailureAgent.Runner.Tests, NimBus.Adapter.Mcp.Tests, NimBus.Agents.Tests, NimBus.Alerts.Tests, NimBus.AspireHosting.Tests, NimBus.CommandLine.Tests, NimBus.Core.Tests, NimBus.EndToEnd.Tests, NimBus.Extensions.Http.Tests, Nim |
| `Microsoft.AspNetCore.Identity.EntityFrameworkCore` | 10.0.16 | 11.0.1 | major | 1 | NimBus.Extensions.Identity |
| `Microsoft.AspNetCore.Identity.UI` | 10.0.16 | 11.0.1 | major | 1 | NimBus.Extensions.Identity |
| `Microsoft.AspNetCore.Mvc.Testing` | 10.0.14 | 11.0.1 | major | 1 | NimBus.WebApp.Tests |
| `Microsoft.AspNetCore.SignalR.Client` | 10.0.14 | 11.0.1 | major | 1 | NimBus.WebApp.Tests |
| `Microsoft.AspNetCore.TestHost` | 10.0.14 | 11.0.1 | major | 5 | CrmErpDemo.AppHost.Tests, NimBus.Adapter.Mcp.Tests, NimBus.Extensions.IntegrationIntelligence.Tests, NimBus.ServiceDefaults.Tests, NimBus.WebApp.Tests |
| `Microsoft.Azure.Cosmos` | 3.63.3 | 3.65.0 | minor | 2 | NimBus.Extensions.IntegrationIntelligence, NimBus.MessageStore.CosmosDb |
| `Microsoft.Bcl.Cryptography` | 10.0.16 | 11.0.1 | major | 5 | CrmErpDemo.AppHost, NimBus.Adapter.Mcp, NimBus.AppHost, NimBus.AspireHosting, NimBus.WebApp |
| `Microsoft.Data.SqlClient` | 7.1.1 | 8.0.0 | major | 9 | NimBus.CommandLine, NimBus.Extensions.Identity.Tests, NimBus.Extensions.IntegrationIntelligence, NimBus.Inbox.SqlServer, NimBus.Inbox.SqlServer.Tests, NimBus.MessageStore.SqlServer, NimBus.MessageStore.SqlServer.Tests, NimBus.Outbox.SqlServer, NimBus.Outbox.SqlServer.Tests |
| `Microsoft.Data.SqlClient.Extensions.Azure` | 7.1.1 | 8.0.0 | major | 4 | NimBus.Extensions.IntegrationIntelligence, NimBus.Inbox.SqlServer, NimBus.MessageStore.SqlServer, NimBus.Outbox.SqlServer |
| `Microsoft.EntityFrameworkCore.Design` | 10.0.14 | 11.0.1 | major | 2 | Crm.Api, Erp.Api |
| `Microsoft.EntityFrameworkCore.SqlServer` | 10.0.14 | 11.0.1 | major | 3 | Crm.Api, Erp.Api, NimBus.Extensions.Identity |
| `Microsoft.Extensions.Configuration` | 10.0.14 | 11.0.1 | major | 1 | NimBus.MessageStore.CosmosDb |
| `Microsoft.Extensions.Configuration.Abstractions` | 10.0.14 | 11.0.1 | major | 3 | NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer, NimBus.OpenTelemetry |
| `Microsoft.Extensions.Configuration.Binder` | 10.0.14 | 11.0.1 | major | 4 | CrmErpDemo.LoadTest, FailureAgent.Runner, NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer |
| `Microsoft.Extensions.Configuration.CommandLine` | 10.0.14 | 11.0.1 | major | 1 | FailureAgent.Runner |
| `Microsoft.Extensions.Configuration.EnvironmentVariables` | 10.0.14 | 11.0.1 | major | 2 | CrmErpDemo.LoadTest, FailureAgent.Runner |
| `Microsoft.Extensions.Configuration.Json` | 10.0.14 | 11.0.1 | major | 1 | FailureAgent.Runner |
| `Microsoft.Extensions.Configuration.UserSecrets` | 10.0.14 | 11.0.1 | major | 1 | CrmErpDemo.LoadTest |
| `Microsoft.Extensions.DependencyInjection` | 10.0.14 | 11.0.1 | major | 10 | NimBus.Core.Tests, NimBus.EndToEnd.Tests, NimBus.Extensions.Http.Tests, NimBus.Extensions.Notifications.Tests, NimBus.Inbox.AzureTables.Tests, NimBus.Inbox.SqlServer.Tests, NimBus.MessageStore.CosmosDb.Tests, NimBus.MessageStore.InMemory.Tests, NimBus.MessageStore.SqlServer.Tests, NimBus.SDK.Tests |
| `Microsoft.Extensions.DependencyInjection` | 10.0.16 | 11.0.1 | major | 1 | NimBus.Extensions.Identity.Tests |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | 10.0.14 | 11.0.1 | major | 11 | NimBus.Core, NimBus.Inbox.AzureTables, NimBus.Inbox.SqlServer, NimBus.Manager, NimBus.MessageStore.Abstractions, NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer, NimBus.OpenTelemetry, NimBus.Outbox.SqlServer, NimBus.SDK, NimBus.Testing |
| `Microsoft.Extensions.Diagnostics.HealthChecks` | 10.0.14 | 11.0.1 | major | 3 | NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer, NimBus.ServiceBus |
| `Microsoft.Extensions.Hosting` | 10.0.14 | 11.0.1 | major | 9 | AspirePubSub.ResolverWorker, AspirePubSub.Subscriber, AspirePubSub.WarehouseSubscriber, CrmErpDemo.AgentZone, CrmErpDemo.LoadTest, EnrichmentAgent, NimBus.MessageStore.SqlServer.Tests, NimBus.Resolver.Host, RegionalHub |
| `Microsoft.Extensions.Hosting` | 10.0.16 | 11.0.1 | major | 1 | NimBus.Extensions.Identity.Tests |
| `Microsoft.Extensions.Hosting.Abstractions` | 10.0.14 | 11.0.1 | major | 5 | NimBus.Agents, NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer, NimBus.OpenTelemetry, NimBus.SDK |
| `Microsoft.Extensions.Http` | 10.0.14 | 11.0.1 | major | 5 | NimBus.Agents, NimBus.Extensions.Http, NimBus.Extensions.Http.Tests, NimBus.Extensions.Notifications, NimBus.Extensions.Notifications.Tests |
| `Microsoft.Extensions.Http.Resilience` | 10.11.0 | 11.1.0 | major | 1 | NimBus.ServiceDefaults |
| `Microsoft.Extensions.Logging` | 10.0.14 | 11.0.1 | major | 2 | NimBus.Core.Tests, NimBus.Extensions.Notifications.Tests |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.14 | 11.0.1 | major | 8 | NimBus.Agents, NimBus.Alerts, NimBus.Core, NimBus.Extensions.Notifications.Tests, NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer, NimBus.OpenTelemetry, NimBus.SDK |
| `Microsoft.Extensions.Logging.Abstractions` | 10.0.16 | 11.0.1 | major | 1 | NimBus.Extensions.Identity.Tests |
| `Microsoft.Extensions.Options` | 10.0.14 | 11.0.1 | major | 4 | NimBus.MessageStore.CosmosDb, NimBus.MessageStore.SqlServer, NimBus.MessageStore.SqlServer.Tests, NimBus.OpenTelemetry |
| `Microsoft.Extensions.Options.ConfigurationExtensions` | 10.0.14 | 11.0.1 | major | 1 | NimBus.OpenTelemetry |
| `Microsoft.Extensions.ServiceDiscovery` | 10.11.0 | 11.1.0 | major | 1 | NimBus.ServiceDefaults |
| `Microsoft.Extensions.TimeProvider.Testing` | 9.0.0 | 11.1.0 | major | 10 | CrmErpDemo.AppHost.Tests, NimBus.Adapter.Mcp.Tests, NimBus.CommandLine.Tests, NimBus.Extensions.Http.Tests, NimBus.MessageStore.CosmosDb.Tests, NimBus.MessageStore.SqlServer.Tests, NimBus.Resolver.Tests, NimBus.SDK.Tests, NimBus.ServiceBus.Tests, NimBus.WebApp.Tests |
| `Microsoft.Identity.Client` | 4.92.0 | 4.93.0 | minor | 4 | NimBus.Manager, NimBus.MessageStore.CosmosDb, NimBus.Resolver, NimBus.ServiceBus |
| `Microsoft.Identity.Web` | 4.17.0 | 4.19.0 | minor | 1 | NimBus.WebApp |
| `Microsoft.Identity.Web.UI` | 4.17.0 | 4.19.0 | minor | 1 | NimBus.WebApp |
| `Microsoft.IdentityModel.JsonWebTokens` | 8.23.0 | 8.25.0 | minor | 1 | NimBus.Adapter.Mcp |
| `Microsoft.IdentityModel.Protocols.OpenIdConnect` | 8.23.0 | 8.25.0 | minor | 1 | NimBus.Adapter.Mcp |
| `Microsoft.NET.Test.Sdk` | 18.11.0 | 18.13.0 | minor | 28 | CrmErpDemo.AppHost.Tests, CrmErpDemo.LoadTest.Tests, EnrichmentAgent.Tests, FailureAgent.Runner.Tests, NimBus.Adapter.Mcp.Tests, NimBus.Agents.Tests, NimBus.Alerts.Tests, NimBus.AspireHosting.Tests, NimBus.CommandLine.Tests, NimBus.Core.Tests, NimBus.EndToEnd.Tests, NimBus.Extensions.Http.Tests, Nim |
| `Microsoft.SourceLink.GitHub` | 10.0.403 | 11.0.101 | major | 78 | AspirePubSub.Provisioner, AspirePubSub.Publisher, AspirePubSub.ResolverWorker, AspirePubSub.Subscriber, AspirePubSub.WarehouseSubscriber, Crm.Adapter, Crm.Api, CrmErpDemo.AgentZone, CrmErpDemo.AppHost, CrmErpDemo.AppHost.Tests, CrmErpDemo.Contracts, CrmErpDemo.LoadTest, CrmErpDemo.LoadTest.Tests, Cr |
| `ModelContextProtocol` | 2.3.1 | 2.4.1 | minor | 2 | CrmErpDemo.AppHost.Tests, NimBus.Adapter.Mcp.Tests |
| `ModelContextProtocol.AspNetCore` | 2.3.1 | 2.4.1 | minor | 2 | NimBus.Adapter.Mcp, NimBus.WebApp |
| `ModelContextProtocol.Core` | 2.3.1 | 2.4.1 | minor | 1 | FailureAgent.Runner |
| `NJsonSchema` | 11.6.1 | 11.6.2 | patch | 2 | EnrichmentAgent.Tests, NimBus.WebApp |
| `NSwag.AspNetCore` | 14.7.1 | 14.8.0 | minor | 1 | NimBus.WebApp |
| `NSwag.MSBuild` | 14.7.1 | 14.8.0 | minor | 1 | NimBus.WebApp |
| `OpenTelemetry` | 1.20.1 | 1.22.0 | minor | 1 | NimBus.OpenTelemetry.Tests |
| `OpenTelemetry.Api` | 1.20.1 | 1.22.0 | minor | 2 | NimBus.OpenTelemetry, NimBus.Resolver |
| `OpenTelemetry.Api.ProviderBuilderExtensions` | 1.20.1 | 1.22.0 | minor | 1 | NimBus.OpenTelemetry |
| `OpenTelemetry.Exporter.InMemory` | 1.20.1 | 1.22.0 | minor | 1 | NimBus.OpenTelemetry.Tests |
| `OpenTelemetry.Exporter.OpenTelemetryProtocol` | 1.20.1 | 1.22.0 | minor | 1 | NimBus.ServiceDefaults |
| `OpenTelemetry.Extensions.Hosting` | 1.20.1 | 1.22.0 | minor | 1 | NimBus.ServiceDefaults |
| `OpenTelemetry.Instrumentation.AspNetCore` | 1.20.1 | 1.21.0 | minor | 1 | NimBus.ServiceDefaults |
| `OpenTelemetry.Instrumentation.Http` | 1.20.1 | 1.21.0 | minor | 1 | NimBus.ServiceDefaults |
| `OpenTelemetry.Instrumentation.Runtime` | 1.20.1 | 1.21.0 | minor | 1 | NimBus.ServiceDefaults |
| `System.IO.Hashing` | 10.0.14 | 11.0.1 | major | 1 | NimBus.SDK |
| `System.Security.Cryptography.Pkcs` | 10.0.14 | 11.0.1 | major | 9 | Crm.Api, Erp.Api, NimBus.CommandLine, NimBus.Extensions.Identity, NimBus.Extensions.IntegrationIntelligence, NimBus.Inbox.SqlServer, NimBus.MessageStore.SqlServer, NimBus.Outbox.SqlServer, NimBus.WebApp |
| `YamlDotNet` | 18.1.0 | 18.1.1 | patch | 2 | NimBus.CommandLine, NimBus.ServiceBus |

## 5. Solution membership

| Project | In `src/NimBus.slnx` | Reason |
| --- | --- | --- |
| `samples/CloudEventsInterop/CloudEventsInterop.Contracts` | Yes (added) | Builds and passes in the Release restore/build/test of the solution; added under `/Samples/CloudEventsInterop/`. |
| `samples/CloudEventsInterop/CloudEventsInterop.NonNimBusConsumer` | Yes (added) | Same. |
| `samples/CloudEventsInterop/CloudEventsInterop.Provisioner` | Yes (added) | Same. |
| `samples/CloudEventsInterop/CloudEventsInterop.Publisher` | Yes (added) | Same. |
| `samples/CloudEventsInterop/CloudEventsInterop.Subscriber` | Yes (added) | Same. |
| `deploy/package/NimBus.Deploy.csproj` | No (intentionally standalone) | Payload-only package (`NoBuild=true`, `IsPackable=true`) whose pack target errors unless `resolver.zip` and `webapp.zip` are staged; including it would break `dotnet pack src/NimBus.slnx`. |

`samples/CloudEventsInterop/CloudEventsInterop.slnx` is kept, and the sample README now says the projects are also in `src/NimBus.slnx` and built by CI. After the change, `deploy/package/NimBus.Deploy.csproj` is the only tracked `.csproj` outside the solution.

## 6. Unused-reference check

**Scope.** Every direct `PackageReference` in the 78 projects of `src/NimBus.slnx` (plus the five CloudEventsInterop projects, which reference only `Aspire.Azure.Messaging.ServiceBus`, `Azure.Messaging.ServiceBus` and project references, all used), and every `dependencies` and `devDependencies` entry in `src/NimBus.WebApp/ClientApp/package.json` and `website/package.json`.

**Method (NuGet).** A script listed each project's direct references and searched that project's `.cs`, `.razor`, `.cshtml`, `.json`, `.props` and `.targets` files for the package ID or namespaces derived from it (`using X`, `X.`). Each reference without a hit was then checked by hand for implicit use: the extension methods it provides (for example `AddDbGate`, `AddAzureServiceBusClient`, `AddInMemoryExporter`, `AddAspNetCoreInstrumentation`, `UseOtlpExporter`, `DeployChanges`/`DbUp`, `Host.CreateApplicationBuilder`, `FakeTimeProvider`, `Assert` in `NimBus.Testing`), build tooling (`NSwag.MSBuild`, `Microsoft.SourceLink.GitHub`), test adapters (`Microsoft.NET.Test.Sdk`, `MSTest.TestAdapter`), and references whose comment or role is to lift a transitive version (`Microsoft.Bcl.Cryptography`, `System.Security.Cryptography.Pkcs`, `Microsoft.Identity.Client`, `Grpc.Net.ClientFactory`, `OpenTelemetry.Api` in `NimBus.Resolver`). Each removal was then confirmed by the full Release restore, build, test and pack.

**Method (npm).** Each entry was searched for in the workspace's source, configuration and scripts (lockfile and `package.json` excluded). Entries without a textual import were checked against implicit use: `@types/*` (TypeScript type packages), CLI binaries called from `scripts` (`rimraf` in `clean`, `typescript` via `tsc` in `build`, `prettier` in `fmt`, `@docusaurus/core` via `docusaurus`), plugins and environments named in configuration (`jsdom` as the Vitest environment, `globals` in `eslint.config.js`), and peer dependencies (`react-dom` and `@mdx-js/react` are peer dependencies of `@docusaurus/core`; `playwright` is used by `website/tests`).

**Result.**

| Removed entry | Project | Evidence |
| --- | --- | --- |
| `System.ComponentModel.Annotations` 5.0.0 | `src/NimBus.Core` | No `System.ComponentModel` use anywhere in `NimBus.Core`. The namespace ships in the net10.0 shared framework, and `NimBus.Abstractions` (referenced by Core) still declares the package. |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | `src/NimBus.MessageStore.Abstractions` | No `Microsoft.Extensions` namespace or `IServiceCollection` use in the project. It still arrives transitively through `NimBus.Core` at 10.0.16. |
| `Microsoft.Extensions.Http` | `tests/NimBus.Extensions.Notifications.Tests` | The tests use `System.Net.Http` only (no `AddHttpClient` / `IHttpClientFactory`). `NimBus.Extensions.Notifications` still references the package. |

All three removals build and test green in Release, and the pack output keeps the same package IDs. No npm entry in either workspace was found unused; none was removed. The change adds no NuGet or npm dependency.

## 7. Prioritized upgrade recommendations

Highest priority first. None of these is done in this change.

### R1. Website: track the `css-what` advisories in the Docusaurus toolchain

- **Description:** Watch for a `css-what` release that fixes GHSA-4x64-245j-54h4, GHSA-2xp8-p559-r942 and GHSA-9j36-46c5-8qff, then add it as an `overrides` entry in `website/package.json` (the file already overrides four transitive packages). Do not run `npm audit fix --force` (it installs a Docusaurus 4.0 canary).
- **Affected components:** `website` (all `@docusaurus/*` 3.10.2, `@easyops-cn/docusaurus-search-local`).
- **Expected benefit:** Clears all 30 moderate npm audit findings in the docs portal.
- **Priority:** High (only open advisories in the repository).
- **Risk:** Low; build-time tooling on trusted input, and an override of a CSS-selector parser can be verified by the portal build.
- **Estimated effort:** 1 hour once a fix is published.

### R2. Align the remaining `Microsoft.Extensions.*` 10.0.x references on the latest 10.0 patch

- **Description:** Move the packages still at 10.0.14 (`Configuration.CommandLine`, `Configuration.Json`, `Diagnostics.HealthChecks`, `Hosting.Abstractions`, `Http`, `Logging`, `Options.ConfigurationExtensions`) and the ASP.NET Core/EF Core 10.0.14 test and sample references (`Microsoft.AspNetCore.Mvc.Testing`, `SignalR.Client`, `TestHost`, `Microsoft.EntityFrameworkCore.*`), plus `System.IO.Hashing` and `System.Security.Cryptography.Pkcs`, to 10.0.16 so the whole .NET 10 servicing train sits on one patch. Stay on 10.0.x; the 11.0.x versions listed as latest are a new major.
- **Affected components:** `NimBus.MessageStore.*`, `NimBus.OpenTelemetry`, `NimBus.SDK`, `NimBus.Agents`, `NimBus.Extensions.*`, `NimBus.ServiceBus`, SQL Server projects, WebApp tests, CrmErpDemo samples.
- **Expected benefit:** One servicing level across the repository; picks up .NET servicing security fixes.
- **Priority:** High.
- **Risk:** Low (patch releases).
- **Estimated effort:** 1-2 hours including a full Release build/test.

### R3. Minor and patch updates of Azure, Aspire and test tooling

- **Description:** `Aspire.*` 17.0.0 -> 17.0.1, `Azure.Core` 1.64.0 -> 1.65.1, `Microsoft.Azure.Cosmos` 3.63.3 -> 3.65.0, `Microsoft.Identity.Client` 4.92.0 -> 4.93.0, `Microsoft.Identity.Web(.UI)` 4.17.0 -> 4.19.0, `Microsoft.IdentityModel.*` 8.23.0 -> 8.25.0, `MSTest.*` 4.5.2 -> 4.5.3, `Microsoft.NET.Test.Sdk` 18.11.0 -> 18.13.0, `Dapper`, `YamlDotNet`, `NJsonSchema`.
- **Affected components:** AppHost and Aspire hosting, Cosmos DB store, IntegrationIntelligence, WebApp authentication, MCP adapter, all test projects.
- **Expected benefit:** Bug and security fixes in the identity and Azure SDK stacks; current test tooling.
- **Priority:** Medium.
- **Risk:** Low to medium; the identity packages affect WebApp sign-in and need a manual smoke test.
- **Estimated effort:** Half a day.

### R4. OpenTelemetry 1.20.1 -> 1.21/1.22

- **Description:** Move `OpenTelemetry.*` together (the API, exporter and instrumentation packages version in lockstep), keeping the `OpenTelemetry.Api` pin in `NimBus.Resolver` above the GHSA-g94r-2vxg-569j floor.
- **Affected components:** `NimBus.OpenTelemetry`, `NimBus.ServiceDefaults`, `NimBus.Resolver`, `NimBus.OpenTelemetry.Tests`.
- **Expected benefit:** Current instrumentation and exporter fixes.
- **Priority:** Medium.
- **Risk:** Medium; instrumentation packages occasionally change semantic-convention attribute names that dashboards rely on.
- **Estimated effort:** Half a day.

### R5. NSwag 14.7.1 -> 14.8.0, ModelContextProtocol 2.3.1 -> 2.4.1, Grpc.Net.ClientFactory floor

- **Description:** Update the NSwag pair together (generator and runtime must match) and regenerate the WebApp API contract; update the three ModelContextProtocol packages together; raise the `Grpc.Net.ClientFactory` floor (2.64.0 -> 2.85.0) if the OpenTelemetry/Azure stack still asks for it.
- **Affected components:** `NimBus.WebApp` (generated API client and controllers), `NimBus.Adapter.Mcp`, `FailureAgent.Runner`, `NimBus.ServiceDefaults`.
- **Expected benefit:** Generator and MCP protocol fixes.
- **Priority:** Low to medium.
- **Risk:** Medium for NSwag (regenerated code can differ), low for the others.
- **Estimated effort:** Half a day.

### R6. Drop `System.ComponentModel.Annotations` from `NimBus.Abstractions`

- **Description:** The 5.0.0 package is a .NET Standard shim; on net10.0 the `System.ComponentModel.DataAnnotations` types come from the shared framework. `NimBus.Abstractions` uses the namespace, so this check kept the reference as used; removing it would shrink the dependency list of the published `Akaule.NimBus.Abstractions` package.
- **Affected components:** `NimBus.Abstractions` and its package consumers.
- **Expected benefit:** One fewer (legacy) dependency in every NimBus package graph.
- **Priority:** Low.
- **Risk:** Low; verify the build and that consumers do not rely on the transitive package.
- **Estimated effort:** 30 minutes.

### R7. Plan the .NET 11 major upgrade separately

- **Description:** `Microsoft.Extensions.*`, ASP.NET Core, EF Core, `Microsoft.Bcl.Cryptography`, `Microsoft.SourceLink.GitHub` (11.0.101), `Microsoft.Data.SqlClient` 8.0.0 and `Microsoft.Extensions.TimeProvider.Testing` (still 9.0.0) all have new majors. They belong to a planned .NET 11 move together with `global.json` and the target framework, not to piecemeal bumps.
- **Affected components:** Every project.
- **Expected benefit:** Stay on a supported runtime; new platform features.
- **Priority:** Low now (plan when .NET 11 reaches GA support for Azure Functions and Aspire).
- **Risk:** High (breaking changes, analyzer defaults, Functions worker support).
- **Estimated effort:** Several days, tracked as its own spec.
