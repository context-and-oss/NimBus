# `AddNimBus` follow-up — source mode, applied to the CRM/ERP demo

Follows up the `AddNimBus` Aspire hosting API (`src/NimBus.AspireHosting/NimBusBuilderExtensions.cs`): its open question of how a stack is built from source.
Branch: `feat/aspire-add-nimbus` (after `b1489cd5`).

## Why not `FromSource(repoRoot)`

The `AddNimBus` design sketched `.FromSource(repoRoot)`: the stack builds its children from this repository's
projects instead of tool packages. The CRM/ERP demo, the first user, cannot take that as is:

- It runs the **Functions-hosted Resolver** (`Projects.NimBus_Resolver`) on purpose;
  `src/NimBus.AppHost` notes that the demo "continues to exercise the Functions-hosted resolver",
  and the load-test presets tune it with `AzureFunctionsJobHost__extensions__serviceBus__*`.
- Its resource names (`nimbus-ops`, `resolver`, `servicebus`) are shared with its Azure deployment
  and used by service discovery (`https+http://nimbus-ops`), the e2e suite, the AppHost tests and
  about 58 files of docs and scripts. `AddNimBus` would name them `nimbus-webapp`, `nimbus-resolver`.
- Its own provisioner also creates the partner-interop entities and applies the E2E and load-test
  changes, which `nb topology apply` does not.

## Design: the stack adopts resources the AppHost adds

Source mode becomes three swaps, like the existing `WithServiceBus` / `WithSqlServerStore(db)`:

```csharp
var nimbus = builder.AddNimBus<CrmErpPlatformConfiguration>("nimbus")
    .WithServiceBus(servicebus)                     // the demo's emulator project
    .WithSqlServerStore(nimbusDb)                   // the demo's shared, persistent SQL Server
    .WithTopology(provisioner)                      // its own provisioner
    .WithResolver(builder.AddAzureFunctionsProject<Projects.NimBus_Resolver>("resolver"))
    .WithWebApp(builder.AddDotnetProject("nimbus-ops", "../../../src/NimBus.WebApp/NimBus.WebApp.csproj"))
    .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
    .WithAlertMail()
    .WithMcp();

crmApi.WithReference(nimbus);                      // servicebus + AzureWebJobsServiceBus + wait for provisioner
```

- `WithTopology(resource)`, `WithResolver(resource)` and `WithWebApp(resource)` remove the tool
  child they replace, move every wait that pointed at it, group the given resource under the
  stack, and give it the same environment callback the tool child had. Names stay the caller's.
- The existing `WithWebApp(Action<…>)` / `WithResolver(Action<…>)` escape hatches keep working.
- `NimBusResource.Topology` / `Resolver` / `WebApp` change from
  `IResourceBuilder<ExecutableResource>` to `IResourceBuilder<IResourceWithEnvironment>`, so a
  Functions project (a `ProjectResource`) fits. The package is unreleased, so no public API breaks.
- A WebApp needs `https` and `http` endpoints (the MCP URL, the Resolver's `NimBus__Flow__WebAppUrl`,
  `WithWebAppPorts`); `WithWebApp(resource)` throws when they are missing.
- No `FromSource(repoRoot)` convenience yet: no AppHost here would use it (the slim
  `src/NimBus.AppHost` can adopt its projects the same way, as a later change).

## The demo

- **Run mode only.** `aspire publish` / `deploy` keep today's code: `AddNimBus` resources are local,
  and the Azure deployment uses managed identity (`AzureWebJobsServiceBus__fullyQualifiedNamespace`).
- The stack replaces the demo's hand wiring of the store, Identity, the sign-in bypass, MCP, alert
  mail, the Resolver's Flow URL and `AzureWebJobsServiceBus`. Endpoints connect through one helper:
  `WithReference(nimbus)` in run mode, today's `WithReference(servicebus)` + `WaitForCompletion`
  in publish mode. partner-portal (no NimBus, on purpose) keeps `WithReference(servicebus)`.
