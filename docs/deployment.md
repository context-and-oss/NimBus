# Deploying NimBus

How to stand up the NimBus platform (Service Bus, message store, resolver Function App, management WebApp) in your own Azure subscription — from a laptop, from CI/CD pipelines, or by driving the Bicep templates directly.

## Choose a path

| Path | Best for | What you run |
|---|---|---|
| [Aspire deploy](building-adapters.md#deploy-to-azure-with-aspire-deploy) | Solutions using `AddNimBus<T>()` deploying platform + Container Apps endpoints together | `aspire deploy` (runs `nb setup` in the Aspire 17 pipeline and wires ACA endpoints with Managed Identity RBAC) |
| [One command](#path-1-one-command) | Trying NimBus, dev environments, first-time setup | `dnx Akaule.NimBus.CommandLine -- setup` (guided wizard or explicit flags) — no clone needed |
| [GitHub Actions](#path-2-github-actions) | Teams on GitHub, OIDC (no stored secrets) | The included `Deploy NimBus` workflow |
| [Azure DevOps](#path-3-azure-devops) | Enterprises on Azure DevOps | The included `pipelines/azure-pipelines-deploy.yml` |
| [Raw Bicep](#path-4-raw-bicep-self-service) | Platform teams with their own IaC tooling | `az deployment group create` + the sample `.bicepparam` files |

Every path can deploy NimBus **inside your virtual network** (private endpoints, no public
access, Service Bus Premium) with `--network-mode private` or the equivalent pipeline
settings. It needs your subnets, a DNS decision and a runner inside the network: see
[Private networking](private-networking.md).

## What a deployment consists of

Every path ultimately performs the same three layers, in order:

1. **Azure resources** — `deploy/bicep/deploy.core.bicep` (Service Bus namespace, App Insights, Cosmos DB *or* Azure SQL, Functions storage, hosting plans, resolver Function App, RBAC) followed by `deploy/bicep/deploy.webapp.bicep` (management WebApp + RBAC). Pure Bicep; this layer is replaceable by your own tooling. The templates ship inside the CLI package, so no clone is needed to deploy them.
2. **Service Bus topology** — `nb topology apply` creates the topics, session-enabled subscriptions, and SQL routing rules for every endpoint. The topology is *generated from the compiled `PlatformConfiguration`* — it cannot be expressed in Bicep, so this step always uses the `nb` CLI (or runs in-process, as the Aspire sample's provisioner does). Pass `--assembly` to provision a catalog other than the one compiled into the CLI.
3. **Application code** — `nb deploy apps` zip-deploys the Resolver and WebApp published for the CLI's own version, or builds them from a clone with `--from-source`.

`nb setup` chains all three. The CLI is defensive about existing environments: resources are pinned to their current region, hosting plans to their current plan type/SKU (see [docs/cli.md](cli.md) for the pinning rules).

## Prerequisites (all paths)

> Full reference for governance review — complete resource inventory, resource provider registrations, and the role-assignment matrix: **[Azure Infrastructure Requirements](azure-requirements.md)**.

**Tooling**

- Azure CLI ≥ 2.60.0 **required** for Flex Consumption deploys ([Microsoft-documented minimum](https://learn.microsoft.com/azure/azure-functions/flex-consumption-how-to); `nb` checks this before publishing). ≥ 2.70 recommended; `.bicepparam` support needs ≥ 2.53
- Bicep CLI ≥ 0.35.1 **required for every deployment path** because the templates use secure outputs. Check with `az bicep version` and update with `az bicep upgrade` ([secure-output requirement](https://learn.microsoft.com/azure/azure-resource-manager/bicep/outputs#secure-outputs))
- .NET 10 SDK wherever `nb` runs. Node.js 22 is needed **only** for source builds (`nb deploy apps --from-source`); the released artifacts ship the WebApp SPA already built

**RBAC for the deploying identity.** The Bicep creates role assignments (`Microsoft.Authorization/roleAssignments`: Azure Service Bus Data Owner, Reader on Application Insights for the WebApp and, on Flex Consumption, Storage Blob Data Owner), and plain **Contributor cannot write role assignments**. On the target resource group, grant the pipeline/service principal either:

- **Owner**, or
- least-privilege: **Contributor + Role Based Access Control Administrator** (role id `f58310d9-a9f6-439a-9e8d-f62e7b41a168`), ideally with an ABAC condition that restricts the roles it may assign. The role list and a ready-made condition are in [RBAC for the deploying identity](azure-requirements.md#rbac-for-the-deploying-identity-pipeline-or-user).

**Resource provider registration.** On a fresh subscription, every provider the deployment uses must be registered, and a resource-group-scoped pipeline identity cannot register them itself. Have an administrator pre-register them once per subscription: see [Resource provider registrations](azure-requirements.md#resource-provider-registrations) for the list and the command. `nb infra apply` tries to register `Microsoft.EventGrid` and warns and continues when the identity lacks permission.

**Brownfield namespaces: duplicate detection must be off on the Resolver topic.** From 3.7.0 the
Resolver re-sends a throttled message, and the WebApp replays a dead-lettered one, under the
message's *original* `MessageId`, so the tracking store can recognise a late copy as one it has
already answered. If the topic has `RequiresDuplicateDetection` enabled, the broker silently drops
that copy inside the detection window and the audit update is lost. The provisioner never enables
it, so a namespace NimBus created is fine; verify one it did not:

```bash
az servicebus topic show -g <rg> --namespace-name <ns> -n Resolver
```

`requiresDuplicateDetection` must be `false` (some CLI versions nest the entity settings under
`properties`, so read the field rather than relying on a `--query` path). Duplicate detection is create-time only, so turning it off means recreating
the topic.

## Provisioned Azure SQL: identity and network

This applies to `--storage-provider sqlserver --sql-mode provision` only. Cosmos DB and an
external SQL server (`--sql-mode external`) are not affected.

**The apps sign in as their own managed identities.** `nb` gives the SQL server an Entra
administrator, creates a contained database user for the Resolver's and the WebApp's
system-assigned identities (`db_datareader`, `db_datawriter` and `db_ddladmin`, because the
apps run their schema migrations), and sets both apps' `SqlConnection` (and the WebApp's
`NimBusIdentity__ConnectionString`) to
`Server=tcp:<server>.database.windows.net,1433;Initial Catalog=MessageDatabase;Authentication=Active Directory Managed Identity;Encrypt=true;`.
No app setting holds the admin login or password. A new server is created with SQL
authentication off, so it needs neither `--sql-admin-login` nor `NIMBUS_SQL_ADMIN_PASSWORD`.

**The identity running `nb` must be the server's Entra administrator**, or a member of the
administrator group: it connects to the database to create the two users. The administrator
is `--sql-entra-admin <object id>` (a group is recommended, with the pipeline's service
principal and the operators in it), else the administrator already on the server, else the
identity running `nb` (the `oid` of its access token, which is right for users and service
principals). The users are created by SID from each identity's client id, read from ARM, so
no Microsoft Graph permission is needed. In public mode the step first connects; if the
server refuses this machine's address, `nb` adds a firewall rule for that one address named
`nimbus-nb-<UTC timestamp>` and removes it when the step ends (rules a dead run left behind
are deleted after an hour). In private mode the step runs from the in-network runner and adds
no rule. When the move is complete `nb` writes the resource-group tag
`nimbus-sql-auth=managed-identity`.

**In public mode the server admits only the apps' subnets.** There is no
`AllowAllWindowsAzureIps` rule, which admitted every Azure tenant. Instead both apps join
customer subnets and the server admits exactly those two through virtual network rules:

- `--resolver-subnet-id`: delegated to `Microsoft.App/environments` (Flex Consumption) or
  `Microsoft.Web/serverFarms` (Elastic Premium);
- `--webapp-subnet-id`: delegated to `Microsoft.Web/serverFarms`; the management plan must be
  B1 or above;
- both with the `Microsoft.Sql` service endpoint, two different subnets, in a VNet in the SQL
  server's (and the apps') region.

`nb` checks this before it changes anything and records the two ids on the resource group
(`nimbus-network-resolver-subnet`, `nimbus-network-webapp-subnet`), so later runs need not
repeat them. **Both apps then send all outbound traffic through their subnets**, so the
subnets need outbound access to Service Bus, Entra ID, storage and Azure Monitor: a NAT gateway
on a VNet dedicated to NimBus, or your firewall's rules on a hub-and-spoke network. `nb` never
changes your VNet. Without the subnets, use `--network-mode private` ([Private
networking](private-networking.md)).

```bash
az network vnet subnet update --ids <resolver subnet id> --service-endpoints Microsoft.Sql
az network vnet subnet update --ids <webapp subnet id> --service-endpoints Microsoft.Sql
nb infra apply --solution-id nimbus --environment prod --resource-group rg-nimbus-prod \
  --storage-provider sqlserver --sql-mode provision \
  --resolver-subnet-id <resolver subnet id> --webapp-subnet-id <webapp subnet id>
```

(`--service-endpoints` replaces the list: name every endpoint the subnet already has.)

**An existing provisioned deployment moves on its next `nb infra apply`.** This is a breaking
change for provisioned SQL in public mode: the run is refused until the two subnets are given.
With them, and with `--sql-admin-login` and `NIMBUS_SQL_ADMIN_PASSWORD` as before, the run:

1. deploys the core and WebApp templates with the administrator and the subnet rules added,
   while the apps keep the password connection string and the existing allow-all rule;
2. creates and verifies the two database users;
3. deploys both templates again with the managed-identity strings (one restart of each app;
   Service Bus holds the messages meanwhile) and writes the `nimbus-sql-auth` tag;
4. deletes `AllowAllWindowsAzureIps` once both apps report their subnet and both virtual network
   rules are `Ready`. Otherwise the rule stays and the run fails naming what is missing; rerun
   once that is fixed.

An interrupted run repeats the unfinished stages on the next run. SQL authentication stays on,
so the admin login keeps working until you turn it off: run once more with `--sql-entra-only`
(refused until the move is complete). From then on no run needs the admin login or password.
To roll the identity move back while SQL authentication is on, remove the `nimbus-sql-auth` tag
and redeploy with the previous `nb`. The users and the Entra administrator can stay. After
`--sql-entra-only`, first run `az sql server ad-only-auth disable`.

To roll the network move back, recreate the allow-all rule and redeploy with the previous `nb`,
which declares it:

```bash
az sql server firewall-rule create -g <resource group> -s <sql server> \
  --name AllowAllWindowsAzureIps --start-ip-address 0.0.0.0 --end-ip-address 0.0.0.0
```

Prefer `--network-mode private` over restoring the rule.

**Not yet verified on a live deployment.** This move shipped without a live test run. Three
assumptions are covered only by tests against fakes: that `Microsoft.Sql` service endpoints work
from a Flex Consumption integration subnet, that `CREATE USER ... WITH SID = ..., TYPE = E`
succeeds when `nb` runs as an Entra administrator with no Graph permission and no server
identity, and that the staged move keeps an existing deployment connected throughout. Try the
move on a non-production deployment before relying on it in production.

**Deploying the Bicep with your own tooling.** The templates keep the password path by default
(`sqlAppAuth=password`) because managed identity needs the users that `nb` creates. To use
managed identity:

1. pass `sqlEntraAdminObjectId` (plus `sqlEntraAdminLogin`, and `sqlEntraAdminPrincipalType`
   `User`, `Group` or `Application`), `sqlEntraOnly=true` for a new server, and in public mode
   `resolverSubnetId` and `managementSubnetId` (to `deploy.core.bicep`) and `managementSubnetId`
   (to `deploy.webapp.bicep`). The core template fails validation without the subnets in public
   mode;
2. connect to `MessageDatabase` as the Entra administrator and create the users, with each
   app's client id from `az resource show --ids <site id>/providers/Microsoft.ManagedIdentity/identities/default --query properties.clientId`:

   ```sql
   -- SID = the client id as uniqueidentifier bytes: CONVERT(varbinary(16), CAST('<client id>' AS uniqueidentifier))
   CREATE USER [func-<solution>-<env>-resolver] WITH SID = 0x<client id bytes>, TYPE = E;
   CREATE USER [webapp-<solution>-<env>-management] WITH SID = 0x<client id bytes>, TYPE = E;
   ALTER ROLE db_datareader ADD MEMBER [func-<solution>-<env>-resolver];
   ALTER ROLE db_datawriter ADD MEMBER [func-<solution>-<env>-resolver];
   ALTER ROLE db_ddladmin ADD MEMBER [func-<solution>-<env>-resolver];
   ALTER ROLE db_datareader ADD MEMBER [webapp-<solution>-<env>-management];
   ALTER ROLE db_datawriter ADD MEMBER [webapp-<solution>-<env>-management];
   ALTER ROLE db_ddladmin ADD MEMBER [webapp-<solution>-<env>-management];
   ```

3. deploy both templates again with `sqlAppAuth=managed-identity`, passing the WebApp the
   managed-identity connection string above as `sqlConnectionString`.

## Path 1: One command

Run preflight checks first (`nb doctor --azure` verifies Azure CLI, Bicep, login, provider registrations, RBAC, and resource names), then launch the guided setup:

```bash
dnx Akaule.NimBus.CommandLine -- doctor --azure
dnx Akaule.NimBus.CommandLine -- setup
```

When run on an interactive terminal without required flags (or with `--interactive`), `nb setup` walks through subscription confirmation, naming, resource group creation, storage selection (recommending Azure SQL Server with an optional starter VNet), and WebApp sign-in, then prints the exact reproducible non-interactive command before deploying.

For scripts and automation, pass the flags explicitly. The following command creates a new resource group, registers required Azure providers, provisions a starter VNet with delegated subnets + NAT Gateway for Azure SQL Server (`deploy/bicep/deploy.network.bicep`), deploys the Resolver and WebApp, and configures secretless Microsoft Entra ID sign-in:

```bash
dnx Akaule.NimBus.CommandLine -- setup \
  --solution-id nimbus \
  --environment dev \
  --resource-group rg-nimbus-dev \
  --create-resource-group \
  --location westeurope \
  --storage-provider sqlserver \
  --create-network \
  --auth entra-auto
```

No clone: the CLI carries the bicep templates and downloads the Resolver and WebApp built for its own version ([ADR-015](adr/015-customer-deployment-distribution.md)). `dnx` ships with the .NET 10 SDK and runs the published CLI without installing it (the `--` separator is required).

Deploying your own event catalog rather than the built-in demo one means adding `--platform-package Acme.Contracts@1.4.0` — resolved from the feed you already publish your contracts to, so the pipeline needs neither a NimBus clone nor a build of your own solution. It provisions your topology *and* travels with the WebApp so the management UI shows your endpoints and applies your PII masking. Once a custom catalog is installed (`NimBus__PlatformType` has a non-blank value on the WebApp), later `nb deploy apps` and `nb setup` runs without `--platform-package` (or `--assembly` on `nb setup`) refuse before changing Azure so an upgrade cannot silently replace your catalog with the built-in one; `nb deploy apps --only resolver` leaves the WebApp alone and is not guarded. Pass `--use-built-in-catalog` only when you intend to replace it and clear the settings (which also removes your catalog's PII masking). Full option reference, including `--resolver-plan`, `--management-plan-sku`, and the SQL Server storage variants: [docs/cli.md](cli.md).

To deploy unreleased changes from a working tree, add `--from-source --repo-root .` from a clone.

New resources go to the resource group's region unless you pass `--location`; resources that already exist keep their region.

**Configure WebApp sign-in.** The WebApp refuses to start until it has a sign-in method. Choose one:

- **Microsoft Entra ID (automatic, secretless — recommended)**: pass `--auth entra-auto` to `nb setup`, or run `nb auth entra --solution-id <id> --environment <env> --resource-group <rg>` afterwards. `nb` creates a single-tenant app registration with redirect URI `https://<webapp-host>/.auth/login/aad/callback`, attaches a Managed Identity Federated Identity Credential (`SignedAssertionFromManagedIdentity` — zero client secrets), writes `AzureAd__*`, and grants the signed-in user (or `--admin-user-oid` / `--admin-group-oid`) initial Site Owner access.
- **Username and password** (SQL Server storage): add `--auth identity --identity-admin-email <email>` with `NIMBUS_IDENTITY_ADMIN_PASSWORD` set ([details](authentication.md#on-azure-via-the-nb-cli)).
- **Microsoft Entra ID (manual)**: register an app with the web redirect URI `https://<webapp-host>/.auth/login/aad/callback` (the WebApp's default `AzureAd:CallbackPath`), then set the WebApp app settings `AzureAd__TenantId`, `AzureAd__ClientId`, `AzureAd__Domain` and either a Managed Identity Federated Credential (`AzureAd__ClientCredentials__0__SourceType=SignedAssertionFromManagedIdentity`) or `AzureAd__ClientSecret` ([reference](authentication.md#configuration-reference)). Later `nb setup` runs keep these settings.

## Path 2: GitHub Actions

The repository ships [.github/workflows/deploy.yml](../.github/workflows/deploy.yml) — a manually triggered (`workflow_dispatch`) workflow that logs in with OIDC (no stored secrets) and runs `infra apply` → `topology apply` → `deploy apps`.

### 2.1 Create the Entra identity (once)

```bash
APP_ID=$(az ad app create --display-name "nimbus-github-deploy" --query appId -o tsv)
az ad sp create --id $APP_ID
SP_OBJECT_ID=$(az ad sp show --id $APP_ID --query id -o tsv)

# Grant RBAC on the target resource group (see Prerequisites; Owner also works)
az role assignment create \
  --role "Contributor" \
  --assignee-object-id $SP_OBJECT_ID --assignee-principal-type ServicePrincipal \
  --scope /subscriptions/<SUBSCRIPTION_ID>/resourceGroups/<RESOURCE_GROUP>
az role assignment create \
  --role "Role Based Access Control Administrator" \
  --assignee-object-id $SP_OBJECT_ID --assignee-principal-type ServicePrincipal \
  --scope /subscriptions/<SUBSCRIPTION_ID>/resourceGroups/<RESOURCE_GROUP>
```

### 2.2 Add a federated credential per environment

The workflow job runs with `environment: ${{ inputs.environment }}`, so the OIDC token's subject is `repo:OWNER/REPO:environment:<name>` — **each environment name you deploy (dev, prod, ...) needs its own federated credential** whose subject matches exactly (no wildcards; a mismatch fails at token exchange, not at creation; max 20 credentials per app):

```bash
az ad app federated-credential create --id $APP_ID --parameters '{
  "name": "github-dev",
  "issuer": "https://token.actions.githubusercontent.com",
  "subject": "repo:OWNER/REPO:environment:dev",
  "audiences": ["api://AzureADTokenExchange"]
}'
```

### 2.3 Configure repository variables

Under **Settings → Secrets and variables → Actions → Variables**, set:

| Variable | Value |
|---|---|
| `AZURE_CLIENT_ID` | The app registration's Application (client) ID (`$APP_ID`) |
| `AZURE_TENANT_ID` | Directory (tenant) ID |
| `AZURE_SUBSCRIPTION_ID` | Target subscription ID |

Environment-level variables override repository-level ones, so dev and prod can use different app registrations by defining `AZURE_CLIENT_ID` on each GitHub environment.

### 2.4 Run it

**Actions → Deploy NimBus → Run workflow** with your solution id, environment, and resource group. Optional inputs: `resolver-plan` (ElasticPremium | FlexConsumption), `management-plan-sku` (e.g. B1, S1, P1v3), and `location` — leave empty for the defaults and existing-plan pinning. For a private deployment, set `runs-on` to a runner inside the network and the `NB_*` network variables on the GitHub environment ([Private networking › Pipelines](private-networking.md#pipelines)).

## Path 3: Azure DevOps

The repository ships [pipelines/azure-pipelines-deploy.yml](../pipelines/azure-pipelines-deploy.yml) — a manually triggered pipeline that runs `nb setup` in one `AzureCLI@2` task.

1. **Create a service connection** — Project settings → Service connections → New service connection → **Azure Resource Manager** → *App registration (automatic)* with credential **Workload identity federation** (the recommended, secret-free default; the built-in `AzureCLI@2` task works with it unchanged). Scope it to the subscription or directly to the target resource group, then grant the generated identity the RBAC from [Prerequisites](#prerequisites-all-paths) (full role list in [RBAC for the deploying identity](azure-requirements.md#rbac-for-the-deploying-identity-pipeline-or-user)). The automatic flow requires sufficient permissions in Entra; orgs that block app registrations can use the *Managed identity* option instead. (The `az devops` CLI cannot create workload-identity connections — use the portal.)
2. **Import the pipeline** — Pipelines → New pipeline → select your repo → Existing Azure Pipelines YAML file → `pipelines/azure-pipelines-deploy.yml`.
3. **Run it** with your solution id, environment, resource group, and the service connection name. The same optional `resolverPlan` / `managementPlanSku` / `location` parameters are available. For a private deployment, set `agentPool` to an agent pool inside the network and fill in the network parameters ([Private networking › Pipelines](private-networking.md#pipelines)).

## Path 4: Raw Bicep (self-service)

For platform teams that provision Azure resources with their own tooling. Raw Bicep covers **layer 1 only** — the Service Bus topology and app deployment still need the `nb` CLI afterwards.

Sample parameter files live in [`deploy/bicep/parameters/`](../deploy/bicep/parameters/) (`.bicepparam` deployment needs Azure CLI ≥ 2.53; these templates require Bicep ≥ 0.35.1 for secure outputs).

### 4.1 Core infrastructure

```bash
az deployment group create \
  --resource-group rg-nimbus-dev \
  --template-file deploy/bicep/deploy.core.bicep \
  --parameters deploy/bicep/parameters/deploy.core.dev.bicepparam
```

Parameter notes (see the comments in the sample files):
- `resolverId` must be `Resolver` — it matches the compiled-in constant `src/NimBus.Core/Constants.cs`.
- `solutionId`/`environment` are woven into every resource name; the storage account `st{solutionId}{environment}func` must stay ≤ 24 characters, lowercase alphanumeric.
- `environmentSetting` (both templates; default empty = `environment`) is the WebApp's `Environment` app setting when it differs from the name. Pass the same value to both templates on every deployment; see [Environment setting](#environment-setting).
- Provisioned SQL (`storageProvider=sqlserver`, `sqlMode=provision`): in public mode `resolverSubnetId` and `managementSubnetId` are required, and the apps use the admin password unless you follow [Provisioned Azure SQL: identity and network](#provisioned-azure-sql-identity-and-network) (parameters `sqlAppAuth`, `sqlEntraAdmin*`, `sqlEntraOnly`, and the T-SQL for the users).
- Defaults: `storageProvider=cosmos`, `resolverPlan=FlexConsumption`, `managementPlanSku` empty → B1 when `environment` is dev/development, S1 otherwise. **ElasticPremium ↔ FlexConsumption cannot be converted in place** — to switch, delete the resolver Function App *and* the core App Service Plan first.
- Resolver capacity: `resolverMaxConcurrentSessions` (default 16, range 1–200) is applied as a template-owned host override that wins over the Resolver's `host.json`. `resolverMaxInstances` (Elastic Premium `functionAppScaleLimit`; default 0 = no per-app cap, max 10; 0 is written explicitly, so it also clears a cap set by an earlier deployment) and `resolverFlexMaximumInstanceCount` (Flex Consumption `maximumInstanceCount`; default 100, range 1–1000) cap the instance count for their respective plan. Through the CLI these are `--resolver-max-sessions` and `--resolver-max-instances`.
- `resolverAlwaysReady` (Flex Consumption only; default 0, range 0–1000) keeps that many Resolver instances warm for its Service Bus trigger. At 0 the Resolver scales to zero, so the first message after an idle period waits for a cold start; each always-ready instance is billed while idle. `resolverFlexMaximumInstanceCount` caps on-demand instances only, so always-ready instances come on top of it. Through the CLI this is `--resolver-always-ready`.
- Endpoint alert mail (the WebApp's Alerts tab, see [notifications](notifications.md#endpoint-alerts-alerts-tab)): set `alertMailSmtpHost` and `alertMailFrom` to turn it on; `alertMailSmtpPort` (default 587), `alertMailSmtpUseSsl` (default true), `alertMailSmtpUsername` and the secure `alertMailSmtpPassword` are optional. `alertMailWebAppUrl` defaults to `https://webapp-{solutionId}-{environment}-management.azurewebsites.net`; set it when the WebApp has a custom domain. On `deploy.core.bicep`, `alertMailIncludeErrorText` (`''`, `'true'`, or `'false'`) controls whether Resolver endpoint alert mails include the error text (sent unmasked; empty omits the setting so the Resolver's default applies). Through the CLI these are the `--alert-mail-*` options, with the password in `NIMBUS_ALERT_MAIL_SMTP_PASSWORD`. The Resolver's app settings are replaced on every deploy, so pass them on every deploy; a deploy without them turns alert mail off. `deploy.webapp.bicep` takes the same SMTP `alertMail*` parameters (except `alertMailIncludeErrorText`) for [alert rules](notifications.md#alert-rules-alerts-tab), which the WebApp delivers; pass them to both.
- Endpoint alert webhooks (see [notifications](notifications.md#webhook-configuration)): set the secure `alertWebhookSigningKey` (at least 32 characters) to turn them on, and pass the same value to `deploy.webapp.bicep`, which needs it to show a webhook subscription its signing secret. `alertWebhookBearerTokens` is an array of `{ urlPrefix, audience }`: requests to a URL under a prefix also carry a token of the Resolver's managed identity for that audience. `deploy.webapp.bicep` takes the same array for alert rules, for the WebApp's identity. The template assigns that identity no role at the receiver. Through the CLI these are `NIMBUS_ALERT_WEBHOOK_SIGNING_KEY` and `--alert-webhook-token`. Pass them on every deploy, with the same key: another key changes every subscription's secret, and a deploy without it turns alert webhooks off.
- **Brownfield note.** An unmodified `nb setup` now applies 16 sessions per instance to the Resolver through a template-owned app setting (previously 200 from `host.json`). The other consumer bounds (1 s session idle timeout, prefetch 0, dynamic concurrency off) ship in the Resolver's `host.json` with the binary. No instance cap is applied unless `--resolver-max-instances` is passed. Sessions and the instance cap roll back with another `nb setup`; changing the `host.json` values needs a Resolver redeploy.
- **Log Analytics and Application Insights cost guardrails (raw Bicep).** `monitorDailyQuotaGb` (string, default `''`) sets `workspaceCapping.dailyQuotaGb` on the Log Analytics workspace NimBus creates — fractional GB values are supported (recommended `'0.25'`–`'0.5'` for dev/demo, `'1'`+ for production, `'-1'` for unlimited; empty omits `workspaceCapping` so existing workspaces keep their configured cap). `monitorSamplingPercentage` (int `0`–`100`, default `-1`) sets Application Insights server-side ingestion sampling (`-1` leaves it unchanged / at the 100% Azure default).

Optional parameters added by the production hardening work. Each has an `nb` option and an
input in both shipped pipelines; [Azure requirements](azure-requirements.md#deployment-parameters)
lists what each one adds to the subscription.

| Parameter | Template | `nb` option | Default |
|---|---|---|---|
| `resolverAlwaysReady` | core | `--resolver-always-ready` | `0` (scale to zero) |
| `monitorDiagnostics` | core and WebApp | `--monitor-diagnostics` | `audit` |
| `monitorRetentionDays` | core | `--monitor-retention-days` | existing workspace's, else `30` |
| `monitorWorkspaceId` | core and WebApp | `--monitor-workspace-id` | empty: create `log-{solutionId}-{environment}` |
| `monitorAlerts` | core and WebApp | `--monitor-alerts` | empty: on unless the [environment setting](#environment-setting) is `dev`/`development` |
| `monitorActionGroupId` | core and WebApp | `--monitor-action-group` | empty |
| `monitorAlertEmail` | core and WebApp | `--monitor-alert-email` | empty |
| `monitorAlertThresholds` | core and WebApp | `--monitor-alert-threshold` | `{}` (defaults in [SLOs](slos.md#platform-alert-rules)) |
| `keyVault` | core and WebApp | `--key-vault` | `create` |
| `keyVaultId` | core and WebApp | `--key-vault-id` | empty |
| `costVisibility` | WebApp | `--cost-visibility` | empty (off on new deployments; `on` enables & grants RG Cost Management Reader; `off` disables & `nb` deletes the role) |

Raw-Bicep upgrades of an existing deployment must also pass what `nb` discovers by itself, as
they already pass `webAppExists` and the `*Location` pins: `appInsightsExists=true` with
`appInsightsWorkspaceId` set to the component's current workspace (empty for a classic
component) on the core template, and that same `appInsightsWorkspaceId` on the WebApp template.
Without them the template treats the component as new and attaches it to the NimBus workspace,
which [cannot be undone](#workspace-based-application-insights). An existing
`log-{solutionId}-{environment}` workspace also needs its current retention in
`monitorRetentionDays`, or it is set back to 30 days.


### 4.2 WebApp infrastructure

`deploy.webapp.bicep` needs values produced by the core deployment. Obtain them the same way the CLI does (`InfrastructureDeployer.cs`):

```bash
az extension add --name application-insights --upgrade

APP_ID=$(az monitor app-insights component show \
  --app ai-nimbus-dev-global-tracelog --resource-group rg-nimbus-dev --query appId -o tsv)
AI_WORKSPACE=$(az monitor app-insights component show \
  --app ai-nimbus-dev-global-tracelog --resource-group rg-nimbus-dev --query workspaceResourceId -o tsv)
COSMOS_ENDPOINT=$(az cosmosdb show \
  --resource-group rg-nimbus-dev --name cosmos-nimbus-dev --query documentEndpoint -o tsv)

az deployment group create \
  --resource-group rg-nimbus-dev \
  --template-file deploy/bicep/deploy.webapp.bicep \
  --parameters deploy/bicep/parameters/deploy.webapp.example.bicepparam \
  --parameters appInsightsAppId="$APP_ID" \
    appInsightsWorkspaceId="$AI_WORKSPACE" \
    cosmosAccountEndpoint="$COSMOS_ENDPOINT"
```

A SQL Server deployment also passes the secure `sqlConnectionString` (and, with username and
password sign-in, `identityAdminPassword`). Keep secret values out of the `az` process
arguments and deployment history: write them to a parameters file with owner-only
permissions (`umask 077`), pass it as `--parameters "@<file>"`, and delete it right after the
deployment.

The Service Bus namespace follows the convention `sb-{solutionId}-{environment}.servicebus.windows.net`.

For Cosmos deployments, the template also configures `CosmosAccountResourceId` and grants the WebApp's managed identity Cosmos DB Operator on `MessageDatabase`. The **Topology → Storage** view uses that ARM access to list and delete containers outside the current platform catalog; Cosmos data-plane Entra authentication cannot perform container deletion.

The template also grants the WebApp's managed identity Reader on the Application Insights component (`ai-{solutionId}-{environment}-global-tracelog`), because the event logs endpoint (`GET /api/v1/event/details/{endpointId}/{id}/logs`) queries Application Insights with that identity ([details](authentication.md#application-insights-log-queries)). No API key is involved.

To prevent Azure deployments from inheriting the local `Debug` log level in `src/NimBus.WebApp/appsettings.json`, `deploy.webapp.bicep` explicitly sets `Logging__LogLevel__Default` via the `defaultLogLevel` parameter (default `'Information'`) along with `Warning` defaults for `Logging__LogLevel__Azure`, `Logging__LogLevel__System.Net.Http.HttpClient`, and `Logging__LogLevel__Polly`.

**Re-running against an existing WebApp?** Pass `webAppExists=true`. The app-settings deployment is a full replace, and several settings are configured out of band — `webAppExists=true` makes the template read the site's current settings and carry those keys forward instead of wiping them (which, for the auth settings, takes authentication down). Eight prefixes and three exact keys are preserved:

| Prefix or key | Why it is set out of band |
|---|---|
| `AzureAd__` | Entra ID sign-in; this template creates no app registration |
| `ServiceBusManagement__` | Optional portal deep-link config |
| `Authorization__` | Platform-admin grants |
| `RateLimiting__` | Operator-tuned request-rate limits ([Rate Limiting](rate-limiting.md)) |
| `NimBus__Mcp__` | The operator MCP endpoint's switch and Entra app registration ([MCP server](mcp-server.md)) |
| `Cors__` | The REST API's browser origin allow-list ([CORS](webapp-rest-api.md#cors)) |
| `NimBusIdentity__` | NimBus Identity sign-in, including its connection string; `nb infra apply` has no identity option, and without it the WebApp does not start |
| `NimBus__` | Every other NimBus setting, such as `NimBus__Retention__*` (the only switch for SQL Server cleanup, see [Retention](storage-providers.md#retention)), `NimBus__PlatformType` / `NimBus__PlatformAssembly`, and the alert mail and webhook settings |
| `EventGrid__WebhookKey` | Shared secret for the storage-hook webhook |
| `TicketLinkTemplate` | URL template for reported-event issue links |
| `RepositoryUrl` | Default repository URL surfaced in the WebApp |

The one exception is `RateLimiting__TrustForwardedForHeader`, which the template owns and sets itself — it describes deployment topology rather than a tuning preference, so a portal edit to it does **not** survive a re-run. The numeric limits and `RateLimiting__Enabled` do survive.

A key the template sets in the same deployment takes the template's value instead of the preserved one — for example `NimBusIdentity__Bootstrap__Email` when you pass `identityAdminEmail`, or the `NimBus__Alerts__*` keys when you pass the alert parameters. Preserved `AzureAd__`, `ServiceBusManagement__`, `Authorization__`, `NimBusIdentity__`, `NimBus__`, `EventGrid__WebhookKey`, `TicketLinkTemplate` and `RepositoryUrl` values reach the site through the template's secure settings object, so they stay out of deployment history. Removing one of these settings takes a portal or `az` edit: a re-run does not drop it. That includes alert settings you stop passing, such as surplus entries of a shortened `alertWebhookBearerTokens` list.

**Resolver settings and plan SKU on re-runs.** `deploy.core.bicep` still replaces all settings the template does not write on the Resolver Function App on every infrastructure deployment (`nb infra apply`, `nb setup`, or raw Bicep), except `WEBSITE_CONTENTSHARE` on Elastic Premium, which `nb` reads and keeps automatically (a raw Bicep deployment keeps an existing non-default share only when `existingResolverContentShare` is passed). Hand-set settings such as `EventGrid__WebhookKey`, `NimBus__Flow__*` (for example `NimBus__Flow__WebAppUrl`), and other custom settings must be set again afterwards. On an Elastic Premium Resolver, `deploy.core.bicep` also hardcodes `EP1` for the core App Service Plan, so a plan scaled by hand to `EP2` or `EP3` is deployed back to `EP1`.

The `nb` CLI passes `webAppExists` automatically from its resource discovery; only raw-Bicep deployments need it by hand. Leave it `false` on the first deployment only — the template cannot read settings from a site that does not exist yet.

**Alert rules run in the WebApp.** The [alert rule](notifications.md#alert-rules-alerts-tab) evaluator is a background service in the WebApp, so rules are evaluated only while it runs. Keep `alwaysOnEnabled` true (the default; the CLI passes false only on Free and Shared plans, where rules then stop while the site is idle), and keep at least one replica on Container Apps.

### 4.3 Topology and apps (still required)

```bash
nb topology apply --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
nb deploy apps   --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
```

Neither needs a repository clone: `nb deploy apps` deploys the Resolver and WebApp released for the CLI's own version. To build them from a clone instead, add `--from-source`; that source build needs Node.js 22 for the WebApp SPA.

## Environment setting

`--environment` (Bicep: `environment`) is part of every resource name, so it cannot change on an
existing deployment. The WebApp's `Environment` app setting takes the same value by default. To
give it another one, for example on an installation that is named `dev` and serves production,
pass `--environment-setting` (Bicep: `environmentSetting`):

```bash
nb infra apply --solution-id nimbus --environment dev --resource-group rg-nimbus-dev \
  --environment-setting prod --monitor-alert-email platform-ops@example.com
```

Add the other options the installation is deployed with, as on every run.

**What follows which value**

| Follows `--environment` | Follows the environment setting |
|---|---|
| Every resource name, including the alert rules' and the action group's; the workbook title; the `nimbus-deployment` tag; the default plan size (`B1` or `S1`) | The WebApp's `Environment` app setting and everything below that reads it; whether the platform alert rules are on by default; the app settings `ASPNETCORE_DETAILEDERRORS` and `ASPNETCORE_CAPTURESTARTUPERRORS`, which only a development value gets |

**What reads the value.** Use `prod` for production: every reader below treats that name as
production.

| Reader | Compares with (any case) | Any other value |
|---|---|---|
| Purging an endpoint in the WebApp | `dev`, `development`: the endpoint's Owner may purge it | Needs a site Owner |
| Default of the platform alerts, development app settings | `dev`, `development`: alerts off, settings present | Alerts on, settings absent |
| Demo endpoints Alice, Bob and Charlie in the endpoint lists, the Monitor and the MCP tools | `dev`, `sbdev`: listed | Not listed |
| [Simulation](webapp-simulate.md#where-it-may-run) | `prod`, `production`, `prd`, `live`: always blocked | Allowed only when `NimBus:Simulation:AllowedEnvironments` lists it |
| The CrmErpDemo load-test tool | `prod`, `production`, `prd`, `live`: refuses to run | Runs |
| The Service Bus assignment script the WebApp generates for an endpoint | `SBDev`, `Dev`, `Test`, `UAT`, `Education`, `Stag`, `Prod`: covers the catalog's `AssignRole` entries for that environment | Covers none (`production` and `staging` match nothing) |

A misspelled production value, such as `prodd`, still needs a site Owner to purge and still has
alerts on. It loses the fixed block on simulation and load tests, and the generated assignment
script covers no `AssignRole` entry. The endpoint Owner role those entries give in the WebApp does
not depend on the value. The value is also shown in the WebApp, the Monitor and the MCP results.

**Later runs.** `nb` reads the live setting before it deploys and prints the value it uses and
where it comes from:

- With `--environment-setting`, that value.
- Without it, an existing WebApp keeps its value, unless that is `dev` or `development`. A value
  set by hand is kept as well.
- Otherwise the `--environment` value: a new WebApp, one without the setting, or one whose value
  is `dev` or `development`. `--environment-setting dev` on an installation with another name
  therefore lasts one run; pass it on every run.
- When `nb` cannot establish whether the WebApp exists or what its value is, it stops before it
  deploys anything. Fix the cause, or state the value with `--environment-setting`. The message
  names the kind of failure and the exit code of `az`, not its error text, which may quote app
  settings. When no read shows whether the WebApp exists, `nb` stops even with the option: an
  existing WebApp deployed as a new one would lose its sign-in settings.

These reads need the following permissions on the resource group. Contributor includes them; add
them to a custom role that lacks them.

| Read | Permission |
|---|---|
| The WebApps in the resource group (`az webapp list`) | `Microsoft.Web/sites/read` |
| The WebApp by name, when that list fails, or leaves it out and the resource list shows it or could not be read (one `GET` of the site with `az rest`) | `Microsoft.Web/sites/read` |
| The `Environment` and platform catalog app settings (`az webapp config appsettings list`) | `Microsoft.Web/sites/config/list/action`, `Microsoft.Web/sites/config/read`, `Microsoft.Web/sites/read` |

`nb` does not read the publishing profile or its credentials for this.

`nb` releases without the option write the `--environment` value on every run. Update a pipeline
that pins its `nb` version, as the generated ones do, before you set another value.

**The first run that leaves a development value** (`dev` or `development`) changes the following.
`nb` lists what applies before it deploys:

- The WebApp restarts.
- Purging an endpoint needs a site Owner.
- Simulation is blocked unless `AllowedEnvironments` lists the value (never for a production name).
- The demo endpoints are no longer listed, when the value was `dev` and the new one is not `sbdev`.
- The two `ASPNETCORE_*` settings above are removed.
- MCP action previews that are still open must be prepared again.
- 15 [platform alert rules](slos.md#platform-alert-rules) are on, 13 with an external SQL Server.
  Those that do not exist yet are created, and Azure bills them. Without `--monitor-action-group` or `--monitor-alert-email` they
  notify nobody. `--monitor-alerts off` leaves them out when it is passed on this run and on
  every later one; passing it later does not delete rules that exist.

On an installation with a development name where the value was set by hand before, the first run
that keeps it creates the alert rules and removes the two `ASPNETCORE_*` settings too.

**With your own Bicep deployment** the templates remember nothing. Pass the same
`environmentSetting` to `deploy.core.bicep` and `deploy.webapp.bicep` on every deployment, best
in both parameter files. Left out, it means `environment`, whatever the WebApp has now. The
network template does not take it.

To read the value in force:

```bash
az webapp config appsettings list --resource-group rg-nimbus-dev \
  --name webapp-nimbus-dev-management --query "[?name=='Environment'].value" -o tsv
```

The query compares names with case; the WebApp does not. An empty answer can also mean that the
setting was entered in another case, such as `ENVIRONMENT`. `nb` finds it in any case.

## Azure Monitor

Every deployment path sends platform logs and metrics to Log Analytics and runs Application
Insights on that workspace.

- **Workspace.** NimBus creates `log-{solutionId}-{environment}` (`PerGB2018`, 30 days, set
  with `--monitor-retention-days`), or uses the workspace you name with
  `--monitor-workspace-id`. An existing NimBus workspace keeps its retention and pricing tier.
- **Diagnostic settings.** Each resource gets a `nimbus-diagnostics` setting.
  `--monitor-diagnostics` chooses how much it sends:

  | Resource | `audit` (default) | `all` |
  |---|---|---|
  | Service Bus namespace | `OperationalLogs`; on Premium also `RuntimeAuditLogs` and `VNetAndIPFilteringLogs`; all metrics | every category |
  | Cosmos DB account | `ControlPlaneRequests`, `PartitionKeyRUConsumption`; request metrics | every category, including `DataPlaneRequests` |
  | SQL database (provisioned) | `Errors`, `Timeouts`, `Deadlocks`, `SQLInsights`; basic metrics | every category |
  | Resolver storage, blob service | `StorageWrite`, `StorageDelete`; transaction metrics | adds `StorageRead` |
  | Resolver | `FunctionAppLogs` | the same |
  | WebApp | `AppServiceHTTPLogs`, `AppServiceAppLogs`, `AppServiceAuditLogs`; all metrics | adds `AppServiceIPSecAuditLogs` |
  | Key Vault (only the vault NimBus creates) | the `audit` category group; all metrics | the `allLogs` category group |

  Service Bus, Cosmos DB and the apps write resource-specific tables (`AZMS*`, `CDB*`,
  `AppService*`, `FunctionAppLogs`); Azure SQL writes `AzureDiagnostics`. **`all` can cost
  more than the resources it watches**: Cosmos DB data-plane logs write a row per request, and
  on a busy account their ingestion can exceed the account's own bill. `off` stops creating
  settings but leaves existing ones in place; delete them with
  `az monitor diagnostic-settings delete --name nimbus-diagnostics --resource <id>`.

- **Platform alerts and workbook.** Unless the [environment setting](#environment-setting) is
  `dev` or `development`, Azure Monitor alert rules
  watch Service Bus, the store, the Resolver storage account, the WebApp and the NimBus
  metrics, and a shared workbook shows the same signals. The rules, their thresholds and the
  objectives they guard are on [Service level objectives](slos.md). Pass
  `--monitor-action-group` or `--monitor-alert-email` so they notify someone.

### Workspace-based Application Insights

A new component is workspace-based on the NimBus workspace. **An existing component keeps the
workspace it has**: `nb` reads it and passes it back, so telemetry never moves between
workspaces. Since Microsoft retired classic Application Insights, most existing components
already sit on a workspace Microsoft created for them (`managed-<name>-ws` in a resource group
`ai_<name>_<id>_managed`, see [managed workspaces](https://learn.microsoft.com/azure/azure-monitor/app/managed-workspaces));
they stay there. Microsoft documents attaching a workspace to a classic component as
permanent, so `nb` leaves a component that still has none as it is and warns: classic
components no longer ingest telemetry. To move one, attach it yourself once you have decided
on the workspace:

```bash
az monitor app-insights component update --app ai-nimbus-dev-global-tracelog \
  --resource-group rg-nimbus-dev --workspace <workspace-resource-id>
```

The WebApp's managed identity queries telemetry through the component, with Reader on it.
When the component's workspace is in the deployment's resource group, it also gets Log
Analytics Reader on the workspace ([details](authentication.md#application-insights-log-queries)).

### Resolver OpenTelemetry filtering

In the Azure Functions isolated worker, the Resolver settles every message through the local
Functions host over gRPC (`POST /Settlement/*`). By default, the Functions-hosted Resolver
drops OpenTelemetry `HttpClient` dependency spans for gRPC calls to the Functions host so
those local IPC hops do not inflate Application Insights `AppDependencies` ingestion; Service
Bus, database, and other outbound HTTP dependencies stay traced as usual.

To re-enable tracing of Functions host gRPC calls while troubleshooting host-worker
communication, set the `NimBus__Telemetry__TraceFunctionsHostCalls=true` app setting on the
Resolver Function App (defaults to `false`).

### WebApp background job tracing

The WebApp suppresses OpenTelemetry spans from its timer-driven background jobs by default so
periodic SQL, Cosmos DB, Service Bus and webhook dependency calls do not dominate Application
Insights on low-traffic deployments. Logs (including failed ticks) and metrics from those jobs
continue to be exported, and traces from HTTP requests, operator actions and message handling
are unaffected.

Set `NimBus:Telemetry:TraceBackgroundJobs` (environment variable
`NimBus__Telemetry__TraceBackgroundJobs`, default `false`) to turn spans back on for
troubleshooting — either globally or per job:

| Key | Background job | Cadence |
|---|---|---|
| `Heartbeat` | `HeartbeatBackgroundService` | 30 s |
| `Approvals` | `ApprovalRequestWorker` | 30 s |
| `AlertRules` | `AlertRuleEvaluatorService` | 1 min |
| `SqlServerRetention` | `SqlServerRetentionService` | 1 h (`NimBus:SqlServer:RetentionInterval`) |
| `ClassificationRetention` | `ClassificationRetentionWorker` | 60 s (when Integration Intelligence is enabled) |
| `OperationReconciler` | `OperatorOperationReconciler` | 30 s (when operator MCP is enabled) |

Examples:

- Turn on tracing for a single job via App Service app settings / environment variables:
  `NimBus__Telemetry__TraceBackgroundJobs__Heartbeat=true`
- Turn on tracing for every background job:
  `NimBus__Telemetry__TraceBackgroundJobs=true`
- Turn on tracing for every background job except one in `appsettings.json` (use `Default`
  when combining a fallback with per-job overrides in JSON):

```json
{
  "NimBus": {
    "Telemetry": {
      "TraceBackgroundJobs": {
        "Default": true,
        "Heartbeat": false
      }
    }
  }
}
```

## Key Vault for deployment secrets

By default every deployment path keeps NimBus's deployment secrets in a Key Vault,
`kv-{solutionId}-{environment}` (`--key-vault create`), instead of in app settings:

| Secret | Vault secret | App settings that reference it |
|---|---|---|
| SQL connection string (provisioned or external) | `resolver-sql-connection`, `webapp-sql-connection` | `SqlConnection`, and `NimBusIdentity__ConnectionString` with username and password sign-in |
| Identity bootstrap password | `webapp-identity-admin-password` | `NimBusIdentity__Bootstrap__Password` |
| SMTP password | `resolver-alert-mail-smtp-password`, `webapp-alert-mail-smtp-password` | `NimBus__Alerts__Mail__Smtp__Password` |
| Webhook signing key | `resolver-alert-webhook-signing-key`, `webapp-alert-webhook-signing-key` | `NimBus__Alerts__Webhook__SigningKey` |

The setting then holds `@Microsoft.KeyVault(VaultName=…;SecretName=…)`, and App Service
resolves it with the app's managed identity, which gets **Key Vault Secrets User** on the
vault. The apps themselves are unchanged: they read the same setting names.

- **Moving an existing deployment.** `nb` reads every secret from its environment variable on
  each run, so the next `nb infra apply` or `nb setup` writes them into the vault and switches
  the settings over. `--key-vault none` switches back to plain settings; the vault stays.
- **Your own vault.** `--key-vault-id <resource id>` uses a vault you own instead, in any
  resource group. It must use RBAC authorization, and the deploying identity needs to write
  its secrets and role assignments. NimBus then creates no vault, private endpoint or
  diagnostic setting for it.
- **Not moved.** The Functions host's storage connection strings (`AzureWebJobsStorage`, and
  `WEBSITE_CONTENTAZUREFILECONNECTIONSTRING` on Elastic Premium) stay plain settings, as do
  the Application Insights connection string and settings you add by hand, such as
  `AzureAd__ClientSecret`. Microsoft documents extra steps for a Key Vault reference in
  `WEBSITE_CONTENTAZUREFILECONNECTIONSTRING`, such as skipping the content share validation
  ([Key Vault references](https://learn.microsoft.com/azure/app-service/app-service-key-vault-references)),
  that have not been verified for NimBus.
- **First start.** On a new deployment, or the run that moves secrets into the vault, the apps
  restart with their references while the new role assignment may still be propagating. An
  unresolved reference leaves the reference text in the setting, and App Service otherwise
  fetches it again only on the next configuration change or after 24 hours. After deploying,
  `nb` therefore reads each app's reference status and, while any reference is unresolved,
  asks App Service to fetch them again, for up to three minutes. If one is still unresolved
  it prints a warning with the command to retry; the deployment itself does not fail.
- **Rotation.** Run `nb infra apply` or `nb setup` with the new value in the environment
  variable. Each run stores the current value as the newest version; the apps follow it within
  24 hours, or at once after the restart the deployment causes.
- **Purge protection.** The vault has soft delete (90 days) and purge protection, and neither
  can be turned off. Deleting the resource group keeps the vault's name reserved for 90 days,
  so redeploying it under the same name fails until you recover the vault
  (`az keyvault recover --name kv-<solution>-<environment>`) or pass `--key-vault-id`.
- **Private mode.** The vault gets a private endpoint and the
  `privatelink.vaultcore.azure.net` zone like the other services, and its firewall denies all
  but trusted Azure services. ARM writes the secrets through the Key Vault control plane,
  which the vault firewall does not filter.
- **Name length.** A vault name is at most 24 characters. When
  `kv-{solutionId}-{environment}[-{postfix}]` is longer, `nb` keeps the secrets as plain
  settings and warns, unless `--key-vault create` was passed explicitly, which then fails.
  Raw Bicep fails at validation; pass `keyVault=none` or `keyVaultId`.

Raw Bicep: pass the same `keyVault` and `keyVaultId` to both templates; the core template
creates the vault that the WebApp template writes to.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `The existing core App Service Plan is X but --resolver-plan requested Y` | Azure cannot convert ElasticPremium ↔ FlexConsumption in place. Delete the resolver Function App **and** the core plan, then redeploy. |
| WebApp fails to start: `No sign-in method is configured for the NimBus WebApp` | No Entra or username/password sign-in is configured. See [Configure WebApp sign-in](#path-1-one-command). |
| `InvalidResourceLocation` / region errors | A same-named resource exists in another region. The CLI pins existing resources automatically; raw-Bicep users must pass the per-resource `*Location` override params. To actually move a resource, delete it first. |
| `Failed to register Azure provider` warning | The identity lacks subscription-level `/register` permission. Harmless unless you use Event Grid storage hooks — then pre-register once per subscription (see [Resource provider registrations](azure-requirements.md#resource-provider-registrations)). |
| SQL server name conflict after deleting an environment | Azure SQL server DNS names are held globally for 24–72 h after deletion. Use `--sql-server-name` (or the `sqlServerName` param) to pick a fresh name. |
| Flex Consumption zip deploy fails with `SSLEOFError` / "Certificate verification failed … behind a proxy" against `<app>.scm.azurewebsites.net` | The local Azure CLI is < 2.60.0 and pushed to the legacy Kudu zipdeploy endpoint — the proxy/certificate hint is a red herring. Run `az upgrade` (or `winget upgrade Microsoft.AzureCLI`) and retry. `nb` fails fast on this before publishing. |
| Resolver backlog alert fires during `nb deploy apps` on Elastic Premium | Expected: the Elastic Premium Resolver is stopped for its zip deploy (one to three minutes) to avoid file locks, because it does not run from a package. Messages wait in the subscription and are processed after the restart. |
| Resolver zip deploy reports failure on Flex Consumption | Update the Azure CLI (≥ 2.70 recommended). Do not stop the app before deploying — the CLI health-checks the running host after publishing. |
| Role assignment errors during Bicep deployment | The deploying identity lacks `Microsoft.Authorization/roleAssignments/write`, or an ABAC condition on its grant doesn't list the role being assigned (see the role list in [RBAC for the deploying identity](azure-requirements.md#rbac-for-the-deploying-identity-pipeline-or-user)). |
| `RoleAssignmentExists` from the WebApp role assignments | The identity already holds that role from a grant made outside the template, for example a manual Reader grant on Application Insights. Delete the manual assignment and re-run; the template then owns it. |
| `VaultAlreadyExists` or a soft-deleted vault name when creating `kv-…` | A deleted vault keeps its name for 90 days (purge protection). Recover it with `az keyvault recover --name <vault>`, or pass `--key-vault-id`. See [Key Vault for deployment secrets](#key-vault-for-deployment-secrets). |
| `Key Vault references … are still unresolved` after a deployment | The app identity's Key Vault Secrets User assignment had not propagated, or the app cannot reach the vault. Check the app's environment variables in the portal, then retry with the `az rest … refresh` command `nb` printed. |
| Private-mode errors: Standard namespace, subnet delegation, pre-flight DNS check, recorded network mode | See [Private networking › Troubleshooting](private-networking.md#troubleshooting). |
| The event logs endpoint returns no entries | The WebApp queries Application Insights with its managed identity. Check that `AppInsights:ApplicationId` is set and that the identity has Reader on the component. See [Authentication](authentication.md#application-insights-log-queries). |
