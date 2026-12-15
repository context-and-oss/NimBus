# Spec 056 — Zero-Friction Onboarding (`nb doctor`, `nb init`, Interactive `nb setup`, Starter Network & Secretless Entra Auth)

Status: **implemented** (2026-12-14). Target: a 5.x minor.
Baseline: `master` (`68751a38`, v5.13.0).
Related: [ADR-015](../../adr/015-customer-deployment-distribution.md) (`nb init` and `nb doctor` follow-ons), [Spec 048](../048-sql-server-default-provider/spec.md) (SQL Server default provider), [Spec 054](../054-aspire-add-nimbus/spec.md) (`AddNimBus()` for Aspire).
Scope: `src/NimBus.CommandLine` (`nb doctor`, `nb init`, `nb auth`, `nb setup`, `nb infra apply`), `deploy/bicep/deploy.network.bicep`, `tests/NimBus.CommandLine.Tests`, `tests/NimBus.WebApp.Tests`, and onboarding/CLI/deployment documentation.
Unchanged: `NimBus.Core`, `NimBus.SDK`, `NimBus.Resolver`, `NimBus.AspireHosting` (`AddNimBus()`), `deploy/bicep/deploy.core.bicep`, `deploy/bicep/deploy.webapp.bicep`, and all existing non-interactive CLI flags and defaults.

## 1. Summary

NimBus already ships a one-call local Aspire host (`AddNimBus<T>()`) and a self-contained Azure deployment CLI (`nb setup` with embedded Bicep templates and prebuilt release zips). Despite that, newcomers still hit four high-friction cliffs:

1. **No preflight diagnostics.** Missing tooling (wrong `az` or `bicep` version, missing Docker/Aspire CLI/dev-certs), wrong subscription, unregistered Azure resource providers, or insufficient RBAC (`Contributor` without `Role Based Access Control Administrator`) fail minutes into a run with opaque errors.
2. **Manual Azure pre-steps and a broken first boot.** Running `nb setup` fails if the resource group does not exist or providers are unregistered; choosing Azure SQL Server in public mode fails unless two delegated subnets with `Microsoft.Sql` service endpoints already exist; and after `nb setup` finishes, the WebApp refuses to start until an Entra ID app registration or Identity bootstrap admin is configured manually.
3. **30+ flags with no guided path.** `nb setup` requires memorizing options and environment variables rather than guiding an operator and printing the reproducible CI command.
4. **Manual project scaffolding.** Starting a new adapter/platform solution on `AddNimBus()` and `nb setup --platform-package` requires copying boilerplate from multiple docs pages.

This spec closes all four gaps without weakening security or breaking any existing pipeline:

- **`nb doctor`** — fast local and Azure preflight checks (`--local`, `--azure`, `--resource-group`, `--json`).
- **Starter VNet (`deploy/bicep/deploy.network.bicep` + `--create-network`)** — opt-in Bicep template creating a dedicated VNet, two properly delegated subnets with `Microsoft.Sql` service endpoints, and a NAT Gateway for outbound connectivity, preserving the zero-`AllowAllWindowsAzureIps` SQL posture.
- **Secretless Entra ID Auto-Bootstrap (`nb auth entra` + `nb setup --auth entra-auto`)** — creates a single-tenant Entra ID app registration, binds a Managed Identity Federated Identity Credential (`SignedAssertionFromManagedIdentity`, zero client secrets) to the WebApp's System-Assigned Managed Identity, writes `AzureAd__*` settings, and grants the deploying user (or explicit OID/group) Site Owner via `Authorization__AdminUserObjectIds` / `Authorization__AdminGroupObjectIds`.
- **Auto-create Resource Group (`--create-resource-group`) & automatic provider registration** — `nb setup` creates the target resource group when requested and ensures required Azure resource providers are registered before Bicep runs.
- **Interactive `nb setup` wizard** — when invoked on an interactive terminal without required flags (or with `--interactive` / `-i`), guides the user through subscription confirmation, naming, resource group, storage, networking, and authentication, displays a deployment/cost summary plus the exact reproducible non-interactive command, and verifies WebApp `/health` afterwards.
- **`nb init`** — scaffolds a minimal, runnable Contracts + Aspire 17 `AddNimBus()` AppHost + optional sample Publisher/Subscriber + optional GitHub Actions or Azure DevOps deployment workflow pinned to the current `nb` version.

