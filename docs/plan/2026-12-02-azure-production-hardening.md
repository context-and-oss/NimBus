# Azure production hardening: telemetry, secrets, resilience, alerts and runbooks

## Context

The Tier 3 review (2026-12-02) covered infrastructure, observability, CI and day-2 operations.
Its findings were checked against master `747c9092`. The small fixes went out as two PRs:

- #522: CI, pipeline and docs fixes.
- #523: real health probes, `nb` exit codes and `--yes`.

This plan covers the rest: the infrastructure and operations work that changes what a NimBus
deployment *is*. Some of it was already deferred: `docs/private-networking.md` ("Not in this
release") and ADR-016 line 79 list workspace-based Application Insights, private monitoring,
SQL with managed identity, local auth off and Key Vault references as "later hardening".

### What the code does today

- **Telemetry.** `deploy/bicep/templates/applicationInsights.bicep` creates a classic component
  (`Microsoft.Insights/components@2020-02-02-preview`) with no `WorkspaceResourceId`. No
  resource has a `Microsoft.Insights/diagnosticSettings`. The apps export through
  `UseAzureMonitor()` (`src/NimBus.ServiceDefaults/Extensions.cs:112-114`) when
  `APPLICATIONINSIGHTS_CONNECTION_STRING` is set. The WebApp queries telemetry with its managed
  identity, which holds Reader on the component.
- **Secrets.** Secrets reach app settings as plain values (`secretSettings` in `webApp.bicep`
  and the Function App templates):
  - the SQL connection string, with the admin password inline in provision mode
    (`deploy.core.bicep:555`);
  - `WEBSITE_CONTENTAZUREFILECONNECTIONSTRING` (Elastic Premium);
  - the SMTP password;
  - the identity bootstrap password;
  - the webhook signing key.

  The CLI reads them from environment variables on every deploy
  (`src/NimBus.CommandLine/DeploymentSecrets.cs`). There is no Key Vault.
- **Identity.**
  - The apps already reach Service Bus (Data Owner) and Cosmos (Data Contributor) through
    Entra (`templates/roleAssignments.bicep`).
  - `nb` accepts either a connection string or an endpoint plus `DefaultAzureCredential`
    (`CommandRunner.cs`).
  - Cosmos and Service Bus don't set `disableLocalAuth`.
  - SQL uses an admin login and password, with `AllowAllWindowsAzureIps` in public mode.
- **Resilience.**
  - Cosmos: one region, periodic backup, no zone redundancy, no throughput settings.
  - SQL: Basic to S2 only, no backup redundancy setting.
  - Service Bus: Standard by default, no geo-DR.
  - Storage: `Standard_LRS`.
  - WebApp: one S1 instance (B1 in dev). `webApp.bicep` sets no `minTlsVersion`,
    `http20Enabled` or `healthCheckPath`.
  - Flex Resolver: `alwaysReady: []`.
  - Elastic Premium Resolver: stopped for the whole zip deploy (`AppDeploymentService.cs:225`,
    added in `6646c8f0` without a stated reason).
- **Alerts.** NimBus has endpoint alerts for its users (Spec 053: mail and webhooks), but no
  platform alerts in Azure Monitor, no workbook and no SLOs. The metrics exist in
  `src/NimBus.Core/Diagnostics/NimBusMeters.cs` (`nimbus.message.*`, `nimbus.outbox.*`,
  `nimbus.resolver.*`, `nimbus.store.*`, `nimbus.circuit_breaker.transitions_total`).
- **Runbooks.** There are none for disaster recovery, upgrade and rollback, scaling or
  incidents. Agent-key rotation is documented. Replacing the webhook signing key "replaces
  every secret" (`docs/notifications.md:353`), so rotating it today breaks every receiver at
  once.

## Principles

1. **Safe on existing deployments.** `nb infra apply` and raw Bicep are incremental
   deployments onto existing resources. If a property can't change in place, or changing it is
   one-way, the CLI reads it from the existing resource and keeps it, as it already does for
   locations, the Service Bus tier and the content share. A new default applies only to
   resources the deployment creates.
2. **Opt in when a change breaks callers or can't be undone.** Turning off SAS on the shared
   namespace breaks customer adapters that use connection strings. Switching Cosmos to
   continuous backup can't be reversed. Changes like these are options in this major version.
   Making them the default is a decision for the next major, recorded in `docs/versioning.md`.
3. **Every new Bicep parameter gets the full path.** That means:
   - an `nb` option (`InfraCommands` and `SetupCommand`);
   - `deploy.yml` and `pipelines/azure-pipelines-deploy.yml` inputs, passed through `env:`
     (#522);
   - a row in `docs/azure-requirements.md` and `docs/deployment.md`.

   Name the options `--monitor-*` where they concern Azure Monitor, so they don't collide with
   the existing `--alert-*` options for in-app alerts.
4. **Additive public surface.** Bicep parameters, CLI options and app setting names count as
   public (`docs/versioning.md`). Deprecate rather than remove, as `apiKey` and `uniqueDeploy`
   already are.
5. **Check against a real subscription.** This VM has no Azure access. Each PR is deployed
   twice to a scratch resource group before merge:
   - a fresh deployment;
   - an upgrade from the last release, with what-if output attached to the PR.

## Workstreams

Parts 0-3 ship together as a single PR, on branch
`feat/azure-hardening-telemetry-alerts-keyvault`. Its commits follow the part order, one or
more per part, so each part can be reviewed on its own. This plan is the PR's first commit.
Parts 4-7 follow as separate PRs and can run in parallel, in separate worktrees, once that PR
has merged. Below, "PR n" means part n.

### PR 0: Bicep validation in CI and low-risk site hardening

This lands first because every later PR changes Bicep, and CI doesn't compile Bicep today.

- **CI job.** Add a `bicep` job to `dotnet.yml` that runs `az bicep build` on
  `deploy/bicep/*.bicep` and `bicep lint`, using a `bicepconfig.json` with the rules set to
  error. Also run `az bicep build-params` on the sample `.bicepparam` files.
- **`webApp.bicep` settings:**
  - `minTlsVersion: '1.2'` and `http20Enabled: true`.
  - `healthCheckPath: '/alive'`. Use `/alive`, not `/ready`. App Service removes instances that
    fail the check, and a dependency outage would fail `/ready` on every instance at once.
- **Service Bus TLS.** Set `minimumTlsVersion: '1.2'` on Standard namespaces too, after
  checking that the 2024-01-01 API accepts it on Standard.
- **Flex always-ready.** Add a `resolverAlwaysReady` parameter and a
  `--resolver-always-ready <n>` option for the Flex Resolver. The default stays 0, because
  always-ready instances cost money. Document the cold-start trade-off.
- **Elastic Premium deploy without stopping.** Investigate why `6646c8f0` stops the Resolver
  around the zip deploy. If run-from-package swaps atomically on Elastic Premium too, as it
  does on Flex, drop the stop/start. Otherwise keep it and document how long processing
  pauses.

**Tests.** Unit tests for the new option parsing and argument building, alongside the existing
`InfrastructureDeployer` tests, plus the new CI job itself.

### PR 1: Workspace-based telemetry and diagnostic settings

- **Workspace template.** Add `templates/logAnalyticsWorkspace.bicep`, named
  `log-{solutionId}-{environment}` with the usual postfix rules. Retention is set by
  `--monitor-retention-days`, default 30.
  - `--monitor-workspace-id <resourceId>` uses an existing workspace instead of creating one.
- **Workspace-based component.** `applicationInsights.bicep` moves to the GA API and sets
  `WorkspaceResourceId` and `IngestionMode: LogAnalytics`.
  - **Existing components.** The CLI reads the existing component's `WorkspaceResourceId` and
    keeps it, so telemetry never moves between workspaces.
  - **Open question:** what Azure does to an existing classic component, given the 2024
    retirement. It may already be attached to a Microsoft-managed workspace, and attaching a
    workspace is one-way. Check on a real classic component before writing the migration
    path.
- **Diagnostic settings.** Add one small module per resource type, because a Bicep
  `scope:` needs a typed resource. Each takes `workspaceId`; empty means none.
  - Use `categoryGroup: 'audit'` or `'allLogs'` rather than naming categories. Fall back to
    named categories only where a type doesn't support category groups.
  - Use resource-specific tables (`logAnalyticsDestinationType: 'Dedicated'`) where supported.
  - Resources covered:

    | Resource | Logs |
    |---|---|
    | Service Bus | `OperationalLogs`, runtime audit, VNet/IP filtering, metrics |
    | Cosmos | control plane; data-plane requests only at level `all`; partition key RU consumption |
    | SQL database | errors, timeouts, deadlocks, `SQLInsights`, basic metrics |
    | Function storage blob service | blob service logs |
    | WebApp | HTTP, app, console and platform logs |
    | Resolver | `FunctionAppLogs` |

  - `--monitor-diagnostics off|audit|all` sets how much is collected. The default is `audit`
    plus metrics. `all` is opt-in, and the docs must say that Cosmos data-plane logs can cost
    more than the database itself.
- **WebApp queries.** Confirm that the WebApp's managed-identity telemetry queries, which go
  through the component API and `appId`, still work against a workspace-based component with
  only Reader on the component. If they don't, add Log Analytics Reader on the workspace to
  `roleAssignments.bicep`.
- **Cleanup.** Remove the unused `GlobalTraceLogInstrKey` app setting (nothing in `src/` reads
  it). Deprecate `deploy.webapp.bicep`'s `instrumentationKey` parameter the same way `apiKey`
  was deprecated.
- **Out of scope:** Azure Monitor Private Link Scope (`--monitor-private-link existing|create`,
  which the CLI already parses). This PR is its prerequisite. Update the "Not in this release"
  list in `private-networking.md`.

**Tests.**
- A Bicep sync test in the style of `CosmosBicepContainerSyncTests`: every resource in
  `deploy.core.bicep` and `deploy.webapp.bicep` that supports diagnostic settings has one.
- CLI tests for keeping an existing workspace.

### PR 2: Platform alerts, workbook and SLO baseline (needs PR 1)

These complement Spec 053; they don't duplicate it. Spec 053 alerts on endpoint business
outcomes for NimBus users. These alerts are about the health of the platform itself, for
whoever runs it.

- **Turning alerts on.** Rules are created when `--monitor-alerts on`. The default is on when
  the environment is not dev. Rules have no actions unless the operator passes
  `--monitor-action-group <resourceId>`, or `--monitor-alert-email <address>` to create a
  simple action group.
- **Metric alerts** (`Microsoft.Insights/metricAlerts`), with thresholds as Bicep parameters
  and defaults documented in the SLO page:

  | Resource | Signal |
  |---|---|
  | Service Bus | dead-lettered messages > 0, per entity |
  | Service Bus | active messages on the Resolver subscription above a backlog threshold |
  | Service Bus | `ServerErrors`, `ThrottledRequests` |
  | Cosmos | 429 rate (`TotalRequests` by `StatusCode`) |
  | Cosmos | `NormalizedRUConsumption` > 90% for 15 minutes |
  | SQL | DTU above 80%; storage above 85% |
  | WebApp | `Http5xx`, `HealthCheckStatus` |
  | Function storage | availability |

- **Log alerts** (`scheduledQueryRules`) on `customMetrics` from `NimBusMeters`:
  - `nimbus.outbox.parked` > 0;
  - the `nimbus.store.operation.failed` rate;
  - `nimbus.message.publish.failed`;
  - spikes in `nimbus.resolver.store_retry`;
  - circuit-breaker transitions to open;
  - **Resolver silent:** no `nimbus.resolver.outcome_written` for N minutes while the
    Resolver subscription has a backlog. This covers the Resolver having no HTTP health
    endpoint.

  Before writing the KQL, confirm how the Azure Monitor exporter names OTel histograms and
  dimensions in `customMetrics`. Capture real telemetry from the CrmErpDemo load test
  (`tests/CrmErpDemo.LoadTest.Tests`).
- **Workbook.** Add `deploy/workbooks/nimbus-overview.workbook.json`, deployed by
  `templates/workbook.bicep`, covering:
  - throughput, failure rate, p95 processing and end-to-end latency;
  - queue wait and backlog per endpoint;
  - outbox and deferred counters;
  - Resolver write duration;
  - Cosmos RU and SQL DTU.

  Optionally, a Grafana JSON export of the same panels for Azure Managed Grafana users.
- **SLO page.** Add `docs/slos.md` (in `website/sidebars.js`). It proposes SLIs and starting
  targets:
  - `/ready` availability;
  - Resolver outcome-write latency p95;
  - dead-letter count;
  - end-to-end latency p95.

  It links each target to the alert that guards it. Measure the starting numbers with the load
  test, and label them as measured on that run, not as guarantees.

**Tests.**
- A Bicep sync test: every metric name used in the alert and workbook KQL exists in
  `NimBusMeters`, so renaming a metric fails the build.
- CLI tests for the alert options.

### PR 3: Key Vault for deployment secrets

- **Vault template.** Add `templates/keyVault.bicep`:
  - RBAC authorization, soft delete and purge protection;
  - a private endpoint and the `privatelink.vaultcore.azure.net` zone in private mode,
    following `privateDnsZones.bicep`;
  - firewall `Deny` with the trusted-services bypass when public access is off.
- **Choosing a vault.** `--key-vault create|none`, or `--key-vault-id <resourceId>` for a
  customer's vault. The default is `create` for new deployments.
  - Existing deployments move on their next `nb infra apply`. The CLI already receives every
    secret from the environment on each deploy, so it writes them into the vault and switches
    the settings over.
  - `none` keeps today's behaviour.
- **What moves.** Each secret listed under Context becomes a vault secret, written from the
  existing `@secure()` parameters. The app setting becomes a
  `@Microsoft.KeyVault(VaultName=…;SecretName=…)` reference. Both apps get Key Vault Secrets
  User.
  - `WEBSITE_CONTENTAZUREFILECONNECTIONSTRING` stays a plain setting unless Azure's
    documented Key Vault support for that setting holds up in testing. It carries a known
    caveat about skipping content-share validation.
- **Startup race.** On a fresh deployment, role propagation can lag, and the apps resolve
  references at startup. Document the retry behaviour, and check that a first deploy reaches
  `/ready` without a manual restart.

**Tests.** CLI tests for the secret-to-reference mapping, and a Bicep sync test that no
`@secure()` parameter reaches an app setting as a literal when the vault is on.

### PR 4: SQL with Entra authentication (provision mode)

- **Entra admin.** Set the server's Entra admin from `--sql-entra-admin <objectId>`, which
  defaults to the deploying principal.
- **Contained users.** Create contained database users for both apps' managed identities. That
  needs T-SQL run with an Entra token. Do it as a CLI step with `Microsoft.Data.SqlClient` and
  the operator's credential, in the same flow that already handles the firewall rule (an
  ARM-only path can't do it).
- **Roles.** Grant only what DbUp needs. The WebApp and Resolver migrate on first use (see
  #499), so they need DDL rights. Read `docs/storage-providers.md`'s `VerifyOnly` mode and
  keep it working.
- **Connection string.** Switch to `Authentication=Active Directory Managed Identity`, with no
  password. With PR 3 merged, nothing secret is left for provisioned SQL.
- **Entra-only.** `--sql-auth entra-only` sets `azureADOnlyAuthentication`, opt-in. It's safe
  to turn on only after the switch above, so document the two-step migration.
- **External mode.** `--sql-mode external` is unchanged: the customer owns that connection
  string.

**Tests.** CLI tests for the user-provisioning step's SQL text and ordering, plus the live
SQL suite in CI (unchanged, since it uses its own connection).

### PR 5: Turning off local auth on Cosmos and Service Bus (opt-in)

- **Option.** `--local-auth disabled` sets `disableLocalAuth: true` on Cosmos and Service Bus.
  The default stays enabled in this major.
- **Pre-flight check.** Before applying the setting, the CLI lists the namespace's SAS
  authorization rules other than `RootManageSharedAccessKey`, plus Cosmos key usage if a
  metric for it exists. It warns that adapters using connection strings will stop working.
- **Docs.** Add a checklist to `private-networking.md` and `deployment.md`:
  - adapters use Entra with Data Sender/Receiver;
  - `nb` commands get an endpoint, not a connection string;
  - Service Bus Explorer and Cosmos Data Explorer need Entra data roles.
- **Storage.** `allowSharedKeyAccess: false` on the Function storage account only when the
  Resolver runs on Flex (identity-based). Elastic Premium's content share needs the key.
- **Next major.** Record the decision to make this the default in `docs/versioning.md`.

**Tests.** CLI tests for the warning path and for passing the parameter through.

### PR 6: Resilience defaults

Each item is either "new resources only" (the CLI keeps what exists) or opt-in:

| Resource | Change | Rule |
|---|---|---|
| Cosmos | `backupPolicy` Continuous7Days for new accounts; `--cosmos-backup continuous7\|continuous30\|periodic` | Existing accounts opt in, because the switch is one-way |
| Cosmos | `isZoneRedundant` from `--zone-redundant` | New accounts only; can't change in place |
| Cosmos | Autoscale throughput, `--cosmos-max-throughput <RU>` | Decide shared database throughput or per container from ADR-017's current container layout first |
| SQL | `requestedBackupStorageRedundancy` (Geo, or Zone with `--zone-redundant`) | Set explicitly |
| SQL | Wider allowed SKUs (S3+, `GP_S_Gen5` serverless, Premium) so zone redundancy is possible | Failover groups: documented in the DR runbook, not automated |
| Service Bus | Premium is zone-redundant in supported regions; Standard can't be | Document the choice. Geo-DR alias pairing: runbook only, no CLI automation |
| Function storage | `Standard_ZRS` for new accounts where the region supports it | LRS to ZRS is a live migration request, not an ARM update |
| Management plan | `--webapp-instances <n>`; zone redundancy only on P1v3+ at plan creation | Deployment slots are a separate, later item: they change `AppDeploymentService` |
| Flex Resolver plan | Zone redundancy where the region supports it, with `--zone-redundant` | New plans only |

`--zone-redundant` is a single option that turns on every zone-redundant setting it can for
new resources, and reports the ones it can't.

**Tests.** CLI tests that existing settings are read and kept, following the pattern of the
`ExistingServiceBus` and content-share tests.

### PR 7: Day-2 runbooks (docs; drafted early, finished after PRs 1-6)

Add `docs/runbooks/` with an index, each page in `website/sidebars.js`. Each playbook follows
one shape:

1. symptom;
2. the alert that fires (PR 2);
3. KQL to diagnose it (PR 1);
4. how to fix it;
5. how to confirm it's fixed.

- **Disaster recovery.**
  - An RPO/RTO table per store and configuration: Cosmos periodic vs continuous; SQL PITR
    (7-35 days) and geo-restore; Service Bus in-flight messages, which aren't backed up;
    geo-DR, which copies metadata only.
  - Restore steps. Both stores restore into a new account or database, so the steps include
    repointing app settings.
  - **Recovering when the broker and the store disagree after a restore.** The store goes back
    to time T while the broker kept going. Messages settled after T have no tracking rows, and
    some outcomes are lost. Recovery uses `docs/stale-pending-reconcile.md` and resubmit.
  - **Open question:** whether a "reconcile after restore" command is needed. If so, it is a
    separate spec.
- **Upgrade and rollback.**
  - Order: `infra apply` → `topology apply` → SQL schema (first use, or `VerifyOnly`) →
    Resolver → WebApp → endpoints and SDK.
  - The SDK/Resolver compatibility window, from `docs/versioning.md`.
  - Rolling back with `--platform-package id@<previous>`.
  - What can't be rolled back: forward-only schema migrations, Cosmos reindexing after an
    indexing-policy change.
- **Secret rotation.**
  - SQL admin password, which goes away with PR 4.
  - SMTP password.
  - Function storage keys: rotate key2, switch, rotate key1.
  - Agent keys: link to the existing docs.
  - **Webhook signing key: a code gap.** Rotating it without downtime needs the Resolver to
    sign with both keys during a rotation window (two `v1=` signatures) and receivers to
    accept either. That is a small feature with its own spec (spec 054, or the next free
    number). The runbook documents the current behaviour, which breaks every receiver, until
    the feature ships.
- **Scaling.**
  - Resolver sessions and instances, linking `docs/throughput-tuning.md`.
  - Service Bus Standard → Premium, which needs a new namespace (migration steps).
  - Cosmos RU and autoscale.
  - SQL tier changes.
  - Management plan size.
- **Incident playbooks:**
  - a Cosmos 429 storm;
  - SQL DTU or storage exhaustion (link the retention settings in `storage-providers.md`);
  - recovering parked outbox rows;
  - stuck `PendingHandoff` (`docs/pending-handoff.md`);
  - dead-letter queue growth;
  - Resolver down (the heartbeat page, the `servicehealth` container);
  - broker throttling.

## Not in this plan

These were confirmed by the review but belong elsewhere:

- Pipeline parity with the CLI (`--storage-provider`, `--alert-*`, `--platform-package`),
  `concurrency:` guards, Bicep what-if and post-deploy smoke tests.
- `nb` day-2 commands: `topology diff`, `infra what-if`, `doctor`, DLQ tools, SQL operator
  commands, `--dry-run`.
- A Resolver HTTP health endpoint, and plain-text Serilog in the Resolver.
- PII redaction in logs and span exception events.
- CodeQL/SAST/IaC scanning, SBOM and provenance, SHA-pinned Actions.
- Soak and chaos testing; remaining test gaps T4, T7 and T10.

## Verification

For every PR:

- `dotnet build src/NimBus.slnx -c Release`, plus the affected test projects;
- the PR 0 Bicep job;
- `npm --prefix website run build` when docs change;
- **in Azure:** a fresh deployment and an upgrade from the latest release into a scratch
  resource group, in both public and private network mode where the PR touches networking.
  Attach the what-if output for the upgrade.

Before calling the plan complete, check `/ready`, a sample publish → Resolver → WebApp round
trip, and that the alerts fire, by deliberately dead-lettering a message and stopping the
Resolver.
