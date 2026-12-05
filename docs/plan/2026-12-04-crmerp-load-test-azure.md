# CrmErpDemo load testing on Azure (PR 3)

Status: Step 1 (the code) is written on `feat/crmerp-load-test-azure`; nothing has been deployed.
Steps 2 and 3 do not run without a go-ahead, because they cost money.
It details "PR 3: Azure numbers" of
[the load-test plan](2026-11-30-crmerp-load-test.md). PR 1 (#526) and PR 2 (#534) are merged.

Decided 2026-12-04, in this order:

- The load test gets **a setup of its own, in a new resource group**. Running it in the existing
  deployed demo was considered and rejected. That would have meant redeploying a live demo with
  other settings, load-test rows in its databases (Basic tier, 2 GB each), a tool whose `reset`
  deletes every business row, and an ops agent that watches that deployment and acts on failed
  messages. A setup of its own has none of that and is deleted when the runs are done.
- The runs use **Service Bus Standard only**. Premium is out of this PR, and its deploy
  parameters, written first, were removed again.
- The owner **deploys from their own machine and runs the tool from it**, in `swedencentral`,
  under a budget of $50 with an alert at $25. Cosmos DB stays out.

## Goal

Measured numbers for NimBus on Azure Service Bus, to put next to the starting points in
[docs/throughput-tuning.md](../throughput-tuning.md). The emulator baselines compare settings
with each other. They say nothing about a real namespace: its network, its throttling, its
tier. PR 3 answers, for Service Bus Standard, the tier the demo deploys:

1. What rate does the pipeline path sustain, and which component stops it?
2. What is the latency at a sustained rate?
3. Does the session formula predict a receiver's ceiling on Azure as it did on the emulator?
4. What does the round trip sustain with the demo's APIs and databases on the path?

## What the research found

**The demo deploys with `aspire deploy`** to Container Apps
(`samples/CrmErpDemo/README.md`, "Deploy to Azure"). In publish mode the AppHost provisions:

| Resource | As the AppHost deploys it |
|---|---|
| Service Bus | Standard, local auth disabled; every app signs in with its managed identity |
| Azure SQL | three databases (`crm`, `erp`, `nimbus`) on Basic: 5 DTU and 2 GB each |
| crm-api, erp-api, crm-adapter, hubs, nimbus-ops, agent zone, partner-portal | Container Apps pinned to one replica (`PinToOneReplica`) |
| resolver, erp-adapter, dataplatform-adapter | Functions projects on Container Apps (`kind: functionapp`), at least one replica and no ceiling of their own, so the platform scales them up to 10 |
| provisioner | a Container Apps job, started by hand after a deploy |
| telemetry | one Application Insights resource, with no ingestion cap set by the AppHost |

No app has a size of its own, so each replica gets the Container Apps default of 0.5 vCPU and
1 GiB. These facts are read from the templates `aspire publish` writes, which needs no Azure
access.

**The load-test switch refuses to publish.** `Program.cs` throws when `NIMBUS_LOADTEST` is set in
publish mode, so an Azure deployment has no load-test routes and the tool refuses it. Lifting
that is the first piece of work.

**The switch's settings travel as environment variables**, so they need no new mechanism in
Azure: `AzureFunctionsJobHost__extensions__serviceBus__*` for the Functions apps, `Receiver__*`
and `Outbox__*` for the others, `LoadTest__*` for the routes and the catalog.

**The tool's `azure` profile exists and has never met Azure.** It reads the three URLs, the demo
service key, a dashboard token and the namespace from user-secrets or environment variables, and
signs in to Service Bus with `DefaultAzureCredential`. The namespace has no keys, so the tool's
identity needs the Azure Service Bus Data Owner role. On the pipeline path the tool's publisher
and sink use the same identity.

**What the emulator baselines say to look at.** At the `tuned` settings the Resolver, not the
sink, limited the pipeline path (16 messages per second sustained, 24 not). The Resolver handled a
hot session at about 3.5 messages per second. The emulator's limit of 255 AMQP links per
connection stopped a receiver with 128 sessions; Azure's limit is 4999.

**Basic SQL will be the limit before Service Bus is.** 5 DTU is sized for a demo nobody is
using. Every pipeline message costs the Resolver two writes to the `nimbus` database. A run on
Basic measures the database tier, so the main runs need a larger one.

**This VM can publish but not deploy.** It is a `Standard_D4s_v5` in `swedencentral`, the region
the README names as known to work. It has Docker, the .NET SDK and the Aspire CLI (in the NuGet
cache, version 17.0.0), which is enough for `aspire publish`. It has no Azure CLI and no Azure
sign-in. It is shared with other work.

**An existing demo deployment is live**, from the same AppHost, and must not be touched. Aspire
keeps deployment state on the machine that deploys, per AppHost path and environment name
(`aspire deploy -e <name>`, default `Production`). This VM holds no deployment state at all, so a
deploy from here cannot reach the demo's. Every resource name in the templates is derived from
the resource group's id, so two deployments cannot collide by name either.

## Decisions

1. **A new resource group.** `rg-crmerp-loadtest`: a complete deployment of the demo with its
   own namespace, databases, registry, Container Apps environment and telemetry, deleted whole
   when the runs are done. Nothing is shared with the existing demo: not its resource group, not
   its deployment state, not its ops agent. The new deployment has no ops agent, and gets no
   enrichment-agent key and no Anthropic key, so the enrichment agent only logs 401s.

2. **A separate Aspire environment name for the deploys** (`-e loadtest`), so the load-test
   deployment state cannot be confused with the demo's on a machine that holds both. Every deploy
   command also names its resource group.

3. **The switch may publish, and stays explicit.** `NIMBUS_LOADTEST=true` on `aspire deploy`
   does what it does locally: the load-test routes, the preset and overrides, the load-test
   catalog on the provisioner job and nimbus-ops, partner leads off. It still refuses to combine
   with `E2E:Enabled`. A deploy without the switch produces exactly what it produces today; a
   test holds that.

4. **Deploy parameters, read only with the switch.** Defaults keep today's shape, so a load-test
   deployment with no parameters differs from the demo only by the switch itself.

   | Parameter (AppHost configuration) | Default | What it sets |
   |---|---|---|
   | `LoadTest:Sql:Sku` | `Basic` | the service objective of the `crm` and `erp` databases, such as `S3` |
   | `LoadTest:Sql:NimbusSku` | the value above | the `nimbus` database alone, where the Resolver writes |
   | `LoadTest:<App>:Replicas` | 1; the Functions apps scale by themselves | replicas as `N` or `min-max`, for crm-adapter, the hubs and the three Functions apps |
   | `LoadTest:<App>:Cpu` | 0.5 | vCPUs per replica for those five and for crm-api, erp-api and nimbus-ops; memory follows at 2 GiB per vCPU |
   | `LoadTest:Apps:Cpu` | 0.5 | the same for every app |
   | `LoadTest:Telemetry:DailyCapGb` | 5 | the telemetry workspace's daily ingestion cap |

   The names follow the overrides that exist (`LoadTest:Resolver:MaxConcurrentSessions`). The
   first draft had `LoadTest:Replicas:*` and a CPU and memory pair for the two APIs only. Every
   app gets the size parameter because every app has half a core: without it the answer to "what
   stops it" would be that half core, whichever app it belonged to. crm-api, erp-api and
   nimbus-ops stay at one replica, because they keep state in memory, and refuse a `Replicas`.

5. **The environment says what it is.** Under the switch nimbus-ops gets `Environment=loadtest`.
   The tool's production guard reads that name from the Monitor feed, and every report shows it.
   The same setting feeds the WebApp's simulation policy, which allows `dev` and `development`
   only, and labels the operator MCP answers. Neither matters to a load test.

6. **The tool runs from the owner's machine, outside Azure.** That costs nothing and needs no
   runner VM, and it has two consequences the results must state:
   - On the pipeline path the latency is measured in the tool, so it includes the network between
     that machine and `swedencentral`, twice (publish and receive). The sustained rates and the
     drain rates do not depend on it; the latency percentiles do, by a few tens of milliseconds.
     The results page names where the tool ran.
   - The tool reaches Service Bus over AMQP on port 5671, which some networks block. The profile
     has `ServiceBusTransport=websockets` for that (port 443).

   The tool signs in with the account from `az login`, which needs Azure Service Bus Data Owner
   on the namespace. Send lag marks a run the machine could not keep up with as invalid.

7. **Secrets stay out of files.** The service key and the dashboard token go into the tool's
   user-secrets on the owner's machine, as the profile already expects. The
   dashboard token is issued in the load-test nimbus-ops. Nothing is committed, and no report
   contains either. Both die with the resource group.

8. **One deployment, on Service Bus Standard.** The namespace is the demo's, unchanged; no
   parameter reaches it.

9. **Database tier.** The main runs use `S3` (100 DTU) for all three databases. One short
   pipeline ramp runs on Basic first, to record what the deployment as shipped sustains and to
   show the database as the limit. Each run's peak DTU percentage is read from Azure Monitor
   (`az monitor metrics list`) for its time window and recorded next to it; the tool does not read
   it.

10. **Runs.** In this order, on the `tuned` preset unless a row says otherwise:

    | # | Run | Why |
    |---|---|---|
    | 1 | pipeline `smoke` | the deployment and the profile work end to end |
    | 2 | pipeline `ramp`, on the `shipped` preset and Basic SQL | what the demo sustains exactly as its README deploys it |
    | 3 | pipeline `ramp` | the sustained rate, and what stops it |
    | 4 | pipeline `burst` of 5000 | the sink's and the Resolver's drain rates |
    | 5 | pipeline `burst`, three sweep cases: profile A at 64 and at 128 sessions, profile B at 32 | the session formula on Azure; 128 sessions without the emulator's link limit |
    | 6 | pipeline `payload` | latency against message size on a real broker |
    | 7 | pipeline `hot-session` | the Resolver's rate per session |
    | 8 | round trip `smoke`, then `ramp` | the realistic integration |
    | 9 | pipeline `ramp` with the Resolver raised (`LoadTest:Resolver:MaxConcurrentSessions=128`, `LoadTest:Resolver:Replicas` and `:Cpu` up) | whether the Resolver's settings move the limit, if run 3 stopped at it |

    The deployed shape for every run but 2 and 9: `LoadTest:Sql:Sku=S3`, `LoadTest:Apps:Cpu=1`,
    and the three Functions apps pinned to one replica each, which is what the emulator baselines
    ran, so the two can be compared. Run 2 has no parameter at all: half a core per app, Basic
    databases, the Functions apps scaling by themselves.

    Runs 2, 5 (128 sessions) and 9 go beyond the original plan's list (`ramp`, `burst` and
    `payload` on the pipeline, `ramp` on the round trip). They are the questions the emulator
    baselines raised. About five hours of runs, and six to seven with the three deploys. Because the deployment is
    disposable, `reset` between runs is allowed, and `failure-storm` or `data-volume` can be added
    if time is left; neither is needed for the goal.

