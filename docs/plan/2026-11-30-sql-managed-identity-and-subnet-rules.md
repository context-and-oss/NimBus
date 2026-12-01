# Provisioned SQL: managed identity and no allow-all-Azure rule (security finding M6)

Task: AF-248, from the 2026-11-30 security review, finding M6. Design of record: Spec 048 §5.3
("Managed identity for provisioned SQL") and Step 4 of
`docs/plan/2026-11-14-spec-048-implementation-plan.md`, with the network states of Spec 034
§5.12–§5.13. Where the task description differs from those specs, the task wins (see its
"Decisions"): the allow-all rule goes away in every state, an existing Entra administrator is kept,
a user with a mismatched SID fails the run, and raw Bicep keeps the password path by default.

Scope: `--storage-provider sqlserver --sql-mode provision` only. Cosmos DB and external SQL are not
touched.

## 1. What changes

| Area | Change |
|---|---|
| `deploy/bicep/templates/azureSql.bicep` | `administrators` block (Entra admin, `azureADOnlyAuthentication`), admin login and password only while SQL authentication is on, no `AllowAllWindowsAzureIps` in any state, one `Microsoft.Sql/servers/virtualNetworkRules` per allowed subnet (service endpoint `Microsoft.Sql`, `ignoreMissingVnetServiceEndpoint: false`). |
| `deploy/bicep/deploy.core.bicep` | `sqlAppAuth` (`password` default, or `managed-identity`), `sqlEntraAdminObjectId`, `sqlEntraAdminLogin`, `sqlEntraAdminPrincipalType`, `sqlEntraOnly`, `managementSubnetId`. Public provisioned SQL requires `resolverSubnetId` and `managementSubnetId` (template validation `fail()`), passes both to `azureSql.bicep`, and integrates the Resolver with its subnet after the SQL module (and so its rules) exists. |
| `deploy/bicep/deploy.webapp.bicep` | `sqlAppAuth` (validates that a `managed-identity` string carries no password), WebApp integration whenever `managementSubnetId` is given. |
| `templates/roleAssignments.bicep` | The stale comment about the SQL login is corrected. |
| `nb infra apply`, `nb setup` | `--sql-entra-admin <object id>`, `--sql-entra-only`; admin login and password required only for an existing server with SQL authentication on; `--resolver-subnet-id` and `--webapp-subnet-id` accepted (and required) in public mode for provisioned SQL. |
| `InfrastructureDeployer` | Reads the SQL server state strictly, picks the Entra administrator, runs the stages of §3, runs the user step, writes the `nimbus-sql-auth` tag, removes the allow-all rule once the subnet path is ready, and turns SQL authentication off on request. |
| New `SqlServerState`, `SqlEntraAdmin`, `SqlUserStep`, `ISqlDatabaseConnector` | State reads, administrator choice (`oid` from the token, decoded locally), the user step and its network path, behind a seam so no test needs a database. |
| `NetworkSelection`, `NetworkIntent`, `PrivateNetworkCleanup` | Public-mode subnet rules and checks (service endpoint, region), recording of the two subnets in public mode, and no VNet-integration removal when a provisioned SQL deployment leaves private mode. |
| Docs | `docs/deployment.md`, `docs/private-networking.md`, `docs/cli.md`, `docs/storage-providers.md`, `docs/azure-requirements.md`, release notes (breaking for provisioned SQL in public mode). |

## 2. State read at the start of a run

Before any deployment, for provisioned SQL only:

1. **Server**: `az sql server list --resource-group <rg> --query "[?name=='<server>']"`. An empty
   array is "no server". A failed or unreadable answer stops the run with the `az` error.
2. **SQL authentication** (only when the server exists): `az sql server ad-only-auth get`. Its
   `azureAdOnlyAuthentication` decides "SQL authentication on/off". A failed or unreadable answer
   stops the run.
3. **Entra administrator** (only when the server exists): `az sql server ad-admin list`. A failure
   stops the run.
4. **Tag**: `nimbus-sql-auth` from the resource group (the tag read is already strict:
   `ResourceGroupTags.ReadAsync` throws).

Everything here runs before the first `az deployment` command, so a failed read changes nothing.

## 3. Stage order per server state

