# Spec 054 — `AddNimBus()` for Aspire, with `WithMcp()` and one-line endpoints

Status: implemented (2026-12-09), with the adjustments in
[the plan](../../plan/2026-12-09-spec-054-aspire-add-nimbus.md) folded in below. Baseline: master `12546558`; the latest release is v5.9.0.
Builds on the package-based hosting in `NimBus.AspireHosting`
([building-adapters.md](../../building-adapters.md#run-a-local-stack-from-packages)) and the operator MCP
endpoint ([Spec 035](../035-mcp-operator-access/spec.md), [mcp-server.md](../../mcp-server.md)).
Scope: `NimBus.AspireHosting` (new resource type and extension methods),
`NimBus.AspireHosting.Tests`, `docs/building-adapters.md`, `docs/mcp-server.md`. Unchanged: the
WebApp, the Resolver, the SDK, the MCP tools and every existing `AddNimBus*` hosting method.

Let an adapter repository's AppHost add a complete local NimBus stack with one call, turn on the
operator MCP server with `.WithMcp()`, and connect each endpoint process with one call:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var nimbus = builder.AddNimBus<AcmePlatform>("nimbus")
    .WithMcp();

nimbus.AddEndpoint("billing", "../Acme.Billing/Acme.Billing.csproj");
nimbus.AddEndpoint("warehouse", "../Acme.Warehouse/Acme.Warehouse.csproj");

builder.Build().Run();
```

## 1. Problem

Today the same stack takes about 25 lines and eight NimBus-specific calls
(`docs/building-adapters.md`):

```csharp
var servicebus = builder.AddNimBusServiceBusEmulator("servicebus").ConnectionString;
var nimbusDb = builder.AddSqlServer("sql").AddDatabase("nimbus");
var platformAssembly = typeof(AcmePlatform).Assembly.Location;
var platformType = typeof(AcmePlatform).FullName!;
var topology = builder.AddNimBusTopology("topology", servicebus, platformAssembly, platformType);
var webApp = builder.AddNimBusWebApp("nimbus-ops", platformAssembly, platformType)
    .WithNimBusServiceBus(servicebus).WithNimBusSqlServerStore(nimbusDb).WaitForCompletion(topology);
builder.AddNimBusResolver()
    .WithNimBusServiceBus(servicebus).WithNimBusSqlServerStore(nimbusDb)
    .WithNimBusWebAppNotifications(webApp).WaitForCompletion(topology);
builder.AddDotnetProject("acme-adapter", "../Acme.Adapter/Acme.Adapter.csproj")
    .WithReference(servicebus).WithReference(nimbusDb).WaitForCompletion(topology);
```

Each piece is easy to get wrong without an error:

- The Resolver and the WebApp must use the **same** store. Wiring only one leaves the other on
  auto-detection, which prefers Cosmos when a developer's user secrets carry a Cosmos setting.
- Forgetting `WithNimBusWebAppNotifications` stops the WebApp's live pages from updating on SQL
  Server, with nothing to say why.
- Forgetting `WaitForCompletion(topology)` on an endpoint makes it start before its subscription
  exists and fail its first receive.
- A Functions-hosted endpoint also needs `AzureWebJobsServiceBus`, which `WithReference(servicebus)`
  does not set.

MCP is the opposite problem: `AddNimBusWebApp` always sets
`NimBus__Mcp__EnableForLocalDevelopment=true`, so `/mcp` is on whether the developer wants it or
not, and nothing in the Aspire dashboard says it exists or where it lives. A developer finds the
URL by reading `mcp-server.md`.

## 2. Goals and non-goals

Goals:

1. One call, `AddNimBus`, adds the emulator, a store, topology provisioning, the Resolver and the
   WebApp, correctly wired to each other.
2. `.WithMcp()` turns the operator MCP server on and shows its URL in the dashboard.
3. One call connects an endpoint process: `nimbus.AddEndpoint(...)` for a project, or
   `.WithReference(nimbus)` for any resource the developer already added (Functions project,
   container, executable).
4. Every default can be replaced fluently: real Service Bus, Cosmos DB, an existing database, fixed
   ports, a tool version, Identity sign-in, alert mail.

Non-goals:

- Azure deployment. `nb deploy` stays the deployment path; `AddNimBus` is for local runs, like the
  methods it wraps.
- Changing the WebApp's MCP authentication. `.WithMcp()` sets configuration the WebApp already
  understands.
- Removing the existing methods. `AddNimBusWebApp`, `AddNimBusResolver`, `AddNimBusTopology` and
  the `WithNimBus*` methods stay as the low-level API, unchanged (`docs/versioning.md`).

## 3. Design

### 3.1 The `nimbus` resource

`AddNimBus` returns `IResourceBuilder<NimBusResource>`. `NimBusResource` is a logical parent: it
runs nothing itself and holds the child resources it created. Each child gets
`WithParentRelationship(nimbus)`, so the dashboard shows one collapsible **nimbus** group. The
SQL database keeps Aspire's own hierarchy: `nimbus-db` sits under `nimbus-sql`, which sits under
`nimbus`.

| Child | Default | Created by today's method |
| --- | --- | --- |
| `nimbus-servicebus` | Service Bus emulator from its tool package | `AddNimBusServiceBusEmulator` |
| `nimbus-sql` / `nimbus-db` | SQL Server container for this run (needs Docker) | `AddSqlServer().AddDatabase()` |
| `nimbus-topology` | `nb topology apply` for the platform, then exits | `AddNimBusTopology` |
| `nimbus-resolver` | Resolver worker | `AddNimBusResolver` |
| `nimbus-webapp` | WebApp, Development, local sign-in bypass | `AddNimBusWebApp` |

The SQL Server container is not persistent: a persistent container keeps its first generated `sa`
password, and an AppHost without user secrets generates a new one every run, which then fails to
sign in. A developer who wants data to survive a restart passes their own database to
`WithSqlServerStore`.

Child names are prefixed with the parent name, so two NimBus stacks (or a user resource called
`servicebus`) never collide. The wiring §1 lists is done once, inside `AddNimBus`: both runtimes get
the same store, the Resolver notifies the WebApp, and both wait for topology.

The parent's state follows the children: it reports **Running** once the WebApp and the Resolver
run, and **Failed** when either does. It publishes that through `ResourceNotificationService`.

### 3.2 `AddNimBus` overloads

```csharp
// The platform catalog, from a contracts project the AppHost references.
IResourceBuilder<NimBusResource> AddNimBus<TPlatform>(this IDistributedApplicationBuilder builder, string name = "nimbus",
    string? version = null)
    where TPlatform : class;

// The same, for an AppHost that only has the assembly path.
IResourceBuilder<NimBusResource> AddNimBus(this IDistributedApplicationBuilder builder, string name,
    string platformAssemblyPath, string platformType, string? version = null);
```

The generic overload reads `typeof(TPlatform).Assembly.Location` and `FullName`, which is what
every adapter AppHost writes by hand today. It constrains only to `class`, so the hosting package
needs no reference to `NimBus.Abstractions`. `version` is the tool version for every child; it
defaults to `NIMBUS_TOOL_VERSION`, then the hosting package's own version, as today. It is a
parameter rather than a `.WithVersion()` method because each child's `dotnet tool exec` arguments
are fixed when the child is added.

### 3.3 Fluent configuration on the stack

| Method | Effect |
| --- | --- |
| `.WithMcp()` | §3.4 |
| `.WithServiceBus(IResourceBuilder<IResourceWithConnectionString>)` | Use this Service Bus instead of the emulator (a real namespace through `AddConnectionString`, or `AddAzureServiceBus`) |
| `.WithServiceBusEmulator(int? port = null)` | Keep the emulator and pin its port |
| `.WithSqlServerStore(IResourceBuilder<IResourceWithConnectionString>? database = null)` | SQL Server store; with an argument, that database instead of the default container |
| `.WithCosmosStore(IResourceBuilder<IResourceWithConnectionString> cosmos)` | Cosmos DB store instead of SQL Server |
| `.WithWebAppPorts(int? httpsPort, int? httpPort = null)` | Fixed WebApp ports (stable MCP client URLs, bookmarks) |
| `.WithIdentity(string adminEmail, IResourceBuilder<ParameterResource> adminPassword, IResourceBuilder<IResourceWithConnectionString>? database = null)` | NimBus Identity sign-in instead of the bypass; uses the SQL store's database unless given one. Given the default store's database explicitly, Identity keeps it through a later `WithCosmosStore` |
| `.WithAlertMail()` | Adds Mailpit and points the Resolver's and WebApp's alert mail at it |
| `.WithTopology(IResourceBuilder<T> topology)` | A provisioner of the AppHost's own instead of `nb topology apply` (addendum, 2026-12-09) |
| `.WithResolver(IResourceBuilder<T> resolver)` / `.WithWebApp(IResourceBuilder<T> webApp)` | A Resolver or WebApp resource of the AppHost's own instead of the tool, for example run from source (addendum, 2026-12-09) |
| `.WithWebApp(Action<IResourceBuilder<IResourceWithEnvironment>>)` / `.WithResolver(...)` | Escape hatch for anything else on a child, for example an extra environment variable |

The two swaps (`WithServiceBus`, `WithCosmosStore` or `WithSqlServerStore(database)`) replace a
default resource `AddNimBus` already added. `NimBusResource` records which resources it created,
removes only those from `builder.Resources`, points every wait annotation that targeted them (or
the swapped connection string) at the replacement with the same wait type, and rewires the
children. The resources the developer passed in are never removed. Passing the current resource
again changes nothing. When Identity was given the default store's database explicitly, a swap
keeps that container for Identity, the WebApp keeps waiting for it, and a later
`WithSqlServerStore()` makes it the store again instead of adding a second one.

Every `With…` method, `WithReference` and `AddEndpoint` validates the proposed configuration
before changing anything, so a call that throws leaves the stack as it was. §5 compares
swap-by-removal with the alternative.

### 3.4 `WithMcp()`

```csharp
IResourceBuilder<NimBusResource> WithMcp(this IResourceBuilder<NimBusResource> nimbus,
    Action<NimBusMcpOptions>? configure = null);
```

Without `WithMcp()` the stack's `/mcp` is **off**: `AddNimBus` does not set
`NimBus__Mcp__EnableForLocalDevelopment`. That is the change from `AddNimBusWebApp`, which keeps
its current always-on behavior for compatibility.

With `WithMcp()`:

1. **Local development (default).** Sets `NimBus__Mcp__EnableForLocalDevelopment=true` on the
   WebApp. With the local sign-in bypass the WebApp maps `/mcp`, and every call runs as the
   "Local Developer" user, exactly as `mcp-server.md` describes for `src/NimBus.AppHost` today.
2. **Dashboard URL.** Adds an **MCP** URL to the WebApp resource, the `https` endpoint plus `/mcp`,
   so the developer copies it from the dashboard instead of reading the docs.
3. **Client hint.** Logs one line to the AppHost console once the WebApp runs:
   `NimBus MCP: claude mcp add --transport http nimbus https://localhost:<port>/mcp`.
4. **Fails early on a combination that cannot work.** `.WithMcp()` together with `.WithIdentity()`
   throws at whichever of the two calls comes second: the WebApp maps `/mcp` in local mode only
   under the bypass, so it would start without `/mcp` and say nothing. The same goes for Entra mode
   **without** `.WithIdentity()`: the WebApp prefers the bypass whenever it is on, so Entra settings
   would be ignored. Every combination check runs at the end of the call that changes the stack;
   `Build()` has no hook a hosting package can use.

`NimBusMcpOptions` covers the deployed-style modes for a developer who wants to test them locally:

| Option | Effect |
| --- | --- |
| `Entra(IResourceBuilder<ParameterResource> tenantId, IResourceBuilder<ParameterResource> clientId)` | Sets `NimBus__Mcp__Enabled=true` and `NimBus__Mcp__Entra__*` instead of the local-development mode; needs `.WithIdentity()` |
| `Scopes(params string[] scopes)` | `NimBus__Mcp__Entra__Scopes__*` |
| `AllowAgentKeys()` | `NimBus__Mcp__AgentKeys__Enabled=true`; Entra mode only, as the WebApp requires |
| `AllowedOrigins(params string[] origins)` | `NimBus__Mcp__AllowedOrigins__*` |

A dynamic WebApp port changes every run, which breaks an MCP client that stored the URL. When
`WithMcp()` runs without `WithWebAppPorts`, the console hint says so and suggests a fixed port.

### 3.5 Endpoints

```csharp
// A worker or web project, added and connected in one call.
IResourceBuilder<DotnetProjectResource> AddEndpoint(this IResourceBuilder<NimBusResource> nimbus,
    string name, string projectPath);

// Any resource the developer added themselves: AddAzureFunctionsProject, a container, an executable.
IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> endpoint, IResourceBuilder<NimBusResource> nimbus,
    Action<NimBusReferenceOptions>? configure = null)
    where T : IResourceWithEnvironment, IResourceWithWaitSupport;
```

`AddEndpoint` is `builder.AddDotnetProject(name, projectPath).WithReference(nimbus)`. Either way the
endpoint gets:

- `ConnectionStrings__servicebus`, which `builder.AddAzureServiceBusClient("servicebus")` and the
  SDK read, whatever the Service Bus child is called;
- `AzureWebJobsServiceBus`, the same connection string, for `[ServiceBusTrigger]` functions;
- `WaitForCompletion` on the topology child, so it never starts before its subscription exists.

`NimBusReferenceOptions.Database()` also passes the NimBus database as `ConnectionStrings__nimbus`
for an adapter that keeps its inbox or outbox there, as the `building-adapters.md` example did. It
throws when the store is Cosmos DB, at whichever of `Database()` and `WithCosmosStore` comes second.

`WithReference` is the Aspire idiom, and it cannot clash with Aspire's own overloads:
`NimBusResource` implements neither `IResourceWithConnectionString` nor
`IResourceWithServiceDiscovery`, so the overloads never compete for the same argument.

The endpoint's NimBus endpoint name stays where it is today, in the endpoint's own code
(`AddNimBusSubscriber("BillingEndpoint", ...)`) and the platform catalog. The Aspire resource name
is only the process name.

### 3.6 Full example with every swap

```csharp
var sbConnection = builder.AddConnectionString("servicebus");      // a real namespace
var cosmos = builder.AddConnectionString("cosmos");

var nimbus = builder.AddNimBus<AcmePlatform>("nimbus")
    .WithServiceBus(sbConnection)
    .WithCosmosStore(cosmos)
    .WithWebAppPorts(httpsPort: 18443, httpPort: 18080)
    .WithAlertMail()
    .WithMcp();

builder.AddAzureFunctionsProject("erp-adapter", "../Erp.Adapter.Functions/Erp.Adapter.Functions.csproj")
    .WithReference(nimbus);
```

## 4. Testing

`NimBus.AspireHosting.Tests` already builds an app model and asserts on arguments, environment
and wait annotations. New tests, same style:

- `AddNimBus` adds the five children, each with the parent relationship, and the Resolver and the
  WebApp carry the same `NimBus__StorageProvider` and store connection string.
- Without `WithMcp()` the WebApp has no `NimBus__Mcp__*` variable; with it, it has
  `EnableForLocalDevelopment=true` and an **MCP** URL ending in `/mcp`.
- `WithMcp(o => o.Entra(...))` sets `NimBus__Mcp__Enabled` and the Entra keys, and not
  `EnableForLocalDevelopment`.
- `WithMcp()` with `WithIdentity()` throws in either order; Entra without Identity and agent keys
  without Entra throw.
- `WithServiceBus` removes the emulator and its connection-string resource, and no child waits for
  them; `WithCosmosStore` removes the SQL container and database. A resource passed in is never
  removed.
- `AddEndpoint` and `WithReference(nimbus)` set `ConnectionStrings__servicebus` and
  `AzureWebJobsServiceBus` and wait for topology completion; `Database()` adds
  `ConnectionStrings__nimbus`, follows a store swap, and throws with a Cosmos store.
- A fully configured stack builds in run mode.
- `AddNimBusWebApp` still sets `EnableForLocalDevelopment` (compatibility).

A manual check runs a sample adapter AppHost against packed local packages, connects Claude Code
with the logged command, and calls `nimbus_get_capabilities`.

## 5. Alternatives considered

- **A plain builder object instead of a resource** (`NimBusStack` with `.WithMcp()`). Simpler, no
  swap-by-removal, but the dashboard shows five unrelated resources and `WithReference(nimbus)`
  stops reading like Aspire. Rejected for the user-facing API; the internals look much like this
  anyway.
- **Create the defaults lazily**, only when nothing replaced them, by deferring child creation to an
  Aspire lifecycle event. Avoids removing resources, but adding resources from an event is not a
  supported Aspire pattern and breaks manifest publishing. Rejected in favor of removing what
  `AddNimBus` itself created.
- **Defaults as constructor options** (`AddNimBus<T>("nimbus", o => o.Store = ...)`). Avoids the
  swap, but splits configuration between an options callback and the fluent chain. Rejected.
- **Flip `AddNimBusWebApp` to MCP off.** Consistent, but silently removes `/mcp` from every
  existing adapter AppHost on upgrade. Rejected; the new API starts off and the old one stays as is.

## 6. Open questions

1. **Source mode for this repository's AppHosts.** `src/NimBus.AppHost` and the CrmErpDemo AppHost
   run the Resolver and the WebApp from source, not tool packages. A `.FromSource(repoRoot)` option
   could make them use `AddNimBus` too, which dogfoods the API and shrinks `src/NimBus.AppHost` from
   about 280 lines. Recommendation: a follow-up, once the package path ships.
   **Addendum (2026-12-09): resolved by adopting resources** instead of `FromSource`:
   `WithTopology`, `WithResolver` and `WithWebApp` take a resource the AppHost added itself, which
   keeps the demo's names, its Functions-hosted Resolver and its own provisioner. The CrmErpDemo
   AppHost uses them in a local run; its Azure deployment keeps its explicit wiring. Plan:
   [docs/plan/2026-12-09-spec-054-source-mode-crmerp.md](../../plan/2026-12-09-spec-054-source-mode-crmerp.md).
   `src/NimBus.AppHost` can follow the same way.
2. **Write the MCP client configuration.** `WithMcp(o => o.WriteClientConfig(".mcp.json"))` could
   write or update the repository's `.mcp.json`. Convenient, but an AppHost writing into the
   developer's repository is surprising. Recommendation: not in v1; the logged command covers it.
3. **Default store.** SQL Server needs Docker for its container, and adds an
   `Aspire.Hosting.SqlServer` dependency to the hosting package. Decided: SQL Server stays the
   default (it is the NimBus default provider, Spec 048) and the package takes the dependency.
4. **Endpoints under the `nimbus` group.** Nesting endpoints under the parent makes the dashboard
   tidier but hides the developer's own processes inside NimBus's group. Recommendation: leave
   endpoints at the top level.