11. **Cosmos DB is not part of this PR.** The original plan lists it as a rerun with
    `NIMBUS_STORAGE_PROVIDER=cosmos` against a local stack. It needs an account and a decision on
    RU/s and no new code, so it can follow separately.

12. **The numbers are published in two places.** `samples/CrmErpDemo/docs/load-test-results.md`
    gets "Baseline 3: Azure", with the same tables as Baseline 2 and each run's `summary.md`
    attached to the pull request. `docs/throughput-tuning.md` gets the measured values next to its
    starting points, with the tier, region, database tier and date. That page is rendered by the
    documentation portal, so the portal build is part of the verification.

## Cost

Rough figures for `swedencentral`, mostly from memory and older price lists. Step 0 replaces them
with the pricing calculator's numbers before anything is deployed.

| Item | About |
|---|---|
| Container Apps, a dozen apps under load | $1 an hour |
| Azure SQL, three databases on S3 | $0.60 an hour ($0.20 each) |
| Service Bus Standard | $0.02 an hour, plus $0.80 per million operations beyond the included 13 million |
| Container registry (Basic), Application Insights under a 5 GB daily cap | a few dollars a day |

That is about $2 an hour while the databases are on S3, and well under $1 before that. Six to
seven hours, deploys and teardown included, come to **$12 to $20**.

