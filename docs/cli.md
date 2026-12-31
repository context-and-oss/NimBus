# NimBus CLI (`nb`)

Command-line tool for provisioning Azure infrastructure, managing Service Bus topology, deploying applications, and performing operational tasks on the NimBus platform.

## Installation

The CLI is distributed as a .NET tool (package `Akaule.NimBus.CommandLine` — the bare
`NimBus.*` prefix is reserved on nuget.org, assemblies and namespaces stay `NimBus.*`):

```bash
dotnet tool install --global Akaule.NimBus.CommandLine
```

Or run it npx-style without installing, via `dnx` (ships with the .NET 10 SDK). The `--`
separator is required so tool options aren't picked up by `dnx` itself:

```bash
dnx Akaule.NimBus.CommandLine -- <command> [options]
```

Or run directly from source:

```bash
dotnet run --project src/NimBus.CommandLine -- <command>
```

### One-command cloud install

Run preflight checks, then launch the guided setup (or pass explicit flags for CI/CD). No repository clone: the CLI carries the bicep templates and downloads the applications built for its own version.

```bash
dnx Akaule.NimBus.CommandLine -- doctor --azure
dnx Akaule.NimBus.CommandLine -- setup
```

Or run non-interactively with auto-created resource group, starter VNet for Azure SQL, and secretless Entra ID sign-in:

```bash
dnx Akaule.NimBus.CommandLine -- setup \
  --solution-id nimbus --environment dev --resource-group rg-nimbus-dev \
  --create-resource-group --location westeurope \
  --storage-provider sqlserver --create-network --auth entra-auto
```