## 2. Goals and non-goals

### Goals
1. A developer can run `nb doctor` to validate local and/or Azure prerequisites before touching Azure or starting Aspire.
2. A newcomer can run `dnx Akaule.NimBus.CommandLine -- setup` interactively and end up with a **running, sign-in-ready NimBus WebApp and Resolver on Azure** in one session, with zero plaintext secrets.
3. Every interactive choice maps 1:1 to explicit, scriptable non-interactive flags (`--create-resource-group`, `--create-network`, `--auth entra-auto`, `--admin-user-oid`, `--admin-group-oid`, `--vnet-address-prefix`).
4. Provisioned Azure SQL keeps its strict subnet-only firewall posture (`deploy.network.bicep` creates delegated subnets + `Microsoft.Sql` service endpoints + NAT Gateway; `AllowAllWindowsAzureIps` is never re-introduced).
5. `nb init` generates a clean starter solution built directly on `Akaule.NimBus.AspireHosting` (`AddNimBus<T>()`) and a CI/CD workflow using `nb setup --platform-package`.
6. Existing non-interactive `nb infra apply` and `nb setup` invocations remain 100% backward compatible.

### Non-goals
- Changing `AddNimBus<T>()` or adding a Docker Compose / SQLite local runtime.
- Flipping the non-interactive `--storage-provider` default from `cosmos` to `sqlserver` (governed by Spec 048; interactive mode recommends SQL Server explicitly).
- Managing private-mode hub-and-spoke VNets automatically (`--create-network` is for dedicated public-mode SQL deployments; enterprise private deployments continue using `--network-mode private` with customer-owned subnets).
- Modifying `deploy.core.bicep` or `deploy.webapp.bicep` contracts.

## 3. Design

### 3.1 `nb doctor`

```
nb doctor [--local] [--azure] [--resource-group <NAME>] [--solution-id <ID>]
          [--environment <NAME>] [--storage-provider <cosmos|sqlserver>] [--json]
```

When neither `--local` nor `--azure` is passed, both groups run.

**Local checks:**
1. `.NET SDK` — `dotnet --version` succeeds and major version ≥ 10.
2. `Container runtime` — `docker info` (fallback: `podman info`) succeeds (required for Aspire SQL container).
3. `Aspire CLI` — `aspire --version` succeeds (warning if missing; `dotnet run --project *.AppHost` still works).
4. `HTTPS dev certificate` — `dotnet dev-certs https --check --trust` succeeds (warning with exact remediation command if untrusted).

**Azure checks:**
1. `Azure CLI` — `az version --output json` reports `azure-cli` ≥ `2.60.0` (required for Flex Consumption).
2. `Bicep CLI` — `az bicep version` reports version ≥ `0.35.1` (required for secure outputs).
3. `Azure login` — `az account show --output json` succeeds; reports subscription name, ID, and tenant ID.
4. `Resource providers` — checks registration state of required namespaces (`Microsoft.ServiceBus`, `Microsoft.Web`, `Microsoft.Storage`, `Microsoft.Insights`, `Microsoft.OperationalInsights`, `Microsoft.KeyVault`, plus `Microsoft.Sql`, `Microsoft.Network`, and `Microsoft.App` for SQL/Flex Consumption or `Microsoft.DocumentDB` for Cosmos; `Microsoft.EventGrid` as advisory warning).
5. `Resource group & RBAC` (when `--resource-group` is supplied):
   - Checks whether the resource group exists.
   - Inspects effective role assignments for the signed-in principal on the RG (and subscription scope) to verify `Owner` (`8e3af657-a8ff-443c-a75c-2fe8c4bcb635`) or both `Contributor` (`b24988ac-6180-42a0-ab88-20f7382dd24c`) and `Role Based Access Control Administrator` (`f58310d9-a9f6-439a-9e8d-f62e7b41a168`).