The risk is not the runs but an environment left running: a forgotten deployment with S3
databases costs about $50 a day. So:

- **A budget of $50 with an alert at $25** on the subscription, filtered to the resource group,
  created before the first deploy.
- **Teardown is a step of the procedure**, not an afterthought: the runs end with the resource
  group deleted and a check that it is gone.
- **Every session ends with the environment off or gone.** If the runs span more than a day, the
  apps are turned off overnight with `scripts/demo-power.ps1 off -ResourceGroup …` and the
  databases are redeployed on Basic; they bill whether or not anything runs.

## Non-goals

- No changes under `src/`. The two findings from PR 2 (the emulator's link limit, and NimBus
  dead-lettering a message when the broker refuses a link) are plans of their own.
- No Service Bus Premium, no partitioned entities, no geo-replication. A Premium comparison
  needs a second deployment and its own parameters, and is a follow-up if the Standard numbers
  raise the question.
- No distributed load generation. If the tool is the limit (send lag), that is a finding, and
  more runners are the follow-up.
- No CI job against Azure.
- No change to the existing demo deployment, or to the demo's defaults, documented cost and
  README procedure.

## Work

### Step 0: before anything is deployed (no cost)

1. Done: the answers are at the end of this plan.
2. Price the table above in the Azure pricing calculator for the chosen region, and correct this
   plan's cost section.
