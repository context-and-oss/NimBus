# Upgrading to 6.0.0

This page takes an installation from 5.x to 6.0.0. It has two readers: the **developer** of an
adapter or app that uses the `Akaule.NimBus.*` packages, and the **operator** who deploys the
Resolver and the WebApp. If you are both, work through it from top to bottom.

NimBus 6.0.0 removes the unversioned REST routes and deprecated .NET members, changes two defaults
(`SessionIdleTimeout` and alert-mail error text), hardens `nb` deployments, and tightens who may do
what in the WebApp. Topology and message format stay as they are.

## Who has to do what, at a glance

The last column has the number of the [search](#find-out-whether-you-are-affected) that finds it, and the
hits that need no change.

| Change | Affects | If you do nothing | Search, and hits to ignore |
|---|---|---|---|
| [The unversioned `/api/…` routes are gone](#rest-api-only-apiv1) | Scripts, monitors, gateway rules, Event Grid subscriptions, agent hosts | The call gets 404 | 1, 2. Ignore other systems' addresses, such as your own `/api/admin` |
| [The extension packages moved their routes](#hosts-of-the-identity-and-integration-intelligence-packages) | Your own apps that host Identity or Integration Intelligence | Their clients don't find the route | 3. Ignore an extension that is switched off; it serves no routes |
| [Deprecated members are removed](#removed-members) | Code that uses or implements them | The build fails | 4–8. Ignore: 4, `DeferredSequenceNumbers` in stored JSON; 5, calls with `from` and `to`; 6, triggers that also pass `ServiceBusMessageActions` on; 7, the call without a type argument that has a name only or a port second |
| [Store interfaces changed](#custom-stores-and-test-stores) | Custom message stores, some tests | The build fails, or behavior differs | 8. Ignore code that takes a store and calls none of the three heartbeat methods |
| [A SQL Server script is new](#sql-server-script-0039) | Hosts with `SchemaProvisioningMode.VerifyOnly` | The host does not start | 9 |
| [`SessionIdleTimeout` is 1 s, was 30 s](#sessionidletimeout-is-1-s) | Every Worker that does not set it | More throughput, more session accepts | 10 |
| [Two Bicep parameters are removed](#bicep-parameters-apikey-and-instrumentationkey) | Your own Bicep call, an old `nb` | The deployment fails | 11. Ignore the `instrumentationKey` output of Application Insights, and its use |
| [Each app names its endpoint in the AppHost](#aspire-each-app-names-its-endpoint) | AppHosts deployed with `aspire deploy` | Publish and deploy stop with an error | 12. Ignore references to other resources |
| [`Environment` decides who may purge](#set-environment-in-production) | Every installation (default is `dev`); `nb` deploy roles | Production named `dev` gets dev rules; `nb` stops on unreadable site | 13 |
| [Alert mail omits error text by default](#alert-mail-omits-error-text-by-default) | Installations with Resolver endpoint alert mail | Mails omit error text and link to NimBus | 17 |
| [SQL Server payload search matches payload only](#sql-server-payload-search-matches-the-event-payload-only) | SQL Server payload searches, `InMemoryMessageStore` tests | Error text no longer matches; raw quotes match as typed | 15 |
| [Entra ID sign-out lands on `/signed-out`](#entra-id-sign-out-lands-on-signed-out) | Entra ID WebApp installations | Sign-out redirect fails until `/signout-callback-oidc` is registered | 19 |
| [`nb` guards (`--create-network`, targets, catalog, plans)](#the-upgrade-step-by-step) | `nb infra apply`, `nb setup`, `nb topology apply`, `nb deploy apps` | Exit 1 on missing catalog, conflicting target, unreadable plan or mismatched network | 18 |
| [PII Reader, live updates, agents](#roles-and-settings-that-behave-differently) | WebApp users, API scripts, MCP agents | 403 (`ErrorTextSearchRequiresPiiReader` / `PayloadSearchRequiresPiiReader`), empty audit data, or redacted text | 14–16. Ignore blank filters and `PiiReader` callers |

## Before you start

- **From 5.15.1:** this page is written for this step. No infrastructure or topology change is required,
  unless you set `--environment-setting` for a production install with a development name or
  `--alert-mail-include-error-text true` for Resolver alert mail.
- **From 5.15.0:** the same step — 5.15.1 differs from 5.15.0 only in its `YamlDotNet` version.
- **From an older 5.x:** first do the actions of every release you skip; read the *Compatibility*
  section of each in the [release history](https://github.com/context-and-oss/NimBus/releases). Then do
  step 2 below. Without it a Cosmos DB installation from before 5.5.0 lacks the container for alert
  rules, one from before 5.8.0 the container for approval requests, and apps that use a managed identity
  cannot create them. If you can, go to 5.15.1 first and check that it runs.
- **A WebApp older than 4.12.0** does not serve `/api/v1`. Bring it to 5.15.1 first.
- **Did you ever run a version before 4.0.0?** Look at `legacyDeferredCount` in the session state of your
  sessions. It counts messages from that time that NimBus no longer processes. Decide what happens to them
  before you clear any state; the purge commands of `nb` remove them without processing them.
- **Write down** how you deploy: solution id, environment name, resource group, storage provider, and
  the package, version and feed of your platform catalog. You need all of them below.

## Find out whether you are affected

Run these searches in each repository that uses NimBus: adapters, AppHosts, deployment repositories
and scripts. They work in Bash and PowerShell. Where there is no `git`, such as a wiki or a pipeline
editor, search for the names in the patterns.

```bash
# 1 old routes
git grep -niwE 'api/(access-control|admin|agent|alert-rules|app|approvals|audits|auth|endpoint|event|event-types|failed|heartbeat|integration-intelligence|me|messages|metadata|metadatashort|metrics|monitor|storagehook)'
# 2 agent hosts
git grep -nE 'AddNimBusAgent|NimBus\.Agents'
# 3 hosts of the extension packages
git grep -nE 'AddNimBusIdentity|AddNimBusIntegrationIntelligence|NimBus\.Extensions\.(Identity|IntegrationIntelligence)'
# 4 removed names
git grep -nwE 'SendContinuationRequestToSelf|DeferredSequenceNumbers|NimBusServiceBusEmulatorHandle'
# 5 metrics methods
git grep -nwE 'Get(EndpointMetrics|EndpointLatencyMetrics|FailedMessageInsights|TimeSeriesMetrics|EventTypeTimeSeriesMetrics)'
# 6 Azure Functions triggers with session actions
git grep -nw 'ServiceBusSessionMessageActions'
# 7 emulator in an AppHost
git grep -nw 'AddNimBusServiceBusEmulator'
# 8 stores, adapters, controllers of your own
git grep -nwE 'INimBusMessageStore|IMetricsStore|IEndpointMetadataStore|IResponseService|IServiceBusAdapter|ISubscriberClient|AccountController|InMemoryMessageStore|SetHeartbeat|SweepTimedOutHeartbeats|EnableHeartbeatOnEndpoint'
# 9 SQL Server store and schema verification
git grep -nwE 'AddSqlServerMessageStore|VerifyOnly'
# 10 receivers
git grep -nwE 'AddNimBusReceiver|NimBusReceiverOptions|NimBusReceiverHostedService|SessionIdleTimeout'
# 11 Bicep parameters
git grep -nwE 'apiKey|instrumentationKey' -- '*.bicep' '*.bicepparam' '*.json' '*.yml' '*.yaml' '*.ps1' '*.sh'
# 12 AppHost, health checks, handoff clients
git grep -nwE 'AddNimBus|AddEndpoint|WithReference|WithServiceBus|WithAzureDeployment|AddServiceBusHealthCheck|AddNimBusHandoffClient|NIMBUS_TOOL_VERSION|NIMBUS_CLI_PATH'
# 13 environment name
git grep -nE '(^|[^A-Za-z])Environment[^A-Za-z]{0,3}[:=]|WithEnvironment\(.Environment.,|Deployment(:|__)Environment|param environment|environment=|--environment'
# 14 failed error-text search & alert-rule error-text filter (hits: callers need PiiReader)
git grep -nwE 'errorText|errorTextContains'
# 15 payload search (hits: non-blank payload needs PiiReader; SQL matches payload only)
git grep -nwE 'getByFilter|EventFilter|eventFilter'
# 16 hand-off reasons & the five PII-gated audit types (hits: need PiiReader, or use externalJobId)
git grep -nwE 'handoffReason|CompleteHandoff|FailHandoff|ResubmitWithChanges|Compose|SearchEvents'
# 17 alert mail options (hits: Resolver omits error text unless --alert-mail-include-error-text true)
git grep -nE 'IncludeErrorText|alert-mail-|alertMail'
# 18 starter network & topology connection strings (hits: --create-network reruns & topology target conflicts)
git grep -nE 'create-network|vnet-address-prefix|VnetAddressPrefix|AzureServiceBus_ConnectionString|sb-connection-string|(^| )-sbc\b'
# 19 Entra sign-out redirect (hits: explicit setting wins; unset now lands on /signed-out)
git grep -nw 'SignedOutRedirectUri'
```

**What a search cannot show:** a route that is built from parts, such as `baseUrl + "/api"`, and a value
that comes from a pipeline variable or a portal. So no hit is a good sign, not a proof. The compiler finds
every use of a removed member; for the rest, use the next section.

### Outside a repository

- **Who still calls the old routes?** When the WebApp's HTTP logs go to a Log Analytics workspace,
  this query lists the callers of the last 30 days, 5.x agent hosts and the 5.x Resolver included:

  ```kusto
  AppServiceHTTPLogs
  | where TimeGenerated > ago(30d)
  | where CsUriStem startswith "/api/" and CsUriStem !startswith "/api/v1/"
  | summarize calls = count(), last = max(TimeGenerated) by CsMethod, CsUriStem, UserAgent, CIp
  ```

- **Status monitors** often call `/api/app/stats`. Look in your monitoring product and in the
  availability tests of Application Insights.
- **Gateway rules** in Application Gateway, Front Door, API Management or a firewall can match on
  the path. Look for `/api/`.
- **Event Grid subscriptions** that call the WebApp, or something in front of it, are always made by
  hand; NimBus creates none. List them for every subscription and region you use, and for `global`:

  ```bash
  az eventgrid event-subscription list --location <region> \
    --query "[].{name:name, address:destination.endpointBaseUrl}" -o table
  ```

- **The environment name in force:** sign in to the WebApp and open
  `https://<webapp>/api/v1/app/stats`. `env` is the value it runs with, whatever set it. Check this for
  every installation.
- **Entra ID app registration:** keep the existing sign-in redirect URI
  (`https://<webapp-host>/.auth/login/aad/callback` for `nb auth entra`) and add
  `https://<webapp-host>/signout-callback-oidc` under Web redirect URIs.

## The upgrade, step by step

A WebApp from 4.12.0 on serves `/api/v1` next to the old routes. So the callers move first and the
WebApp last. Replace the values in the commands with your own.

1. **Update `nb`** and your copy of the Bicep templates, if you have one. Remove `apiKey` and
   `instrumentationKey` from your parameter files. `nb` before 5.9.0 cannot deploy the 6.0.0 templates.

   ```bash
   dotnet tool update --global Akaule.NimBus.CommandLine --version 6.0.0
   ```

2. **From 5.15.1 you can skip this step.** Run `nb infra apply` here only if you need
   `--environment-setting` (production deployed as `dev` or `development`), want to set
   `--alert-mail-include-error-text` through Bicep, or last applied infrastructure before 5.15.0.
   **Use `nb infra apply`, never `nb setup`** — `nb setup` also applies topology and deploys both apps,
   which breaks steps 3–7. Before running it, follow [Before you run `nb infra apply`](#before-you-run-nb-infra-apply).

   ```bash
   nb infra apply --solution-id acme --environment prod --resource-group rg-acme-prod --storage-provider cosmos
   ```

   Run `nb topology apply` only if you last applied topology before 5.15.0 (mandatory before 5.9.0, when
   forwarding rules changed). Repeat your previous topology options **except `--recreate-subscription`**:
   never carry it into an upgrade automatically, because recreating a subscription discards its queued,
   deferred and dead-lettered messages and session state (investigate any session mismatch first).

   ```bash
   nb topology apply --solution-id acme --environment prod --resource-group rg-acme-prod \
     --storage-provider cosmos --platform-package Acme.Contracts@1.4.0 --platform-feed <feed>
   ```

   Check `az account show` first. `nb topology apply` prints the Service Bus host (never a key) and stops
   with exit 1 if `-sbc` / `--sb-connection-string` or `AzureServiceBus_ConnectionString` meets any of
   `--solution-id`, `--environment`, `--resource-group`, `--service-bus-namespace-name` or
   `--resource-name-postfix`. Unset the variable for resource-group mode (which also creates Cosmos DB
   containers), or drop the target options. An empty `-sbc` beside complete resource-group options still
   works when the variable is unset.
3. **SQL Server with `VerifyOnly` in any host: [apply the new script](#sql-server-script-0039)** before you
   start the first 6.0.0 host.
4. **Move scripts, monitors, gateway rules and [Event Grid subscriptions](#event-grid) to `/api/v1`.**
   *Check:* each gets an answer from the running 5.x WebApp, without a `Deprecation` header.
5. **Upgrade the adapters.** Update all `Akaule.NimBus.*` packages of an app together, fix the
   [compile errors](#removed-members), decide on `SessionIdleTimeout`, and deploy.
   *Check:* the app receives, and its messages show as Completed.
6. **Upgrade the agent hosts** (`Akaule.NimBus.Agents`). *Check:* each agent receives and settles an event.
7. **Check [`Environment`](#set-environment-in-production)**, grant the
   [roles](#roles-in-the-webapp) people will need, and for Entra ID add the
   [sign-out redirect URI](#entra-id-sign-out-lands-on-signed-out).
8. **Deploy the Resolver and then the WebApp.** One command does both in that order:

   ```bash
   nb deploy apps --solution-id acme --environment prod --resource-group rg-acme-prod \
     --platform-package Acme.Contracts@1.4.0 --platform-feed <feed>
   ```

   When deploying the WebApp without `--platform-package` (or `--assembly` on `nb setup`), `nb` reads the
   live `NimBus__PlatformType` before changing Azure and stops with exit 1 if an own catalog is installed.
   Passing a package does not check that it matches the installed catalog; find the package id and version
   in the last deployment log (`Using platform` or `Staged the WebApp`; after `--assembly`, it names the
   assembly). Pass `--use-built-in-catalog` only to revert on purpose — it clears those settings and your
   catalog's PII masking. `--only resolver` is not guarded. Add `--platform <type>` if the package exposes
   more than one catalog.
   *Check:* the Endpoints page lists your endpoints, and a new message appears.
9. Reload open browser tabs and go through [After the upgrade](#after-the-upgrade).

### Before you run `nb infra apply`

Skip this subsection if you only update packages and run `nb deploy apps`.

- **Record first:** note the Resolver's app settings and both App Service plan sizes. If you export
  settings to a file, keep it outside the repository and any shared folder (it contains secrets) and
  delete it afterwards.
- **Pass again:** pass every `--alert-mail-*` and `--alert-webhook-*` option and their secret variables
  (`NIMBUS_ALERT_MAIL_SMTP_PASSWORD`, `NIMBUS_ALERT_WEBHOOK_SIGNING_KEY`). If alert mail must stay without
  error text across upgrade or rollback, pass `--alert-mail-include-error-text false` with the SMTP
  options.
- **What `nb` checks on the first run (in order):**
  1. WebApp existence and live `Environment` (keeps any non-dev value unless `--environment-setting` is
     passed; stops if existence cannot be determined, or if the value cannot be read and
     `--environment-setting` is omitted).
  2. Existing App Service plans: stops if resource discovery found the target plan in the resource group
     but SKU/tier lookup failed and `--management-plan-sku` / `--resolver-plan` is omitted. If resource
     discovery itself is incomplete (or a Resolver tier is unrecognized), pass both options explicitly
     (`--resolver-plan` picks `FlexConsumption` or `ElasticPremium`, not the `EP` size).
  3. `--create-network`: reuses recorded starter subnets without redeploying `deploy.network.bicep`;
     stops on non-starter or single subnets or a mismatched `--vnet-address-prefix`
     ([Starter network reruns](#starter-network-reruns)).
  4. Core then WebApp deploy: an existing WebApp keeps `EventGrid__WebhookKey`, `TicketLinkTemplate` and
     `RepositoryUrl`; on the Resolver, every setting the template does not write is replaced and a manual
     `EP2`/`EP3` plan returns to `EP1`.
- **Restore afterwards (also after a failed run):** put hand-set Resolver settings back
  (`EventGrid__WebhookKey`, `NimBus__Flow__*`, and any other manual settings), restore `EP2`/`EP3` if
  needed, and verify live notifications before reopening.
- **Raw Bicep:** pass `webAppExists = true` for an existing WebApp, `existingResolverContentShare` (the
  current `WEBSITE_CONTENTSHARE`) for an existing Elastic Premium Resolver, `environmentSetting` on every
  run, and your existing plan, storage and authentication inputs.

### Upgrading with `aspire deploy`

Skip this subsection if you do not deploy with Aspire.

1. Complete step 3 (`VerifyOnly`), step 4 (`/api/v1` callers) and step 7 (`Environment`, roles and Entra
   `/signout-callback-oidc`).
2. Upgrade agent hosts first against the running 5.15.1 WebApp, or stop new agent work and let in-flight
   handoffs settle before the WebApp changes (restart only upgraded agents): `aspire deploy` upgrades
   Resolver and WebApp before your own apps, and a cutover mid-handoff can publish results twice.
3. Name every app's endpoint in the AppHost, update packages, and clear `VnetAddressPrefix` if your
   starter network uses another range.
4. For an existing Entra installation, preserve administrator IDs with `AdminUserObjectIds` and
   `AdminGroupObjectIds` (or set `Auth = NimBusAzureAuthMode.None` to leave auth untouched); without them,
   `entra-auto` can overwrite the admin list with the signed-in deploy user. (The same applies to
   `nb setup --auth entra-auto` and `nb auth entra`: pass `--admin-user-oid` / `--admin-group-oid`, or
   `--auth none`.)
5. Follow [Before you run `nb infra apply`](#before-you-run-nb-infra-apply) for Resolver settings and plan
   sizes, then run `aspire deploy` and verify an existing site Owner can still sign in.

The `nb` version is the `version` argument of `AddNimBus`, else `NIMBUS_TOOL_VERSION`, else that of
`Akaule.NimBus.AspireHosting`; `NIMBUS_CLI_PATH` replaces the tool. With `SkipPlatformDeploy`, do steps 2
and 8 yourself (after upgrading or draining agent hosts).

### When only half is upgraded

`nb infra apply` updates infrastructure under the running apps; `nb topology apply` updates broker
topology (and Cosmos DB containers in resource-group mode). Packaged `nb deploy apps` and `nb setup`
deploy `nb`'s own release: `nb` 6.0.0 upgrades 5.15.1 apps, and `nb` 5.15.1 downgrades 6.0.0 apps. An
absent `NimBus__Alerts__Mail__IncludeErrorText` means `true` on a 5.15.1 Resolver and `false` on 6.0.0.

| Combination | What to expect |
|---|---|
| 5.15.1 and 6.0.0 adapters and Resolver together | They exchange messages; format and topology are the same |
| 6.0.0 agent host or Resolver, WebApp 4.12.0 to 5.x | Works; that WebApp serves `/api/v1`. A 6.0.0 Resolver omits error text in alert mail by default |
| 6.0.0 agent host, WebApp before 4.12.0 | The agent cannot subscribe, define its event types, receive, publish or settle |
| 5.x agent host, 6.0.0 WebApp | The same. Its events stay pending handoffs until the host is upgraded. An event that was in work when the WebApp changed may be handled again and publish its results twice |
| Resolver 5.x with WebApp 6.0.0, or 6.0.0 with one before 4.12.0 | Messages are handled; live notifications to the WebApp are not delivered |

Without live notifications the Flow page and the Monitor wall still refresh on their own. The
Heartbeat page and the health cards keep old values until the page is reloaded.

### Going back to 5.15.1

Roll back **applications only** — do not run 5.15.1 `nb setup`, `nb infra apply`, or a platform-deploying
`aspire deploy` (5.15.1 `setup` runs infrastructure first, overwrites `Environment` with the deployment
name, drops WebApp `EventGrid__WebhookKey` / `TicketLinkTemplate` / `RepositoryUrl`, and deploys Resolver
before WebApp).

1. Downgrade the CLI:

   ```bash
   dotnet tool update --global Akaule.NimBus.CommandLine --version 5.15.1 --allow-downgrade
   ```

2. Deploy the 5.15.1 WebApp first (5.x agents and scripts may still need old routes) using the step 8
   command with `--only webapp`. **`nb` 5.15.1 has no catalog guard, so you must pass `--platform-package`**
   (omitting it deploys the built-in catalog and clears your masking). Package a local catalog beforehand.
3. Deploy the 5.15.1 Resolver with `--only resolver`, and reload open browser tabs. If alert mail must
   keep omitting error text on 5.15.1, set `NimBus__Alerts__Mail__IncludeErrorText=false` explicitly
   before deploying (an absent setting means `true` on 5.15.1).
4. Upgraded adapters, agent hosts and scripts can stay, unless they use the new agent tools or
   `readConfiguration`, which 5.15.1 does not know and can drop from the saved policy. Keep a copy of the
   policy, and check what people and agents may do after going back and after upgrading again.

Leave the database as it is: 5.15.1 works with the new column, also with `VerifyOnly`. Do not delete
[old role assignments](#after-the-upgrade) before you are sure that you stay on 6.0.0.

## Each change

### REST API: only `/api/v1`

Every route is served under `/api/v1`. To migrate, insert `/v1` after `/api`; method, query, body,
authentication and answer stay the same.

```diff
- GET https://<webapp>/api/app/stats
+ GET https://<webapp>/api/v1/app/stats
```

**A missed caller** gets a 404 problem document with the detail `The REST API is served under /api/v1.
The unversioned /api routes were removed in NimBus 6.0.0.`

The packages of 6.0.0 have the new addresses, so agent hosts and the Resolver need no setting changed.
`NimBus:Flow:WebAppUrl` stays the base address, without a path.

A 5.x agent host logs `Agent loop iteration failed (consecutive errors: …)` as Error, with
`agent API -> 404` in the exception. A 5.x Resolver logs `WebApp storage-hook … returned …` only at
Debug.

`/health`, `/alive`, `/ready`, `/hubs/gridevents`, `/mcp`, `/login` and `/account/*` keep their
addresses.

#### Event Grid

The new address is `/api/v1/storagehook/cosmos/{endpointId}`, with the same webhook key. Event Grid
validates an address before it delivers to it, and the WebApp does not return the validation code.

- If a function, a Logic App or a gateway forwards the events, change the address there. The
  subscription itself stays.
- A subscription that calls the WebApp directly and uses the Event Grid schema needs
  [manual validation](https://learn.microsoft.com/en-us/azure/event-grid/end-point-validation-event-grid-events-schema):
  someone opens the `validationUrl` from the validation event within 10 minutes. The WebApp does not log
  that event, so put a forwarder in between that shows it or answers the validation.
- With the CloudEvents schema, Event Grid
  [asks with an `OPTIONS` request](https://learn.microsoft.com/en-us/azure/event-grid/end-point-validation-cloud-events-schema)
  instead. The WebApp does not answer it, so you need the forwarder.

Create the new subscription next to the old one. Delete the old one when the new one shows the
provisioning state `Succeeded` and successful deliveries.

#### Hosts of the Identity and Integration Intelligence packages

An app of your own that hosts `Akaule.NimBus.Extensions.Identity` or
`Akaule.NimBus.Extensions.IntegrationIntelligence` had no `/api/v1` form of these routes before:

| 5.x | 6.0.0 |
|---|---|
| `GET /api/auth/me` | `GET /api/v1/auth/me` |
| `POST /api/auth/logout` | `POST /api/v1/auth/logout` |
| `/api/integration-intelligence/…` | `/api/v1/integration-intelligence/…` |

No version serves both, so release the host and its clients together and reload open tabs. What an
old address answers depends on your host: with a single-page app it can be `index.html` with status
200, so test the sign-out as well as the sign-in.

### Removed members

A project that uses a removed member does not compile. If you build it with 5.15.1 first, the compiler
names each use with the warning `CS0618`. A class that only implements such a member need not get that
warning. An assembly that was built against 5.x and runs with 6.0.0 packages fails with
`MissingMethodException` or `TypeLoadException` instead, so rebuild everything that references NimBus,
shared libraries included.

| Removed | Use instead |
|---|---|
| `IMetricsStore`: `GetEndpointMetrics(from)`, `GetEndpointLatencyMetrics(from)`, `GetFailedMessageInsights(from)` | The overload with `(from, to)` |
| `IMetricsStore`: `GetTimeSeriesMetrics(from, …)`, `GetEventTypeTimeSeriesMetrics(from, …)` | The overload with `(from, to, …)` |
| `Handle(message, sessionActions, ct)` on `IServiceBusAdapter`, `ISubscriberClient` and their classes | `Handle(message, messageActions, sessionActions, ct)` |
| `IResponseService.SendContinuationRequestToSelf` | Nothing; NimBus no longer needs it |
| `SessionState.DeferredSequenceNumbers` | Nothing. The stored JSON keeps the member; see [What does not change](#what-does-not-change) |
| `AccountController` constructor without a logger | The one that ends with `ILogger<AccountController>` |
| `AddNimBusServiceBusEmulator<TProject>(name)`, `AddNimBusServiceBusEmulator(name, projectPath)` | `AddNimBusServiceBusEmulatorProject(name, projectPath)` |
| `NimBusServiceBusEmulatorHandle` | `NimBusServiceBusEmulatorProjectHandle`; its `Project` is an `IResourceBuilder<DotnetProjectResource>` |

Metrics take an end time, which is exclusive:

```diff
- var metrics = await store.GetEndpointMetrics(from);
+ var metrics = await store.GetEndpointMetrics(from, DateTime.UtcNow);
```

An Azure Functions trigger takes `ServiceBusMessageActions messageActions` as an extra parameter and
passes it on ([full example](azure-functions-hosting.md)):

```diff
- await _subscriber.Handle(message, sessionActions, ct);
+ await _subscriber.Handle(message, messageActions, sessionActions, ct);
```

An AppHost that runs the emulator from source names its project file.
`AddNimBusServiceBusEmulator(name, port, version)` stays:

```diff
- var emulator = builder.AddNimBusServiceBusEmulator<Projects.NimBus_ServiceBusEmulator>("servicebus");
+ var emulator = builder.AddNimBusServiceBusEmulatorProject("servicebus", "<path>/NimBus.ServiceBusEmulator.csproj");
```

### Custom stores and test stores

A class of your own that implements a NimBus interface gets `CS0535` for each missing member:

- **`IEndpointMetadataStore`** has the new
  `Task<bool> TrySetEndpointMetadata(EndpointMetadata endpointMetadata, string? expectedRevision)`.
  It writes only when the stored `EndpointMetadata.Revision` equals `expectedRevision`, with `null`
  for "create only when none is stored", and returns `false` otherwise. Your store fills `Revision`
  on every read and changes it on every write. The conformance suite in
  [`NimBus.Testing`](testing.md) covers it.
- **`IMetricsStore`**: the five methods with `from` and `to` no longer have a default body.
  Implement all five.
- **`IServiceBusAdapter`, `ISubscriberClient`, `IResponseService`**: delete the removed members.

These changes give no compile error:

- **Tests with `InMemoryMessageStore`:** the store now copies endpoint metadata on every read and write
  (save edits explicitly), and applies `EventFilter.Payload` (ignoring casing). A subclass that overrides
  `GetFailedEventsAcrossEndpoints` to change the error groups must override `GetFailedEventErrors` too.
  External stores running `MessageTrackingStoreConformanceTests` get a new payload-search conformance test.
  For every caller, a whitespace-only `EventFilter.Payload` term no longer filters results.
- **`SetHeartbeat` and `SweepTimedOutHeartbeats` of the Cosmos DB store** throw
  `StorageProviderTransientException` when all attempts lose to concurrent writes, no longer
  `CosmosException`. `EnableHeartbeatOnEndpoint` can still throw `CosmosException` then.

### SQL Server script `0039`

6.0.0 adds one script, `0039_EndpointMetadataRowVersion.sql`, which adds a column to the endpoint metadata
table. A host with the default `AutoApply` runs all pending scripts at start, so you have nothing to do;
its identity needs the right to change the schema, as before.

A host with `SchemaProvisioningMode.VerifyOnly` does not start while a script is pending. It fails with
`SQL Server schema is out of date. Run DbUp scripts via the deployment pipeline` and their names. Do not
run the SQL text by hand: it contains a placeholder for the schema name, and the store also checks its
journal table. Let the 6.0.0 package apply the scripts instead, from a small console app in your
pipeline that references `Akaule.NimBus.MessageStore.SqlServer` 6.0.0 and `Microsoft.Extensions.Hosting`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NimBus.Core.Extensions;
using NimBus.MessageStore.SqlServer;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddNimBus(nimbus => nimbus.AddSqlServerMessageStore(options =>
{
    options.ConnectionString = Environment.GetEnvironmentVariable("SqlConnection")!;
    options.Schema = "nimbus";   // the schema your hosts use
    options.ProvisioningMode = SchemaProvisioningMode.AutoApply;
}));

using var host = builder.Build();
await host.StartAsync();         // returns when all pending scripts are applied, or throws
await host.StopAsync();
```

See [Provisioning modes](storage-providers.md#provisioning-modes).

### `SessionIdleTimeout` is 1 s

`NimBusReceiverOptions.SessionIdleTimeout` is how long a Worker holds a session that has no more
messages. The default is 1 s; it was 30 s. Nothing fails and nothing is logged.

With many short sessions the Worker gets faster: 8 sessions and a fast handler make about 7 messages
per second instead of about 0.3. The cost is that it accepts sessions more often. Each accept is a
Service Bus operation, which the Standard tier bills and can throttle, and the systems behind your
handler get messages faster.

To keep the old value:

```csharp
services.AddNimBusReceiver(opts =>
{
    opts.TopicName = "BillingEndpoint";
    opts.SubscriptionName = "BillingEndpoint";
    opts.SessionIdleTimeout = TimeSpan.FromSeconds(30);
});
```

Azure Functions hosts take the value from `host.json` and do not change. Neither does the Resolver.
[Throughput tuning](throughput-tuning.md#sessionidletimeout) says when a longer time is right.

### Bicep parameters `apiKey` and `instrumentationKey`

`deploy.webapp.bicep` no longer has them; since 5.9.0 it ignored both. A `.bicepparam` file that
still sets one fails with `BCP259`; `az` with `--parameters apiKey=…` answers
`unrecognized template parameter 'apiKey'`. Remove the parameter; it needs no replacement, because
the WebApp reads Application Insights with its managed identity.

```diff
  param appInsightsAppId = '<app-insights-app-id>'
- param instrumentationKey = '<key>'
```

### Aspire: each app names its endpoint

`aspire deploy` gives each app its Service Bus roles on its own endpoint only, no longer on the
whole namespace. The AppHost therefore says which endpoint an app hosts, by the endpoint's id in your
platform catalog:

```diff
- nimbus.AddEndpoint("billing", "../Acme.Billing/Acme.Billing.csproj");
+ nimbus.AddEndpoint("billing", "../Acme.Billing/Acme.Billing.csproj", o => o.Endpoint("BillingEndpoint"));
```

`.WithReference(nimbus, o => o.Endpoint("BillingEndpoint"))` does the same for a resource you added
yourself. Call `Endpoint` once for each endpoint when an app hosts several, and keep an existing
`.Database()`: `o => o.Endpoint("BillingEndpoint").Database()`.

**A missed app** in a stack with Azure Service Bus stops `aspire publish` and `aspire deploy` with `'billing' does not say which NimBus
endpoint it hosts`. `aspire run` works without it. Also check:

- **The id:** at most 44 characters from `A–Z`, `a–z`, `0–9`, `.`, `-` and `_`, starting and ending with a
  letter or digit, and not `Resolver`, `Deferred` or `DeferredProcessor` in any casing. Another value throws `ArgumentException`.
- **`WithServiceBus`:** pass the resource that `AddAzureServiceBus` returned. A topic, queue, subscription
  or connection string made from it stops with `refers to the Azure Service Bus`. `nb setup` deploys to
  the namespace in `WithAzureDeployment`, so set `ServiceBusNamespaceName` and `ResourceGroup` there to
  match your own.
- **Health checks:** point `AddServiceBusHealthCheck` at [the app's own endpoint](sdk-api-reference.md#health-checks)
  (`o => { o.EntityPath = "BillingEndpoint"; o.SubscriptionName = "BillingEndpoint"; }`); by default it
  reads the Resolver's subscription and reports Unhealthy.
- **Handoffs of another endpoint** (`AddNimBusHandoffClient`) need Data Sender on that endpoint's topic.
  Your own topics and queues need roles that you assign.

[Service Bus roles per endpoint](building-adapters.md#service-bus-roles-per-endpoint) has the details.

### Alert mail omits error text by default

`AlertMailOptions.IncludeErrorText` defaults to `false` on the Resolver (was `true`): endpoint alert
mails omit the error text and link to NimBus instead. To include it again (cut to 500 characters, sent
unmasked), pass `--alert-mail-include-error-text true` on **every** `nb infra apply` or `nb setup` with
`--alert-mail-smtp-host` and `--alert-mail-from` (raw Bicep: `alertMailIncludeErrorText` on
`deploy.core.bicep`); setting it by hand on the Resolver is lost on the next deploy
([Mail alerts](notifications.md#mail-alerts)).

### SQL Server payload search matches the event payload only

Payload search on SQL Server matches `EventContent.EventJson` only, as on Cosmos DB; search failures by
error text on the **Failed** page (`errorText` on `POST /api/v1/failed/search`). Quotes and backslashes
match as typed (`"customer":"Northwind"`), terms are capped at 3,998 UTF-16 code units after escaping,
and malformed JSON rows are skipped ([Payload search](storage-providers.md#payload-search)).

### Entra ID sign-out lands on `/signed-out`

Before 6.0.0, an Entra-only sidebar showed no signed-in user or sign-out button, and
`/MicrosoftIdentity/Account/SignOut` returned to `/`, which immediately challenged for a new sign-in.
Now the sidebar shows the user and **Sign out**, landing on `/signed-out` unless
`AzureAd:SignedOutRedirectUri` is set (including `/`). Keep the existing sign-in redirect URI
(`https://<webapp-host>/.auth/login/aad/callback` for `nb auth entra`) and add
`https://<webapp-host>/signout-callback-oidc` as another Web redirect URI in the Entra app registration.
`GET /api/v1/me` adds optional `signInMode` (`identity`, `entra` or `localDevelopment`;
[Signing in and out](authentication.md#signing-in-and-out)).

### Starter network reruns

With `--create-network`, while both starter subnet tags (`nimbus-network-resolver-subnet`,
`nimbus-network-webapp-subnet`) exist on the resource group, `nb` reuses them and skips redeploying
`deploy.network.bicep` (so reruns do not repair, recreate or update the starter network). A rerun stops
if non-starter or single subnets are recorded, or if `--vnet-address-prefix` is not in the VNet's
address space (omit it on reruns; clear `VnetAddressPrefix` in Aspire) — even when `nimbus-network-mode`
is missing, which 5.15.1 accepted. To redeploy the template on purpose, remove both subnet tags and
rerun with the first run's `--vnet-address-prefix` (Azure may drop additions not in the template;
[Rerunning with `--create-network`](cli.md#rerunning-with---create-network)).

## Roles and settings that behave differently

### Set `Environment` in production

The WebApp's `Environment` setting names the installation. **It defaults to `dev` and must be set to the
real name, such as `prod`, in production.** It is not `ASPNETCORE_ENVIRONMENT`.

| The WebApp reads it to decide | Effect |
|---|---|
| Who may purge an endpoint | `dev` or `development`: site Owner or endpoint Owner. Any other name or none: site Owner only |
| Whether [traffic simulation](webapp-simulate.md) is allowed | Only names in `NimBus:Simulation:AllowedEnvironments` (`dev`, `development` by default); never `prod`, `production`, `prd` or `live` |
| Which principals an endpoint's role assignment script lists | Those your catalog lists for that name |
| Whether demo endpoints Alice, Bob and Charlie are listed | `dev` or `sbdev`: yes. Any other name: no |
| The name shown to users and agents | That name |

In 5.x an endpoint Owner could purge under names such as `test`; only `prod` and `stag` required a site
Owner. Now they get 404 with `Purging this endpoint requires a site Owner in this environment.`

**Live reading and `--environment-setting`.** `nb infra apply` and `nb setup` read the live `Environment`
value and keep any value other than `dev` or `development` (including hand-set ones); pass
`--environment-setting <name>` once to change it (`dev` on a non-dev install lasts one run). If `nb`
cannot tell whether the WebApp exists it stops even with the option; if only the value cannot be read,
pass `--environment-setting <value>`. Custom deploy roles need `Microsoft.Web/sites/read`,
`Microsoft.Web/sites/config/read` and `Microsoft.Web/sites/config/list/action` on the resource group
(Contributor has them; `nb deploy apps` uses the same for `NimBus__PlatformType`).

**Production deployed as `dev` or `development`:** update `nb` everywhere, then run `nb infra apply` or
`nb setup` once with `--environment-setting prod` (plus `--monitor-action-group` or
`--monitor-alert-email` on every run). Later `nb` runs keep `prod`. With raw Bicep, pass
`environmentSetting` to both `deploy.core.bicep` and `deploy.webapp.bicep` on **every** deployment. The
first run leaving `dev`/`development` restarts the WebApp, enforces site-Owner purge, blocks simulation,
hides Alice/Bob/Charlie (if leaving `dev`), removes `ASPNETCORE_DETAILEDERRORS` and
`ASPNETCORE_CAPTURESTARTUPERRORS`, invalidates open MCP action previews, and creates the 15 Azure Monitor
alert rules (13 with external SQL Server; pass `--monitor-alerts off` on every run to skip them).
Resource names and plan size still follow `--environment` ([Environment setting](deployment.md#environment-setting)).

### Roles in the WebApp

#### What needs PII Reader in 6.0.0

| What | Who is affected | Without PII Reader |
|---|---|---|
| Search failed messages by error text (`POST /api/v1/failed/search`, `/failed/histogram`, `/failed/error-groups`, Failed page) | Every role, including Owners | `403` (`ErrorTextSearchRequiresPiiReader`); Failed page shows a notice with **Clear error text**; `SearchEvents` audit holds `errorTextHash` |
| Search endpoint events by payload (`POST /api/v1/event/{endpointId}/getByFilter`, **Payload contains** on Endpoint page; Messages page unchanged) | Every role, including Owners, on every endpoint | `403` (`PayloadSearchRequiresPiiReader`); Endpoint page shows a notice with **Clear payload**; `SearchEvents` audit holds `payloadHash` |
| Alert rules with `errorTextContains` (preview, create, set/change filter, or change counting condition while keeping it — UI, REST, MCP) | Every role, including Owners (existing rules still evaluate; Owners can rename, toggle, edit timing/targets, delete or clear the filter) | `403` (`ErrorTextSearchRequiresPiiReader`) over REST; `[PermissionDenied]` with `ErrorTextSearchRequiresPiiReader` over MCP; UI disables input with **Clear** and hides preview |
| Audit data of `CompleteHandoff`, `FailHandoff`, `ResubmitWithChanges`, `Compose` and `SearchEvents` | Endpoint Owners and site Owners (UI, REST, MCP activity view) | Row stays visible with empty `data` (`-` in UI); MCP activity view omits `reason` for `CompleteHandoff`, `FailHandoff` and `ResubmitWithChanges` |
| Full error text, stack traces, log lines, `handoffReason`, and `[Sensitive]` payload values (including dictionary values) | Every role, including Owners (UI, REST and `/mcp`) | `[Sensitive]` values show as `***`, credentials as `[redacted]`, uncheckable text as `[REDACTED:unverified-text]`, unreadable payloads as `[REDACTED:invalid-json]`; edited resubmit with a leftover mask or unreadable payload gets `400` in WebApp (`[InvalidArgument]` over MCP for every caller) |
| **Copy endpoint data** (`POST /api/v1/admin/endpoint/{endpointId}/copy`) | Site Owners (needs both site Owner and PII Reader) | `403` |

A site Owner grants PII Reader under **Manage → Access Control** (`Owner` does not include it; see
[Authorization](authentication.md#authorization-storage-backed-roles)). **Agent API keys never hold PII
Reader**, so scripts or integrations that need these reads must use a role-bearing principal, omit the
restricted filter, or use `externalJobId` instead of parsing `handoffReason`.

- **Error text, hand-off reasons and error groups:** `[REDACTED:unverified-text]` appears when an event
  type is unknown or unclassifiable, stored messages are missing, a call exceeds 500 events (error texts
  before hand-off reasons), or scrubbing hits its time limit (1 s/search, 10 s shared per call).
  Unserialized `[Sensitive]` and unclassifiable members still count; to retire a `[Sensitive]` member,
  keep it public with `[Sensitive]`, keep its JSON name, and add `[JsonIgnore]` while stored payloads can
  hold it ([Authorization](authentication.md#authorization-storage-backed-roles)). Without PII Reader,
  Failed-page error groups can differ from 5.x (reload and discard saved keys/tokens), and alert-rule
  mails and webhooks omit the filter text and `errorText=` link
  ([Alert rules](notifications.md#alert-rules-alerts-tab)).
- **Dictionary masking:** `[Sensitive]` properties on dictionary value classes are followed for masking,
  redaction, error text and resubmit ([Sensitive data in an event](building-adapters.md#sensitive-data-in-an-event)
  lists shapes not followed).
- **Copy endpoint data target:** `AccountEndpoint` + `AccountKey` for a public Azure Cosmos DB host
  (`*.documents.azure.com`, `.us` or `.cn`) on port 443 only (`400` otherwise); for private endpoints use
  [`nb container copy`](cli.md#nb-container-copy).
- **Live updates (`/hubs/gridevents`):** requires Reader or higher on the site or any endpoint (`403`, or
  `401` without sign-in; service health needs a site role; PII Reader alone, agent keys and dashboard
  tokens do not count). Connections close on role loss and after 8 hours; Heartbeat needs a reload.

### Agents and API clients

- **Read configuration** is a new switch in **Settings → MCP access**. It is on, also in a policy you
  saved earlier. It lets the agent of a signed-in site Owner read access lists, platform settings and
  topology drift, and the agent of an endpoint Owner the access list of that endpoint, with the
  site-wide grants that apply to it. Agent keys and workloads may see the tools in the list, but every call is refused.
  `nimbus_get_endpoint_configuration`, also new, does not depend on the switch: a Reader of the endpoint
  can use it. A client that saves the policy over REST must copy `capabilities.readConfiguration` from the
  saved policy into the settings it sends. Leaving it out means on: where the switch was off, a save with
  `confirmWidening` turns it on, and one without gets 400 `ConfirmationRequired`.
- **Set up endpoints**, where it is already on, now also covers three tools that create, update and
  delete an endpoint's alert rules. They need the delegated scope `nimbus.setup` and the Owner role on the
  endpoint; setting, changing, or altering the counting condition with `errorTextContains` also needs
  PII Reader.
- **Alert rules over REST:** the audit entry is now written before the change. If it cannot be written, the
  answer is 503 and nothing changes. An audit entry alone does not prove that the change succeeded;
  look at the answer or at the rule.
- **Endpoint ownership:** when someone else changes the record at the same time,
  `POST /api/v1/metadata/{endpointId}` answers 409 and the agent tool `[StaleEndpoint]`. Read the record
  again, merge your change and repeat it.
- **Enabling or disabling an endpoint's subscription** can now fail after Service Bus has already changed,
  when the stored status loses to concurrent writes. Endpoint lists can then stay wrong, beyond their 30 s
  cache. Before you repeat the call, ask `GET /api/v1/endpoint/{endpointId}/subscriptionstatus`.

## After the upgrade

**Verify:**

1. `/ready` on the WebApp answers 200. `/api/v1/app/stats`, opened as a signed-in user, shows version
   6.0.0, your own catalog and the right `env`.
2. If `NimBus__Flow__WebAppUrl` or an Event Grid subscription is set up, the notifications arrive. The Flow
   page is no proof, because it also polls. Look in the WebApp's HTTP logs for `POST` with status 200 on
   each `/api/v1/storagehook/…` route you expect:

   ```kusto
   AppServiceHTTPLogs
   | where TimeGenerated > datetime(<cutover-utc>) and CsMethod == "POST"
   | where CsUriStem startswith "/api/v1/storagehook/"
   | summarize calls = count() by CsUriStem, ScStatus
   ```

3. Each agent has received and settled an event, and no event waits as a pending handoff for longer
   than usual.
4. An endpoint Reader sees live updates for that endpoint.
5. Resubmit a controlled test failure whose replay is safe, or an existing failure investigated and
   approved for replay, and follow it to Completed.
6. The query from [Outside a repository](#outside-a-repository) shows no new calls to old routes.
7. Service Bus operations and throttled requests stay in the range you expect with the shorter
   `SessionIdleTimeout`.
8. With Entra ID, signing out from the sidebar lands on `/signed-out` (or your configured
   `AzureAd:SignedOutRedirectUri`). With Resolver alert mail, confirm whether error text is omitted or
   opted in as intended.

**Clean up:**

- **Old role assignments.** `aspire deploy` with 5.14.0 or 5.15.x gave each app Data Sender and Data
  Receiver on the whole namespace. A new deployment does not remove them. Before deleting the old
  namespace grants, verify each app has **Data Sender** on its endpoint topic and **Data Receiver** on its
  four subscriptions (`{endpoint}`, `{endpoint}-reply`, `Deferred`, `DeferredProcessor`) — working traffic
  while the old grants remain is not proof. Once verified and you will not go back, delete the old
  assignments with the commands in [Service Bus roles per endpoint](building-adapters.md#service-bus-roles-per-endpoint)
  (leave the Resolver and WebApp roles) and confirm every app still sends and receives.
- **The old Application Insights API key**, if an early deployment created one:

  ```bash
  az monitor app-insights api-key delete --app <component> --resource-group <rg> --api-key management-app
  ```

## What does not change

- **Stored data:** messages, audits and settings stay. Script `0039` only adds a column.
- **Session state:** blocked sessions and messages that NimBus has deferred continue after the upgrade.
  The [parked messages from before 4.0.0](deferred-messages.md#legacy-service-bus-deferral-removed-in-v400)
  stay as they are, in 6.0.0 as in 5.x.
- **Topology:** 6.0.0 adds no topic, subscription or rule to those of 5.15.1.
- **Message format:** 5.15.1 and 6.0.0 apps exchange messages in both directions.
- **`/api/v1`:** paths and answers of a caller that already uses it stay the same, apart from the
  roles and status codes named above. The three `metrics/failed-insights` operations that are described as
  deprecated are still served.