Prerequisites (.NET 10 SDK, which provides `dnx`, Azure CLI ≥ 2.60.0 and Bicep CLI ≥ 0.35.1) and the
full walkthrough are in [Deploying NimBus › Path 1: One command](deployment.md#path-1-one-command).

## Global Options

| Option | Description |
|---|---|
| `-sbc`, `--sb-connection-string` | Azure Service Bus connection string, or a fully qualified namespace for Entra ID auth (overrides `AzureServiceBus_ConnectionString` env var) |
| `-dbc`, `--db-connection-string` | Cosmos DB connection string, or an account endpoint URI for Entra ID auth (overrides `CosmosDb_ConnectionString` env var) |
| `--unresolved-retention-days` | Retention in days stamped on unresolved rows this command rewrites: `-1` for unlimited (default) or `1`–`365` (overrides `NimBus__Cosmos__UnresolvedRetentionDays` env var). Registered on `nb container resubmit` |
| `-h`, `--help` | Show help for any command |

Connection strings can be set via environment variables instead of passing them on every call:

```bash
export AzureServiceBus_ConnectionString="Endpoint=sb://..."
export CosmosDb_ConnectionString="AccountEndpoint=https://..."
export NimBus__Cosmos__UnresolvedRetentionDays="365"
```

`NimBus__Cosmos__UnresolvedRetentionDays` is the environment form of the host
configuration key `NimBus:Cosmos:UnresolvedRetentionDays`, so one exported value
configures the NimBus hosts and the CLI alike. See
[Retention of unresolved rows](storage-providers.md#retention-of-unresolved-rows).

### Entra ID / managed identity

Instead of a connection string, pass a fully qualified Service Bus namespace or a Cosmos DB
account endpoint. The CLI then authenticates with `DefaultAzureCredential` (`az login`,
managed identity, environment credentials, etc.) — the same heuristic the WebApp and
Resolver use, so no keys need to be distributed:

```bash
export AzureServiceBus_ConnectionString="mybus.servicebus.windows.net"
export CosmosDb_ConnectionString="https://myaccount.documents.azure.com/"
```

The signed-in identity needs `Azure Service Bus Data Owner` on the namespace and a Cosmos
DB data-plane role (e.g. `Cosmos DB Built-in Data Contributor`) on the account.

---

## Exit codes

| Code | Meaning |
|---|---|
| `0` | The command did what it was asked, found nothing to do, or the operator answered "no" at a confirmation prompt. |
| `1` | The command did not run: invalid arguments, a missing connection string, a confirmation that can't be asked (see below), or an error before or outside the per-item work. |
| `2` | A bulk command ran to the end, but one or more items failed. |

The bulk commands (`nb container skip`, `resubmit`, `delete`, `event delete`, `message delete`
and `copy`; `nb endpoint session delete`, `purge` and `topics removeDeprecated`) carry on past an
item that fails, print why it failed, and end with a summary such as `2 of 40 skips failed.`
A store that reports it changed nothing (for example, the event was already gone) counts as a
failed item. Items a command leaves on purpose, such as an event that blocks its session in
`nb container delete`, are listed as left unchanged and don't count as failures.

### Confirmation prompts

`nb endpoint purge` and `nb endpoint topics removeDeprecated` ask before they delete anything.
Pass `-y` or `--yes` to answer yes without a prompt, for scripts and pipelines. Without it, when
input is redirected or there is no terminal, the command stops with exit code `1` before it
connects, and asks you to pass `--yes`.

## Commands

### `nb doctor`

Validate local developer tooling and/or Azure deployment prerequisites before starting Aspire or deploying to Azure.

```bash
nb doctor
nb doctor --local
nb doctor --azure --resource-group rg-nimbus-dev --solution-id nimbus --environment dev --storage-provider sqlserver
```

| Option | Required | Description |
|---|---|---|
| `--local` | No | Run only local checks (.NET 10 SDK, Docker/Podman, Aspire CLI, HTTPS dev cert, Node.js ≥ 22, Azure Functions Core Tools v4). Node.js and `func` only warn: an `nb init` starter needs neither, while the CRM/ERP sample and other Functions-hosted or JavaScript resources need both. |
| `--azure` | No | Run only Azure checks (`az` ≥ 2.60.0, Bicep ≥ 0.35.1, login, resource providers, RBAC, naming, soft-deleted Key Vault collisions). |
| `--resource-group` | No | Optional target resource group to check existence and RBAC (`Owner`, or `Contributor` + `Role Based Access Control Administrator`). |
| `--solution-id` | No | Optional solution id to validate derived Azure resource name lengths (e.g. storage account ≤ 24 chars). |
| `--environment` | No | Optional environment name paired with `--solution-id`. |
| `--storage-provider` | No | Filter Azure provider checks for `cosmos` or `sqlserver`. |
| `--json` | No | Emit machine-readable JSON output. |

Exits `0` when no check fails (warnings do not fail the exit code) and `1` when any check fails.

---

### `nb init`

Scaffold a new NimBus solution built on `Akaule.NimBus.AspireHosting` (`AddNimBus<T>()`) and optional packaged CI/CD deployment workflows (ADR-015).

```bash
nb init Acme.Orders --ci github
nb init Acme.Platform --mode platform --ci azdo
```

| Argument / Option | Required | Description |
|---|---|---|
| `<name>` | Interactive if omitted | Solution and root namespace name (e.g. `Acme.Orders`). |
| `-o`, `--output` | No | Target directory (defaults to `./<name>`). |
| `--mode` | No | `starter` (Contracts + Publisher + Subscriber + Aspire AppHost, default) \| `platform` (Contracts + pipeline only). |
| `--ci` | No | Generate an Azure deployment pipeline: `none` (default) \| `github` \| `azdo`. |
| `--nimbus-version` | No | Pin a specific NimBus NuGet package version (defaults to the CLI's own version). |
| `--force` | No | Overwrite existing files in the target directory. |

---

### `nb auth entra`

Create a single-tenant Microsoft Entra ID app registration, bind a secretless Managed Identity Federated Identity Credential (`SignedAssertionFromManagedIdentity`) to the deployed WebApp's System-Assigned Managed Identity, configure `AzureAd__*`, and assign initial Site Owner access via `Authorization__AdminUserObjectIds` / `Authorization__AdminGroupObjectIds`.

```bash
nb auth entra --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
```

| Option | Required | Description |
|---|---|---|
| `--solution-id` | Yes | Solution identifier |
| `--environment` | Yes | Environment name |
| `--resource-group` | Yes | Target Azure resource group |
| `--resource-name-postfix` | No | Optional deployment postfix |
| `--display-name` | No | Entra app registration display name (default: `NimBus (<solution-id>-<env>)`) |
| `--admin-user-oid` | No | Entra user object ID to grant initial Site Owner access (repeatable; defaults to the signed-in user) |
| `--admin-group-oid` | No | Entra group object ID whose members become initial Site Owners (repeatable) |
| `--force` | No | Create a new registration and overwrite existing `AzureAd__*` settings even when Entra ID is already configured |

No client secret is created or stored. Because `deploy.webapp.bicep` preserves `AzureAd__*` and `Authorization__*` settings, subsequent `nb setup` / `nb infra apply` runs keep this configuration intact.

---

### `nb infra apply`

Deploy Azure infrastructure using bicep templates.

```bash
nb infra apply --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
```

The bicep templates ship inside the CLI package, so this command needs no repository
clone. `--repo-root` remains as the developer override for testing template changes
before they are released.

| Option | Required | Description |
|---|---|---|
| `--solution-id` | Yes | Solution identifier used in resource names |
| `--environment` | Yes | Environment name (dev, staging, prod). Part of every resource name, so it cannot change on an existing deployment |
| `--environment-setting` | No | Value of the WebApp's `Environment` app setting when it differs from `--environment`, e.g. `prod`. The defaults for the platform alerts and the development diagnostics follow it; resource names and the plan size do not. 1–64 letters, digits, spaces, `-`, `_` or `.`. Default: an existing WebApp keeps its value unless that is `dev` or `development`, otherwise the `--environment` value. See [Environment setting](deployment.md#environment-setting) |
| `--resource-group` | Yes | Azure resource group name |
| `--repo-root` | No | Developer override: use the bicep templates in a repository clone instead of the ones shipped in the CLI |
| `--location` | No | Azure region for new resources. Default: the resource group's region |
| `--webapp-version` | No | Version string for web app settings |
| `--resource-name-postfix` | No | For compatibility with the legacy pipeline scripts. Appended as `-<value>` to the Service Bus namespace, Cosmos DB account, SQL server, Resolver function app and management WebApp names **only**. App Insights, the App Service plans and the function storage account are not postfixed. Letters and digits. Recorded on the resource group. See [Legacy resource names](#legacy-resource-names). |
| `--func-storage-account-name` | No | Use this storage account for the Resolver instead of `st{solution-id}{environment}func`, e.g. the legacy `st{solution-id}{environment}msgstore{postfix}` account. An existing account keeps its SKU and kind. Recorded on the resource group. |
| `--storage-provider` | No | Storage backend: `cosmos` (default) or `sqlserver` |
| `--sql-mode` | No | When `--storage-provider sqlserver`: `provision` (default, creates a new Azure SQL server + DB) or `external` (use an existing SQL Server) |
| `--sql-admin-login` | Conditional | With `--sql-mode provision`: required only while the server exists with SQL authentication on (an existing server deployed by an earlier `nb`), with `NIMBUS_SQL_ADMIN_PASSWORD`. A new server, or one with SQL authentication off, needs neither |
| `--sql-entra-admin` | No | With `--sql-mode provision`: object id of the SQL server's Entra administrator (a group is recommended). Default: the administrator already on the server, otherwise the identity running `nb` (the `oid` of its access token). The identity running `nb` must be the administrator or a member of the administrator group. See [Provisioned SQL: managed identity](#provisioned-sql-managed-identity) |
| `--sql-entra-only` | No | With `--sql-mode provision`: turn SQL authentication off on an existing server (`az sql server ad-only-auth enable`). Refused until a run without it has finished the move to managed identity (`nimbus-sql-auth` tag). A new server is created without SQL authentication anyway |
| `--sql-server-name` | No | Override the SQL server name (default: `sql-{solution-id}-{environment}`). Useful when the default DNS name is held in Azure's global namespace from a recent delete (24–72h cooldown). |
| `--sql-sku` | No | With `--storage-provider sqlserver --sql-mode provision`: Azure SQL database tier (`Basic`, `S0`, `S1`, `S2`, `S3` or `S4`, case-insensitive). New databases default to `S0`. An existing database keeps its current size (including tiers outside that list, such as Premium, vCore/serverless or elastic pool) unless `--sql-sku` asks for a different tier; `nb` then resizes it with `az sql db update --service-objective` after the deployment succeeds. Stops before deploying if the database cannot be read. Refused with Cosmos DB or `--sql-mode external`. |
| `--resolver-plan` | No | Resolver Function App hosting plan: `FlexConsumption` (default for new deployments; FC1, scale-to-zero Linux) or `ElasticPremium` (EP1 Windows). When `nb` can read an existing core plan, it keeps that plan type unless this flag is passed; when `nb` finds the plan in the resource group but cannot read its size, it stops before deploying unless `--resolver-plan` is given. Note: `deploy.core.bicep` always deploys `EP1` on Elastic Premium, so a plan scaled by hand to `EP2` or `EP3` goes back to `EP1`. |
| `--resolver-max-sessions` | No | Resolver Service Bus session concurrency per instance (1–200). Defaults to the template value (16). Applied as a template-owned host override (`AzureFunctionsJobHost__extensions__serviceBus__maxConcurrentSessions`), so it wins over the Resolver's `host.json`. |
| `--resolver-max-instances` | No | Resolver Function App instance ceiling. Elastic Premium: `0` (no cap, default) to `10`, applied as `functionAppScaleLimit`; passing `0` clears a cap set by an earlier deployment. Flex Consumption: `1`–`1000`, applied as `maximumInstanceCount` (default 100). |
| `--resolver-always-ready` | No | Flex Consumption only: Resolver instances kept warm for its Service Bus trigger (0–1000). Default 0: the Resolver scales to zero, and the first message after an idle period waits for a cold start (typically several seconds). Always-ready instances are billed while idle and count against the regional core quota; `--resolver-max-instances` caps on-demand instances only, so they come on top of it. Template-owned: a run without the option sets 0 again. Refused on Elastic Premium, which keeps at least one instance warm by plan. |
| `--management-plan-sku` | No | SKU for the management App Service Plan hosting the WebApp. Default for new deployments: `B1` when `--environment` is `dev`/`development`, `S1` otherwise; `--environment-setting` does not change it. When `nb` can read an existing management plan, it keeps that SKU unless this flag is passed; when `nb` finds the plan in the resource group but cannot read its size, it stops before deploying unless `--management-plan-sku` is given. |
| `--network-mode` | No | `public` or `private`. `private` puts every NimBus endpoint behind a private endpoint in your subnets and turns public network access off ([Private networking](private-networking.md)). Defaults to the mode recorded on the resource group, otherwise `public`. |
| `--allow-public-access` | No | With private mode: the transition pass for an existing deployment. Private endpoints, DNS and VNet integration are added while public access stays on. |
| `--skip-transition` | No | Switch an existing public deployment straight to private, accepting downtime while the apps join the VNet. |
| `--private-endpoint-subnet-id` | Private mode | Subnet the private endpoints take their addresses from. Must not be delegated. |
| `--resolver-subnet-id` | Private mode; public mode with a provisioned SQL server | Resolver VNet integration subnet (with a provisioned SQL server in public mode also the `Microsoft.Sql` service endpoint and the SQL server's region; recorded on the resource group): delegated to `Microsoft.App/environments` (Flex Consumption) or `Microsoft.Web/serverFarms` (Elastic Premium), in the Resolver's region. |
| `--webapp-subnet-id` | Private mode; public mode with a provisioned SQL server | WebApp VNet integration subnet (with a provisioned SQL server in public mode also the `Microsoft.Sql` service endpoint and the SQL server's region; recorded on the resource group), delegated to `Microsoft.Web/serverFarms`, in the WebApp's region. |
| `--private-dns` | Private mode | `create` (NimBus creates and links the privatelink zones; for VNets dedicated to NimBus), `existing` (zones in a hub resource group) or `external` (your policy or DNS servers write the records). |
| `--private-dns-zone-scope` | With `existing` | Resource group id holding the privatelink zones. |
| `--private-dns-link-vnet-id` | No | With `create`: VNet to link the zones to. Repeatable. Defaults to the private-endpoint subnet's VNet. |
| `--monitor-private-link` | Private mode | `none` in this release: telemetry leaves through your firewall to the public Azure Monitor endpoints. |
| `--service-bus-capacity` | No | Premium messaging units: `1`, `2`, `4`, `8` or `16`. Defaults to the existing namespace's capacity, otherwise 1. |
| `--service-bus-namespace-name` | No | Override the namespace name (default `sb-{solution-id}-{environment}`), e.g. a new Premium namespace next to the Standard one it replaces. Recorded, so `nb topology apply` follows it. |
| `--dns-wait` | No | Minutes to wait for this machine to resolve the private endpoints before locking at the end of a transition (default 10; `0` checks once). |
| `--monitor-diagnostics` | No | `off`, `audit` (default) or `all`. What each NimBus resource sends to Log Analytics through its diagnostic setting: Service Bus, Cosmos DB or the provisioned SQL database, the Resolver's storage blob service, the Resolver, the WebApp and, with a Key Vault, the vault. `audit` sends audit and operational logs plus metrics; `all` sends every log category, and **Cosmos DB data-plane logs can then cost more than the database itself**. `off` creates no settings and leaves existing ones in place; delete them with `az monitor diagnostic-settings delete`. See [Azure Monitor](deployment.md#azure-monitor). |
| `--monitor-retention-days` | No | Retention of the Log Analytics workspace NimBus creates, 30–730 days. Defaults to the existing workspace's retention, otherwise 30, so a redeployment never shortens it. |
| `--monitor-workspace-id` | No | An existing Log Analytics workspace (resource id) for the diagnostic settings and a new Application Insights component, instead of creating `log-{solution-id}-{environment}`. An existing component keeps the workspace it already has. |
| `--monitor-alerts` | No | `on` or `off`: the Azure Monitor platform alert rules listed in [Service level objectives](slos.md#platform-alert-rules). Default `on` unless the [environment setting](deployment.md#environment-setting) is `dev` or `development`. These are not the `--alert-*` options, which configure NimBus's own endpoint alerts. |
| `--monitor-action-group` | No | Resource id of an action group the platform alert rules notify. Without it or `--monitor-alert-email` the rules fire in the portal only. |
| `--monitor-alert-email` | No | Creates `ag-{solution-id}-{environment}`, an action group that mails this address, for the platform alert rules. Ignored with `--monitor-action-group`. |
| `--monitor-alert-threshold` | No | `<name>=<value>`: overrides one platform alert threshold, e.g. `resolverBacklog=5000`. Repeatable. Names and defaults: [Service level objectives](slos.md#platform-alert-rules). The rules are template-owned, so pass overrides on every run. |
| `--key-vault` | No | `create` (default) or `none`. With `create`, NimBus keeps the deployment secrets below in `kv-{solution-id}-{environment}` and both apps read them through Key Vault references; an existing deployment moves on its next run. `none` keeps them as plain app settings. See [Key Vault for deployment secrets](deployment.md#key-vault-for-deployment-secrets). |
| `--key-vault-id` | No | Resource id of an existing vault (RBAC authorization) to keep the secrets in instead. The deploying identity must be able to write secrets and role assignments there. Not together with `--key-vault`. |
| `--cost-visibility` | No | `on` or `off`: optional pre-tax Azure Cost Management visibility in the WebApp (`Manage → Cost`, Site Owner only, 6-hour per-instance cache). `on` enables `NimBus:AzureCost:*` and grants resource-group-scoped Cost Management Reader; `off` explicitly sets `Enabled=false` and deletes the role assignment. Note: in a shared resource group, Site Owners see every resource's ID and pre-tax cost even without Azure RBAC on that group. |
| `--alert-mail-smtp-host` | No | SMTP server the Resolver mails [endpoint alert](notifications.md#endpoint-alerts-alerts-tab) subscribers through, and the WebApp mails [alert rule](notifications.md#alert-rules-alerts-tab) targets through, e.g. `smtp.azurecomm.net`. Alert mail is on only with both this and `--alert-mail-from`. |
| `--alert-mail-from` | With `--alert-mail-smtp-host` | Sender address of endpoint alert mail. |
| `--alert-mail-smtp-port` | No | SMTP port (1–65535). Default 587. |
| `--alert-mail-smtp-use-ssl` | No | `true` (default) or `false`. |
| `--alert-mail-smtp-username` | No | SMTP user name; the password is read from `NIMBUS_ALERT_MAIL_SMTP_PASSWORD`. |
| `--alert-mail-webapp-url` | No | Public WebApp URL for the links in each mail. Default `https://webapp-{solution-id}-{environment}-management.azurewebsites.net` (with the resource-name postfix, if any). |
| `--alert-mail-include-error-text` | No | `true` or `false`: whether Resolver endpoint alert mails include the error text (cut to 500 characters). Error text is sent unmasked — sensitive values are not replaced. Omitting leaves the Resolver's default in place. |
| `--alert-webhook-token` | No | `<https-url-prefix>=<audience>`. [Alert webhooks](notifications.md#webhook-alerts) to a URL under the prefix also carry a bearer token of the sending app's identity (the Resolver for subscriptions, the WebApp for alert rules) for the audience, e.g. `https://my-agent.example.com/api/=https://azuresre.dev`. Repeatable. Needs `NIMBUS_ALERT_WEBHOOK_SIGNING_KEY`. |

#### Legacy resource names

`--resource-name-postfix` and `--func-storage-account-name` let
`nb` deploy onto resources the legacy pipeline scripts created. The postfix goes exactly where
those scripts put it, so with `--resource-name-postfix avk`:

| Resource | Name |
|---|---|
| Service Bus namespace | `sb-{solution-id}-{environment}-avk` |
| Cosmos DB account | `cosmos-{solution-id}-{environment}-avk` |
| SQL server | `sql-{solution-id}-{environment}-avk` |
| Resolver function app | `func-{solution-id}-{environment}-resolver-avk` |
| Management WebApp | `webapp-{solution-id}-{environment}-management-avk` |
| App Insights | `ai-{solution-id}-{environment}-global-tracelog` (not postfixed) |
| App Service plans | `asp-{solution-id}-{environment}-management` / `-core` (not postfixed) |
| Function storage account | `st{solution-id}{environment}func`, or `--func-storage-account-name` (not postfixed) |

`--service-bus-namespace-name` and `--sql-server-name` still win over the postfix. The run
prints which names carry the postfix. Both values are recorded as resource group tags
(`nimbus-resource-name-postfix`, `nimbus-func-storage-account`), and `nb topology apply`,
`nb deploy apps` and later `nb infra apply` runs use them without the options. A value that
differs from the recorded one fails before anything deploys: Azure cannot rename resources, so
it would create a second set next to the first. To start a new set on purpose, remove the tag.
The first run on a resource group with no recorded postfix checks the same thing against the
resources already there: a postfix next to an un-postfixed deployment or one with a different
postfix, or no postfix next to a postfixed one, fails and names the postfix to pass. The other
commands stop when they cannot read the resource group's tags, rather than fall back to the
un-postfixed names. Names that the postfix makes too long fail before anything deploys; a new
Elastic Premium Resolver name is limited to 50 characters, because its content share adds 13.

A reused storage account keeps its SKU, kind and firewall rules (a `Storage` account is not
upgraded to `StorageV2`); `BlobStorage`, `FileStorage` and `BlockBlobStorage` accounts and
Premium SKUs cannot host a function app and are refused. The account must be in the deployment
resource group: when it cannot be read there, the run fails unless the name is still free, in
which case the account is created. The deployment otherwise manages the account like its own: it
sets HTTPS-only and the public-network-access setting of the network mode (private mode also sets
the firewall to deny, keeping the existing rules; leaving private mode sets it back to allow with
the Azure services bypass, still keeping the rules, so the Resolver can reach the account once
the private endpoints are gone), and
adds the `app-package-resolver` container (Flex Consumption) or the content share (private
Elastic Premium). Existing blobs, queues and tables are left alone.

**Endpoint alert mail.** The alert mail options are not recorded. They go to the Resolver and, for
alert rules, to the WebApp — except `--alert-mail-include-error-text`, which goes to the Resolver only (alert rule mails never carry error text). Both apps' settings are replaced on every run, so a run without `--alert-mail-smtp-host` and `--alert-mail-from` turns
alert mail off; pass the same options on every `nb infra apply` and `nb setup`.

**Endpoint alert webhooks.** Alert webhooks are on when `NIMBUS_ALERT_WEBHOOK_SIGNING_KEY` holds
a key of at least 32 characters. The key goes to the Resolver and to the WebApp and is not
recorded either. Pass the same key, and the same `--alert-webhook-token` options, on every
`nb infra apply` and `nb setup`: another key changes every webhook subscription's signing
secret, and a run without the key turns alert webhooks off.

**Private networking.** Private mode deploys Service Bus Premium and creates every data
service and both apps with public network access disabled. `nb` checks the subnets'
delegation and region before deploying, refuses private mode on an existing Standard
namespace, and refuses a direct public → private switch of an existing deployment
without `--skip-transition`. Before deploying, it records the full network setup as tags on
the resource group, so a rerun without network options reproduces it. `--network-mode public`
on a deployment with a record reopens public access, then removes the apps' VNet
integration (kept with a provisioned SQL server, which admits only the apps' subnets) and
deletes the private endpoints and DNS resources tagged
`nimbus-deployment={solution-id}-{environment}`. Details and the migration runbook:
[Private networking](private-networking.md).

Deployment secrets are intentionally not accepted as command-line options because process arguments can be inspected by other tools. Set the required environment variable before invoking `nb`. `nb` reads them on every run and, with a Key Vault (the default), writes them into the vault, so rotating one means running `nb infra apply` or `nb setup` with the new value:

| Environment variable | Required when |
|---|---|
| `NIMBUS_SQL_CONNECTION_STRING` | `--storage-provider sqlserver --sql-mode external` |
| `NIMBUS_SQL_ADMIN_PASSWORD` | `--storage-provider sqlserver --sql-mode provision` on a server that exists and still accepts SQL logins |
| `NIMBUS_IDENTITY_ADMIN_PASSWORD` | `nb setup` is given `--identity-admin-email` |
| `NIMBUS_ALERT_MAIL_SMTP_PASSWORD` | The SMTP server for `--alert-mail-smtp-host` needs a password |
| `NIMBUS_ALERT_WEBHOOK_SIGNING_KEY` | Endpoint alert webhooks should be on |

Canceling `nb` terminates its local Azure CLI process tree before removing the
ephemeral parameter file. An ARM deployment that Azure already accepted may
continue server-side, so check the resource group's deployment history after a
cancellation.

Deploys core infrastructure (Service Bus, App Insights, and either Cosmos DB or Azure SQL depending on `--storage-provider`) and the web app infrastructure via bicep. The provisioned SQL path authenticates the apps with their managed identities: the `SqlConnection` app setting carries no login or password ([Provisioned SQL: managed identity](#provisioned-sql-managed-identity)). The external path passes the supplied connection string verbatim to both the WebApp and the Resolver as their `SqlConnection` app setting, as a secure deployment parameter ([details](storage-providers.md#sql-only-deployment)). Resolves required resource endpoints/namespace settings. It creates no Application Insights API key: the WebApp queries Application Insights with its managed identity, which the web app template grants Reader on the component ([details](authentication.md#application-insights-log-queries)).

#### Provisioned SQL: managed identity

With `--storage-provider sqlserver --sql-mode provision`, `nb infra apply` (and `nb setup`) gives
the server an Entra administrator, creates contained users for the Resolver's and the WebApp's
managed identities, and sets both apps' connection strings to
`Authentication=Active Directory Managed Identity`, so the `SqlConnection` app setting carries no
login or password. In public mode a provisioned server also requires `--resolver-subnet-id` and
`--webapp-subnet-id` (or `--create-network`). The steps, the temporary firewall rule, the subnet
requirements and the migration of an existing deployment are described in
[Provisioned Azure SQL: identity and network](deployment.md#provisioned-azure-sql-identity-and-network).

**Existing-resource location pinning.** Before deploying, the CLI lists the resources already in the target resource group and pins each known NimBus resource (Service Bus, App Insights, Cosmos, SQL Server, function storage, app service plans, function app, web app) to its current location. This avoids the `InvalidResourceLocation` error Azure raises when a same-named resource already exists in another region. Net-new resources use `--location`, or the resource group's region if unset. To actually move a resource between regions, delete it first.

**Existing-plan pinning.** The same applies to hosting plans: when `nb` can read an existing core App Service Plan, it pins the resolver plan type (Azure cannot convert between Elastic Premium and Flex Consumption in place), and when it can read an existing management plan, it pins its SKU so re-runs do not silently rescale it. When `nb` finds a target plan in the resource group but cannot read its size, it stops before recording tags or deploying unless the option for that plan (`--resolver-plan` or `--management-plan-sku`) is passed. Explicit `--resolver-plan` / `--management-plan-sku` flags win; a `--resolver-plan` that conflicts with a readable existing plan type fails with guidance (delete both the resolver Function App and the core plan first). On Elastic Premium, `deploy.core.bicep` always deploys `EP1`, so a plan scaled by hand to `EP2` or `EP3` goes back to `EP1`.

**Existing SQL database size.** With `--storage-provider sqlserver --sql-mode provision`, `nb` reads the existing `MessageDatabase` before deploying (only when the SQL server already exists) and omits it from the incremental Bicep deployment so its current tier, maximum size, elastic pool, serverless pause, zone redundancy and licence stay untouched. A run without `--sql-sku` never resets an existing database back to `S0` (pass `--sql-sku S0` explicitly to resize it back). When `--sql-sku` requests a different tier, `nb` prints the size change and runs `az sql db update --service-objective` once after all deployment passes succeed. Passing `--sql-sku` for a database in an elastic pool moves it out of the pool onto that standalone tier, and Azure SQL does not allow converting a Hyperscale database directly to a DTU tier such as `S0`; if Azure refuses the resize, `nb` fails and shows Azure's own error. If the database cannot be read, or if its current size is missing when `--sql-sku` is given, `nb` stops before recording tags or deploying anything.

#### Rerunning with `--create-network`

The first run deploys the starter network and records its two subnets on the resource group
(`nimbus-network-resolver-subnet`, `nimbus-network-webapp-subnet`).
While both tags are there, later runs use those subnets and leave the network alone, so what you
added to it stays. Such a run therefore also does not:

- repair a starter network that was changed. A missing delegation or `Microsoft.Sql` service
  endpoint stops the run, naming the subnet; a removed NAT gateway is not noticed;
- recreate a deleted one: the run stops because it cannot read the subnet, or, with
  `--vnet-address-prefix`, the network;
- bring a later `nb` version's changes to `deploy.network.bicep` to an existing starter network.

Make such a change on the network yourself. Or remove both recorded tags from the resource group:
the next run with `--create-network` deploys the template again. The template declares the whole
network, so pass the same `--vnet-address-prefix` as on the first run, and expect that Azure may
drop what the template does not declare, such as other service endpoints or subnets.

With only one of the two tags the run is refused. If the Resolver uses the starter network's own
`snet-resolver` and the WebApp its `snet-webapp`, restore the missing tag with the id of that subnet,
and leave out a `--vnet-address-prefix` that the network does not have. Otherwise remove
`--create-network` and `--vnet-address-prefix`, and pass both `--resolver-subnet-id` and
`--webapp-subnet-id`.

---

### `nb topology export`

Export the platform configuration to JSON.

```bash
nb topology export -o platform-config.json
```

| Option | Required | Description |
|---|---|---|
| `-o`, `--output` | No | Output file path (default: `platform-config.json`) |

Outputs a JSON file with all endpoints, event types, and Service Bus identifiers for use by deployment scripts.

---

### `nb topology apply`

Provision the Service Bus topology for all endpoints.

```bash
nb topology apply --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
```

| Option | Required | Description |
|---|---|---|
| `--solution-id` | Conditional | Solution identifier (required without `--sb-connection-string` or `AzureServiceBus_ConnectionString`) |
| `--environment` | Conditional | Environment name (required without `--sb-connection-string` or `AzureServiceBus_ConnectionString`) |
| `--resource-group` | Conditional | Resource group with the Service Bus namespace (required without `--sb-connection-string` or `AzureServiceBus_ConnectionString`) |
| `--platform-package` | No | NuGet package containing **your** catalog, as `Id@Version`. Required to provision a catalog that is not compiled into this CLI. |
| `--platform-feed` | No | Feed serving that package |
| `-a`, `--assembly` | No | Local assembly exposing a public parameterless `IPlatform` — the same thing from a build output instead of a feed |
| `--platform` | No | `IPlatform` type name when the assembly or package exposes more than one |
| `--service-bus-namespace-name` | No | Namespace name override. Defaults to the name `nb infra apply` recorded on the resource group, otherwise `sb-{solution-id}-{environment}`. |
| `--resource-name-postfix` | No | The postfix passed to `nb infra apply`. Defaults to the one recorded on the resource group. |
| `--dns-wait` | No | Private deployments: minutes to wait for this machine to resolve the Service Bus private endpoint (default 10; `0` checks once). |
| `--recreate-subscription` | No | `<topic>/<subscription>`: authorises deleting and recreating that existing subscription when its session setting differs from the catalog. Repeatable; names match case-insensitively. See [Session setting changes](#session-setting-changes). |

**Target namespace.** Pass either the resource-group options (`--solution-id`, `--environment`,
`--resource-group`, optionally `--service-bus-namespace-name` and `--resource-name-postfix`) or a
Service Bus connection string with a shared access key (`-sbc` / `--sb-connection-string`,
or `AzureServiceBus_ConnectionString`; a bare Entra ID namespace is not supported on this command).
Combining a connection string (option or environment variable) with any of those five target options
stops with exit code `1` before touching Azure or Service Bus; `-sbc` overrides
`AzureServiceBus_ConnectionString` when no target options are passed. `--dns-wait` and
`--storage-provider` do not name a target and stay without effect when a connection string is used.
Before it changes the topology, `nb topology apply` (and the topology step of `nb setup`) prints the
target Service Bus host name and where it came from, never a key.

On a private deployment the command first checks that this machine resolves the Service Bus
private endpoint, and stops with the failing host names if it does not
([Pre-flight check](private-networking.md#pre-flight-check)).

The topology is generated from a compiled `PlatformConfiguration`. In a pipeline, resolve
it from the feed you already publish your contracts to — no clone and no build of your
solution:

```bash
nb topology apply --solution-id acme --environment dev --resource-group rg-acme-dev \
  --platform-package Acme.Contracts@1.4.0
```

The version is deliberately explicit: the catalog decides the Service Bus topology, so a
floating version would let a contracts release change routing without a reviewed change.

Locally, `--assembly ./src/Acme.Contracts/bin/Release/net10.0/Acme.Contracts.dll` does the
same from a build output. Use one or the other, not both.

| Environment variable | Purpose |
|---|---|
| `NIMBUS_PLATFORM_FEED` | Feed serving `--platform-package`. Falls back to `NIMBUS_ARTIFACT_FEED`, then nuget.org. |
| `NIMBUS_PLATFORM_FEED_TOKEN` | Token for a private feed (Azure Artifacts PAT), sent as Basic auth. Falls back to `NIMBUS_ARTIFACT_FEED_TOKEN`. |

Your contracts package must be built against a compatible NimBus version, since the CLI
loads it to resolve the `IPlatform` type.

Creates topics, subscriptions, and routing rules for each endpoint. Idempotent: an entity that
already matches is left alone, and a forward target, message expiry or rule that differs is
updated in place. Creates:
- Main subscription (session-enabled) per endpoint
- Resolver subscription (forwarding)
- Continuation and Retry subscriptions (forwarding back to self)
- Deferred subscription (session-enabled)
- DeferredProcessor subscription (sessions=OFF)
- Event-type forwarding subscriptions for cross-endpoint routing

#### Session setting changes

Whether a subscription requires sessions cannot change in place: the subscription has to be
deleted and recreated, which discards its queued, deferred and dead-lettered messages and its
session state. So before it changes anything, the command reads every subscription the catalog
describes. If any existing one has a different session setting, it stops with a non-zero exit
code, changes nothing, and lists each such subscription with its topic, its current and its
required setting, and the option that authorises the recreate. This happens even when the
subscription is empty; message counts are not consulted.

To migrate, drain or replay what the subscription holds if you need it, then name it:

```bash
nb topology apply --solution-id nimbus --environment dev --resource-group rg-nimbus-dev \
  --recreate-subscription orders/Deferred
```

Only the subscriptions you name are recreated, and only if their session setting actually
differs; a named subscription that already matches is left alone. `nb setup` runs the same
check but has no `--recreate-subscription`: run `nb topology apply` with it, then `nb setup`
again.

---

### `nb deploy apps`

Deploy the resolver and web app to Azure.

```bash
nb deploy apps --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
```

| Option | Required | Description |
|---|---|---|
| `--solution-id` | Yes | Solution identifier |
| `--environment` | Yes | Environment name |
| `--resource-group` | Yes | Resource group with target apps |
| `--platform-package` | No | NuGet package containing your catalog, as `Id@Version`. Its assemblies are deployed with the WebApp. |
| `--platform-feed` | No | Feed serving that package |
| `--platform` | No | `IPlatform` type name when the package exposes more than one |
| `--use-built-in-catalog` | No | Replace a live custom platform catalog on the WebApp with NimBus's built-in catalog and clear `NimBus__PlatformType` / `NimBus__PlatformAssembly`. Cannot be combined with `--platform-package` or `--only resolver`. |
| `--from-source` | No | Build the applications from a repository clone instead of deploying the released artifacts |
| `--repo-root` | No | Repository root for a source build. Implies `--from-source`. |
| `--resource-name-postfix` | No | The postfix passed to `nb infra apply`. Defaults to the one recorded on the resource group. |
| `--configuration` | No | Build configuration (default: `Release`). Source builds only. |
| `--only` | No | Deploy a single application: `resolver` \| `webapp`. Defaults to both. |
| `--dns-wait` | No | Private deployments: minutes to wait for this machine to resolve the apps' private endpoints before deploying (default 10; `0` checks once). The deployment goes through each app's Kudu/scm site, which private mode exposes only through its private endpoint. |

**Deploying your own catalog.** The management UI renders Endpoints, Event Types and PII
masking from an `IPlatform`, and the released WebApp artifact carries only NimBus's
built-in one. Pass `--platform-package` and the CLI adds your assemblies to a copy of the
released zip and points the site at them via `NimBus__PlatformType` /
`NimBus__PlatformAssembly`:

```bash
nb deploy apps --solution-id acme --environment dev --resource-group rg-acme-dev \
  --platform-package Acme.Contracts@1.4.0
```

The cached artifact is never modified, and an assembly the WebApp already ships is skipped
rather than replacing a tested binary. **The Resolver needs none of this** — it holds no
catalog, so one released `resolver.zip` is correct for every platform and adding endpoints
never requires redeploying it.

**Protecting a live custom catalog.** When you deploy the WebApp without `--platform-package`,
`nb deploy apps` reads the WebApp's `NimBus__PlatformType` app setting before touching DNS
preflight, artifacts, or the Resolver. If `NimBus__PlatformType` has a non-blank value (in any
letter case), or if the live state cannot be read and confirmed absent, the command refuses
with exit code `1` and deploys nothing. Look for `Using platform` or `Staged the WebApp` in
the log of the previous successful deployment to find the package ID and version to pass with
`--platform-package` (after an `nb setup --assembly` deployment, that log line names the
assembly instead). To intentionally revert an installation to NimBus's built-in catalog,
pass `--use-built-in-catalog`: that deploys the built-in zip and deletes the exact spellings
of `NimBus__PlatformType` and `NimBus__PlatformAssembly` found on the site (which also removes
the PII masking your custom catalog defines). Without `--use-built-in-catalog`, neither
setting is deleted. `--only resolver` does not touch the WebApp and is not guarded.

By default the CLI downloads the Resolver and WebApp built for **its own version** and
zip-deploys them, so the deploying machine needs neither the .NET SDK nor Node.js, and
the deployed bits are exactly the ones that release was tested with. Artifacts are cached
per version under the user's local application data directory.

| Environment variable | Purpose |
|---|---|
| `NIMBUS_ARTIFACT_FEED` | Base URL of the NuGet feed serving `Akaule.NimBus.Deploy` (default: `https://api.nuget.org`). Point this at a private mirror — for example Azure Artifacts — to deploy without reaching nuget.org. |
| `NIMBUS_ARTIFACT_FEED_TOKEN` | Token for a feed that requires authentication; sent as the password half of Basic auth. |

Running inside a repository clone does **not** change this — deploying a working tree has
to be asked for with `--from-source` (or `--repo-root`), which restores the previous
behaviour: `dotnet publish` both apps locally, stamping the version from the latest git
tag. If no artifacts exist for the installed CLI version the command fails and says so;
it never falls back to a source tree that could be a different revision.

Deploys via the Azure CLI. `--only webapp` skips the resolver build and deploy entirely (and vice versa) — useful for fast WebApp-only iterations. On a Flex Consumption resolver the zip is deployed directly (the app must stay running — the Azure CLI verifies host health after publishing); on Elastic Premium the app is stopped for the deployment and restarted afterwards. The Elastic Premium Resolver does not run from a package (`WEBSITE_RUN_FROM_PACKAGE` is not set), so a zip deploy copies files over the running app; stopping it first avoids the file-lock failures Microsoft documents for that case. **The Resolver processes nothing while it is stopped**, typically one to three minutes for the zip upload and the restart. Messages wait in the Resolver subscription and nothing is lost, but alerts that watch the Resolver backlog can fire during a deployment.

---

### `nb setup`

Run infrastructure, topology, app deployment, and optional WebApp sign-in bootstrap in sequence. When invoked without `--solution-id`, `--environment`, or `--resource-group` on an interactive terminal (or with `-i` / `--interactive`), launches a guided setup wizard that confirms the active subscription, validates names, shows a deployment and cost summary plus the reproducible non-interactive command, and asks for confirmation before deploying.

```bash
# Interactive guided setup
nb setup

# Non-interactive one-command setup with starter VNet and secretless Entra ID
nb setup --solution-id nimbus --environment dev --resource-group rg-nimbus-dev \
  --create-resource-group --location westeurope \
  --storage-provider sqlserver --create-network --auth entra-auto
```

Combines `infra apply` → `topology apply` → `deploy apps` → optional `auth entra` + WebApp `/health` check in a single command. Also ensures required Azure resource providers are registered before deploying. Additional onboarding options:

| Option | Description |
|---|---|
| `-i`, `--interactive` | Launch the interactive setup wizard even when required options are supplied. |
| `-y`, `--yes` | Skip confirmation prompts in interactive mode. |
| `--create-resource-group` | Create `--resource-group` in `--location` if it does not exist yet (also on `nb infra apply`). |
| `--create-network` | With `--storage-provider sqlserver --sql-mode provision` (public mode): deploy `deploy/bicep/deploy.network.bicep` to create a starter VNet, delegated `snet-resolver` and `snet-webapp` subnets with `Microsoft.Sql` service endpoints, and a NAT Gateway (also on `nb infra apply`). Pass it on every run: while the resource group records both starter subnets, a later run keeps the apps in them and [does not deploy the network again](#rerunning-with---create-network). Refused when the resource group records other app subnets, or only one: to keep those, pass `--resolver-subnet-id` and `--webapp-subnet-id` instead, and remove `--vnet-address-prefix` too. |
| `--vnet-address-prefix` | With `--create-network`: IPv4 CIDR block `/8`–`/23` for the starter VNet (default `10.42.0.0/22`, also on `nb infra apply`). On a later run that uses the recorded starter subnets it may be left out, and a range the existing starter VNet does not have is refused. |
| `--auth` | WebApp sign-in bootstrap: `none` (default) \| `entra-auto` (secretless Managed Identity FIC) \| `identity` (SQL Server username/password). |
| `--admin-user-oid` | With `--auth entra-auto`: initial Site Owner user OID (repeatable; defaults to the signed-in user). |
| `--admin-group-oid` | With `--auth entra-auto`: initial Site Owner group OID (repeatable). |

Accepts all options from the individual commands, including `--environment-setting`, `--storage-provider`, `--sql-mode`, `--sql-admin-login`, `--sql-entra-admin`, `--sql-entra-only`, `--sql-server-name`, `--sql-sku`, `--resource-name-postfix`, `--func-storage-account-name`, `--resolver-plan`, `--resolver-max-sessions`, `--resolver-max-instances`, `--resolver-always-ready`, `--management-plan-sku`, the private networking options, the `--monitor-*` options, `--key-vault`, `--key-vault-id`, the `--alert-mail-*` options, `--alert-webhook-token`, `--assembly`, `--use-built-in-catalog`, and `--from-source`. On a private deployment the topology and app steps each check first that this machine resolves the private endpoints, so the check runs after the infrastructure step has created them. SQL, bootstrap-admin, SMTP and alert webhook secrets use the environment variables documented under `nb infra apply`.

Like the individual commands, this needs no repository clone. Deploying your own event
catalog means passing `--platform-package` (or `--assembly` for a local build): the topology
step provisions your endpoints and the app step stages your catalog with the WebApp and sets
`NimBus__PlatformType` / `NimBus__PlatformAssembly`. Running `nb setup` without
`--platform-package` or `--assembly` against an existing WebApp that already has a non-blank
`NimBus__PlatformType` refuses right after login — before registering resource providers,
applying infrastructure, or provisioning demo topology — unless you pass
`--use-built-in-catalog`.

---

### `nb endpoint session delete`

Delete all messages on a Service Bus session and clear its state.

```bash
nb endpoint session delete <endpoint-name> <session-id> -sbc "..."
```

| Argument | Required | Description |
|---|---|---|
| `endpoint-name` | Yes | Name of the endpoint |
| `session` | Yes | Session ID to delete |

Accepts the session, removes all active and deferred messages from Service Bus, removes corresponding events from Cosmos DB, and clears the session state. A message or row that can't be removed is reported, the rest still run, and the command exits `2` (see [Exit codes](#exit-codes)).

---

### `nb endpoint topics removeDeprecated`

Remove deprecated subscriptions and rules from a Service Bus topic.

```bash
nb endpoint topics removeDeprecated <endpoint-name> -sbc "..." [--yes]
```

| Option | Required | Description |
|---|---|---|
| `-y`, `--yes` | No | Delete without the confirmation prompt. Required when input is not interactive |

Compares the expected topology (from `PlatformConfiguration`) against the actual Service Bus state. Displays a visual tree with deprecated items highlighted in red, prompts for confirmation, then deletes each rule and subscription. A rule or subscription that can't be deleted is reported, the rest are still deleted, and the command exits `2`.

---

### `nb endpoint purge`

Purge messages from a Service Bus subscription by state and/or enqueued time.

```bash
nb endpoint purge <endpoint-name> --state Active,Deferred --before 2026-03-01T00:00:00 -sbc "..."
```

| Option | Required | Description |
|---|---|---|
| `--subscription` | No | Subscription name (defaults to endpoint name) |
| `--state` | No | Comma-separated states: `Active`, `Deferred` (default: all) |
| `--before` | No | Only purge messages enqueued before this UTC datetime |
| `-y`, `--yes` | No | Purge without the confirmation prompt. Required when input is not interactive |

Scans all messages, filters by state and time, organizes by session, prompts for confirmation, then completes matching messages. A message that can't be completed, or a session that can't be accepted, is reported, the other messages are still purged, and the command exits `2`.

---

> **No audit record.** The `nb container` commands below (`event delete`, `message delete`,
> `delete`, `resubmit`, `copy` and `skip`) work on the store directly and write no audit record.
> The matching WebApp Operations actions are audited (Admin → Audit log). Use the WebApp when a
> run must show who ran it, on which endpoint, and what it changed.

### `nb container event delete`

Delete a specific event from Cosmos DB.

```bash
nb container event delete <endpoint-name> <event-id> -dbc "..."
```

An event that blocks its session (a `Failed` event, or `Pending` with a hand-off) is kept, and the
command says so. Deleting it would leave the session blocked by an event no one can see. Skip it
first (`nb container skip`), then delete it.

---

### `nb container message delete`

Delete messages from the messages container filtered by the "To" field.

```bash
nb container message delete <to-field-value> -dbc "..."
```

Example: `nb container message delete BillingEndpoint` deletes all messages addressed to BillingEndpoint.

---

### `nb container delete`

Delete events from Cosmos DB by resolution status.

```bash
nb container delete <endpoint-name> -s failed,deadlettered -dbc "..."
```

| Option | Required | Description |
|---|---|---|
| `-s`, `--status` | No | Comma-separated statuses (default: `DeadLettered`) |

Valid statuses: `Pending`, `Deferred`, `Failed`, `DeadLettered`, `Unsupported`, `Completed`, `Skipped`

Events that block their session (`Failed`, and `Pending` with a hand-off) are kept and listed, for
the reason given under `nb container event delete`. Skip them first (`nb container skip`), then
delete them with `-s skipped`.

---

### `nb container resubmit`

Resubmit failed messages older than 10 minutes via Service Bus.

```bash
nb container resubmit <endpoint-name> -sbc "..." -dbc "..."
```

Finds `Failed` events older than 10 minutes in Cosmos DB, resolves each event's failed message and original event payload (falling back to event history when the terminal `ErrorResponse` carries no payload, such as failed hand-offs and CloudEvents), sends a `ResubmissionRequest` to the endpoint topic (with `From = Manager`, matching the WebApp), and archives the failed tracking row (soft-deleted with a 30-day TTL).

Events updated within the last 10 minutes are left unchanged. A per-event error (missing failed message, missing payload, or send/archive failure) is reported, the remaining events still run, and the command exits `2` (see [Exit codes](#exit-codes)).

The `--unresolved-retention-days` option (and `NimBus__Cosmos__UnresolvedRetentionDays` environment variable) remains accepted on this command for backward compatibility with existing scripts.

---

### `nb container copy`

Copy endpoint data (events + messages) from one Cosmos DB to another.

```bash
nb container copy <endpoint-name> -dbc "source-conn-string" --target-dbc "target-conn-string"
```

| Option | Required | Description |
|---|---|---|
| `--target-dbc` | Yes | Target Cosmos DB connection string |
| `--from` | No | Only copy events from this UTC datetime |
| `--to` | No | Only copy events up to this UTC datetime |
| `-s`, `--status` | No | Comma-separated statuses to copy (default: all) |
| `-b`, `--batch-size` | No | Documents per batch (default: all) |

Creates target containers if they don't exist. Removes TTL from copied documents to prevent premature expiration. Only copies messages for events that were copied.

Because copied documents carry no `ttl` field, they never expire in the target
until an operator backfills them — see
[the backfill procedure](storage-providers.md#the-setting-applies-to-newly-written-documents-only).
The target endpoint container is created with container-level TTL enabled, and an
endpoint name that collides with one of the store's own container ids is rejected
(see [Reserved endpoint ids](storage-providers.md#reserved-endpoint-ids)).

---

### `nb container skip`

Send the endpoint a skip for each matching event, as **Skip** in the WebApp does. The endpoint
releases the session the event blocks and replays the messages deferred behind it, and the
Resolver records the event as `Skipped` once the endpoint has handled the skip. The command reads
the events from Cosmos DB and sends the skips through Service Bus, so it needs both connection
strings.

```bash
nb container skip <endpoint-name> -s failed,deadlettered --before 2026-03-01T00:00:00 -sbc "..." -dbc "..."
```

| Option | Required | Description |
|---|---|---|
| `-s`, `--status` | Yes | Source statuses to skip: `failed`, `deadlettered`, `unsupported` |
| `--before` | No | Only skip events last updated before this UTC datetime |

Only `Failed`, `DeadLettered` and `Unsupported` events can be skipped. A `Deferred` event is parked
behind the event that blocks its session and runs once that block clears, so skip the blocking
event instead. `Pending`, `TooManyRequests` and `Published` messages are still on their way, and
`Completed` and `Skipped` are terminal.

---

### `nb catalog export`

Export the platform as a **full runnable [EventCatalog](https://www.eventcatalog.dev/)** in EventCatalog's native MDX format (the free path — the official EventCatalog AsyncAPI generator requires a paid Scale license), with a filtered AsyncAPI 3.0 document attached to every service via the `specifications` frontmatter so specs render in the EventCatalog UI.

```bash
nb catalog export -o ./eventcatalog
cd ./eventcatalog && npm install && npm run dev   # requires Node 22+
```

| Option | Required | Description |
|---|---|---|
| `-o`, `--output` | No | Catalog directory (default: `./eventcatalog`) |
| `-a`, `--assembly` | No | Host assembly exposing a public parameterless `IPlatform`; default is the built-in platform. Attribute (`[AsyncApiMessage]`) enrichment applies; fluent host-DI enrichment is not observable through this path. |
| `--platform` | No | `IPlatform` type name when the assembly exposes more than one |
| `-t`, `--title` | No | Catalog title/organization, used only when scaffolding a missing `eventcatalog.config.js` (default: `NimBus`) |

Generated structure:
```
eventcatalog/
├── eventcatalog.config.js       # scaffolded once (stable cId), never overwritten
├── package.json / .gitignore / public/   # scaffolded once, never overwritten
├── domains/{SystemId}/index.mdx          # one per ISystem ('platform' fallback)
├── services/{EndpointId}/index.mdx       # sends/receives routed via the endpoint's channel
├── services/{EndpointId}/asyncapi.yaml   # per-service AsyncAPI 3.0, attached via specifications
├── events/{EventTypeId}/index.mdx        # + schema.json (self-contained JSON Schema, $defs)
├── commands/{EventTypeId}/index.mdx      # Command-derived contracts (ADR-014) + schema.json
└── channels/{EndpointId}.topic/index.mdx # Service Bus topic: address, amqp, at-least-once
```

Mapping highlights: `[AsyncApiMessage]` `Version` drives the message version and every service pin; `Deprecated` renders EventCatalog's deprecation banner; `Owner`/`Team`/`Tags` surface as badges; `[SessionKey]` is documented in the message body; dynamically-typed events (`DynamicForward`) appear under `events/` with a `Dynamic event` badge and no schema.

> **Ownership rule.** The exporter fully owns the five generated directories `domains/`, `services/`, `events/`, `commands/`, `channels/` — they are **deleted and regenerated on every run** (removing resources for renamed/deleted endpoints and events). Everything else in the catalog directory — the scaffold files, `public/`, `teams/`, `users/`, custom pages, and any resources you add outside those five directories — is never touched. Scaffold files are created only when missing, so `eventcatalog.config.js` customizations (and its generated-once `cId`) survive re-export.

---

### `nb catalog asyncapi`

Export platform topology as an AsyncAPI 3.0 specification.

```bash
nb catalog asyncapi -o ./asyncapi.yaml
nb catalog asyncapi --format json -o ./asyncapi.json
```

| Option | Required | Description |
|---|---|---|
| `-o`, `--output` | No | Output file (default: `./asyncapi.yaml`, or `./asyncapi.json` for `--format json`) |
| `-f`, `--format` | No | `yaml` (default) or `json`. When omitted, an `.json` output path is auto-detected as JSON. |

Generates an AsyncAPI 3.0 specification with:
- **Servers** — Azure Service Bus namespace (AMQP 1.0), with an `x-nimbus-topology` extension describing the topic-per-endpoint pattern, SQL-rule routing, and auto-forwarding.
- **Channels** — one per endpoint **topic** (both producers and consumers, since a consumer's own topic carries the auto-forwarded copy), with `x-servicebus` topic bindings.
- **Operations** — a `send` per producer and a `receive` per consumer. Each `receive` carries an `x-servicebus-delivery` extension documenting the **physical delivery path**: the consumer's own session subscription (`user.To = '<endpoint>'`) plus the forward subscription(s) on each producer topic (filter `user.EventTypeId = 'X' AND user.MessageType = 'EventRequest' AND user.From IS NULL`, the rewrite action, and `forwardTo`). The `MessageType` guard keeps the producer's own control traffic off the forwarder and `From IS NULL` keeps forwarded copies off it; see [Upgrading forwarder rules](asyncapi-mapping.md#upgrading-forwarder-rules).
- **Messages** — event types with a shared `NimBusMessageHeaders` header schema (the `user.*` application properties), `x-servicebus` message settings (session requirement, dead-letter, `MessageId`/`CorrelationId` conventions), an example payload, and `[Description]`/`[AsyncApiMessage]` enrichment.
- **Schemas** — JSON Schema from C# types (formats, required from `[Required]`/non-nullable, `[Range]`, enums, collections, and nested objects). Dynamically-typed events (`DynamicForward`) appear as messages flagged `x-nimbus-dynamic`.

> **Mapping note.** Because there is no official AsyncAPI Service Bus binding, the document keeps portable **logical** channels/operations and carries Service Bus specifics via `x-servicebus*` / `x-nimbus*` specification extensions. See [`docs/asyncapi-mapping.md`](asyncapi-mapping.md) for the full NimBus → AsyncAPI concept mapping.

The spec can be used with:
- [EventCatalog AsyncAPI plugin](https://www.eventcatalog.dev/integrations/asyncapi) for architecture visualization
- [AsyncAPI HTML template](https://github.com/asyncapi/html-template) for documentation
- Schema validation and contract testing tools

> **Note.** `nb catalog asyncapi` is a backward-compatible alias for `nb asyncapi export` (below) and produces identical output from the same code path.

---

### `nb asyncapi`

Generate, validate, and diff AsyncAPI 3.0 documents for CI/CD governance. Three subcommands:

#### `nb asyncapi export`

Export the platform topology as an AsyncAPI 3.0 specification — identical generation to `nb catalog asyncapi`.

```bash
nb asyncapi export -o ./asyncapi.yaml
nb asyncapi export --format json -o ./asyncapi.json
# include fluent Publish<T>(o => o.AsyncApi…) enrichment recorded by a host assembly:
nb asyncapi export --assembly ./bin/MyApp.dll -o ./asyncapi.yaml
```

| Option | Required | Description |
|---|---|---|
| `-o`, `--output` | No | Output file (default: `./asyncapi.yaml`, or `./asyncapi.json` for `--format json`) |
| `-f`, `--format` | No | `yaml` (default) or `json`. When omitted, an `.json` output path is auto-detected as JSON. |
| `-a`, `--assembly` | No | Path to a host assembly exposing an `IAsyncApiDocumentProvider` or `IAsyncApiDocumentProviderFactory`. Use to include **fluent** `Publish<T>(o => o.AsyncApi…)` enrichment, which lives in the host's DI container and cannot be observed from the static built-in platform. When omitted, the built-in `PlatformConfiguration` is exported (attribute enrichment only). |
| `-p`, `--provider` | No | Provider/factory type name (full or simple) to select when `--assembly` exposes more than one candidate. |

Because `AddNimBusAsyncApiDocument(platform, (p, f, r) => AsyncApiExporter.Serialize(p, f, r))` registers a **private, DI-backed** `IAsyncApiDocumentProvider` (it has constructor dependencies the standalone CLI cannot instantiate), a host bridges to it by exposing a public, parameterless `IAsyncApiDocumentProviderFactory` whose `Create()` builds its container and resolves the provider:

```csharp
public sealed class MyAsyncApiFactory : IAsyncApiDocumentProviderFactory
{
    public IAsyncApiDocumentProvider Create()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ServiceBusClient(connectionString));
        services.AddNimBusPublisher("Orders", b => b.Publish<OrderPlaced>(o => o.AsyncApi.Owner = "orders-team"));
        services.AddNimBusAsyncApiDocument(platform, (p, f, r) => AsyncApiExporter.Serialize(p, f, r));
        return services.BuildServiceProvider().GetRequiredService<IAsyncApiDocumentProvider>();
    }
}
```

The CLI loads the assembly (`Assembly.LoadFrom`), instantiates the factory (or a directly-exposed public parameterless `IAsyncApiDocumentProvider`), and writes `GetDocument(format)` — so fluent enrichment surfaces from the CLI export. Export exits non-zero with a message when the assembly, factory, or provider cannot be loaded.

#### `nb asyncapi validate <file>`

Structurally validate a generated or hand-authored AsyncAPI 3.0 document. Checks `asyncapi: 3.0.0`; the presence of `info`, `channels`, `operations`, `components`; and that every `$ref` resolves to the **correct** section for its context (operation → channel; operation message → channel-scoped message → component message, or directly to component message; channel message → component message; message `payload`/`headers` → a component **schema**). A payload `$ref` that points at a non-schema node is rejected.

```bash
nb asyncapi validate ./asyncapi.yaml
```

**Exit codes** (for CI gating): `0` valid, non-zero when invalid (errors are printed, one per line).

#### `nb asyncapi diff <old-file> <new-file>`

Compare two AsyncAPI documents, classify added / removed / changed channels, operations, messages, and schemas (including schema properties), and flag breaking changes.

```bash
nb asyncapi diff ./asyncapi.previous.yaml ./asyncapi.yaml
```

Treated as **breaking**: a removed channel / operation / message / schema; a removed property or a property that becomes newly required; a property **effective-shape** change (`type`/`format`/`$ref`/array `items`); a removed enum value (including on an array `items` schema); a **tightened** validation bound (a `[Range]`-derived `minimum` raised or `maximum` lowered, or one newly added); a message-association removed from an operation; a same-key channel message whose `$ref` is **retargeted** to a different component message; an operation `action` flip or `channel` retarget; a `payload`/`headers` `$ref`, `contentType`, or session-semantics (`x-servicebus.requiresSession`/`sessionKeyProperty`) change. Additive/informational changes are **non-breaking** and still reported: new channels/operations/messages/schemas/properties, added enum values, a **relaxed or removed** validation bound (`minimum` lowered / `maximum` raised), and metadata changes at both the property level (`description`) and the schema root (`title` / `description` / `deprecated`) — so a metadata-only schema delta is still reported, never swallowed as "No differences".

**Exit codes** (for build gating): `0` when the only differences are non-breaking, non-zero when a breaking change is detected.

---

## Examples

### Full environment setup

```bash
# Default — Cosmos DB backend
nb setup --solution-id nimbus --environment dev --resource-group rg-nimbus-dev
```

### Deploy with SQL Server as the storage provider

Provision a fresh Azure SQL server + database. The WebApp and the Resolver sign in with their managed identities, the server accepts no SQL login, and in public mode it admits only the two app subnets (each with the `Microsoft.Sql` service endpoint):

```powershell
nb setup `
  --solution-id nimbus --environment dev --resource-group rg-nimbus-dev `
  --storage-provider sqlserver `
  --sql-mode provision `
  --resolver-subnet-id <resolver subnet id> `
  --webapp-subnet-id <webapp subnet id>
```

An existing server created by an earlier `nb` still needs `--sql-admin-login` and `NIMBUS_SQL_ADMIN_PASSWORD` until a run with `--sql-entra-only` has turned SQL authentication off.

Reuse an existing SQL Server:

```powershell
$env:NIMBUS_SQL_CONNECTION_STRING = 'Server=tcp:my-existing.database.windows.net,1433;Initial Catalog=MessageDatabase;Authentication=Active Directory Default;Encrypt=true;'
nb setup `
  --solution-id nimbus --environment dev --resource-group rg-nimbus-dev `
  --storage-provider sqlserver `
  --sql-mode external
Remove-Item Env:NIMBUS_SQL_CONNECTION_STRING
```

The same options and environment variables work on `nb infra apply` if you prefer running infrastructure, topology, and app deployment as separate steps.

### Operational maintenance

```bash
# Purge old failed messages
nb container delete my-endpoint -s failed,deadlettered -dbc "..."

# Skip failed messages older than a week, so the sessions they block continue
nb container skip my-endpoint -s failed --before 2026-03-20T00:00:00 -sbc "..." -dbc "..."

# Clean up a blocked session
nb endpoint session delete my-endpoint session-123 -sbc "..." -dbc "..."

# Remove stale Service Bus subscriptions
nb endpoint topics removeDeprecated my-endpoint -sbc "..."

# The same from a pipeline: no prompt, and a non-zero exit code if any deletion failed
nb endpoint topics removeDeprecated my-endpoint -sbc "..." --yes || echo "exit code $?"
```

### Generate architecture documentation

```bash
# EventCatalog markdown
nb catalog export -o ./docs/eventcatalog

# AsyncAPI specification
nb catalog asyncapi -o ./docs/asyncapi.yaml
```

## Key Source Files

| File | Purpose |
|---|---|
| `src/NimBus.CommandLine/Program.cs` | CLI entry point and top-level error handling |
| `src/NimBus.CommandLine/CliApplicationFactory.cs` | Registers the commands |
| `src/NimBus.CommandLine/Commands/*.cs` | Command and option definitions |
| `src/NimBus.CommandLine/Endpoint.cs` | Session delete, topic cleanup, subscription purge |
| `src/NimBus.CommandLine/Container.cs` | Cosmos DB operations (delete, resubmit, copy, skip) |
| `src/NimBus.CommandLine/CommandRunner.cs` | Connection string handling and client factory |
| `src/NimBus.CommandLine/EventCatalogExporter.cs` | EventCatalog native-MDX catalog builder (pure, in-memory) |
| `src/NimBus.CommandLine/EventCatalogCli.cs` | `nb catalog export` disk semantics: scaffold, refresh, exit codes |
| `src/NimBus.CommandLine/PlatformLoader.cs` | Loads a public parameterless `IPlatform` from a host assembly |
| `src/NimBus.ServiceBus/AsyncApi/AsyncApiExporter.cs` | AsyncAPI 3.0 generation; the CLI calls it directly |
| `src/NimBus.ServiceBus/AsyncApi/JsonSchemaBuilder.cs` | Shared reflection JSON Schema generation (AsyncAPI components + standalone `schema.json`) |
| `src/NimBus.CommandLine/ServiceBusTopologyProvisioner.cs` | Service Bus topology provisioning |
| `src/NimBus.CommandLine/InfrastructureDeployer.cs` | Azure infrastructure deployment |
| `src/NimBus.CommandLine/AppDeploymentService.cs` | App build and deployment |
| `src/NimBus.CommandLine/ColoredHelpTextGenerator.cs` | Colored help output |