3. Done: the templates `aspire publish` writes were read. The findings are under "What the
   research found" and in Decision 4.
4. Done as far as it can be without deploying: the CLI keeps state per environment name, and
   this VM has none. The first deploy is still checked in the portal before the provisioner job
   is started.
5. The owner's machine needs the .NET 10 SDK, the Aspire CLI, the Azure CLI, Docker and a
   sign-in; the runbook below starts there.

### Step 1: the code (this PR's diff, from a new branch off `master`)

1. **AppHost.** Done. The publish refusal is lifted. `LoadTestProfile.AzureSettings` reads the
   parameters of Decision 4, and `Program.cs` applies them in publish mode only: the namespace
   SKU and capacity, the database SKUs, each app's replicas and size, the telemetry cap,
   `Environment=loadtest`. The report's settings list them.
2. **Provisioner job.** Done: the job's template carries `LoadTest__Enabled`.
3. **Tool.** Whatever the first Azure smoke run shows the `azure` profile lacks. Known
   candidates: token lifetime on runs of hours, the namespace's throttling surfacing as publish
   failures that need their own line in the report, and the Monitor feed's sampling under a
   store that is far away.
4. **Tool.** Done: `ServiceBusTransport` in a profile (`tcp` or `websockets`), for a tool that
   runs outside Azure. No runner script: the tool runs from the owner's machine.
5. **Docs.** Done. `load-testing.md`: the Azure section becomes a procedure (budget, deploy, start the
   provisioner job, issue the dashboard token, set the profile, run, read DTU, tear down), with
   the parameters and the cost warning, and a plain statement that it is for a deployment of its
   own. The README's "Deploy to Azure" gets one paragraph that points there.

### Step 2: the runs

Deploy to `rg-crmerp-loadtest` with the `shipped` preset and no parameter; runs 1 and 2. Redeploy
with `tuned` and the shape of Decision 10 (in place; a database tier can change); run 1 again and
then 3 to 8. Redeploy with the Resolver raised; run 9. Record each run.

### Step 3: tear down

Delete the resource group the same day, and check that it is gone.

### Step 4: publish

Baseline 3 in `load-test-results.md`, the measured values in `docs/throughput-tuning.md`, an
addendum to the load-test plan with what the runs found, and the pull request.

Steps 2 and 3 are run from the branch before the pull request is opened, as PR 1's and PR 2's
baselines were. If a run shows a defect in the tool, the fix goes into the same PR and the run is
repeated.

## Tests

