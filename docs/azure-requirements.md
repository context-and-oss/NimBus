# Azure Infrastructure Requirements

Everything an Azure platform/governance team needs to review and prepare **before** a NimBus deployment runs — what gets provisioned, which resource providers must be registered, and exactly which RBAC the deploying identity, the provisioned apps, and operators need. The how-to lives in the [Deployment Guide](deployment.md); this page is the reference.

## Resources provisioned

One resource group holds everything for a `{solutionId}` + `{environment}` pair. Bicep sources: [`deploy/bicep/deploy.core.bicep`](../deploy/bicep/deploy.core.bicep) and [`deploy/bicep/deploy.webapp.bicep`](../deploy/bicep/deploy.webapp.bicep).

| Resource | Name convention | Default SKU / configuration | Purpose |
|---|---|---|---|
| Service Bus namespace | `sb-{solutionId}-{environment}` (override: `--service-bus-namespace-name`) | **Standard** (topics are required; the Basic tier has no topics), minimum TLS 1.2. **Premium** (1 messaging unit by default) with `--network-mode private` | Messaging backbone — one topic per endpoint plus the Resolver topic |
| Application Insights | `ai-{solutionId}-{environment}-global-tracelog` | `kind: web`, workspace-based (ingestion into the Log Analytics workspace). An existing component keeps the workspace it already has, or stays classic | Telemetry; the WebApp queries traces with its managed identity (Reader on the component) |
| Log Analytics workspace | `log-{solutionId}-{environment}` (not created with `--monitor-workspace-id`) | `PerGB2018`, 30 days retention (`--monitor-retention-days`), resource-context access. An existing workspace keeps its retention and pricing tier | Diagnostic settings and new Application Insights telemetry |
| Platform alert rules *(`--monitor-alerts on`, the default unless the [environment setting](deployment.md#environment-setting) is `dev`/`development`)* | `nimbus-{solutionId}-{environment}-<rule>` | Metric alerts on Service Bus, Cosmos DB or SQL, the Resolver storage account and the WebApp; log alerts on NimBus metrics in Application Insights ([list](slos.md#platform-alert-rules)) | Platform health alerts for operators |
| Action group *(only `--monitor-alert-email`)* | `ag-{solutionId}-{environment}` | One email receiver | Notifies the platform alert rules |
| Workbook | NimBus overview ({solutionId}-{environment}) | Shared workbook on the Application Insights component | Throughput, latency, backlog, store load |
| Diagnostic settings | `nimbus-diagnostics` on each resource | `--monitor-diagnostics audit` (default) on Service Bus, Cosmos DB or the SQL database, the Resolver's blob service, the Resolver, the WebApp and the Key Vault NimBus creates. See [Azure Monitor](deployment.md#azure-monitor) for the categories | Resource logs and metrics in Log Analytics |
| Cosmos DB account *(default storage provider)* | `cosmos-{solutionId}-{environment}` | Standard offer (provisioned throughput), Session consistency, single region; database `MessageDatabase` with containers `messages` (partition `/eventId`, TTL 90 days) and `audits` (TTL 1 year). The shared platform containers are declared in [`cosmosDB.bicep`](../deploy/bicep/templates/cosmosDB.bicep). The per-endpoint containers ([ADR-008](adr/008-per-endpoint-cosmos-containers.md)) are created by `nb topology apply` and `nb setup` through the control plane, one per catalog endpoint that does not have one yet; the apps cannot create them, because Entra data-plane RBAC does not allow container management | Message store + audit trail |
| Azure SQL server + database *(only `--storage-provider sqlserver --sql-mode provision`)* | `sql-{solutionId}-{environment}` / `MessageDatabase` | **S0** for new databases (`--sql-sku`: `Basic`, `S0`–`S4`; an existing database keeps its current size unless `--sql-sku` requests a different tier), TLS ≥ 1.2, Entra administrator, SQL authentication off on new servers. Public mode: public network access **enabled**, admitting only the Resolver's and the WebApp's subnets through virtual network rules (no `AllowAllWindowsAzureIps` rule) | Message store alternative. The apps sign in as contained users for their managed identities, created by `nb` ([details](deployment.md#provisioned-azure-sql-identity-and-network)); `--network-mode private` uses a private endpoint instead ([Private networking](private-networking.md)) |
| Storage account | `st{solutionId}{environment}func` | StorageV2, `Standard_LRS`, HTTPS-only; blob container `app-package-resolver` added on Flex Consumption | Functions host storage + Flex deployment package |
| App Service Plan (core) | `asp-{solutionId}-{environment}-core` | **FC1 Flex Consumption (Linux)** by default, or EP1 Elastic Premium (Windows) via `--resolver-plan` | Hosts the resolver Function App |
| App Service Plan (management) | `asp-{solutionId}-{environment}-management` | **B1** for `dev`/`development`, **S1** otherwise (override via `--management-plan-sku`) | Hosts the management WebApp |
| Function App | `func-{solutionId}-{environment}-resolver` | .NET 10 isolated worker, FTPS-only, system-assigned managed identity | The NimBus Resolver |
| Web App | `webapp-{solutionId}-{environment}-management` | HTTPS-only, TLS ≥ 1.2, HTTP/2, FTPS-only, run-from-package, Always On (Basic+), App Service health check on `/alive`, system-assigned managed identity | Management UI |
| Role assignments | (deterministic GUIDs) | See [Role assignments created by the deployment](#role-assignments-created-by-the-deployment) | Managed-identity data-plane access |
| Key Vault *(unless `--key-vault none` or `--key-vault-id`)* | `kv-{solutionId}-{environment}` (at most 24 characters) | Standard, RBAC authorization, soft delete (90 days) and purge protection, which cannot be turned off; public access off in private mode | Deployment secrets, read by the apps through Key Vault references |
| Private endpoints *(only `--network-mode private`)* | `pe-{resource}-{groupId}` | 6–9 endpoints in your subnet: Service Bus, store (none for an external SQL server), storage (blob, queue, table, plus file on Elastic Premium), the Key Vault NimBus creates, Resolver and WebApp sites. Tagged `nimbus-deployment={solutionId}-{environment}` | Private access to every NimBus endpoint |
| Private DNS zones *(only `--private-dns create`)* | `privatelink.*` | One per service type, linked to your VNet with fallback to internet | Resolve the private endpoints |

With `--network-mode private` the Cosmos DB account, SQL server, storage account, Service Bus
namespace and both apps are created with public network access disabled, and both apps are
VNet-integrated. Subnets, DNS, egress and runners: [Private networking](private-networking.md).

Legacy names: `--resource-name-postfix` appends `-{postfix}` to the Service Bus, Cosmos DB, SQL
server, Function App and Web App names only, and `--func-storage-account-name` points the
Resolver at an existing storage account ([details](cli.md#legacy-resource-names)).

Naming constraint: the storage account name `st{solutionId}{environment}func` must be ≤ 24 lowercase alphanumeric characters — keep `solutionId` + `environment` within 17 characters combined.

## Deployment parameters

Each parameter below is a `deploy.core.bicep` parameter with an `nb infra apply` / `nb setup`
option and an input in both shipped pipelines. All are optional; the defaults are what an
unmodified `nb setup` deploys.

| Bicep parameter | `nb` option | Pipeline input (GitHub / Azure DevOps) | Default | What it changes |
|---|---|---|---|---|
| `resolverAlwaysReady` | `--resolver-always-ready` | `resolver-always-ready` / `resolverAlwaysReady` | `0` | Flex Consumption only: Resolver instances kept warm. Billed while idle; counts against the regional core quota |
| `monitorDiagnostics` (also `deploy.webapp.bicep`) | `--monitor-diagnostics` | `monitor-diagnostics` / `monitorDiagnostics` | `audit` | Diagnostic settings on every NimBus resource; Log Analytics ingestion cost. `all` can cost more than the resources themselves |
| `monitorRetentionDays` | `--monitor-retention-days` | `monitor-retention-days` / `monitorRetentionDays` | existing, else `30` | Retention of the NimBus workspace; longer retention costs more |
| `monitorAlerts` (also `deploy.webapp.bicep`) | `--monitor-alerts` | `monitor-alerts` / `monitorAlerts` | empty: on unless the environment setting is `dev`/`development` | Creates the alert rules (metric alerts are billed per monitored time series, log alerts per rule) |
| `monitorActionGroupId` (also `deploy.webapp.bicep`) | `--monitor-action-group` | `monitor-action-group` / `monitorActionGroup` | empty | The rules notify your action group; the deploying identity needs read access to it |
| `monitorAlertEmail` (also `deploy.webapp.bicep`) | `--monitor-alert-email` | `monitor-alert-email` / `monitorAlertEmail` | empty | Creates the `ag-{solutionId}-{environment}` action group |
| `monitorAlertThresholds` (also `deploy.webapp.bicep`) | `--monitor-alert-threshold` (repeatable) | `monitor-alert-thresholds` / `monitorAlertThresholds` (space-separated `name=value`) | `{}`: the defaults in [SLOs](slos.md#platform-alert-rules) | Alert thresholds only |
| `keyVault` (also `deploy.webapp.bicep`) | `--key-vault` | `key-vault` / `keyVault` | `create` | Creates `kv-{solutionId}-{environment}`, writes the deployment secrets into it on every run, and grants both apps Key Vault Secrets User. Purge protection cannot be turned off |
| `keyVaultId` (also `deploy.webapp.bicep`) | `--key-vault-id` | `key-vault-id` / `keyVaultId` | empty | Uses your vault instead; the deploying identity needs secret write and role assignment rights on it |
| `monitorWorkspaceId` (also `deploy.webapp.bicep`) | `--monitor-workspace-id` | `monitor-workspace-id` / `monitorWorkspaceId` | empty (create `log-{solutionId}-{environment}`) | Sends to your workspace instead. The deploying identity needs write access to it, for example Log Analytics Contributor, to point diagnostic settings and a new component at it |

## Resource provider registrations

The deployment uses these resource providers:

| Provider | Used for | When |
|---|---|---|
| `Microsoft.ServiceBus` | Namespace | Always |
| `Microsoft.Web` | Plans, Function App, Web App | Always |
| `Microsoft.Storage` | Functions storage | Always |
| `Microsoft.Insights` | Application Insights, diagnostic settings | Always |
| `Microsoft.KeyVault` | Key Vault | Unless `--key-vault none` |
| `Microsoft.OperationalInsights` | Log Analytics workspace | Always (unless `--monitor-workspace-id` names a workspace elsewhere) |
| `Microsoft.DocumentDB` | Cosmos DB | `--storage-provider cosmos` (default) |
| `Microsoft.Sql` | Azure SQL | `--storage-provider sqlserver --sql-mode provision` |
| `Microsoft.EventGrid` | Optional storage-hook webhooks | Only if you use Event Grid storage hooks — nothing in the Bicep deploys Event Grid resources |
| `Microsoft.Network` | Private endpoints, private DNS zones, the app subnets of a provisioned SQL server | `--network-mode private`, or `--storage-provider sqlserver` |
| `Microsoft.App` | Flex Consumption subnet delegation | A subnet for the Flex Consumption Resolver: `--network-mode private`, or `--storage-provider sqlserver` |

ARM registers a provider automatically on first use **only when the deploying identity holds the subscription-scoped `.../register/action` permission** (included in Contributor/Owner *at subscription scope*). A resource-group-scoped pipeline identity cannot register providers, so on a fresh subscription have an administrator pre-register once:

```bash
for ns in Microsoft.ServiceBus Microsoft.Web Microsoft.Storage Microsoft.Insights Microsoft.OperationalInsights Microsoft.KeyVault Microsoft.DocumentDB Microsoft.EventGrid; do
  az provider register --namespace $ns
done
```

Add `Microsoft.Sql`, `Microsoft.Network` and `Microsoft.App` for `--storage-provider sqlserver` or private networking (see the When column above). `nb doctor --azure` checks the providers the chosen storage provider needs, and `nb setup` registers them when the signed-in identity may.

`nb infra apply` attempts to register `Microsoft.EventGrid` itself; when the identity lacks permission it prints a warning and continues (it never blocks the deployment).

## Role assignments created by the deployment

For governance review — the Bicep grants the two system-assigned managed identities these roles:

| Role | Role ID | Scope | Granted to | When |
|---|---|---|---|---|
| Azure Service Bus Data Owner | `090c5cfd-751d-490a-894a-3ce6f1109419` | Service Bus namespace | Resolver + WebApp identities | Always |
| Cosmos DB Built-in Data Contributor *(Cosmos data-plane `sqlRoleAssignments`)* | `00000000-0000-0000-0000-000000000002` | Cosmos account | Resolver + WebApp identities | Cosmos provider |
| Cosmos DB Operator *(Azure control plane; account keys remain inaccessible)* | `230815da-be43-4aae-9cb4-875f7bd000aa` | `MessageDatabase` | WebApp identity | Cosmos provider; required by Topology → Storage container cleanup |
| Storage Blob Data Owner | `b7e6dc6d-f1e8-4753-8033-0f276bb0955b` | Functions storage account | Resolver identity | Flex Consumption plan (identity-based host storage + deployment package) |
| Reader | `acdd72a7-3385-48ef-bd42-f606fba81ae7` | Application Insights component | WebApp identity | When `appInsightsAppId` is set (always through `nb`); the event logs endpoint queries Application Insights with Microsoft Entra ([details](authentication.md#application-insights-log-queries)) |
| Key Vault Secrets User | `4633458b-17de-408a-b874-0445c86b69e6` | The Key Vault (NimBus's or `--key-vault-id`) | Resolver + WebApp identities | Unless `--key-vault none`; App Service resolves the apps' Key Vault references with it |
| Log Analytics Reader | `73c42c96-874c-492b-b04d-ab87d138a893` | The component's Log Analytics workspace | WebApp identity | When the component is workspace-based and its workspace is in the deployment's resource group (a new deployment's `log-{solutionId}-{environment}`). A safeguard for the query path above |
| Cost Management Reader *(also includes `Microsoft.Support/*`)* | `72fafb9e-0641-4937-9268-a91bfd8191a3` | Deployment resource group | WebApp identity | Opt-in only (`--cost-visibility on` / `costVisibility='on'`); lets Site Owners view pre-tax resource-group spend in the WebApp (6h cache). Removed by `nb` when `--cost-visibility off` is passed |

No store secrets are distributed to the apps on the Cosmos path — everything is managed identity. The SQL path, the SMTP password, the identity bootstrap password and the webhook signing key are secrets: with the default Key Vault they live in the vault and the app settings hold Key Vault references; with `--key-vault none` they are plain app settings. The Functions host's storage connection strings (`AzureWebJobsStorage` and, on Elastic Premium, `WEBSITE_CONTENTAZUREFILECONNECTIONSTRING`) stay plain app settings in both cases.

## RBAC for the deploying identity (pipeline or user)

The identity running `nb infra apply` / the pipelines needs, **on the target resource group**:

- **Owner** — simplest, or
- **least privilege: Contributor + Role Based Access Control Administrator** (`f58310d9-a9f6-439a-9e8d-f62e7b41a168`).

Why Contributor alone is not enough: the table above is written as `Microsoft.Authorization/roleAssignments`, and Contributor's `NotActions` explicitly exclude `Microsoft.Authorization/*/Write`. The Cosmos entries are the exception — they are `Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments` resources and **are** covered by Contributor.

Hardening the RBAC Administrator grant with an [ABAC condition](https://learn.microsoft.com/azure/role-based-access-control/delegate-role-assignments-overview) restricting assignable roles to the IDs the deployment needs. A condition written before a grant was added lacks that role; add it, or the deployment fails when it assigns the role. Reader, Log Analytics Reader and Key Vault Secrets User are the most recent additions. The condition below lists every role the default deployment assigns; with `--cost-visibility on`, also add Cost Management Reader (`72fafb9e-0641-4937-9268-a91bfd8191a3`):

```bash
az role assignment create \
  --role "Role Based Access Control Administrator" \
  --assignee-object-id <SP_OBJECT_ID> --assignee-principal-type ServicePrincipal \
  --scope /subscriptions/<SUB_ID>/resourceGroups/<RG> \
  --condition-version 2.0 \
  --condition "((!(ActionMatches{'Microsoft.Authorization/roleAssignments/write'})) OR (@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {090c5cfd-751d-490a-894a-3ce6f1109419, b7e6dc6d-f1e8-4753-8033-0f276bb0955b, 230815da-be43-4aae-9cb4-875f7bd000aa, acdd72a7-3385-48ef-bd42-f606fba81ae7, 73c42c96-874c-492b-b04d-ab87d138a893, 4633458b-17de-408a-b874-0445c86b69e6}))"
```

Everything else the CLI does is covered by resource-group Contributor:

- `az deployment group create` for both Bicep templates
- `nb topology apply` reads the Service Bus root connection string (`listKeys`) to create topics/subscriptions/rules
- `nb deploy apps` zip-deploys the Function App and Web App

Subscription-scope permissions are **not** required, provided the resource providers are pre-registered (previous section).

Private mode additionally needs rights outside the resource group: joining your subnets
(`Microsoft.Network/virtualNetworks/subnets/join/action`, for example Network Contributor on
the VNet) and, with `--private-dns existing`, Private DNS Zone Contributor on the hub DNS
resource group. See [Private networking › Permissions](private-networking.md#permissions-for-the-deploying-identity).

## Operator and developer access (after deployment)

| Who | Needs | Why |
|---|---|---|
| Operators using `nb` ops commands (`endpoint`, `container`) or local WebApp with Entra auth | **Azure Service Bus Data Owner** on the namespace + **Cosmos DB Built-in Data Contributor** on the account | Data-plane access via `DefaultAzureCredential` — same heuristic the apps use (see [docs/cli.md](cli.md)) |
| CI identity re-running deployments | Same as [deploying identity](#rbac-for-the-deploying-identity-pipeline-or-user) | Re-runs are idempotent; existing plans/regions are pinned |

## Tooling and platform constraints

| Requirement | Detail |
|---|---|
| Azure CLI ≥ **2.60.0** | Hard minimum for Flex Consumption zip deploys ([Microsoft-documented](https://learn.microsoft.com/azure/azure-functions/flex-consumption-how-to)); `nb deploy apps` refuses to deploy to a Flex plan with an older CLI. ≥ 2.70 recommended; `.bicepparam` files need ≥ 2.53 |
| Bicep CLI ≥ **0.35.1** | Required on every deployment path because the templates use `@secure()` outputs. Check with `az bicep version` and update with `az bicep upgrade` ([Microsoft documentation](https://learn.microsoft.com/azure/azure-resource-manager/bicep/outputs#secure-outputs)) |
| .NET 10 SDK | Wherever `nb` runs. `nb deploy apps` downloads the released, prebuilt artifacts by default. Node.js 22 and npm registry access are needed only for source builds (`nb deploy apps --from-source`), where the WebApp SPA builds during `dotnet publish` |
| Flex Consumption region availability | Not available in every region — check with `az functionapp list-flexconsumption-locations` |
| Region consistency | Apps must live in the same region as their plans; the CLI pins existing resources to their current region automatically |
| Plan-type immutability | ElasticPremium (Windows) ↔ FlexConsumption (Linux) cannot be converted in place — delete the resolver Function App *and* the core plan to switch |
| Azure SQL DNS cooldown | A deleted SQL server's name is held globally for 24–72 h; use `--sql-server-name` to redeploy sooner |
| Service Bus tier | Standard minimum (topics). Premium for private networking (private endpoints are Premium-only) or predictable throughput — the topology is tier-agnostic. Azure cannot convert Standard to Premium in place; `nb` keeps an existing Premium namespace Premium |