6. `Derived resource names` (when `--solution-id` and `--environment` are supplied):
   - Runs `ResourceNaming.ValidateDerivedNames` to catch storage account length > 24 characters or invalid characters up front.

Exit code is `0` when no check has status `Fail`, and `1` when any check fails (`Warn` does not fail the exit code). `--json` outputs a machine-readable report.

### 3.2 Starter Network (`deploy/bicep/deploy.network.bicep` & `--create-network`)

New standalone entry template embedded in `NimBus.CommandLine`: `deploy/bicep/deploy.network.bicep`.

Parameters:
- `solutionId` (`string`)
- `environment` (`string`, default `'dev'`)
- `locationParam` (`string`, default `resourceGroup().location`)
- `resolverPlan` (`'FlexConsumption' | 'ElasticPremium'`, default `'FlexConsumption'`)
- `vnetAddressPrefix` (`string`, default `'10.42.0.0/22'`)
- `resolverSubnetPrefix` (`string`, default `'10.42.0.0/24'`)
- `webAppSubnetPrefix` (`string`, default `'10.42.1.0/24'`)

Resources created:
- `pip-{solutionId}-{environment}-nat` (Standard static Public IP)
- `nat-{solutionId}-{environment}` (Standard NAT Gateway linked to the Public IP)
- `vnet-{solutionId}-{environment}` with two subnets:
  - `snet-resolver`: delegated to `Microsoft.App/environments` (FlexConsumption) or `Microsoft.Web/serverFarms` (ElasticPremium), `serviceEndpoints: [{ service: 'Microsoft.Sql' }]`, attached to `natGateway`
  - `snet-webapp`: delegated to `Microsoft.Web/serverFarms`, `serviceEndpoints: [{ service: 'Microsoft.Sql' }]`, attached to `natGateway`

Outputs: `vnetId`, `resolverSubnetId`, `webAppSubnetId`.

CLI rules:
- Available as `--create-network` (and optional `--vnet-address-prefix <CIDR>`) on `nb infra apply` and `nb setup`.
- Mutually exclusive with `--network-mode private` and with explicit `--resolver-subnet-id` / `--webapp-subnet-id`.
- Only applies when `--storage-provider sqlserver --sql-mode provision` (public mode); rejected with a clear error otherwise.
- Deployed immediately before `ResolvePublicSqlSubnetsAsync` in `InfrastructureDeployer.ApplyAsync`. The returned subnet IDs flow into the existing subnet validation, RG tag recording (`nimbus-network-resolver-subnet`, `nimbus-network-webapp-subnet`), `deploy.core.bicep`, and `deploy.webapp.bicep`.

### 3.3 Secretless Entra ID Auto-Bootstrap (`nb auth entra` & `nb setup --auth`)

**Standalone command:**
```
nb auth entra --solution-id <ID> --environment <NAME> --resource-group <NAME>
              [--resource-name-postfix <VALUE>] [--display-name <NAME>]
              [--admin-user-oid <OID>] [--admin-group-oid <OID>] [--force]
```

**On `nb setup`:**
- `--auth <MODE>`: `none` (default, current behavior), `entra-auto`, or `identity`.
- `--admin-user-oid <OID>` / `--admin-group-oid <OID>`: optional initial Site Owner override(s) for `entra-auto`.

