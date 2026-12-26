# NimBus — Agent Instructions

NimBus is an Azure-native event-driven integration platform on Azure Service Bus with
Cosmos DB or SQL Server storage: session-ordered processing, a centralized Resolver with a
full audit trail, a management WebApp (resubmit/skip), and declarative topology provisioning.

## Workflow

- Plan before implementing architectural changes, changes involving 5+ files, or work with
  uncertain scope. Do not use Superpowers skills or workflows. Store plans in `docs/plan/`
  and design specs in `docs/spec/`. Plans and specs are temporary: once one is fully
  implemented, remove it; the code is then the truth. Move any rationale the code does not
  carry into an ADR or a guide first, and don't cite plans or specs from code or guides.
- Branch from `master` and submit changes through pull requests; follow
  [CONTRIBUTING.md](CONTRIBUTING.md).
- Add regression tests for bug fixes and verify changed behavior before declaring work
  complete. Report the checks run and any skipped integration tests explicitly.
- For PRs changing UI (anything a user sees or interacts with, such as the WebApp), capture a
  representative screenshot of the finished UI and include it in the PR description. In this
  repository a screenshot is enough: a screen recording is not required. Use neutral demo
  data, never client names or real tickets.
- For a review by the other model (Claude reviewing Codex's work or vice versa) against the
  originating spec or plan, use `/review-change` (Codex: `$review-change`). It runs only when
  invoked; don't start it yourself after implementing.

## Build & test

```bash
dotnet build src/NimBus.slnx                    # .NET 10
dotnet build src/NimBus.slnx -c Release         # full Release build with analyzers — run once before pushing
dotnet test tests/<Project>.Tests/<Project>.Tests.csproj -c Release --no-build   # run tests for what you changed; CI runs the full suite
npm --prefix src/NimBus.WebApp/ClientApp install   # Node.js 22
npm --prefix src/NimBus.WebApp/ClientApp run test:ci
npm --prefix src/NimBus.WebApp/ClientApp run build
npm --prefix website ci && npm --prefix website run build   # docs portal
dotnet run --project src/NimBus.AppHost        # local Aspire stack
```

```bash
# Fast Debug inner loop (opt-in): one test project without analyzers or SPA build
dotnet build tests/NimBus.WebApp.Tests/NimBus.WebApp.Tests.csproj -m:1 -p:RunAnalyzers=false -p:SkipSpaBuild=true && dotnet test tests/NimBus.WebApp.Tests/NimBus.WebApp.Tests.csproj --no-build --filter "FullyQualifiedName~AccessControlServiceTests"
```

- Keep `-p:RunAnalyzers=false` to local Debug iterations. Turning analyzers back on in the
  same configuration recompiles upstream projects.
- Omit `-p:SkipSpaBuild=true` when changing `api-spec.yaml`, `api-gen.nswag` or `ClientApp/`:
  it skips NSwag, npm install and the SPA build.
- This is for iterating. Before pushing, run the full Release build above without either flag
  and run the test projects for what you changed (`--no-build`). Open a draft PR so CI runs
  the full test suite (including live SQL Server and Cosmos DB tests that skip locally when no
  connection is configured). Mark the PR ready only when `ci` is green. The checklist in
  CONTRIBUTING.md applies to every PR.
- `global.json` pins the SDK to 10.0.4xx (latest patch). A newer SDK, such as a .NET 11 preview
  on a hosted runner, applies stricter code-style defaults and fails the build with IDE errors.
- Release promotes **compiler (CS) warnings** to errors, plus **CA1848** (compiled logging via
  `[LoggerMessage]` / `LoggerMessage.Define`) across `src/` via `src/Directory.Build.targets`;
  other analyzer warnings (CA/S/SA) stay non-fatal. **CS8767** (nullability mismatch on an
  interface implementation) fails Release while Debug stays green.
- Every project runs the .NET analyzers and `EnforceCodeStyleInBuild`. Don't opt a project
  out; suppress a specific rule where it doesn't fit (see the test-file pragma below).
- Use `npm run test:ci` (or `npm test -- --run`) for a terminating frontend test run;
  `npm test` can enter watch mode. The Vitest setup loads no jest-dom matchers: use
  `toBeDefined()` / `toBeNull()`, not `toBeInTheDocument()`.
- Live SQL Server conformance tests require `NIMBUS_SQL_TEST_CONNECTION`. Live Cosmos DB
  tests require `NIMBUS_COSMOS_TEST_CONNECTION`, or both `NIMBUS_COSMOS_TEST_ENDPOINT` and
  `NIMBUS_COSMOS_TEST_KEY`. They skip when configuration is absent, except that
  `NIMBUS_COSMOS_TEST_REQUIRED=1` makes missing Cosmos configuration fail. The Cosmos
  emulator uses `NIMBUS_COSMOS_TEST_GATEWAY=1`. CI supplies both providers and rejects
  skipped conformance tests; see `.github/workflows/dotnet.yml`.

## Where things live

- `src/` — `NimBus.Core` (pipeline, retry, outbox), `NimBus.ServiceBus` (transport,
  provisioning), `NimBus.SDK` (DI registration), `NimBus.Resolver`,
  `NimBus.MessageStore.*` (storage contracts and providers), `NimBus.WebApp` (+ `ClientApp/`:
  React 19, TypeScript, Vite 8, Tailwind, Vitest), `NimBus.CommandLine` (`nb` CLI),
  `NimBus.Testing` (in-memory transport and storage conformance suite), `NimBus.Extensions.*`.
- `tests/` — one `*.Tests` project per library (MSTest). `samples/` — AspirePubSub,
  CloudEventsInterop, CrmErpDemo (the showcase demo), FailureAgent.
- `docs/` — guides, `docs/adr/` for design rationale, `docs/spec/` for specs and designs,
  `docs/plan/` for implementation plans and plan reviews. Do not create `docs/superpowers/`
  or `docs/specs/`.
- `website/` — the Docusaurus documentation portal. It renders `docs/` (not `plan/` or `spec/`)
  and is published with `site/` by `.github/workflows/pages.yml`.

## Conventions

- C# latest: file-scoped namespaces, nullable enabled, namespaces `NimBus[.Project][.Folder]`.
- MSTest (`[TestClass]`, `[TestMethod]`); test files start with
  `#pragma warning disable CA1707, CA2007`. Parameterized tests use `[TestMethod]` with
  `[DataRow]`; `[DataTestMethod]` is obsolete (`MSTEST0044`).
- Newtonsoft.Json for core message serialization. WebApp MVC uses System.Text.Json;
  Newtonsoft attributes alone do not enforce its request contracts.
- `Microsoft.Extensions.Logging` for logging (ADR-006); features register through
  `services.AddNimBus*()` extension methods.
- Dependency versions belong in individual `.csproj` files. `Directory.Packages.props`
  provides shared analyzer references but disables central package version management.
- XML doc comments on public types and members.
- Never delete public API of a published package outright: mark it `[Obsolete]` with a
  backward-compatible bridge and remove it in the next major (`docs/versioning.md`, which
  defines what counts as public API).
- Conventional Commits (`feat(webapp): …`, `fix(core): …`).

## Gotchas

- The WebApp API is generated from `src/NimBus.WebApp/api-spec.yaml` by NSwag at build time.
  Edit the spec, not `Controllers/ApiContract.g.cs` or `ClientApp/src/api-client/index.ts`.
  `SkipSpaBuild=true` also skips NSwag generation; validate API-spec changes with a build
  that leaves generation enabled.
- Extension routes (`NimBus.Extensions.Identity`, `NimBus.Extensions.IntegrationIntelligence`)
  stay out of `api-spec.yaml`: NSwag generates a server interface the WebApp must implement,
  which would pull the controllers out of the extension, and a disabled extension must leave
  no routes behind.
- Append a new `MessageAuditType` value last and add it to every `auditType` enum list in
  `api-spec.yaml`: Cosmos DB stores audit types as numbers, so inserting one in the middle
  relabels stored audits.
- A new storage interface member must be implemented in every provider (Cosmos DB, SQL
  Server, in-memory), covered by the conformance suite, and forwarded by
  `InstrumentingMessageTrackingStoreDecorator` (OpenTelemetry). An unforwarded default
  interface method silently bypasses the real store.
- SQL Server schema scripts (`src/NimBus.MessageStore.SqlServer/Schema/NNNN_Name.sql`) run in
  file-name order and are journaled by file name. Give a new script the next free number, and
  check again after rebasing: a test fails when two scripts share one. Never rename a script a
  release contains, or every database runs it again.
- In the SQL Server provider, bind Dapper `datetime2` parameters explicitly as
  `DbType.DateTime2`: the inferred `datetime` rounds fractional seconds, so key matches and
  conditional writes miss.
- `EventTypeId` is the unqualified class name and is global to the Service Bus namespace:
  two event classes with the same name collide.
- A new page under `docs/` must be added to `website/sidebars.js`, or to `unpublishedFiles` in
  `website/docs-scope.js`; the portal build fails otherwise. It also fails on broken links, so
  keep docs links relative: links to repository files are rewritten to GitHub at build time.
- Service Bus topology is created only by `ServiceBusTopologyProvisioner`
  (`nb topology apply`).
- Releases follow `docs/versioning.md#cutting-a-release` exactly, including the
  release-notes pattern.

## What not to do

- Don't abstract transports prematurely; Azure Service Bus is NimBus's strength.
- Don't chase NServiceBus feature parity; focus on the Resolver, WebApp and sessions.
- Don't rewrite the WebApp; enhance it incrementally.
- Don't build event sourcing without a concrete use case.
