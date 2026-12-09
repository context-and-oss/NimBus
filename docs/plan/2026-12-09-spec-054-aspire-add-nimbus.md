# Spec 054 implementation plan — `AddNimBus()`, `WithMcp()` and one-line endpoints

Spec: [docs/spec/054-aspire-add-nimbus/spec.md](../spec/054-aspire-add-nimbus/spec.md).
Baseline: master `7a07d966`. Branch: `feat/aspire-add-nimbus`.

## Adjustments to the spec found while planning

1. **Tool version is an `AddNimBus` parameter, not `.WithVersion()`.** The children's
   `dotnet tool exec` arguments are fixed when each tool is added; changing the version afterwards
   would mean rewriting argument annotations of resources already in the model.
   `AddNimBus<T>("nimbus", version: "5.9.0")` plus the existing `NIMBUS_TOOL_VERSION` setting
   cover the same need.
2. **Invalid combinations throw at the call that makes them invalid**, not at `Build()`.
   `Build()` has no hook a hosting package can use, and `BeforeStartEvent` runs only at start.
   The checks run at the end of every `With*` call, so the developer sees the stack trace of the
   offending line.
3. **Entra MCP needs `.WithIdentity()`.** The WebApp's `McpAuthenticationModeResolver` lets the
   local sign-in bypass win whenever it is on, so Entra settings under the bypass are ignored.
   `WithMcp(o => o.Entra(...))` without Identity throws, like local MCP with Identity does.
4. **The default SQL Server container is not persistent.** A persistent container keeps its first
   generated `sa` password, and an adapter AppHost without user secrets generates a new one on
   every run, which then cannot sign in. Persistence is one `WithSqlServerStore(database)` away.

## Design

- `NimBusResource : Resource` holds the stack's state: platform, child builders, the chosen
  Service Bus, the store, the MCP options, Identity, alert mail, and the resources `AddNimBus`
  itself created for the default Service Bus and store.
- Every state-dependent setting is written by **one environment callback per child**, reading
  the state when the environment is built. A later `With*` call only changes the state, so call
  order does not matter and nothing has to be unset.
- A swap (`WithServiceBus`, `WithCosmosStore`, `WithSqlServerStore(db)`) removes the default
  resources it replaces (captured by diffing `builder.Resources` around their creation, so the SQL
  password parameter goes too), moves every `WaitAnnotation` that pointed at them to the new
  resource, and records the new choice.
- The children are created with internal helpers split out of the existing `AddNimBus*` methods,
  which keep their public behavior. `NimBusTools.AddTool` is reused unchanged.
- The parent is excluded from the manifest, gets an initial snapshot (type `NimBus`), and on
  `InitializeResourceEvent` watches the Resolver and WebApp to publish Running / Failed.
- `WithMcp()` adds a dashboard URL (`MCP`, https endpoint + `/mcp`) through `WithUrls`, and on the
  WebApp's `ResourceReadyEvent` logs the `claude mcp add` command to the parent's console log.
- Endpoints: `nimbus.AddEndpoint(name, path)` = `AddDotnetProject(...).WithReference(nimbus)`.
  `WithReference(nimbus)` adds a dynamic environment callback (`ConnectionStrings__servicebus`,
  `AzureWebJobsServiceBus`, and `ConnectionStrings__nimbus` with `.Database()`), waits for topology
  completion, and records a reference relationship for the dashboard graph.

## Files

| File | Change |
| --- | --- |
| `src/NimBus.AspireHosting/NimBus.AspireHosting.csproj` | Add `Aspire.Hosting.SqlServer` and `Aspire.Hosting.Dotnet` 17.0.0 |
| `src/NimBus.AspireHosting/NimBusResource.cs` | New: the resource and its state |
| `src/NimBus.AspireHosting/NimBusBuilderExtensions.cs` | New: `AddNimBus`, `With*`, `AddEndpoint`, `WithReference` |
| `src/NimBus.AspireHosting/NimBusMcpOptions.cs`, `NimBusReferenceOptions.cs` | New options types |
| `src/NimBus.AspireHosting/NimBusHostingExtensions.cs` | Split internal child helpers out; public behavior unchanged |
| `tests/NimBus.AspireHosting.Tests/NimBusBuilderExtensionsTests.cs` | New tests, spec §4 |
| `docs/building-adapters.md`, `docs/mcp-server.md`, `docs/features.md` | Lead with `AddNimBus`; keep the low-level methods documented |
| `docs/spec/054-aspire-add-nimbus/spec.md` | Fold in the three adjustments |

## Verification

- `dotnet build src/NimBus.slnx -c Release` (0 CS warnings) and
  `dotnet test tests/NimBus.AspireHosting.Tests -c Release`.
- The app-model tests cover the spec's §4 list. A live `aspire run` against packed packages needs
  the tool packages on a feed; if it cannot run on agentvm01, the PR says so.
- `npm --prefix website run build` for the docs changes.

## Review follow-up (Codex `$review-change`, 2026-12-09)

Codex reviewed `ef3bb3f7` statically (its sandbox cannot start on agentvm01). Fixed, each with a
regression test that fails on `ef3bb3f7`:

- Identity given the default store's database explicitly lost it on `WithCosmosStore`. The swap
  now keeps those resources and the WebApp's wait on them; `WithSqlServerStore()` reuses them.
- Validation ran after the change, so a rejected call (`WithCosmosStore`, `WithIdentity`,
  `WithMcp`, `WithReference(o => o.Database())`, `AddEndpoint`) left the model half-changed.
  `NimBusResource.EnsureValid` now checks the proposed settings first.
- Passing the current Service Bus or store again dropped ownership of the defaults; it is now a
  no-op.
- A wait on a removed default other than the connection string (for example `nimbus-sql`) was
  dropped; it now moves to the replacement with its wait type.
- Identity now sets `EnableLocalDevAuthentication=false` explicitly.
- The spec's full example used `WithWebAppPorts(https:, http:)`; the spec now uses the shipped
  `httpsPort`/`httpPort` names, and a test compiles the example.

Not changed: `nimbus-db` stays under `nimbus-sql` (Aspire's hierarchy, now recorded in §3.1); the
`Aspire.Hosting` namespace matches the existing hosting extensions; the test-helper wrappers keep
the existing tests unchanged.