**How `entra-auto` works (zero client secrets):**
1. Resolves the deployed WebApp name and checks existing `AzureAd__ClientId` on the WebApp. Unless `--force` is passed, if `AzureAd__ClientId` is already non-empty, skips creation and prints a notice (idempotent reruns).
2. Reads tenant ID and default verified domain from `az account show` / `az rest` (`https://graph.microsoft.com/v1.0/domains` or `az account show --query tenantDefaultDomain`, with fallback to `az ad signed-in-user show` UPN domain).
3. Reads the WebApp's System-Assigned Managed Identity `principalId` (`az webapp identity show --resource-group <rg> --name <webapp> --query principalId -o tsv`).
4. Resolves the initial Site Owner: uses `--admin-user-oid` and/or `--admin-group-oid` if provided; otherwise queries `az ad signed-in-user show --query id -o tsv` and uses that user's object ID.
5. Creates (or reuses by tag/name when `--force` is not set) a single-tenant Entra ID application registration:
   - `az ad app create --display-name "NimBus (<solutionId>-<env>)" --sign-in-audience AzureADMyOrg --web-redirect-uris "https://<webapp>.azurewebsites.net/.auth/login/aad/callback" --enable-id-token-issuance true`
   - Ensures its Service Principal exists (`az ad sp create --id <appId>`).
6. Attaches a **Federated Identity Credential** trusting the WebApp's System-Assigned Managed Identity (if not already present):
   - `name`: `nimbus-webapp-msi`
   - `issuer`: `https://login.microsoftonline.com/<tenantId>/v2.0`
   - `subject`: `<webAppPrincipalId>`
   - `audiences`: `["api://AzureADTokenExchange"]`
7. Configures WebApp app settings via `az webapp config appsettings set`:
   - `AzureAd__Instance=https://login.microsoftonline.com/`
   - `AzureAd__TenantId=<tenantId>`
   - `AzureAd__ClientId=<appId>`
   - `AzureAd__Domain=<domain>`
   - `AzureAd__CallbackPath=/.auth/login/aad/callback`
   - `AzureAd__ClientCredentials__0__SourceType=SignedAssertionFromManagedIdentity`
   - `Authorization__AdminUserObjectIds=<oid>` (and/or `Authorization__AdminGroupObjectIds=<groupOid>`)

Because `deploy/bicep/deploy.webapp.bicep` preserves all `AzureAd__*` and `Authorization__*` app settings across redeployments, subsequent `nb infra apply` / `nb setup` runs keep the secretless Entra configuration untouched.

### 3.4 Auto-Create Resource Group, Provider Registration & Interactive `nb setup`

- `--create-resource-group`: on `nb infra apply` and `nb setup`. Checks `az group exists --name <rg>`; if `false`, requires `--location` and runs `az group create --name <rg> --location <location>`.
- Automatic provider registration on `nb setup`: checks required providers for the chosen storage/network options and registers any that are `NotRegistered`, polling briefly until `Registered` (warns with exact `az provider register` command if subscription-level permission is missing).
- Interactive mode (`nb setup` with missing required flags on a TTY, or `-i|--interactive`):
  - Uses `Confirmation.IsInteractive()` (test-injectable) and an `ISetupPrompter` abstraction so every prompt path is unit-tested.
  - Confirms active Azure subscription from `az account show`.
  - Prompts for Solution ID, Environment, Resource Group (+ create if missing + region), Storage provider (defaults interactive recommendation to SQL Server with starter VNet, notes Cosmos cost floor), Auth mode (`entra-auto` / `identity` / `none`), and optional `--platform-package`.
  - Prints a summary table (resources, estimated rough monthly cost tier, and the **exact reproducible non-interactive `nb setup ...` command**) and asks for confirmation before executing.
  - After apps deploy and auth is configured, probes `https://<webapp>.azurewebsites.net/health` (best-effort) and prints a ready-to-open summary box.
  - Non-interactive stdin without required flags fails immediately with clear missing-flag errors (existing CI behavior preserved).

### 3.5 `nb init` Scaffolder

```
nb init [<NAME>] [--output <DIR>] [--mode <starter|platform>]
        [--ci <github|azdo|none>] [--nimbus-version <VERSION>] [--force]
```