- `tests/CrmErpDemo.AppHost.Tests/LoadTestPublishTests.cs` runs the real publish pipeline (the
  one `aspire publish` runs; it takes a tenth of a second and reaches nothing outside the
  process) and reads the templates it writes:
  - without the switch, the deployment is the demo: Basic databases, a Standard namespace, one
    replica where one is pinned, the Functions apps without a ceiling, no size, no telemetry cap,
    and no `LoadTest__` or `Environment` setting on any resource;
  - with the switch and no parameter, the load-test settings are there and the shape is still the
    demo's;
  - with the `shipped` preset, no receiver setting is deployed;
  - each parameter reaches its resource: the namespace SKU and capacity, each database's
    objective, replicas and size per app, the telemetry cap;
  - a parameter that is not usable fails with a message that names it: an unknown tier, a
    replica count for an app that must stay at one, a size outside the
    quarter-core steps.
- `LoadTestSwitchTests`: the Azure parameters change nothing in a local run. The switch with
  `E2E:Enabled` still fails.
- `DemoSignInTests`: an anonymous request to `/api/admin/load-test` is refused and the service
  key is accepted; both APIs map their load-test routes inside the group that requires sign-in.
- `tests/CrmErpDemo.LoadTest.Tests`: whatever Step 1.3 changes in the tool, each with a test.
- The Playwright e2e suite is untouched and must stay green.

## Verification before the PR

- `dotnet build src/NimBus.slnx -c Release` and `dotnet test src/NimBus.slnx -c Release --no-build`.
- `npm --prefix website ci && npm --prefix website run build`, because `docs/throughput-tuning.md`
  changes.
- A local run with the switch and one without, as for PR 1 and PR 2, to confirm the local
  behaviour did not change.
- The runs of Decision 10, each `summary.md` attached to the pull request.
- The load-test resource group does not exist when the pull request is opened, and the
  existing demo's resources show no change in the window (its resource group's activity log).

## Risks

- **Cost overrun from an environment left running.** Covered under Cost.
- **A deploy lands on the existing demo.** The same AppHost deploys both. Decision 2 covers it,
  and every deploy command names its resource group explicitly; the first deploy is checked in
  the portal before the provisioner job is started.
- **The database is the limit, again.** S3 may still stop the pipeline before Service Bus does.
  The DTU reading per run says so, and one step up (S4, about $0.40 an hour per database) is the
  response, on the `nimbus` database alone.
- **Standard throttles.** The Standard tier limits a namespace by credits per second. A ramp or
  burst may be stopped by throttling, which shows as failed or slow publishes. That is a result
  to report, not a defect to work around.
- **Application Insights ingestion.** A load test writes far more telemetry than a demo. The
  Functions hosts already log at Warning; the daily cap bounds the rest. A capped day loses
  telemetry, not messages, and the reports do not depend on it.
- **The Functions apps scale by themselves.** The demo deploys them with one replica at least
  and no ceiling, so a run without `LoadTest:<App>:Replicas` measures a moving target. The runs
  pin them, and the reports show the pinned counts.
- **Quota.** A second and third Container Apps environment, and the SQL servers, count against
  the subscription's regional quotas. The first deploy shows it; another region is the response.
- **One region, one day.** The numbers are one deployment's on one day. The results page says so,
  as it says of the emulator's.
- **The tool has not run against Azure.** The first smoke run is where that shows, on the
  cheapest shape, before the databases are raised.

## Runbook for the owner's machine (Steps 2 and 3)

Every command is one line and has no shell-specific syntax: settings go to the AppHost as
arguments after `--`, which the tests and a local `aspire publish` use the same way. If
`aspire deploy` still asks for the subscription, location or resource group, set them as the
README does (`Azure__SubscriptionId`, `Azure__Location`, `Azure__ResourceGroup`). If your account
can see more than one tenant, also pass `--Azure:TenantId=<tenant-id>` (or `Azure__TenantId`).

Replace `<sub>`, `<email>`, `<password>` and `<key>`. `<key>` is a service key you make up: at
least 32 letters and digits. Use the same four values in every deploy.

### 0. Prepare

1. The machine has the .NET 10 SDK, the Aspire CLI 17, the Azure CLI with the `containerapp`
   extension, and Docker running.