- Visible changes in a local run: a `nimbus` group in the dashboard holding nimbus-ops, resolver,
  provisioner and Mailpit; Mailpit becomes `nimbus-mailpit`; the alert sender becomes
  `nimbus-alerts@nimbus.example`; nimbus-ops and the Resolver now wait for the provisioner; the
  local Identity password becomes a secret parameter (`nimbus-admin-password`).
- Identity and local MCP stay mutually exclusive, as today (MCP was a no-op under Identity).

## Files

| File | Change |
| --- | --- |
| `src/NimBus.AspireHosting/NimBusResource.cs`, `NimBusBuilderExtensions.cs` | `WithTopology` / `WithResolver` / `WithWebApp(resource)`; child property types |
| `tests/NimBus.AspireHosting.Tests/NimBusBuilderExtensionsTests.cs` | Adoption: removal, waits, environment, names, Functions-style project, missing endpoints |
| `samples/CrmErpDemo/CrmErpDemo.AppHost/Program.cs`, `.csproj` | Use `AddNimBus` in run mode; reference `NimBus.AspireHosting` |
| `tests/CrmErpDemo.AppHost.Tests/*` | Mailpit name and sender; a test that run mode builds the stack |
| `samples/CrmErpDemo/README.md`, docs naming `mailpit` | Follow the rename |
| `docs/building-adapters.md` | Document adopting resources |

## Verification

`dotnet build src/NimBus.slnx -c Release`, the hosting and CrmErpDemo AppHost tests, the full
suite, and `npm --prefix website run build`. The CrmErpDemo e2e suite needs Docker and Functions
Core Tools, which agentvm01 lacks; the PR says so.

## Found while implementing

- `AddNimBus("nimbus")` creates its defaults before they are swapped, so it reserves
  `nimbus-db`, `nimbus-sql` and the other default names. The demo's local SQL database resource was
  `nimbus`, which is now the stack's name: it becomes `nimbus-store`, with the database in the
  container still `nimbus`, so the persistent volume keeps its data. The Azure resource keeps `nimbus`.
- `ConnectionStrings__nimbus` on nimbus-ops (from `WithReference(nimbusDb)`) is gone in a local run;
  nothing in `src` reads it.
- `NimBusResource` is in `NimBus.AspireHosting`; an AppHost that names the type (the demo's
  nullable `nimbus` variable) needs `using NimBus.AspireHosting;`.

## Review follow-up (Antigravity, 2026-12-09)

Antigravity reviewed `7a07d966..6b1a5c23` with builds and tests. Fixed, each with a regression test
that fails without the fix:

- The live E2E runner (`e2e/scripts/run-live.ts`) waited for `mailpit`; it now uses
  `nimbus-mailpit`, and a demo AppHost test checks every resource the runner names exists.
- Bringing a default back (`WithServiceBus(sb).WithServiceBusEmulator()`,
  `WithCosmosStore(c).WithSqlServerStore()`) registered its health checks twice, which fails at
  startup. A swap now unregisters the removed resources' health checks.
- `WithWebAppPorts` is kept on the stack and applied to a WebApp given later; a replaced WebApp
  gets its own ports back. (Also raised by Codex.)
- The MCP hint handler stays subscribed on a replaced WebApp; it now logs only for the current one.
- Waits the stack moves or adds after adopting a child (a Service Bus or store swap, Identity) are
  recorded, so replacing the child takes them off too. (Also raised by Codex.)
- The demo AppHost tests share one environment helper instead of five copies.

Codex's other findings on `ef3bb3f7..6b1a5c23` (a provisioner adopted after `WithReference(nimbus)`
waiting on itself, wait-type deduplication, waits of non-NimBus resources on a replaced adopted
provisioner, two SQL/Identity sequences, and the demo helper skipping `InvalidOperationException`)
are still open.