Scaffolds a minimal, buildable solution using the current CLI version (stripping `+sha`):
- **`starter` (default):**
  - `<Name>.slnx`
  - `<Name>.Contracts/`: `OrderPlaced` event with `[SessionKey(nameof(OrderId))]`, `OrderPublisherEndpoint`, `OrderSubscriberEndpoint`, `<Name>Platform : PlatformConfiguration`, packable `.csproj`.
  - `<Name>.Publisher/`: minimal ASP.NET Core Web API with `AddAzureServiceBusClient("servicebus")` + `AddNimBusPublisher(...)` + `POST /publish/order` and `POST /publish/order-failed`.
  - `<Name>.Subscriber/`: .NET Worker with `AddNimBus()`, `AddNimBusSubscriber(...)`, `OrderPlacedHandler`, retry policy, and `AddNimBusReceiver(...)`.
  - `<Name>.AppHost/`: Aspire 17 `Microsoft.NET.Sdk` project referencing `Akaule.NimBus.AspireHosting`, calling `builder.AddNimBus<<Name>Platform>("nimbus").WithMcp()` and `nimbus.AddEndpoint(...)`.
  - `README.md` with exact `nb doctor --local`, `aspire run`, and `nb setup` instructions.
- **`platform`:**
  - `<Name>.slnx`, `<Name>.Contracts/`, and `README.md` (for teams keeping their platform catalog and deployment pipeline in a dedicated repo per ADR-015).
- **`--ci github | azdo`:**
  - Generates `.github/workflows/deploy-nimbus.yml` (OIDC + `nb setup --platform-package`) or `azure-pipelines.yml` (`AzureCLI@2` + pinned `Akaule.NimBus.CommandLine` + `nb setup --platform-package`).

## 4. Security Considerations

- **No client secrets:** `--auth entra-auto` uses Entra Workload Identity Federation (`SignedAssertionFromManagedIdentity`) bound to the WebApp's System-Assigned Managed Identity. No client secret is created, printed, or written to App Service settings or ARM deployment history.
- **Strict SQL firewall preserved:** `--create-network` provisions delegated subnets with `Microsoft.Sql` service endpoints and a NAT Gateway; `AllowAllWindowsAzureIps` is never created.
- **No accidental prompts in CI:** Interactive `nb setup` activates only when `Confirmation.IsInteractive()` is true (non-redirected TTY) or `-i|--interactive` is explicitly passed (and `-i` on a non-interactive terminal fails fast with a clear error).
- **Secrets never echoed in reproducible command output:** When interactive mode prints the equivalent `nb setup ...` command, passwords (`NIMBUS_IDENTITY_ADMIN_PASSWORD`, `NIMBUS_SQL_ADMIN_PASSWORD`) are never printed inline — only the environment variable name is shown.

## 5. Verification Plan

1. Unit tests in `tests/NimBus.CommandLine.Tests/`:
   - `DoctorTests.cs` (local + Azure checks, version parsing, RBAC role matching, provider status, JSON output, exit codes)
   - `StarterNetworkDeployerTests.cs` (template extraction, `--create-network` validation, Bicep invocation, output subnet wiring, RG tag recording, mutual-exclusion errors)
   - `EntraAuthSetupTests.cs` (secretless FIC creation, idempotent skip when already configured, `--force`, admin OID resolution, app settings written, error handling)
   - `SetupWizardTests.cs` (interactive flow via fake prompter, non-interactive refusal, reproducible command formatting with no leaked secrets, RG auto-creation, provider registration)
   - `InitCommandTests.cs` (starter + platform + github/azdo CI scaffolding, overwrite protection, generated file validation)
   - Updated `CliApplicationFactoryTests.cs` and `BicepTemplateProviderTests.cs`.
2. Unit test in `tests/NimBus.WebApp.Tests/`:
   - Verify `MicrosoftIdentityOptions` binds `AzureAd:ClientCredentials:0:SourceType=SignedAssertionFromManagedIdentity` cleanly with empty `AzureAd:ClientSecret`.
3. `dotnet build src/NimBus.slnx -c Release` and `dotnet test src/NimBus.slnx -c Release --no-build`.
4. `npm --prefix website run build` to verify all documentation links and sidebar entries.
