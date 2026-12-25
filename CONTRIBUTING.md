# Contributing to NimBus

Thanks for your interest in contributing. NimBus welcomes external contributions — **all changes come in through pull requests against `master`**. This guide covers how to propose work, the bar a PR has to clear, and where help is most valuable.

NimBus is MIT-licensed. By submitting a contribution you agree to license it under the [MIT License](LICENSE).

## TL;DR

1. **Talk first for anything non-trivial.** Open a [backlog issue](.github/ISSUE_TEMPLATE/backlog-item.yml) (or comment on an existing one) before writing code. Anything touching core gets a design review — see [Design review & ADRs](#design-review--adrs).
2. Fork, branch with a `feat/` · `fix/` · `chore/` · `docs/` prefix.
3. Build the solution in **Release** locally (compiler warnings become errors there) and run the tests for the projects you changed.
4. Open a **draft** PR to `master`, fill in the checklist, and link the issue. Mark it ready once `ci` is green.
5. A maintainer reviews. Keep PRs focused and small where you can.

## Before you start

- **Small fixes** (typos, docs, an obvious bug with a clear repro): just open a PR.
- **Anything else** (a feature, a new pipeline behavior, a storage provider, a UI addition): **open an issue first** using the backlog-item template so we can agree on approach and priority before you invest time. This avoids PRs that have to be reworked or declined.
- Not sure whether your idea fits? See [What we will and won't take](#what-we-will-and-wont-take) and [docs/contribution-areas.md](docs/contribution-areas.md) for where help is actively wanted.

## Development setup

Requirements: **.NET 10 SDK**, **Node.js 22+** (for the WebApp client), a running **Docker-compatible container runtime** (for local SQL Server), **Aspire CLI** matching the AppHost's Aspire package version (`dotnet tool install -g Aspire.Cli --version 17.0.0`), and **Azure Functions Core Tools v4** (`func`, for the local Functions-hosted Resolver and sample adapters). Trust the local HTTPS dev certificate once with `dotnet dev-certs https --trust`.

```bash
# On a fresh machine without ~/.aspire populated, initialize the Aspire CLI bundle once
# so parallel solution builds of both AppHosts do not race (ASPIRE009)
dotnet dnx --yes aspire.cli@17.0.0 -- setup --install-path "$HOME/.aspire"

# From the repository root: build the whole solution in Release (once before pushing)
dotnet build src/NimBus.slnx --configuration Release

# Run the tests for the projects you changed (CI runs the full suite on the draft PR)
dotnet test tests/NimBus.Core.Tests/NimBus.Core.Tests.csproj --configuration Release --no-build

# WebApp client
npm --prefix src/NimBus.WebApp/ClientApp install
npm --prefix src/NimBus.WebApp/ClientApp run build

# Local end-to-end via Aspire (Service Bus emulator and SQL Server are on by default)
aspire run
# Or without the Aspire CLI:
dotnet run --project src/NimBus.AppHost
```

CI (`.github/workflows/dotnet.yml`) runs `restore` → `build --configuration Release` → `test` on every PR to `master`, including draft PRs. It runs the full test suite in parallel jobs, including the ClientApp tests, the Service Bus emulator tests, and the live SQL Server and Cosmos DB conformance suites that skip locally when no connection is configured. The required check `ci` passes only when every build and test job it depends on succeeds; `bicep` and `coverage` are not among them.

You do not need to run the full test suite locally before pushing. Build the solution in Release once locally (compiler warnings become errors there) and run the tests for the projects you changed. Open a **draft** PR so CI runs the full suite, and mark it ready only when `ci` is green. The same tests run before every merge.

**Contributing from a fork:** Open a draft PR as usual. CI may require maintainer approval before it starts. While waiting, you may optionally run `dotnet test src/NimBus.slnx -c Release --no-build` locally. Live SQL Server and Cosmos DB tests skip without configured connections. Mark the PR ready only when `ci` is green.

Give each test project a folder of its own and add it to `src/NimBus.slnx`: CI tells by the folder whether a project's tests ran, and fails when they did not.

The local AppHost uses SQL Server in a container and can use the NimBus Service Bus emulator. A running Docker-compatible container runtime is required. See [Getting Started](docs/getting-started.md) for Azure and Cosmos alternatives. The WebApp builds its frontend during the .NET build; NSwag runs from its NuGet package without a local tool manifest.

## Package publishing (maintainers)

Packages use the `Akaule.NimBus.*` prefix; assemblies and namespaces remain `NimBus.*`. Push a version tag to trigger the [NuGet publish workflow](.github/workflows/nuget-publish.yml):

```shell
git tag v1.0.0
git push origin v1.0.0
```

Use the intended new release version; prerelease tags such as `v1.0.0-preview.1` are supported.

Tag with `git tag -a vX.Y.Z -m "NimBus vX.Y.Z"` and pair every tag with a GitHub Release whose notes follow the house pattern — see [Cutting a release](docs/versioning.md#cutting-a-release) and the [notes template](.github/RELEASE_NOTES_TEMPLATE.md).

## Branching & commits

- Branch from `master`. Name it with a type prefix and a short kebab summary, e.g. `feat/cloudevents-envelope`, `fix/resolver-session-lag`, `docs/contributing-guide`.
- Use [Conventional Commits](https://www.conventionalcommits.org/) for messages: `feat:`, `fix:`, `chore:`, `docs:`, `refactor:`, `test:`. Scope is encouraged, e.g. `feat(webapp-ui): …`.
- Keep each PR to one logical change. Split unrelated work into separate PRs.

## Code conventions

The analyzer packages (AsyncFixer, Meziantou, SecurityCodeScan, SonarAnalyzer, StyleCop) are referenced through `Directory.Packages.props`. The .NET analyzers and `EnforceCodeStyleInBuild` are enabled in every project; `CA1848` (use compiled `[LoggerMessage]` / `LoggerMessage.Define` instead of direct `ILogger.Log*` calls) is enforced as an error across `src/` in Release (`src/Directory.Build.targets`), while other analyzer warnings remain non-fatal in Release.

- **C#**: latest language features — file-scoped namespaces, nullable reference types, implicit usings.
- **Namespaces**: `NimBus[.Project][.Subfolder]`.
- **Tests**: MSTest (`[TestClass]` / `[TestMethod]`). Put `#pragma warning disable CA1707, CA2007` at the top of test files.
- **Serialization**: Newtonsoft.Json (`JsonConvert`).
- **Logging**: `Microsoft.Extensions.Logging` — no custom logging abstraction (see ADR-006). In `src/`, log through `[LoggerMessage]` methods; `samples/` keeps plain `ILogger` calls (CA1848/CA1873 are off in `samples/.editorconfig`) because they read better as teaching code. A type with an optional logger defaults the field to `NullLogger` in its constructor, since a `[LoggerMessage]` method needs a non-null logger; note that the call's arguments are then evaluated even when no logger is configured. CA1873 does not recognize an `IsEnabled` guard around a `[LoggerMessage]` call: evaluate the expensive arguments into locals inside the guard instead of suppressing the rule.
- **Nullable annotations**: annotate the truth and don't change behavior. Use `!` / `= null!` only for a value an invariant guarantees (set by DI, a deserializer or a required construction path). Don't add initializers such as `= string.Empty` or `= new()` to serialized models, entities or DTOs, because they change JSON and stored output, and don't add `required` to public types, which is source-breaking. No `#nullable disable` or `CS86xx` suppressions.
- **Caches**: decide three things explicitly. A cache sits below authorization with keys that carry no user identity; it never caches a fault or a rejected task; and it is registered as a singleton, or it caches nothing.
- **DI**: register features via `services.AddNimBus*()` extension methods.
- **Public API**: XML doc comments on public types and members.
- **Backward compatibility**: don't delete public API of a published package. Mark it `[Obsolete]` and keep a working bridge. See [what counts as public API](docs/versioning.md).

Every contribution should come with tests. New behaviors, storage providers, and transport changes should extend the relevant conformance suite in `NimBus.Testing` where one exists.

## Design review & ADRs

NimBus records significant decisions as [Architecture Decision Records](docs/adr). **Open an issue and expect an ADR discussion before you send a PR** if your change touches:

- the transport (`NimBus.ServiceBus`) or transport abstractions,
- the Resolver or its message-state model,
- the storage abstractions (`NimBus.MessageStore.Abstractions`) or the wire/envelope format,
- anything that changes a public contract in `NimBus.Abstractions`.

Smaller, self-contained work — a new pipeline behavior, an extension, a WebApp enhancement, docs — doesn't need an ADR, just an issue to align on scope.

## What we will and won't take

NimBus has a deliberately narrow focus. Contributions that fit the direction are very welcome; these ones generally aren't, and are worth a conversation before any code:

- **Don't abstract the transport.** Azure Service Bus is NimBus's strength — a generic transport layer is explicitly out of scope.
- **Don't chase NServiceBus feature parity.** The focus is the Resolver, the WebApp, and session-based ordering.
- **Don't rewrite the WebApp.** Enhance it incrementally.
- **No event sourcing** without a concrete, agreed use case.

## Pull request checklist

Before you open a draft PR, confirm:

- [ ] There's a linked issue (for anything beyond a trivial fix), and the approach was agreed.
- [ ] `dotnet build src/NimBus.slnx --configuration Release` is clean (no warnings).
- [ ] Tests for the projects you changed pass locally, and new/changed behavior has tests.
- [ ] Public API changes have XML docs; removed API is bridged with `[Obsolete]`, not deleted.
- [ ] Docs updated if behavior or configuration changed (and an ADR added if the change is architectural).
- [ ] The PR is focused on one logical change with a Conventional-Commit title.

CI runs the full test suite on the draft PR, including the live SQL Server and Cosmos DB tests that skip locally when no connection is configured. Mark the PR ready for review only when `ci` is green. On a PR from a fork, CI may need a maintainer's approval to start.

## Review & merge

A maintainer will review for design fit, correctness, tests, and the conventions above. Expect a round or two of feedback — it's normal. Once approved and green, a maintainer merges the PR by squash; CI runs on `master` after the merge, so you don't need to keep your branch up to date yourself. Releases are published as `Akaule.NimBus.*` packages separately.

## Questions

Open an issue with the question template, or start a discussion on an existing backlog item. For where to begin, see [docs/contribution-areas.md](docs/contribution-areas.md).