| State at the start of the run | Stages |
|---|---|
| A. No SQL server | core (`managed-identity`, `sqlEntraOnly=true`) → WebApp (`managed-identity`) → user step → tag |
| B. Server, SQL authentication on, tag absent | core (`password`, admin added) → WebApp (`password`) → user step → core (`managed-identity`) → WebApp (`managed-identity`) → tag |
| C. Server, SQL authentication on, tag `managed-identity` | core (`managed-identity`) → WebApp (`managed-identity`) → user step (verifies) |
| D. Server, SQL authentication off | core (`managed-identity`, `sqlEntraOnly=true`) → WebApp (`managed-identity`) → user step → tag if absent |

After the last WebApp deployment of every state: the allow-all removal of §5 (public state) or
the notice (private-transition), then `--sql-entra-only` (only when the tag said
`managed-identity` at the start), then the notice naming `--sql-entra-only` while an existing
server still accepts SQL logins.

**Resuming an interrupted run.** Every stage is idempotent and the tag is written last, only after
the user step has verified both users:

- A run of state A interrupted after the core deployment leaves a server with SQL authentication
  off and no tag: the rerun is state D (one `managed-identity` pass, user step, tag).
- A run of state B interrupted anywhere before the tag leaves SQL authentication on and no tag: the
  rerun is state B again. The `password` pass is harmless (the password still works), the user step
  finds the users and issues no `CREATE USER`, and the `managed-identity` pass follows.
- A run of state C or D interrupted after its deployments is the same state on the rerun.
- No `managed-identity` deployment starts on an existing password server before both users are
  verified.

## 4. The user step

1. Client ids from ARM, not Microsoft Graph: `az resource show --ids
   <site id>/providers/Microsoft.ManagedIdentity/identities/default --query properties.clientId`
   for the Resolver function app and the WebApp. No `az ad` command runs. (Live item 2 confirms the
   ARM source.)
2. Token: `az account get-access-token --resource https://database.windows.net/ --query accessToken`
   through `CaptureValueAsync`, which never echoes its output. The token is used for the SQL
   connection and is never written to output or logs.
3. For each app: look the user up in `sys.database_principals`; when absent,
   `CREATE USER [<app name>] WITH SID = 0x<Guid.ToByteArray() hex>, TYPE = E`; then
   `ALTER ROLE db_datareader|db_datawriter|db_ddladmin ADD MEMBER` (idempotent); then verify the
   user and its SID. A user of that name with a different SID, or one missing after the step,
   fails the run naming the user. Nothing removes other role memberships, and no other role is
   granted.
4. Errors: SQL error 18456 (login failed) or similar authentication refusals fail the run stating
   that the identity running `nb` must be the server's Entra administrator or a member of the
   administrator group.

**Network path of the user step.**

- Public and private-transition: at the start of the run, `nimbus-nb-*` firewall rules older than
  one hour are deleted (the timestamp is in the name). The step first connects; only when the
  server refuses the client's address (SQL error 40615, which names the address) does `nb` add
  `nimbus-nb-<yyyyMMddHHmmss UTC>` for that single address, retry, and delete the rule in a
  `finally`. No other firewall rule changes in this step.
- Private: before the step, `nb` checks that `pe-<server>-sqlserver` resolves to its private
  address (the existing pre-flight with `failOnMismatch`) and that a connection succeeds; it stops
  with a message otherwise. It adds no firewall rule.

## 5. App network path: no allow-all rule

- `azureSql.bicep` declares no `AllowAllWindowsAzureIps` in any state.
- Public state: both apps join customer subnets and the server admits exactly those two through
  virtual network rules. `--resolver-subnet-id` and `--webapp-subnet-id` are required (given or
  recorded in `nimbus-network-resolver-subnet` and `nimbus-network-webapp-subnet`), else the run is
  refused before any change, naming both options and `--network-mode private`. Each subnet is
  checked before any change: delegation (existing rule, including the app's region), the two
  differ, the `Microsoft.Sql` service endpoint, the VNet in the SQL server's region, plus the
  management plan SKU check of private mode. They stay refused in public mode for Cosmos DB and
  external SQL, with today's message.
- Existing public deployment: the incremental deployment keeps the rule already on the server, so
  the apps have a path while the passes add the subnet rules and the integration. After the last
  WebApp deployment `nb` reads each site's `virtualNetworkSubnetId` and the server's virtual network
  rules (`az sql server vnet-rule list`). When both sites are on their subnets and both rules are
  `Ready`, it deletes `AllowAllWindowsAzureIps`; otherwise it leaves the rule and fails naming what
  is missing. A rerun repeats the check. This does not depend on the identity move and deletes no
  other rule.
- Private-transition: unchanged except that the template no longer declares the rule; a rule
  already present stays until the switch to private and the run ends with a notice.
- Private: unchanged; the CLI deletes a leftover rule on the switch.
- Private → public with provisioned SQL: the cleanup keeps the apps' VNet integration (the public
  state needs it) and still deletes the private endpoints and DNS. The subnet checks run before any
  change, so subnets without the `Microsoft.Sql` service endpoint stop the switch.