2. `az login`, then `az account set --subscription <sub>`.
3. `git fetch origin` and `git switch feat/crmerp-load-test-azure`.
4. If this machine deployed the demo, copy the folder `.aspire/deployments` in your home
   directory somewhere safe first. The load-test deploys use their own environment name
   (`-e loadtest`) and should not touch the demo's state; the copy is the fallback if they do.
5. `dotnet build samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release`

### 1. Deploy A: the demo as shipped

```text
aspire deploy -e loadtest --apphost samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj -- --NIMBUS_LOADTEST=true --NIMBUS_LOADTEST_PRESET=shipped --Azure:SubscriptionId=<sub> --Azure:Location=swedencentral --Azure:ResourceGroup=rg-crmerp-loadtest --Parameters:ops-admin-email=<email> --Parameters:ops-admin-password=<password> --Parameters:demo-service-key=<key>
```

About 20 minutes. Then:

1. Check that it landed in the right place: `az group show -n rg-crmerp-loadtest --query location -o tsv`
   prints `swedencentral`, and the demo's own resource group shows no new deployment
   (`az deployment group list -g rg-crmerp-demo --query "[0].properties.timestamp" -o tsv` is
   older than today). **If the demo's group changed, stop here.**
2. In the portal, add a budget on `rg-crmerp-loadtest` (Cost Management, Budgets): $50, with an
   alert at 50% to your address. Cost data arrives hours late, so the budget catches a forgotten
   deployment, not an expensive afternoon.
3. Create the topology: `az containerapp job start -g rg-crmerp-loadtest -n provisioner`, and wait
   until `az containerapp job execution list -g rg-crmerp-loadtest -n provisioner --query "[0].properties.status" -o tsv`
   prints `Succeeded`.

### 2. Point the tool at it (once)

1. The three URLs, each with `https://` in front:
   `az containerapp show -g rg-crmerp-loadtest -n crm-api --query properties.configuration.ingress.fqdn -o tsv`,
   and the same for `erp-api` and `nimbus-ops`.
2. The namespace: `az servicebus namespace list -g rg-crmerp-loadtest --query "[0].name" -o tsv`,
   with `.servicebus.windows.net` behind it. Its id, for the next step:
   `az servicebus namespace list -g rg-crmerp-loadtest --query "[0].id" -o tsv`.
3. Give yourself the role. Your object id: `az ad signed-in-user show --query id -o tsv`. Then
   `az role assignment create --role "Azure Service Bus Data Owner" --assignee-object-id <object id> --assignee-principal-type User --scope <namespace id>`.
   It takes a few minutes to apply.
4. The dashboard token: open the nimbus-ops URL, sign in with `<email>` and `<password>`, and
   issue a token in **Settings → Dashboard tokens**.
5. Store the six values, one command each, with `<name>` and `<value>` from the table:
   `dotnet user-secrets set "LoadTest:Profiles:azure:<name>" "<value>" --project samples/CrmErpDemo/CrmErpDemo.LoadTest`

   | `<name>` | `<value>` |
   |---|---|
   | `CrmApiUrl` | `https://` and the crm-api host |
   | `ErpApiUrl` | `https://` and the erp-api host |
   | `NimbusOpsUrl` | `https://` and the nimbus-ops host |
   | `ServiceBusNamespace` | `<namespace>.servicebus.windows.net` |
   | `ServiceKey` | `<key>` |
   | `DashboardToken` | the token from step 4 |

   If a pipeline run later fails to connect to Service Bus, the network blocks port 5671: also
   set `ServiceBusTransport` to `websockets`.

### 3. The runs

Every run is this command with a run id and the arguments from the table:

```text
dotnet run --project samples/CrmErpDemo/CrmErpDemo.LoadTest -c Release --no-build -- run --profile azure --output loadtest-azure --run-id <id> <arguments>
```

Note the UTC time when the first run starts and when the last one ends. A run exits 0 when it
passed, 2 when a check failed and 1 when it could not run. **If a smoke run does not exit 0,
stop and send its output**; the later runs would measure the same fault. Any other run that
fails is a result: go on to the next one once the tool has returned.

On deploy A:

| Run id | Arguments | About |
|---|---|---|
| `a1smoke` | `--path pipeline --scenario smoke` | 2 min |
| `a2ramp` | `--path pipeline --scenario ramp` | up to 35 min, then the drain |
| `a2rtsmoke` | `--scenario smoke --drain-timeout 50m` | about 40 min (shipped `dataplatform-adapter` drains at ~0.025 msg/s) |
| `a2rtramp` | `--scenario ramp --rates 0.01,0.02,0.05,0.1,0.25,0.5,1 --step-duration 10m --warmup 2m --drain-timeout 60m` | about 45 min, then the drain |

**Deploy B**, the measured shape: the deploy command of step 1 without
`--NIMBUS_LOADTEST_PRESET=shipped`, and with these arguments added at the end:

```text
--LoadTest:Sql:Sku=S3 --LoadTest:Apps:Cpu=1 --LoadTest:Resolver:Replicas=1 --LoadTest:ErpAdapter:Replicas=1 --LoadTest:DataPlatformAdapter:Replicas=1
```

About 10 minutes; the provisioner job does not need to run again. Then:

| Run id | Arguments | About |
|---|---|---|
| `b1smoke` | `--path pipeline --scenario smoke` | 2 min |
| `b3ramp` | `--path pipeline --scenario ramp` | up to 35 min, then the drain |
| `b4burst` | `--path pipeline --scenario burst --count 5000 --drain-timeout 20m` | up to 20 min |
| `b5a128` | `--path pipeline --scenario burst --count 5000 --sink-sessions 128 --drain-timeout 20m` | up to 20 min |
| `b5b32` | `--path pipeline --scenario burst --count 3000 --handler-ms 200 --sink-sessions 32 --drain-timeout 20m` | up to 20 min |
| `b6payload` | `--path pipeline --scenario payload` | 15 min |
| `b7hot` | `--path pipeline --scenario hot-session --drain-timeout 30m` | up to 30 min |
| `b8smoke` | `--scenario smoke` | 2 min |
| `b8ramp` | `--scenario ramp` | up to 35 min, then the drain |

**Deploy C**, the Resolver raised: the deploy B command with these arguments added at the end
(the later `Resolver` values win):

```text
--LoadTest:Resolver:MaxConcurrentSessions=128 --LoadTest:Resolver:Replicas=2 --LoadTest:Resolver:Cpu=2
```

| Run id | Arguments | About |
|---|---|---|
| `c1smoke` | `--path pipeline --scenario smoke` | 2 min |
| `c9ramp` | `--path pipeline --scenario ramp` | up to 35 min, then the drain |

### 4. The databases' load

Before tearing down, save the DTU readings for the whole session, one file per database
(`crm`, `erp`, `nimbus`). The server's name:
`az sql server list -g rg-crmerp-loadtest --query "[0].name" -o tsv`. The database's id:
`az sql db show -g rg-crmerp-loadtest -s <server> -n nimbus --query id -o tsv`. Then:

```text
az monitor metrics list --resource <database id> --metric dtu_consumption_percent --interval PT1M --aggregation Maximum --start-time <first run start, UTC> --end-time <last run end, UTC> -o json > loadtest-azure/dtu-nimbus.json
```

### 5. Tear down, the same day

1. `az group delete -n rg-crmerp-loadtest --yes`
2. `az group exists -n rg-crmerp-loadtest` prints `false`.
3. `dotnet user-secrets clear --project samples/CrmErpDemo/CrmErpDemo.LoadTest`

### 6. Hand over

The folder `loadtest-azure` holds a `summary.md`, `summary.json` and `samples.csv` per run, and
the DTU files. It contains no key and no token. Zip it and attach it to the pull request or the
conversation, with where the tool ran (city and kind of connection) and anything that went
differently from this runbook. The results page and the tuning guide are written from it.

## Answers to the open questions

1. **Budget:** $50 with an alert at $25.
2. **Region:** `swedencentral`. The owner picks the subscription when deploying.
3. **Who deploys:** the owner, from their own machine.
4. **Where the tool runs:** the owner's machine.
5. **Cosmos DB:** not in this PR.

Still open from the first plan, and not blocking: is there a volume NimBus must demonstrate, such
as "2 million messages a day with p95 under 5 seconds"? With one, the Azure reports can state pass
or fail against it; without one they state the measured maximum.
