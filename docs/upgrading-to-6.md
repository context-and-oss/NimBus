# Upgrading to 6.0.0

This page takes an installation from 5.x to 6.0.0. It has two readers: the **developer** of an
adapter or app that uses the `Akaule.NimBus.*` packages, and the **operator** who deploys the
Resolver and the WebApp. If you are both, work through it from top to bottom.

NimBus 6.0.0 removes what 4.x and 5.x marked as deprecated, changes one default, and tightens who
may do what in the WebApp. Stored data, topology and message format stay as they are.

## Who has to do what, at a glance

| Change | Affects | If you do nothing |
|---|---|---|
| [The unversioned `/api/…` routes are gone](#rest-api-only-apiv1) | Scripts, monitors, gateway rules, Event Grid subscriptions, agent hosts, hosts of the Identity or Integration Intelligence package | The call gets 404 |
| [Deprecated members are removed](#removed-members) | Code that uses or implements them | The build fails |
| [`IEndpointMetadataStore` has a new member](#custom-stores-and-adapters) | Custom message stores | The build fails |
| [SQL Server script `0039`](#sql-server-script-0039) | Hosts that only verify the schema | The host does not start |
| [`SessionIdleTimeout` is 1 s, was 30 s](#sessionidletimeout-is-1-s) | Every Worker that does not set it | More throughput, more session accepts |
| [Two Bicep parameters are removed](#bicep-parameters-apikey-and-instrumentationkey) | Deployments with your own Bicep call or an old `nb` | The deployment fails |
| [Each app names its endpoint in the AppHost](#aspire-each-app-names-its-endpoint) | AppHosts deployed with `aspire deploy` | Publish and deploy stop with an error |
| [`Environment` decides who may purge](#set-environment-in-production) | Every installation; the default is `dev` | A production left at `dev` gets development rules |
| [Roles for live updates, copy and error text](#roles-and-settings-that-behave-differently) | WebApp users and agents | 403, or a placeholder instead of text |

## Before you start

- **Start from 5.15.0 if you can.** This page is written against 5.15.0. From 5.8.0 on, the
  compiler warns (`CS0618`) about every removed member and names the replacement if there is one.
- **From an older 5.x** you can go to 6.0.0 directly: nothing in the product requires a specific
  5.x first, and the SQL Server scripts of all skipped releases run in one go. You then also owe the
  actions of every release you skip; read the *Compatibility* section of each one in the
  [release history](https://github.com/context-and-oss/NimBus/releases).
- **If your topology was last applied by a version before 5.9.0,** run `nb topology apply` with the
  6.0.0 `nb` before you upgrade any app.
- **A WebApp older than 4.12.0** does not serve `/api/v1`. First bring it to a release from 4.12.0
  to 5.x and follow that release's own notes.
- **`nb` must be 5.9.0 or later** to deploy the 6.0.0 templates; use 6.0.0. Older versions pass a
  Bicep parameter that no longer exists.

## Find out whether you are affected

Run these searches in each repository that uses NimBus: adapters, AppHosts, deployment repositories
and scripts. They work in Bash and PowerShell. No hit means that change does not reach the repository.

```bash
# 1 old routes
git grep -nwE 'api/(access-control|admin|agent|alert-rules|app|approvals|audits|auth|endpoint|event|event-types|failed|heartbeat|integration-intelligence|me|messages|metadata|metadatashort|metrics|monitor|storagehook)'
# 2 removed names
git grep -nwE 'SendContinuationRequestToSelf|DeferredSequenceNumbers|NimBusServiceBusEmulatorHandle'
# 3 metrics methods
git grep -nwE 'Get(EndpointMetrics|EndpointLatencyMetrics|FailedMessageInsights|TimeSeriesMetrics|EventTypeTimeSeriesMetrics)'
# 4 Handle with session actions only
git grep -nwE 'Handle\([A-Za-z_.]+, *[A-Za-z_.]*[sS]ession[A-Za-z]*'
# 5 emulator from source
git grep -nE 'AddNimBusServiceBusEmulator(<|\([^),]+,)'
# 6 your own implementations
git grep -nwE '(class|record) .*(INimBusMessageStore|IMetricsStore|IEndpointMetadataStore|IResponseService|IServiceBusAdapter|ISubscriberClient)|new AccountController|: *AccountController'
# 7 receivers
git grep -nwE 'AddNimBusReceiver|SessionIdleTimeout'
# 8 Bicep parameters
git grep -nwE 'apiKey|instrumentationKey' -- '*.bicep' '*.bicepparam' '*.json' '*.yml' '*.yaml' '*.ps1' '*.sh'
# 9 AppHost endpoints and health checks
git grep -nE '\.AddEndpoint\(|WithReference\(nimbus|AddServiceBusHealthCheck\(\)'
# 10 hosts of the extension packages
git grep -nE 'AddNimBusIdentity|AddNimBusIntegrationIntelligence'
# 11 schema verification
git grep -nw 'VerifyOnly'
# 12 environment name
git grep -nE 'param environment|--environment|\.Environment = '
```

Where there is no `git`, such as a wiki or a pipeline editor, search for the words in the second column.

| # | Words | A hit means | Not affected |
|---|---|---|---|
| 1 | `/api/` without `v1` after it | [Insert `v1`](#rest-api-only-apiv1) | Another system's address, such as your own API with an `/api/admin` route |
| 2 | `SendContinuationRequestToSelf`, `DeferredSequenceNumbers`, `NimBusServiceBusEmulatorHandle` | [Remove or replace it](#removed-members) | Text and comments |
| 3 | `GetEndpointMetrics`, `GetEndpointLatencyMetrics`, `GetFailedMessageInsights`, `TimeSeriesMetrics` | A call with one `DateTime` [needs an end time](#removed-members) | A call with `from` and `to` |
| 4 | `Handle`, `ServiceBusSessionMessageActions` | Session actions as second argument: [pass the message actions too](#removed-members) | A `ServiceBusSessionReceiver` as second argument |
| 5 | `AddNimBusServiceBusEmulator` | `<TProject>` or a project path: [use the new method](#removed-members) | A port as second argument |
| 6 | The interface names, `AccountController` | Your class, test doubles included, [follows the interface](#custom-stores-and-adapters) | A class that only takes one in its constructor; an `AccountController` that gets a logger |
| 7 | `AddNimBusReceiver`, `SessionIdleTimeout` | A receiver without the setting [gets 1 s](#sessionidletimeout-is-1-s) | A receiver that sets it |
| 8 | `apiKey`, `instrumentationKey` | A value for `deploy.webapp.bicep`: [remove it](#bicep-parameters-apikey-and-instrumentationkey) | The `instrumentationKey` output of the Application Insights template; other products' keys |
| 9 | `AddEndpoint`, `WithReference(nimbus`, `AddServiceBusHealthCheck` | Without `.Endpoint("…")`: [name the endpoint](#aspire-each-app-names-its-endpoint), if you use `aspire deploy` | An AppHost that you only run locally |
| 10 | `AddNimBusIdentity`, `AddNimBusIntegrationIntelligence` | Your app serves these routes: [change its clients with it](#hosts-of-the-identity-and-integration-intelligence-packages) | – |
| 11 | `VerifyOnly` | Your pipeline [applies the SQL script](#sql-server-script-0039) | – |
| 12 | `environment`, `--environment` | Production under the name `dev`: [correct the setting](#set-environment-in-production) | Any other name |

Search 1 does not find a client that builds the path from parts, such as `baseUrl + "/api"`; also
search for the WebApp's host name. In search 9, use the name of your own variable instead of
`nimbus`.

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
- **Event Grid subscriptions** that call the WebApp are always made by hand; NimBus creates none:

  ```bash
  az eventgrid event-subscription list --location <region> \
    --query "[].{name:name, address:destination.endpointBaseUrl}" -o table
  ```

- **The `Environment` value in force** is an app setting of the WebApp:

  ```bash
  az webapp config appsettings list -g <resource-group> -n <webapp> \
    --query "[?name=='Environment'].value" -o tsv
  ```

  A signed-in user also sees it as `env` in the answer of `GET /api/v1/app/stats`. No value in the
  list means the built-in default, `dev`.

## The upgrade, step by step

A WebApp from 4.12.0 on serves `/api/v1` next to the old routes. So move every caller first and the
WebApp last. No step needs a topology change when you come from 5.9.0 or later.

1. **Move scripts, monitors, gateway rules and Event Grid subscriptions to `/api/v1`.**
   *Check:* each one gets an answer from the running 5.x WebApp, without a `Deprecation` header.
2. **Update `nb` to 6.0.0**, and your copy of the Bicep templates if you have one. Remove `apiKey`
   and `instrumentationKey` from your parameter files. *Check:* `dotnet tool list -g`.
3. **Upgrade the adapters.** Update all `Akaule.NimBus.*` packages of an app together, fix the
   [compile errors](#removed-members), decide on `SessionIdleTimeout`, and deploy.
   *Check:* the app receives, and its messages show as Completed.
4. **Upgrade the agent hosts** (`Akaule.NimBus.Agents`) to 6.0.0. *Check:* the agent receives an
   event.
5. **With `VerifyOnly`: run [script `0039`](#sql-server-script-0039)** from your pipeline.
6. **Correct [`Environment`](#set-environment-in-production)** where production runs as `dev`, and
   grant the [roles](#roles-and-settings-that-behave-differently) people will need.
7. **Deploy the Resolver, then the WebApp.** `nb deploy apps` does it in that order.
   *Check:* both start, and a new message appears on the Endpoints page.
8. Reload open browser tabs and go through [After the upgrade](#after-the-upgrade).

**With `aspire deploy`**, first name every app's endpoint and update the packages, then deploy. One
run upgrades the platform (Resolver and WebApp) *before* your own apps. A 5.x agent host in the same
AppHost therefore gets 404 until its own step has finished; its events wait and are handled then.

### When only half is upgraded

| Combination | What works | What does not |
|---|---|---|
| 6.0.0 adapter, 5.x platform | Everything | – |
| 5.x adapter, 6.0.0 platform | Everything | – |
| 6.0.0 agent host or Resolver, WebApp 4.12.0 to 5.x | Everything | – |
| 6.0.0 agent host, WebApp before 4.12.0 | – | The agent receives and settles nothing |
| 6.0.0 Resolver, WebApp before 4.12.0 | Message handling | Live notifications to the WebApp |
| 5.x agent host, 6.0.0 WebApp | Events wait as pending handoffs; none is lost | The agent receives and settles nothing |
| 5.x Resolver, 6.0.0 WebApp | Message handling | Live notifications to the WebApp |

Without live notifications the Flow page and the Monitor wall still refresh on their own. The
Heartbeat page and the health cards keep old values until the page is reloaded.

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

| Caller | Change |
|---|---|
| Hand-made Event Grid subscription | Address `/api/v1/storagehook/cosmos/{endpointId}`; keep the webhook key |
| Agent host | Upgrade `Akaule.NimBus.Agents` to 6.0.0; the package has the new addresses |
| Resolver | Deploy 6.0.0; `NimBus:Flow:WebAppUrl` stays the base address, without a path |

A 5.x agent host logs `Agent loop iteration failed (consecutive errors: …)` as Error, with
`agent API -> 404` in the exception. A 5.x Resolver logs `WebApp storage-hook … returned …` only at
Debug.

`/health`, `/alive`, `/ready`, `/hubs/gridevents`, `/mcp`, `/login` and `/account/*` keep their
addresses.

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

A project that uses a removed member does not compile. An assembly that was built against 5.x and
runs with 6.0.0 packages fails with `MissingMethodException` or `TypeLoadException` instead, so
rebuild everything that references NimBus, shared libraries included.

| Removed | Use instead |
|---|---|
| `IMetricsStore`: `GetEndpointMetrics(from)`, `GetEndpointLatencyMetrics(from)`, `GetFailedMessageInsights(from)` | The overload with `(from, to)` |
| `IMetricsStore`: `GetTimeSeriesMetrics(from, …)`, `GetEventTypeTimeSeriesMetrics(from, …)` | The overload with `(from, to, …)` |
| `Handle(message, sessionActions, ct)` on `IServiceBusAdapter`, `ISubscriberClient` and their classes | `Handle(message, messageActions, sessionActions, ct)` |
| `IResponseService.SendContinuationRequestToSelf` | Nothing; NimBus no longer needs it |
| `SessionState.DeferredSequenceNumbers` | Nothing; NimBus still drains stored values |
| `AccountController` constructor without a logger | The one that ends with `ILogger<AccountController>` |
| `AddNimBusServiceBusEmulator<TProject>(name)`, `AddNimBusServiceBusEmulator(name, projectPath)` | `AddNimBusServiceBusEmulatorProject(name, projectPath)` |
| `NimBusServiceBusEmulatorHandle` | `NimBusServiceBusEmulatorProjectHandle` |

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

### Custom stores and adapters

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

Code that catches `CosmosException` around `SetHeartbeat` of the Cosmos DB store: when all
attempts lose to concurrent writes, the store now throws `StorageProviderTransientException`.

### SQL Server script `0039`

`0039_EndpointMetadataRowVersion.sql` adds a `RowVersion` column to the endpoint metadata table. The
Resolver, the WebApp and every host with the default `AutoApply` run it at start. NimBus 5.15.0
works with the new column, so a component that is not upgraded yet keeps running.

A host with `SchemaProvisioningMode.VerifyOnly` does not start until your pipeline has applied the
script. It fails with `SQL Server schema is out of date. Run DbUp scripts via the deployment pipeline`
and the names of the pending scripts. See [Provisioning modes](storage-providers.md#provisioning-modes).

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

Azure Functions hosts, the Resolver among them, take the value from `host.json` and do not change.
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
yourself. Call `Endpoint` once for each endpoint when an app hosts several.

**A missed app** stops `aspire publish` and `aspire deploy` with `'billing' does not say which NimBus
endpoint it hosts`. `aspire run` works without it. Three kinds of app need more than this:

- One with `AddServiceBusHealthCheck()`: point the check at
  [its own endpoint](sdk-api-reference.md#health-checks), or it reports Unhealthy.
- One that settles another endpoint's handoffs: it needs Data Sender on that endpoint's topic.
- One that uses topics or queues of your own: assign those roles yourself.

[Service Bus roles per endpoint](building-adapters.md#service-bus-roles-per-endpoint) has the details.

## Roles and settings that behave differently

### Set `Environment` in production

The WebApp's `Environment` setting is a name for the installation. **It defaults to `dev` and must be
set to the real name, such as `prod`, in production.** It is not `ASPNETCORE_ENVIRONMENT`.

| The WebApp reads it to decide | `dev` or `development` | Any other name |
|---|---|---|
| Who may purge an endpoint | A site Owner or an Owner of that endpoint | A site Owner only |
| Whether [traffic simulation](webapp-simulate.md) can be used, once it is switched on | Yes | Only if listed in `NimBus:Simulation:AllowedEnvironments`; never for `prod`, `production`, `prd` or `live` |
| Whether demo endpoints named Alice, Bob and Charlie are listed | `dev`: yes; `development`: no | No (`sbdev`: yes) |
| The name shown in the WebApp, on the Monitor wall and to agents | That name | That name |

New for endpoint Owners: under any name other than `dev` and `development`, `test` for example, a
site Owner has to purge for them. They get 404 with `Purging this endpoint requires a site Owner in
this environment.`, and the attempt is audited.

**Where to set it:**

| Deployed with | Set |
|---|---|
| `nb setup`, `nb infra apply` | `--environment prod` |
| Bicep | parameter `environment` of both templates; the default is `dev` |
| `aspire deploy` | `.WithAzureDeployment(o => o.Environment = "prod")`; the default comes from the Aspire environment |
| Your own host or container | environment variable `Environment` on the WebApp |

**An installation that was deployed as `dev` and serves production needs another way.** The `nb`
option and the Bicep parameter are also part of every resource name. With another value, the next
deployment creates new resources instead of changing the installation you have. Leave the deployment
name as it is and correct the setting on the WebApp itself:

```bash
az webapp config appsettings set -g <resource-group> -n <webapp> --settings Environment=prod
```

The WebApp restarts. **Every later `nb infra apply`, `nb setup`, `aspire deploy` or deployment of
`deploy.webapp.bicep` writes the deployment name back, so set it again after each one** and check it
with the command [above](#outside-a-repository). `nb deploy apps` leaves it alone.

The templates also derive defaults from the deployment name, which the app setting does not reach. For
`dev` and `development` they create no Azure Monitor alert rules, choose plan size B1 for a new
installation, and switch on `ASPNETCORE_DETAILEDERRORS` and `ASPNETCORE_CAPTURESTARTUPERRORS`. For
production, turn the alert rules on (`--monitor-alerts on`, or `monitorAlerts=on` in both templates)
and check the plan size.

### Roles in the WebApp

| What | Who can use it in 6.0.0 | Everyone else |
|---|---|---|
| Live updates (`/hubs/gridevents`) | Reader or higher, on the site or on at least one endpoint. Each user gets the updates of the endpoints they can read; service health needs a role on the site | 403, or 401 without sign-in |
| **Copy endpoint data** | A site Owner who also has PII Reader | 403 |
| Full error text, stack traces and log lines | PII Reader | Redacted text |

Grant roles under **Settings → Access Control**; see
[Authorization](authentication.md#authorization-storage-backed-roles).

- **Live updates:** PII Reader alone, agent keys and dashboard tokens do not count. A connection closes
  when the user loses their last role, and after 8 hours. The Flow page and the Monitor wall go on by
  polling; reload other pages.
- **Copy endpoint data** takes a connection string with `AccountEndpoint` and `AccountKey` only, for a
  public Azure Cosmos DB address (`*.documents.azure.com`, `.us` or `.cn`) on port 443. Another target
  gets 400 with the reason. For an account behind a private endpoint, run
  [`nb container copy`](cli.md#nb-container-copy) from a machine that reaches the target.
- **Error text** shows `***` for values of `[Sensitive]` members and `[redacted]` for credentials.
  Where NimBus cannot check a text, it shows `[REDACTED:unverified-text]`: the event type is unknown,
  the payload is not stored or not readable, or the list has more than 500 events. Agents on `/mcp`
  see the same. One harmless kind of message is withheld as well: a credential name in quotes directly
  before a colon, such as `Missing required header 'Authorization': no header was supplied.`

### Agents and alert rules

- **Read configuration** is a new switch in **Settings → MCP access**, and it is on, also in a policy
  you saved earlier. It lets the agent of a signed-in site Owner list access, platform settings and
  topology drift. Agent keys and workloads never get these tools. Switch it off if you do not want it.
- **Set up endpoints**, where it is already on, now includes three tools that create, update and
  delete an endpoint's alert rules, for the agent of an Owner of that endpoint.
- **Alert rules over REST:** create, update and delete answer 503 and change nothing when the audit
  entry cannot be written. Try again later.
- **Endpoint ownership over REST:** `POST /api/v1/metadata/{endpointId}` answers 409 when someone
  else changed the record at the same time. Read it again and repeat the change.

## After the upgrade

**Verify:**

1. `/ready` on the WebApp answers 200, and `GET /api/v1/app/stats` as a signed-in user shows the
   right `env`.
2. The Resolver's notifications arrive: open the Flow page and send a message; it moves within
   seconds. A hand-made Event Grid subscription shows successful deliveries in its metrics.
3. Each agent has received and settled an event, and no event waits as a pending handoff for longer
   than usual.
4. An endpoint Reader sees live updates for that endpoint.
5. Resubmit one failed message and follow it to Completed.
6. The query from [Outside a repository](#outside-a-repository) shows no new calls to old routes.
7. Service Bus operations and throttled requests stay in the range you expect with the shorter
   `SessionIdleTimeout`.

**Clean up:**

- **Old role assignments.** `aspire deploy` with 5.14.0 or 5.15.0 gave each app Data Sender and Data
  Receiver on the whole namespace. A new deployment does not remove them. Once the apps send and
  receive with their new roles, delete the old assignments with the commands in
  [Service Bus roles per endpoint](building-adapters.md#service-bus-roles-per-endpoint). Leave the
  roles of the Resolver and the WebApp.
- **The old Application Insights API key**, if an early deployment created one:

  ```bash
  az monitor app-insights api-key delete --app <component> --resource-group <rg> --api-key management-app
  ```

## What does not change

- **Stored data:** messages, audits and settings stay. Script `0039` only adds a column.
- **Session state:** sessions that are blocked or have deferred messages continue after the upgrade.
- **Topology:** 6.0.0 adds no topic, subscription or rule to those of 5.15.0.
- **Message format:** 5.x and 6.0.0 apps exchange messages in both directions.
- **`/api/v1`:** paths and answers of a caller that already uses it stay the same, apart from the
  roles and status codes named above.