## 6. Migration and rollback for an existing deployment

**Identity move (state B).** The next `nb infra apply` with the usual `--sql-admin-login` and
`NIMBUS_SQL_ADMIN_PASSWORD` adds the Entra administrator, creates the users, redeploys both apps
with the managed-identity strings (one restart each), and writes the tag. SQL authentication stays
on until the operator passes `--sql-entra-only` on a later run.

**Network move.** The same run needs the two subnets (with the `Microsoft.Sql` service endpoint and
outbound access to Service Bus, Entra ID, storage and Azure Monitor, for example a NAT gateway,
because the apps route all outbound traffic into them). The allow-all rule is removed only once both
apps are on their subnets and both rules are `Ready`.

**Rollback of the identity move** (while SQL authentication is still on): remove the
`nimbus-sql-auth` tag and redeploy with the released (previous) `nb`, or set both apps'
`SqlConnection` (and the WebApp's `NimBusIdentity__ConnectionString`) back to the password string
with `az webapp config appsettings set` / `az functionapp config appsettings set`. The users and the
Entra administrator can stay; they are harmless. After `--sql-entra-only`, first run
`az sql server ad-only-auth disable`.

**Rollback of the network move:** recreate the rule with
`az sql server firewall-rule create --name AllowAllWindowsAzureIps --start-ip-address 0.0.0.0
--end-ip-address 0.0.0.0` and redeploy with the previous `nb` (which declares it). Prefer
`--network-mode private` over restoring the rule.

## 7. Related hardening (decided, not implemented here)

| Item | Decision | Prerequisites | Risk |
|---|---|---|---|
| `disableLocalAuth` on Service Bus | Follow-up task; default stays as is. | An Entra path for `nb topology apply`, which reads `RootManageSharedAccessKey` today (`ServiceBusTopologyProvisioner`); adapters moved off SAS connection strings. | Breaks `nb topology apply` and every adapter that uses a SAS connection string. |
| `disableLocalAuth` on Cosmos DB | Follow-up task; can go first, as the apps already use RBAC. | Confirm the WebApp's control-plane container operations and `nb` use ARM/RBAC only; document the change for operators. | Stops key-based tools (Data Explorer with keys, scripts with account keys). |
| Narrow the Resolver's Service Bus role | Follow-up task. | Receiver on the Resolver subscription plus Sender; the subscription does not exist when the Bicep runs, so the assignment moves to `nb topology apply`; a live check that Functions scaling works without Manage rights. | A wrong scope stops the Resolver from receiving or scaling. |
| `publicNetworkAccess` default | Keep `Enabled` by default; private mode is the way to turn it off. | A NimBus-created VNet and Premium Service Bus for every deployment. | Turning it off by default breaks every public deployment and makes Premium mandatory. |

## 8. Tests (written first, `tests/NimBus.CommandLine.Tests`)

- `SqlManagedIdentityDeployerTests` (fake `IAzureCliRunner` with a stateful SQL fake and a fake
  `ISqlDatabaseConnector`): credentials per state; administrator choice (option, kept existing,
  token `oid` for a user and a service-principal token, token never in output); connection strings
  per `sqlAppAuth`; stage order for states A–D; interruption after each stage and a rerun; tag
  never written when the user step fails; strict state reads; `--sql-entra-only`; the
  `--sql-entra-only` notice.
- `SqlUserStepTests`: SID bytes, `CREATE USER` only when absent, roles, verification, mismatched
  SID, missing user, authentication refusal message, no `az ad`; temporary firewall rule added,
  used and removed on success and failure; stale `nimbus-nb-*` cleanup; private state adds no
  rule and stops when the endpoint does not resolve or connect.
- `SqlPublicNetworkTests`: subnets required in public mode for provisioned SQL (new and existing),
  delegation, service endpoint and region checks, subnet ids reach both deployments and are
  recorded, a rerun reuses them, allow-all deletion only when both sites and both rules are ready,
  private → public keeps the integration.
- Template text checks: `azureSql.bicep` has no `AllowAllWindowsAzureIps` and no `0.0.0.0`, has
  `virtualNetworkRules`, an `administrators` block with `azureADOnlyAuthentication`, and the admin
  login only while SQL authentication is on; `sqlAppAuth` defaults to `password` in both entry
  templates. `Sql_allow_all_azure_rule_exists_only_while_public_access_does` is replaced.
- Unchanged paths: Cosmos and external SQL issue no new `az sql` command and no `nimbus-sql-auth`
  tag, and still refuse the subnet options in public mode.

Verification: `dotnet build src/NimBus.slnx -c Release && dotnet test src/NimBus.slnx -c Release
--no-build && npm --prefix src/NimBus.WebApp/ClientApp run test:ci`, and
`npm --prefix website ci && npm --prefix website run build`.

## 9. Live validation checklist

Run from the feature branch by an operator with an Azure subscription, on temporary resource
groups in a non-production subscription, deleted afterwards. Install the branch build of `nb`
first:

```bash
dotnet pack src/NimBus.CommandLine -c Release -o ./artifacts
dotnet tool install --global --add-source ./artifacts nb --prerelease   # or: dotnet run --project src/NimBus.CommandLine --
```

Common setup for the public items (one VNet, two delegated subnets with the `Microsoft.Sql` service
endpoint and a NAT gateway for outbound access):

```bash
RG=rg-af248-live; LOC=westeurope
az group create -n $RG -l $LOC
az network vnet create -g $RG -n vnet-af248 --address-prefixes 10.42.0.0/16
az network public-ip create -g $RG -n pip-af248-nat --sku Standard
az network nat gateway create -g $RG -n nat-af248 --public-ip-addresses pip-af248-nat
az network vnet subnet create -g $RG --vnet-name vnet-af248 -n snet-resolver --address-prefixes 10.42.1.0/24 \
  --delegations Microsoft.App/environments --service-endpoints Microsoft.Sql --nat-gateway nat-af248
az network vnet subnet create -g $RG --vnet-name vnet-af248 -n snet-management --address-prefixes 10.42.2.0/24 \
  --delegations Microsoft.Web/serverFarms --service-endpoints Microsoft.Sql --nat-gateway nat-af248
RES_SUBNET=$(az network vnet subnet show -g $RG --vnet-name vnet-af248 -n snet-resolver --query id -o tsv)
WEB_SUBNET=$(az network vnet subnet show -g $RG --vnet-name vnet-af248 -n snet-management --query id -o tsv)
```

| # | Item | Commands | Result (date, who, branch commit, outcome) |
|---|---|---|---|
| 1 | New public deployment, Flex Consumption Resolver, provisioned SQL, two subnets: no SQL login and no allow-all rule; both apps connect with managed identity through the subnet rules; migrations run; a message is processed and shown in the WebApp. Confirms service endpoints from a Flex Consumption integration subnet. If it fails, the task is set to blocked with the finding. | `nb setup --solution-id af248 --environment dev --resource-group $RG --storage-provider sqlserver --sql-mode provision --resolver-plan FlexConsumption --resolver-subnet-id $RES_SUBNET --webapp-subnet-id $WEB_SUBNET`; `az sql server ad-only-auth get -g $RG -n sql-af248-dev` (expect `true`); `az sql server firewall-rule list -g $RG -s sql-af248-dev` (expect no `AllowAllWindowsAzureIps`); `az sql server vnet-rule list -g $RG -s sql-af248-dev` (two rules, `Ready`); `az functionapp config appsettings list -g $RG -n func-af248-dev-resolver --query "[?name=='SqlConnection'].value"` (expect `Authentication=Active Directory Managed Identity`, no password); send a message with Settings → Simulation and open it in the WebApp. | not run: waived by the operator on 2026-12-01 |
| 2 | Users by SID: `nb` run by a user and by a service principal that is the Entra administrator, with no Graph permission and no server identity; the ARM source of each app's client id. | As a user: item 1. As a service principal: `az login --service-principal -u <app id> -p <secret> --tenant <tenant>` (no Graph permission; `az sql server show -g $RG -n sql-af248-dev --query identity` is empty), then `nb infra apply ... --sql-entra-admin <sp object id>` on a second resource group; `az resource show --ids $(az functionapp show -g $RG -n func-af248-dev-resolver --query id -o tsv)/providers/Microsoft.ManagedIdentity/identities/default --query properties.clientId`; compare with `az ad sp show --id <principal id> --query appId` (operator check only); in the database: `SELECT name, sid, type FROM sys.database_principals WHERE type = 'E'`. | not run: waived by the operator on 2026-12-01 |
| 3 | Administrator's object id from the token's `oid`, for a user and a service principal. | `az account get-access-token --resource https://database.windows.net/ --query accessToken -o tsv \| cut -d. -f2 \| base64 -d` (read `oid`); `az sql server ad-admin list -g $RG -s sql-af248-dev --query "[].sid"` after a run without `--sql-entra-admin`; expect the two to match, for the user and for the service principal. | not run: waived by the operator on 2026-12-01 |
| 4 | Existing public password deployment created with the released `nb`, moved under Simulation traffic, interrupted after each stage and resumed: no failed or dead-lettered message; `managed-identity` strings deployed; tag written; allow-all rule deleted. | Released `nb`: `NIMBUS_SQL_ADMIN_PASSWORD=... nb setup ... --storage-provider sqlserver --sql-mode provision --sql-admin-login nimbusadmin`; start Simulation traffic; branch `nb`: `NIMBUS_SQL_ADMIN_PASSWORD=... nb infra apply ... --sql-admin-login nimbusadmin --resolver-subnet-id $RES_SUBNET --webapp-subnet-id $WEB_SUBNET`, interrupted (Ctrl+C) after each stage line (first core, first WebApp, user step, second core, second WebApp), rerun each time; then `az group show -n $RG --query tags` (expect `nimbus-sql-auth=managed-identity`), `az sql server firewall-rule list` (no `AllowAllWindowsAzureIps`), WebApp failed/dead-lettered counts zero. | not run: waived by the operator on 2026-12-01 |
| 5 | Temporary firewall rule: the refused-connection error carries the client address; the rule is added, used and removed. | From a machine outside the subnets, run item 1's `nb infra apply` again with `--verbose` output captured; expect the line naming `nimbus-nb-<timestamp>` and the client address; afterwards `az sql server firewall-rule list -g $RG -s sql-af248-dev --query "[?starts_with(name, 'nimbus-nb-')]"` is empty. | not run: waived by the operator on 2026-12-01 |
| 6 | `--sql-entra-only` on the moved server, and a later run that leaves SQL authentication off and needs no admin login or password. | On item 4's group: `nb infra apply ... --sql-entra-only` (with the password); `az sql server ad-only-auth get` (expect `true`); then `unset NIMBUS_SQL_ADMIN_PASSWORD; nb infra apply ...` without `--sql-admin-login` succeeds and `ad-only-auth get` is still `true`. | not run: waived by the operator on 2026-12-01 |

Results are recorded in the last column: date, who ran it, the branch commit, and `passed` or the
finding. A failed item is fixed and run again.

**Waiver (2026-12-01).** The operator decided on the task board that this change ships without the
live test deployment ("We can do without live testing"). No item above was run. The unverified
assumptions therefore remain open: that service endpoints work from a Flex Consumption integration
subnet (item 1), that `CREATE USER ... WITH SID ..., TYPE = E` succeeds without Graph permission or a
server identity (item 2), and that the staged move keeps an existing deployment connected throughout
(item 4). Run this checklist before relying on the change in production.

## 10. Release notes entry

The repository keeps no unreleased changelog: notes are written when a release is cut
(`docs/versioning.md#cutting-a-release`). The entry for this change, to copy into those notes:

- Highlights: `Improved provisioned Azure SQL deployments: the Resolver and the WebApp sign in with their managed identities, new servers accept no SQL login, and the allow-all-Azure firewall rule is gone.`
- Compatibility, marked **breaking for provisioned SQL deployments in public mode**: `nb infra apply` and `nb setup` with `--storage-provider sqlserver --sql-mode provision` now require `--resolver-subnet-id` and `--webapp-subnet-id` in public mode (subnets with the `Microsoft.Sql` service endpoint and outbound access), and the identity running `nb` must be the SQL server's Entra administrator. The next run on an existing deployment makes one extra deployment pass, restarts each app once and deletes `AllowAllWindowsAzureIps`. Raw `deploy.core.bicep` callers in public mode must pass `resolverSubnetId` and `managementSubnetId`. New options `--sql-entra-admin` and `--sql-entra-only`; new resource-group tag `nimbus-sql-auth`. No schema migration, topology change or wire change.
