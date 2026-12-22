# ADR-025: `AddNimBus()` as One Aspire Resource, Deployed Through `nb setup`

## Status
Accepted (2026-12)

## Context

An adapter repository's AppHost used to wire a local NimBus stack by hand: the Service Bus
emulator, a SQL Server database, `nb topology apply`, the Resolver and the WebApp, each added
separately, with the same store, wait and notification wiring repeated in every AppHost. Deploying
was a second, disconnected workflow: `nb setup` deployed the platform, and the developer then wired
an existing Service Bus resource, granted roles and deployed their endpoints themselves.

`NimBus.AspireHosting` now offers `AddNimBus<TPlatform>()`, a fluent stack configuration
(`WithMcp`, `WithServiceBus`, `WithSqlServerStore`, `WithCosmosStore`, `WithIdentity`,
`WithAlertMail`, `WithTopology` / `WithResolver` / `WithWebApp`, `WithAzureDeployment`), and
`AddEndpoint` / `WithReference(nimbus)` for endpoint processes. The decisions below shape that API.

## Decision

1. **One logical parent resource.** `NimBusResource` runs nothing itself; it holds the children it
   created (`nimbus-servicebus`, `nimbus-sql`/`nimbus-db`, `nimbus-topology`, `nimbus-resolver`,
   `nimbus-webapp`), so the dashboard shows one group and `WithReference(nimbus)` reads like Aspire.
   Child names are prefixed with the parent name, so two stacks never collide.
2. **Defaults are created eagerly and swapped by removal.** `AddNimBus` adds its defaults at once. A
   swap (`WithServiceBus`, `WithCosmosStore`, `WithSqlServerStore(database)`) removes only the
   resources `AddNimBus` itself created, moves every wait on them to the replacement with the same
   wait type, and rewires the children. Resources the developer passed in are never removed, and
   passing the current resource again changes nothing.
3. **Every call validates before it changes anything.** Combination checks (for example `WithMcp()`
   with `WithIdentity()`) throw at whichever call comes second, and a call that throws leaves the
   stack as it was. `Build()` has no hook a hosting package can use, so the checks cannot wait for it.
4. **MCP is off unless asked for.** `AddNimBus` does not set `NimBus__Mcp__EnableForLocalDevelopment`;
   `.WithMcp()` turns `/mcp` on. `AddNimBusWebApp` keeps its always-on behaviour. `.WithMcp()` in its
   default local mode needs the local sign-in bypass, so it cannot be combined with `WithIdentity()`;
   its Entra mode needs `WithIdentity()`, because the WebApp prefers the bypass whenever it is on and
   would ignore the Entra settings.
5. **The tool version is an `AddNimBus` parameter**, not a `.WithVersion()` method, because each
   child's `dotnet tool exec` arguments are fixed when the child is added.
6. **The default SQL Server container is not persistent.** A persistent container keeps its first
   generated `sa` password, and an AppHost without user secrets generates a new one every run, which
   then fails to sign in. Data that must survive a restart goes in a database the developer passes
   to `WithSqlServerStore`.
7. **`aspire deploy` runs `nb setup`.** In publish mode the stack adds a pipeline step,
   `deploy-{name}-platform` (`NimBusDeploymentPipeline`), that runs `nb setup` after Aspire's
   provisioning context and before the endpoints' Service Bus role assignments. The default Service
   Bus becomes a `PublishAsExisting` reference to the namespace `nb setup` creates. The Resolver and
   WebApp are not modelled as Aspire Bicep: `nb setup` stays the single tested platform deployer
   (Flex Consumption Resolver, App Service WebApp, SQL subnet-only firewall with NAT, secretless
   Entra federated credentials). `aspire publish` never runs `nb setup`.
8. **`AddNimBus` adds no compute environment.** The AppHost owns its deployment target (Container
   Apps, AKS, App Service), following Aspire's single-compute-environment convention; `nb init`'s
   starter AppHost adds `AddAzureContainerAppEnvironment` itself.
9. **An app names the endpoint it hosts, and gets Service Bus roles on that endpoint only.** Aspire
   can assign a role on a whole namespace only, so `NimBusEndpointRoles` writes the topic and
   subscription assignments into the role module Aspire creates for the app. The Aspire resource name
   is not the endpoint id, so in publish mode against Azure Service Bus an app without
   `o => o.Endpoint("…")` is rejected. Guessing the id, or falling back to a namespace role, would let
   one endpoint act for another.

## Alternatives considered

1. **A plain builder object instead of a resource.** Simpler and needs no swap, but the dashboard
   would show five unrelated resources and `WithReference(nimbus)` would stop reading like Aspire.
2. **Create the defaults lazily** from an Aspire lifecycle event, only when nothing replaced them.
   Avoids removing resources, but adding resources from an event is not a supported Aspire pattern
   and breaks manifest publishing.
3. **Defaults as an options callback** (`AddNimBus<T>("nimbus", o => o.Store = ...)`). Avoids the
   swap but splits configuration between the callback and the fluent chain.
4. **Turn MCP off in `AddNimBusWebApp` too.** Consistent, but would silently remove `/mcp` from every
   existing adapter AppHost on upgrade.
5. **Model the Resolver and WebApp as Aspire Bicep.** Would duplicate the networking, SQL firewall and
   Entra setup that `nb setup` already deploys and tests.

## Consequences

- An adapter AppHost is a few lines, and the same AppHost deploys with `aspire deploy`.
- `NimBusResource` carries the bookkeeping for swaps (which resources it created, which waits point
  at them); the hosting tests pin the swap and rejected-call behaviour.
- A repository that runs NimBus from source adopts its own resources with `WithTopology`,
  `WithResolver` and `WithWebApp` instead of a separate source mode.
- Teardown is not part of the stack: deleting the resource group removes what `nb setup` created.
