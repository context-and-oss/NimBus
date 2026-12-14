# Implementation Plan — Spec 056: Zero-Friction Onboarding

Spec: [docs/spec/056-frictionless-onboarding/spec.md](../spec/056-frictionless-onboarding/spec.md)
Branch: `feat/frictionless-onboarding` (branched from `master` at `68751a38`)

## Step 1 — `nb doctor` (Preflight Diagnostics)

Files to create / edit:
- `src/NimBus.CommandLine/DoctorService.cs` — `DoctorCheckResult`, `DoctorCheckStatus` (`Pass`, `Warn`, `Fail`), `DoctorOptions`, `DoctorService` (uses `IProcessRunner` and `IAzureCliRunner` for full unit testability).
- `src/NimBus.CommandLine/Commands/DoctorCommand.cs` — registers `nb doctor` with `--local`, `--azure`, `--resource-group`, `--solution-id`, `--environment`, `--storage-provider`, `--json`, and Spectre.Console table output.
- `src/NimBus.CommandLine/CliApplicationFactory.cs` — register `DoctorCommand`.
- `tests/NimBus.CommandLine.Tests/DoctorTests.cs` — comprehensive unit tests.

## Step 2 — Starter Network, Auto-Create RG, Provider Registration & Secretless Entra Auth

Files to create / edit:
- `deploy/bicep/deploy.network.bicep` — standalone Bicep template for starter VNet (`vnet-{solutionId}-{env}`), `snet-resolver`, `snet-webapp`, Public IP, and NAT Gateway.
- `src/NimBus.CommandLine/CommandSupport.cs` — add `NetworkBicepPath` to `CommandContext`.
- `src/NimBus.CommandLine/AzureBootstrapService.cs` — resource group creation (`EnsureResourceGroupAsync`), Azure provider registration (`EnsureProvidersRegisteredAsync`), and WebApp health probe (`ProbeWebAppHealthAsync`).
- `src/NimBus.CommandLine/EntraAuthSetupService.cs` — secretless Entra ID app registration + System-Assigned Managed Identity Federated Identity Credential (`SignedAssertionFromManagedIdentity`) + `AzureAd__*` and `Authorization__*` WebApp settings.
- `src/NimBus.CommandLine/Commands/AuthCommands.cs` — registers `nb auth entra`.
- `src/NimBus.CommandLine/InfrastructureDeployer.cs` & `AzureDeploymentCommand.cs` — add `CreateResourceGroup`, `CreateNetwork`, and `VnetAddressPrefix` to `InfrastructureOptions`; deploy `deploy.network.bicep` ahead of `ResolvePublicSqlSubnetsAsync` when `CreateNetwork` is set.
- `src/NimBus.CommandLine/Commands/InfraCommands.cs` — expose `--create-resource-group`, `--create-network`, `--vnet-address-prefix`.
- `src/NimBus.CommandLine/SetupWizard.cs` — `ISetupPrompter` + `SpectreSetupPrompter` + `SetupWizard` interactive flow, cost/resource summary, and reproducible command generator.
- `src/NimBus.CommandLine/Commands/SetupCommand.cs` — add `-i|--interactive`, `-y|--yes`, `--create-resource-group`, `--create-network`, `--vnet-address-prefix`, `--auth`, `--admin-user-oid`, `--admin-group-oid`, interactive fallback when required options are omitted on a TTY, provider registration, Entra auto-bootstrap, and post-deploy health check.
- `src/NimBus.CommandLine/CliApplicationFactory.cs` — register `AuthCommands`.
- `tests/NimBus.CommandLine.Tests/StarterNetworkDeployerTests.cs`, `EntraAuthSetupTests.cs`, `SetupWizardTests.cs`, `BicepTemplateProviderTests.cs`.
- `tests/NimBus.WebApp.Tests/EntraFederatedCredentialConfigTests.cs` — verify `MicrosoftIdentityOptions` binds `SignedAssertionFromManagedIdentity` cleanly.

## Step 3 — `nb init` Project & Pipeline Scaffolder

Files to create / edit:
- `src/NimBus.CommandLine/ProjectScaffolder.cs` — generates `starter` or `platform` solution layout (`Contracts`, `AppHost` with `AddNimBus<T>()`, optional `Publisher` & `Subscriber`, optional GitHub Actions / Azure DevOps workflows, `README.md`) pinned to the CLI version.
- `src/NimBus.CommandLine/Commands/InitCommand.cs` — registers `nb init` with interactive prompts when invoked without arguments on a TTY.
- `src/NimBus.CommandLine/CliApplicationFactory.cs` — register `InitCommand`.
- `tests/NimBus.CommandLine.Tests/InitCommandTests.cs` — verifies generated files, overwrite protection, CI workflow generation, and content invariants.
- Update `tests/NimBus.CommandLine.Tests/CliApplicationFactoryTests.cs` snapshot for the new commands and options.

## Step 4 — Documentation & Verification

Files to update:
- `README.md` — highlight `nb doctor`, `nb init`, and interactive `nb setup`.
- `docs/getting-started.md` — add `nb init` & `nb doctor --local` quickstart path.
- `docs/deployment.md` — update Path 1 with interactive `nb setup`, `--create-resource-group`, `--create-network`, and secretless `--auth entra-auto`.
- `docs/authentication.md` — document secretless Entra ID (`SignedAssertionFromManagedIdentity` + `nb auth entra`) and fix the stale `/signin-oidc` callback path note to `/.auth/login/aad/callback`.
- `docs/cli.md` — document `nb doctor`, `nb init`, `nb auth entra`, and new `nb setup` / `nb infra apply` options.

Verification:
- `dotnet build src/NimBus.slnx -c Release`
- `dotnet test src/NimBus.slnx -c Release --no-build`
- `npm --prefix website run build`
- Commit cleanly using Conventional Commits, push `feat/frictionless-onboarding`, and open PR.
