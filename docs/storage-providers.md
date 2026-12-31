# Storage Providers

NimBus persists message tracking, audit, resolver state, subscription, endpoint
metadata, and metrics data behind a set of provider-neutral contracts. Today there
are two implementations:

| Provider | Package | When to use |
|---|---|---|
| SQL Server | `NimBus.MessageStore.SqlServer` | Most deployments: the lowest cost at small and medium load, and the same price however many endpoints you add |
| Cosmos DB | `NimBus.MessageStore.CosmosDb` | High or bursty load, a managed-identity-only data path today, or an organization that standardizes on Cosmos |

[Choosing a provider](#choosing-a-provider) compares them, including what each costs at different
loads.

The Cosmos provider used to ship as `NimBus.MessageStore`. Update your
package reference to `NimBus.MessageStore.CosmosDb` and your registration
call to `AddCosmosDbMessageStore(...)`. Type namespaces are unchanged.

Register exactly one provider per running application instance. Nothing checks this at
startup: with two registered, the last registration of each storage interface wins.

Each provider keeps a single public aggregate facade for `INimBusMessageStore`
and `IHeartbeatHistoryStore`. The facade delegates to provider-internal stores
for message tracking, subscriptions, endpoint metadata, heartbeat history, and
service health; this keeps registration and public construction compatibility
while allowing each persistence concern to evolve independently.

## Choosing a provider

Both providers implement the same contracts and pass the same conformance suite, so the
Resolver, the WebApp, the MCP server and the SDK behave the same on either. They differ in price,
in how they scale, in how the apps authenticate, and in a few operator tools.

### At a glance

| | SQL Server (Azure SQL) | Cosmos DB |
|---|---|---|
| What `nb` deploys | One Azure SQL database at **S0** by default (10 DTUs, 250 GB included; override with `--sql-sku`, `Basic` or `S0`–`S4`) | One Cosmos account: 15 platform containers plus one container per endpoint, each at **400 RU/s** manual throughput |
| Fixed monthly cost | ~$15, whatever the endpoint count | ~$350, plus ~$23 per endpoint |
| Adding an endpoint | No storage change | `nb topology apply` creates the endpoint's container |
| Scaling | Change the database tier with `--sql-sku` (`Basic`, `S0`–`S4`) or in the portal. `nb` creates new databases at S0 and leaves an existing database's size and non-SKU settings untouched on later runs unless `--sql-sku` asks for a different tier | Raise a container's throughput; each container scales separately |
| App authentication | Managed identity on a server `nb` provisions ([details](deployment.md#provisioned-azure-sql-identity-and-network)); the connection string you supply with `--sql-mode external` | Managed identity only; no secrets |
| Bring your own store | Yes: `--sql-mode external` with the connection string in `NIMBUS_SQL_CONNECTION_STRING` ([details](#sql-only-deployment)) | No: `nb` always creates the account |
| Data retention | **Nothing is deleted by default**: tracking rows, messages and audits stay until you pin retention periods for the WebApp's cleanup job ([details](#retention)), so by default the database keeps growing toward its tier's limit (250 GB on S0) | Expires automatically: completed rows after 30 days, messages after 90, audits after a year ([details](#retention-of-unresolved-rows)) |
| Cosmos-only tools | — | `nb container` commands, Copy Endpoint Data, Topology → Storage ([details](#operator-tools-that-are-cosmos-only-in-v1)) |
| Deploy pipelines (`deploy.yml`, `pipelines/azure-pipelines-deploy.yml`) | Not yet: neither passes `--storage-provider`, so both deploy Cosmos | Yes |

### Price at different loads

The table estimates the monthly bill for storage and throughput in four scenarios. A *delivery* is
one event processed for one subscribing endpoint, so an event that two endpoints subscribe to
counts twice. The Service Bus, App Service and Function App costs are the same for both providers
and aren't included.

| Scenario | Deliveries a day | Endpoints | Stored data | Cosmos load (average) | Cosmos DB as `nb` deploys it | SQL Server, suggested starting tier |
|---|---|---|---|---|---|---|
| Dev / test | 1,000 | 5 | 1 GB | ~1 RU/s | **~$467** (20 containers) | **~$15** (S0) |
| Small | 50,000 | 10 | 10 GB | ~29 RU/s | **~$587** (25 containers) | **~$15** (S0) |
| Medium | 500,000 | 20 | 50 GB | ~290 RU/s | **~$830** (35 containers) | **~$29–$74** (S1–S2) |
| Large | 5,000,000 | 50 | 200 GB | ~2,900 RU/s | **~$1,568**, plus raising the shared `messages` container above 400 RU/s ($5.84 a month per extra 100 RU/s) | **~$147–$294** (S3–S4) |

How the numbers are worked out:

- **Prices** are US list prices for one region. Azure SQL DTU tiers: Basic $4.90 (2 GB), S0
  $14.72, S1 $29.43, S2 $73.61, S3 $147.19, S4 $294.38 a month, each S tier with 250 GB included.
  Cosmos: manual throughput at $0.008 per 100 RU/s-hour, so 400 RU/s is $23.36 a month, and
  storage at $0.25 per GB-month. Check the
  [Azure pricing calculator](https://azure.microsoft.com/pricing/calculator/) for your region.
- **Cosmos load** assumes about **50 RU per delivery**. That is an estimate from counting the
  Resolver's store calls: each delivery is at least two messages (the event and its response),
  each stored in `messages` and written to the endpoint's tracking row. It has not been measured.
  The WebApp's own reads come on top.
- **Cosmos cost** is the throughput floor plus storage. Up to the Medium scenario the floor
  covers the load. In the Large scenario, about half the load lands on the shared `messages`
  container, which then needs more than its 400 RU/s.
- **SQL tiers are a starting point, not a measurement.** How many deliveries a DTU carries for
  NimBus has not been benchmarked. Start at the suggested tier, watch the database's **DTU
  percentage** in the portal or Azure Monitor, and move up a tier when it stays above about 80%.
  `nb` creates new databases at S0 by default, or at the tier given to `--sql-sku` (`Basic`, `S0`–`S4`).
  Later runs leave an existing database's size untouched (including tiers outside that list, such as
  Premium, vCore/serverless or elastic pool) unless `--sql-sku` asks for a different tier; to revert
  an existing database to S0, pass `--sql-sku S0`.

### Which to choose

Choose **SQL Server** when:

- the load is small or medium. It costs a fraction of Cosmos's fixed floor, and endpoints add
  nothing;
- your organization already runs Azure SQL or SQL Server, or doesn't allow Cosmos DB;
- you want to bring your own database (`--sql-mode external`). Cosmos DB has no equivalent.

**Plan for SQL storage growth.** The SQL provider deletes nothing by default. The WebApp's
cleanup job deletes old `UnresolvedEvents`, `Messages` and `MessageAudits` rows only once you set
retention periods for it ([Retention](#retention)). Until then, watch the database's used space
before it reaches the tier's limit.

Choose **Cosmos DB** when:

- the load is high or very bursty and you would rather raise throughput per container than size
  and change a database tier;
- you cannot give a provisioned SQL server's apps two subnets with the `Microsoft.Sql` service
  endpoint, or private mode: in public mode the server admits only those subnets
  ([details](deployment.md#provisioned-azure-sql-identity-and-network));
- your operators depend on the [Cosmos-only tools](#operator-tools-that-are-cosmos-only-in-v1);
- you deploy through the `deploy.yml` workflow or the Azure Pipelines template, which support only
  Cosmos so far. SQL deployments run `nb` directly, passing `--storage-provider sqlserver` to
  `infra apply`, `topology apply` and `setup` on every run.

Switching an existing deployment between providers isn't supported in place: NimBus doesn't
migrate data between them. Choose at the first deployment.

## Status writes: the stale-write guard

`IMessageTrackingStore.Upload*Message` returns `Task<bool>`. Since 3.7.0 that bool
means something:

- `true` — the audit row was created or replaced.
- `false` — the write was **refused** because the row already holds a later
  outcome. Nothing was written, and the caller must not retry: the row is correct.
- provider failures, including a lost compare-and-swap, **throw**. An unavailable
  store is never reported as a refusal.

The rule lives in one place, `NimBus.MessageStore.StaleWriteGuard`, and every
provider applies it *inside* its guarded status writes, atomically against the
row it is about to replace — Cosmos with a point read plus an `IfMatchEtag`
replace, SQL Server as a `WHEN MATCHED` predicate on the `UnresolvedEvents` MERGE
under `HOLDLOCK`, the in-memory store inside its `AddOrUpdate`. It decides from
the row's `ResolutionStatus`, the `MessageType` that last wrote it, its
`ParentMessageId`, and the ids of the terminal responses applied to it.

What it refuses:

| Incoming write | Refused when the existing row is |
|---|---|
| `EventRequest`, `DeferralResponse` (a request-stage write) | terminal, or written by a control request or a handoff park |
| `PendingHandoffResponse` (a handoff park) | `Completed` or `Skipped` |
| `ResubmissionRequest`, `SkipRequest`, `RetryRequest`, `ContinuationRequest`, `HandoffCompletedRequest`, `HandoffFailedRequest` (control requests) | one whose `ParentMessageId` is this message's own id — the row already holds this message's outcome |
| `HandoffFailedRequest`, in addition | terminal — the endpoint does not answer a failure for an event that no longer blocks its session, so nothing would settle the row again |

A terminal response — an `ErrorResponse`, `ResolutionResponse`, `SkipResponse` or
`UnsupportedResponse` that leaves the row terminal — is refused when the row has
already applied a terminal response with the same `MessageId`. Every row remembers
the ids of the latest 32 terminal responses applied to it (Cosmos: the document's
`appliedTerminalMessageIds`; SQL Server: the `AppliedTerminalMessageIds` column,
migration `0037`). A late copy of an older attempt's response, which keeps its
original id, therefore cannot overwrite a newer attempt's outcome, and a duplicate
delivery changes nothing; a response to a newer attempt has a new id and applies.
Non-terminal writes keep the list, so a late copy is also refused while a
resubmission has the row `Pending`. This works because `ScheduleRedelivery` and the
Resolver dead-letter replay re-send a copy with its original `MessageId`. The rule
does not order attempts by timestamps, sequence numbers, or `RetryCount` (it checks
`RetryCount > 0` together with `OriginatingFrom == "Retry"` only to identify an
automatic retry resolution below), and the wire format is unchanged. Two narrow
terminal-write rules apply alongside identity tracking:

- a duplicate skip (`SkipResponse` with reason `DuplicateDetected`) never rewrites
  a settled row;
- an automatic retry resolution (`ResolutionResponse` with `RetryCount > 0` and
  `OriginatingFrom == "Retry"`) never replaces any non-duplicate `Skipped` row
  (operator skip, classifier discard, or deferred skip). A row skipped as
  `DuplicateDetected` can still be replaced by an automatic retry's resolution, and
  operator resubmissions and genuine retry resolutions over `DeadLettered` are
  accepted as before.

[ADR-019](adr/019-terminal-response-stale-write-guard.md) records why the guard is
built this way.

What the guard does not cover:

- If an `ErrorResponse`'s first delivery was never applied (its status write threw
  and the Resolver rescheduled it) and a policy retry completed in the meantime,
  the late copy still applies. Nothing on the row or the wire orders a policy
  retry's response against an earlier attempt the row never recorded. Operator
  resubmissions are covered, because an operator resubmits only a recorded failure.
- A copy of a terminal response older than the row's latest 32 applies.
- A Cosmos write that does not read the row (the unguarded upsert for
  `MessageType.Unknown`) drops the remembered ids. Existing Cosmos rows whose
  `DeadLettered` write ran before 6.0.1 have no dead-letter id recorded, so a
  late copy of that earlier dead-letter is not recognized as a duplicate.
- If a `Failed` or `DeadLettered` write is applied but the Resolver dies before it
  sends the alert, the redelivery is refused as a duplicate and that failure is
  never alerted.
- A late `PendingHandoffResponse` over a `Failed`, `DeadLettered` or `Unsupported`
  row still applies, because those statuses must stay open for a policy retry's
  park and for a resubmission's park that overtakes its own `Pending` write. The
  result is a phantom Pending+Handoff row, which an operator can Skip or Resubmit.
- A Cosmos Completed document expires after 30 days. A copy replayed after that
  creates a fresh `Pending` row.
- A refused response is still stored in message history so the Flow tab keeps the
  forensic trail; history-based metrics therefore still count that response as
  handled.

Other terminal writes (any status written with `MessageType.Unknown` by the CLI
and test seeds, or without a `LastMessageId`) skip identity tracking and apply
unconditionally, except for the two narrow rules above (duplicate skips and
automatic retry resolutions, which are still guarded even without a
`LastMessageId`).

Why: a copy of a message can reach the Resolver after the outcome it belongs to,
through auto-forward lag, a `ScheduleRedelivery` re-send, a dead-letter replay or a
double deferred drain. Without the guard its `Pending` projection replaced the
settled row.

**If you are writing a provider**, the guard is not optional — the shared
conformance suite fails you until you apply it, and a refusal must be the only
reason you return `false`.

### The one conditional terminal write

`IMessageTrackingStore.TryCompletePendingMessage(eventId, sessionId, endpointId,
expectedLastMessageId, content)` replaces a row with a Completed projection **only if** the row
still exists, is still `Pending`, is not soft-deleted, and its `LastMessageId` still equals
`expectedLastMessageId` (ordinal; null matches null). It returns `true` only when it replaced the
row and `false` for every refusal — missing, already terminal, another last message id, or a lost
compare-and-swap. There is no retry: a lost race means someone else decided, and the caller
re-reads. Provider failures throw.

It exists for one caller, the operator reconcile of rows corrupted before the guard shipped
(driven from the Operations page). Every other
terminal write is subject only to the guard above, with no expected version.

The interface ships a **default implementation** — read the row, compare, then
`UploadCompletedMessage` — so an external provider keeps compiling. That fallback is *not* atomic
and says so in its XML docs. The three built-in providers override it with a single conditional
statement: Cosmos DB an `IfMatchEtag` upsert after a point read (412 → `false`), SQL Server one
`UPDATE … WHERE Status = 'Pending' AND LastMessageId = @Expected` with `@@ROWCOUNT`, the in-memory
store a `ConcurrentDictionary.TryUpdate`. The shared conformance suite pins the behaviour for all
of them.

## Lookups: missing rows and absent fields

Every provider answers single-row lookups the same way. The shared conformance suites pin
these rules:

- **A missing row is `null`, never an exception.** This covers `GetPendingEvent`,
  `GetFailedEvent`, `GetDeferredEvent`, `GetDeadletteredEvent`, `GetUnsupportedEvent`,
  `GetEvent`, `GetEventById`, `GetPendingHandoffByExternalJobId`, `GetMessage`,
  `GetLatestEventRequestMessage`, `GetFailedMessage`, `GetDeadletteredMessage` and
  `GetEndpointMetadata`. A row in another status or session, or one that was removed or
  archived, is also missing. `EndpointNotFoundException` means only that the endpoint's
  storage does not exist.
- **Optional strings round-trip exactly.** A field written as `null` reads back as `null`,
  and one written as `""` reads back as `""`.
- `GetEvent(endpointId, eventId)` returns the most recently updated row across sessions.
- `GetEventById` matches the stored id `{EventId}_{SessionId}`.
- `GetFailedMessage` returns the newest message on the endpoint that carries
  `ErrorContent`. `GetDeadletteredMessage` returns the newest message of any type.

Before v4.0.0, SQL Server and the in-memory store threw `EndpointNotFoundException` or
`MessageNotFoundException` where Cosmos DB returned `null`, and SQL Server read NULL text
columns back as `""`. SQL Server also dropped the handoff fields (`PendingSubStatus`,
`HandoffReason`, `ExternalJobId`, `ExpectedBy`) from message history rows.

## Payload search

**Payload contains** on the endpoint page, `EventFilter.Payload` in code, finds events whose
payload contains the term. The payload is the one stored on the event's row: the event as published
or as last resubmitted, or the details of a completed hand-off. In the WebApp and REST API,
searching with a non-blank payload term requires the
[PII Reader](authentication.md#authorization-storage-backed-roles) role on every endpoint. For
callers who can read the endpoint, a search without PII Reader is refused with 403
(`PayloadSearchRequiresPiiReader`), while all other filters remain available; callers without
endpoint read access receive the ordinary 403 first. The shared conformance suite pins
these rules for every provider:

- The whole payload is searched, whatever its length, and it is searched as text: property names and
  punctuation match too, so `customer` finds every payload with that property.
- Error text, stack traces and the other fields stored with the message are not searched. To search
  error text, use the [Failed page](webapp-failed-messages.md) or `errorText` in the filter of
  `POST /api/v1/failed/search`.
- The term is matched as typed, with no wildcards. `"customer":"Northwind"` finds that property and
  value. An API client escapes the term once, as for any JSON string in a request body.

The providers differ in these points:

| | SQL Server | Cosmos DB | In-memory store (`NimBus.Testing`) |
|---|---|---|---|
| Casing | Depends on the database's collation | Matters | Ignored |
| Accents (`cafe`, `café`) | Depend on the database's collation | Matter | Matter |
| Longest term | 3,998 UTF-16 code units after escaping: each `%`, `_`, `[` and `\` counts as two, and so does a character outside the basic plane, such as an emoji. A longer term fails the search, and the API answers 500 | No limit set by NimBus | No limit |
| Index | None covers the payload: a search may read every event the other filters leave. A page is ordered and can stop early, when it is full | The container's default index covers it, but a "contains" search still scans the index | None |

Narrow the search with a time range, an event type or a status on an endpoint with many events.

## Cosmos DB

Add the package and register:

```csharp
services.AddNimBus(nimbus =>
{
    nimbus.AddCosmosDbMessageStore();
});
```

Reads connection from configuration in this order:
1. `CosmosAccountEndpoint` — endpoint URL (uses `DefaultAzureCredential` for AAD)
2. Connection string named `cosmos`
3. `CosmosConnection` configuration value

For an explicit `CosmosClient` (tests, advanced scenarios):

```csharp
nimbus.AddCosmosDbMessageStore(myCosmosClient);
```

### Retention of unresolved rows

Unresolved tracking rows — the ones in `Pending`, `Failed`, `Deferred`,
`DeadLettered` or `Unsupported` — used to be written with expiry disabled, so a
failed event kept its full payload forever. `UnresolvedRetentionDays` makes that
an explicit operator decision.

| | |
|---|---|
| Option | `CosmosDbMessageStoreOptions.UnresolvedRetentionDays` |
| Configuration key | `NimBus:Cosmos:UnresolvedRetentionDays` |
| Environment form | `NimBus__Cosmos__UnresolvedRetentionDays` |
| Valid values | `-1` (unlimited — the default) or `1`–`365` whole days |
| Recommended when a bound is required | `180` or `365` |

The one-year maximum is a deliberate product bound, not a Cosmos limit — Cosmos
stores `ttl` as integer seconds and would accept far longer windows. It keeps the
longest configurable retention of a payload-bearing unresolved row at or below the
one-year retention of the audit documents that describe it. Operators who need a
longer window keep the default, `-1` (unlimited).

```csharp
nimbus.AddCosmosDbMessageStore(options => options.UnresolvedRetentionDays = 365);
```

```json
{
  "NimBus": {
    "Cosmos": {
      "UnresolvedRetentionDays": 365
    }
  }
}
```

Configuration binds first and the `configure` delegate runs after it, so code wins
over configuration. An invalid value fails host startup, naming the option and the
offending value — it does not wait for the first write.

The retention applies **only** to the five non-terminal statuses, and the window
slides forward on every rewrite of the row: an event that keeps retrying is
re-stamped on each write and does not expire mid-flight.

Everything else keeps its existing, hardcoded retention:

| Document | Retention |
|---|---|
| Unresolved rows (Pending / Failed / Deferred / DeadLettered / Unsupported) | configurable, unlimited by default |
| Terminal rows (Completed / Skipped) | 30 days |
| Soft-deleted rows (`RemoveMessage`: single-event delete, subscription purge, and `DeadLettered` / `Unsupported` / `Completed` / `Skipped` in Delete by status) | 60 seconds |
| Archived rows (resubmitted, skipped, or `Pending` / `Deferred` removed by Delete by status) | 30 days |
| Per-message documents | 90 days |
| Audit documents | 1 year |

> **Expiry deletes the entire tracking document.** The audit metadata and the
> ability to resubmit that event are deleted with it — TTL is not a
> payload-stripping archive. Operators who must keep the metadata should stay on
> unlimited retention until the archive-style option exists (tracked separately as
> GH#94 fix option 2).

#### The setting applies to newly written documents only

Changing `UnresolvedRetentionDays` does not touch documents already in the store;
each keeps whatever `ttl` it was written with until it is rewritten. To backfill,
run this per endpoint container and patch each hit:

```sql
SELECT c.id FROM c
WHERE (c.ttl = -1 OR NOT IS_DEFINED(c.ttl))
  AND c.status IN ("Pending","Failed","Deferred","DeadLettered","Unsupported")
```

then `PatchOperation.Set("/ttl", <seconds>)` on each id. The `NOT IS_DEFINED`
branch matters: `nb container copy` and the WebApp copy both strip `ttl` before
upserting, so copied documents carry no `ttl` field at all. No tooling ships for
this; it is an operator action.

#### Container-level TTL on endpoint containers created before this change

Cosmos honours a document's `ttl` **only** when the container's
`DefaultTimeToLive` is set. Endpoint containers created before this change have it
unset, so every item TTL in them is inert — including the 30-day terminal and
60-second soft-delete values that have been written all along. Configuring
`UnresolvedRetentionDays` against such a container deletes nothing until an
operator enables it.

To enable it: Azure Portal → the Cosmos account → Data Explorer → the endpoint
container → **Settings → Time to Live → On (no default)**. Containers NimBus
creates from this change on need no action.

> **Flipping TTL on for an existing container activates the positive TTLs already
> stored in it.** Rows written earlier as terminal or archived (`ttl = 2592000`) or
> soft-deleted (`ttl = 60`) become deletion-eligible relative to their existing
> `_ts`, so anything already past that age is deleted shortly after the switch —
> soft-deleted rows effectively immediately. Export or back up the container
> **before** enabling TTL if you need those rows.

`DefaultTimeToLive = -1` means "TTL on, no container default": documents with no
`ttl`, and documents with `ttl = -1`, are still never expired.

### Container-level TTL on code-created `messages` and `audits` containers

The Bicep template (`deploy/bicep/templates/cosmosDB.bicep`) already creates the
`messages` container with `defaultTtl: 7776000` (90 days) and the `audits`
container with `defaultTtl: 31536000` (365 days), and the store stamps every
message document with a 90-day `ttl` and every audit document with a 365-day
`ttl`. When those containers are created lazily by application code instead of
Bicep (for example on local/dev accounts or custom account-key deployments),
container-level TTL stays off by default so those document TTLs are inert.

To bring code-created `messages` and `audits` containers to the same 90-day and
365-day expiry as a Bicep deployment for documents written by the store, opt in
with `EnableMessagesAndAuditsContainerTtl`:

| | |
|---|---|
| Option | `CosmosDbMessageStoreOptions.EnableMessagesAndAuditsContainerTtl` |
| Configuration key | `NimBus:Cosmos:EnableMessagesAndAuditsContainerTtl` |
| Environment form | `NimBus__Cosmos__EnableMessagesAndAuditsContainerTtl` |
| Default | `false` (off — code-created `messages` and `audits` containers keep TTL disabled) |

```csharp
nimbus.AddCosmosDbMessageStore(options => options.EnableMessagesAndAuditsContainerTtl = true);
```

When enabled, `messages` and `audits` containers created by `CosmosDbClient` get
`DefaultTimeToLive = -1` ("TTL on, no container default"), activating the 90-day
and 365-day per-document `ttl` values written by the store. Documents without a
`ttl` property never expire under `-1`, whereas Bicep's positive container
defaults (`7776000` and `31536000`) also expire documents that carry no `ttl`.

**What expires and is no longer available afterwards:**

- Message history (Flow tab and message details), message search results, and
  metrics older than 90 days.
- Resubmission from the CLI (`nb container resubmit`), which reads the stored
  message from `messages`.
- Audit entries older than 1 year (365 days).

**Operational rules:**

- **Set the option on both the Resolver and the WebApp before the first start.**
  Both hosts can lazily create `messages` and `audits`. Whichever touches a
  missing container first creates it and locks in its TTL setting; if only one
  host has the option on and the other creates the container first, TTL stays off
  on that container.
- **Containers created by a copy — and copied documents — are not covered.**
  Cross-account copy in the WebApp (**Copy Endpoint Data**) and
  `nb container copy` still create a missing target `messages` container without
  container-level TTL. In addition, both copy tools strip document `ttl` before
  upserting even when the target container already exists, so copied messages
  remain indefinitely under `-1` (whereas a Bicep-created `messages` container's
  positive 90-day default expires them).
- **Existing containers are never modified.** Enabling this option has no effect
  on a `messages` or `audits` container that already exists. When the option is
  on and the store resolves an existing `messages` or `audits` container whose
  `DefaultTimeToLive` is unset, it logs one warning per client and container
  (`EventId` `4200` / `CosmosContainerTtlDisabled`).
- **Enabling TTL by hand on an existing container:** apply these steps **only to
  containers whose Time to Live is currently disabled (unset)** — do not
  overwrite an existing positive default (such as Bicep's `7776000` or
  `31536000`) with `-1`, which would remove container-level expiry for documents
  without a `ttl`. Back up or export the container **first**: Cosmos DB
  [measures TTL from each document's last modification time (`_ts`)](https://learn.microsoft.com/en-us/azure/cosmos-db/time-to-live),
  so turning TTL on activates the 90-day (`messages`) and 365-day (`audits`)
  `ttl` values already stored on existing documents and makes anything whose
  `_ts` is already past that age eligible for deletion shortly after. Then
  enable it in Azure Portal → the Cosmos account → Data Explorer → `messages`
  (and `audits`) → **Settings → Time to Live → On (no default)**, or with Azure
  CLI:

  ```bash
  az cosmosdb sql container update \
    --account-name <account> --resource-group <rg> \
    --database-name MessageDatabase --name messages --ttl -1
  az cosmosdb sql container update \
    --account-name <account> --resource-group <rg> \
    --database-name MessageDatabase --name audits --ttl -1
  ```

- **Turning the option off again** leaves containers already created with TTL on
  unchanged and does not bring expired documents back.

> **Delete by status for `Pending` and `Deferred` events on Cosmos DB uses a 30-day archive TTL.**
> Operations → Delete by status hides `Pending` and `Deferred` rows via conditional archive so
> a row that transitions to `Failed` or a pending hand-off during the delete is kept rather
> than hidden. The archived row disappears from active event views and counts and, when
> container TTL is enabled, expires from Cosmos DB after 30 days (`ttl = 2592000`) instead of
> 60 seconds. `DeadLettered`, `Unsupported`, `Completed`, and `Skipped` deletions still set
> `ttl = 60`. Call `IMessageTrackingStore.EraseEventCopyAsync` when immediate physical removal
> of personal data is required, and check its result for any `Outstanding` places that still
> need retry.

#### Reserved endpoint ids

An endpoint may not be named `subscriptions`, `messages`, `audits`,
`eventschemas`, `eventreports`, `accesscontrol`, `Metadata`, `inbox`, `settings`,
`servicehealth`, `heartbeatuptimedays`, `heartbeatgaps`, `endpointacknowledgements`,
`operatoroperations`, `alertrules` or `approvalrequests` — those are the store's own
containers (`CosmosContainerDefaults.ReservedContainerIds`). Sharing one would mix endpoint tracking rows with
store data and make the container's TTL mode depend on call order, so the store
now rejects such an id instead. Comparison is case-sensitive, matching Cosmos:
`Messages` is a different container from `messages` and is allowed. An operator
who has renamed the inbox container via `CosmosInboxOptions.ContainerId` must
avoid that name too; only the default `inbox` is enforced in code.

#### Custom `ICosmosDatabaseAdapter` implementations

Endpoint-container creation now goes through
`CreateContainerIfNotExistsAsync(ContainerProperties, CancellationToken)`. An
adapter that does not implement it throws `NotSupportedException` rather than
silently creating a TTL-disabled container that accepts item TTLs and never
expires anything. The fix is a one-method override forwarding to
`Database.CreateContainerIfNotExistsAsync(containerProperties, …)`.

#### Provider scope

The SQL Server provider has no TTL mechanism and is unaffected by this setting;
it deletes by age instead, see [SQL Server retention](#retention).

## SQL Server

Add the package and register:

```csharp
services.AddNimBus(nimbus =>
{
    nimbus.AddSqlServerMessageStore(options =>
    {
        // Optional. Defaults below.
        options.Schema = "nimbus";
        options.ProvisioningMode = SchemaProvisioningMode.AutoApply;
    });
});
```

Reads connection from configuration in this order:
1. `SqlConnection` configuration value
2. Connection string named `sqlserver`
3. `SqlServerConnection` configuration value

The database needs compatibility level 130 (SQL Server 2016) or higher, for the JSON functions the
provider uses. Azure SQL databases have it by default.

The provider registers an `IHostedService` that runs DbUp on startup. The schema
scripts are embedded in the package and applied idempotently to the configured
schema (default `nimbus`).

### Provisioning modes

| Mode | Behavior |
|---|---|
| `AutoApply` (default) | Apply pending DbUp scripts on startup. Best for development and managed environments. |
| `VerifyOnly` | Read the DbUp journal table and fail fast if any embedded script is unapplied. Best for production environments where DDL is performed by the deployment pipeline. |

When using `VerifyOnly`, run DbUp from the deployment pipeline against an
arbitrary connection string before the application starts.

### Schema upgrade timeout

Each migration script runs with a command timeout of
`NimBus:SqlServer:SchemaUpgradeTimeoutSeconds` (environment form
`NimBus__SqlServer__SchemaUpgradeTimeoutSeconds`, or
`options.SchemaUpgradeTimeoutSeconds`). The default is `1800` (30 minutes); `0` sets no limit.
An upgrade that builds an index on a large `Messages` table, or runs on a small tier such as
Azure SQL Basic, can take far longer than SqlClient's 30-second default. Before this setting
such an upgrade failed with `DbUp failed to apply NimBus message-store schema: Execution Timeout
Expired`, and the host stopped at startup. A script that times out is rolled back and not
recorded, so the next start runs it again.

The hosts that use the store (WebApp, Resolver) upgrade the schema under one lock, so a second
instance that starts during an upgrade waits for it. It logs that another instance is upgrading,
waits as long as one script may run (at least a minute; without a limit when the setting is
`0`), then finds the schema up to date. If the wait runs out it fails its start and is
restarted. The Integration Intelligence classification store in the WebApp uses the same
setting for its own migrations.

Startup holds until the upgrade (or the wait for it) completes. A platform startup probe that
gives up sooner restarts the instance mid-upgrade; give it at least this long, or run the
upgrade from the deployment pipeline and use `VerifyOnly`.

### Health check

`AddSqlServerMessageStore()` registers `SqlServerMessageStoreHealthCheck`, which the WebApp
adds to `/health` and `/ready` as `sqlserver-messagestore`. It opens a connection and checks
that the schema's DbUp journal exists. The result, healthy or not, is reused for
`NimBus:SqlServer:HealthCheckCacheDuration` (default `00:00:30`; `00:00:00` checks on every
probe), and a check that takes longer than `NimBus:SqlServer:HealthCheckTimeout` (default
`00:00:05`) reports Unhealthy. The environment forms are
`NimBus__SqlServer__HealthCheckCacheDuration` and `NimBus__SqlServer__HealthCheckTimeout`.

### Retention

SQL Server has no TTL, so the WebApp runs a cleanup job that deletes rows whose
retention period ran out. Every period is **unlimited by default**:
an upgraded SQL Server deployment deletes nothing until you pin a period in host
configuration on the WebApp.

| Key (environment form `NimBus__Retention__…`) | Rows deleted when older than the period |
|---|---|
| `NimBus:Retention:OpenEventsDays` | `UnresolvedEvents` in Pending, Failed, Deferred, DeadLettered or Unsupported, by last update |
| `NimBus:Retention:ResolvedEventsDays` | Completed and Skipped rows, archived failures and removed or purged rows, by last update |
| `NimBus:Retention:MessageHistoryDays` | `Messages` (the Flow tab and message details), by when they were stored |
| `NimBus:Retention:AuditTrailDays` | `MessageAudits`, by when they were stored |

Each value is a number of days (1 to 3650; the audit trail at least 30), or `-1` /
`unlimited`. A bounded audit trail must be at least as long as every other bounded
period. An invalid value fails the WebApp at startup with the key and the value.
To match the Cosmos DB defaults, set resolved events to 30, message history to 90
and the audit trail to 365.

- The job runs once per `NimBus:SqlServer:RetentionInterval` (default `01:00:00`),
  after the schema initializer, in `DELETE TOP (5000)` batches until each period has
  nothing older than its cutoff. Each run logs the rows deleted per period and records
  them in the `nimbus.retention.deleted` metric.
- Only the WebApp registers it (`AddSqlServerMessageStoreRetention()`); the Resolver
  and other hosts never delete.
- When every period is unlimited, `SqlServerRetentionService` logs one startup
  warning (`EventId` `4100` / `SqlServerRetentionAllPeriodsUnlimited`) after the
  schema is ready, so an operator sees that automatic cleanup is off. Setting
  any bounded period stops the warning (pinning `-1` or `unlimited` still warns);
  subsequent ticks when all periods are unlimited stay at `Debug`.
- Deleting an open row takes its resubmit and skip with it. A deleted Failed row no
  longer shows in the WebApp, but its Service Bus session stays blocked.
- Script `0031_RetentionIndexes.sql` adds `IX_Messages_CreatedAtUtc` and
  `IX_UnresolvedEvents_Deleted_UpdatedAtUtc` so each batch seeks.

Settings → Retention (setting the periods from the WebApp) and pinning them through
`nb infra apply` come in later phases.

### Event ids that differ only in casing

With a case-insensitive database collation, which is the SQL Server default, two event ids that
differ only in casing in one session are stored as one tracking row. A sender that sets its own
event ids must not rely on casing to tell events apart.

### Schema layout

Single table per concern with `EndpointId` as a discriminator (no per-endpoint
table). Composite indexes target the dominant queries: per-endpoint status
counts, recent-events lists, per-event lookups. See
`src/NimBus.MessageStore.SqlServer/Schema/` for the canonical scripts.
Script `0033_UnresolvedEventsEndpointStatusInclude.sql` rebuilds
`IX_UnresolvedEvents_EndpointId_Status` with `INCLUDE (UpdatedAtUtc)` so the
per-endpoint status counts seek without a key lookup per row. The rebuild is online
on Enterprise, Azure SQL Database and Managed Instance. On editions without online
index builds (Standard, Express) it blocks writes to `UnresolvedEvents` while it runs.

## SQL-only deployment

To deploy NimBus without Cosmos DB at all (no Cosmos resources provisioned, no
Cosmos secrets required, no Cosmos packages referenced):

```bash
nb infra apply \
  --solution-id mybus \
  --environment prod \
  --resource-group rg-mybus-prod \
  --storage-provider sqlserver \
  --sql-mode provision \
  --resolver-subnet-id <resolver subnet id> \
  --webapp-subnet-id <webapp subnet id>
```

The apps sign in with their managed identities and no app setting holds a SQL password. The
identity running `nb` becomes (or must already be) the server's Entra administrator, and the
server admits only the two app subnets, each with the `Microsoft.Sql` service endpoint (or use
`--network-mode private`). A server created by an earlier `nb` still needs `--sql-admin-login`
and `NIMBUS_SQL_ADMIN_PASSWORD` until `--sql-entra-only` turns SQL authentication off. See
[Provisioned Azure SQL: identity and network](deployment.md#provisioned-azure-sql-identity-and-network).

Or to use an externally-provisioned SQL Server:

```bash
export NIMBUS_SQL_CONNECTION_STRING='Server=tcp:...;Initial Catalog=MessageDatabase;...'
nb infra apply \
  --solution-id mybus \
  --environment prod \
  --resource-group rg-mybus-prod \
  --storage-provider sqlserver \
  --sql-mode external
unset NIMBUS_SQL_CONNECTION_STRING
```

The connection string becomes the `SqlConnection` app setting of both the WebApp and the Resolver.
It travels to the deployment as a secure parameter, never on the command line, and decides how both
apps authenticate to the database. Every `nb infra apply` sets it again, so set the variable on
every run.

The Bicep templates skip Cosmos provisioning entirely when `storageProvider == 'sqlserver'`.

## Local development with Aspire

The AppHost reads `NIMBUS_STORAGE_PROVIDER`:

```bash
# SQL Server (default) — Aspire pulls the mssql container, creates the 'nimbusdb' database,
# and wires the connection string into the WebApp/Resolver automatically.
dotnet run --project src/NimBus.AppHost

# Cosmos — requires a Cosmos connection string in the 'cosmos' parameter
NIMBUS_STORAGE_PROVIDER=cosmos dotnet run --project src/NimBus.AppHost
```

The SQL Server container is provisioned with a persistent data volume,
so tables and seeded users survive AppHost restarts. Docker Desktop must
be running.

### Local sign-in via NIMBUS_IDENTITY

Setting `NIMBUS_IDENTITY=true` when launching the AppHost wires the
`NimBus.Extensions.Identity` package into the management WebApp for the
duration of the Aspire run — the WebApp serves cookie-based
username/password sign-in at `/account/login` instead of the default
Entra ID flow. Off by default; the rest of the local-dev experience is
unchanged unless the env var is set.

Identity needs SQL, so flipping the switch also auto-provisions the
Aspire-managed SQL Server container even when the message store is
Cosmos. The container, the `nimbusdb` database, the `nimbus` schema,
the eight `AspNet*` tables, and the bootstrap admin are all created on
first run — no user-secrets setup required.

**Launch.**

```powershell
# PowerShell
$env:NIMBUS_IDENTITY = "true"
dotnet run --project src/NimBus.AppHost
```

```bash
# bash / zsh
NIMBUS_IDENTITY=true dotnet run --project src/NimBus.AppHost
```

Args form also works (`dotnet run --project src/NimBus.AppHost -- --NIMBUS_IDENTITY true`).

**First sign-in.** Open the WebApp URL from the Aspire dashboard.
Unauthenticated requests redirect to `/account/login`. Sign in as:

| Field | Default | Override env var |
|---|---|---|
| Email | `admin@local` | `NIMBUS_IDENTITY_ADMIN_EMAIL` |
| Password | `Local!Admin123` | `NIMBUS_IDENTITY_ADMIN_PASSWORD` |

The defaults are also printed to the AppHost console on start-up. A
successful sign-in sets a `NimBus.Identity` cookie and lands the SPA.

```powershell
$env:NIMBUS_IDENTITY = "true"
$env:NIMBUS_IDENTITY_ADMIN_EMAIL = "you@example.com"
$env:NIMBUS_IDENTITY_ADMIN_PASSWORD = "<your-pwd>"
dotnet run --project src/NimBus.AppHost
```

**Bootstrap is one-shot.** The admin is created only when the user
store is empty. After the first sign-in, change the password from the
UI; the override env vars become inert on subsequent runs. Drop the
`nimbus.AspNet*` tables to reseed.

**Security.** These defaults are for local dev only. For Azure deployment,
pass `--identity-admin-email` and set `NIMBUS_IDENTITY_ADMIN_PASSWORD` only
in the environment of the `nb setup` process (see *SQL-only deployment*
above). Remove it after the command completes. Never set
`NIMBUS_IDENTITY_ADMIN_PASSWORD=Local!Admin123` on a deployed slot.

Implementation reference: `src/NimBus.AppHost/Program.cs` (the env-var
resolution and validation block) and
`docs/sdk-api-reference.md` § Identity Extension (the underlying
`AddNimBusIdentity` surface).

## Operator tools that are Cosmos-only in v1

These operator tools currently work only with the Cosmos provider:

- **`nb container` commands** (`delete`, `resubmit`, `skip`, `copy`, `event delete`,
  `message delete`) connect to the Cosmos account directly. On SQL deployments, use the WebApp's
  operations or the MCP tools, which work on either provider.
- **Topology → Storage** lists and deletes Cosmos containers. The WebApp hides it on SQL
  deployments.
- **Copy Endpoint Data** (WebApp Advanced Operations + `nb` CLI) — uses Cosmos
  cross-account container copy. SQL deployments should use SQL-native
  backup/restore tools instead. The WebApp surfaces a clear error when the
  active provider does not support it.
- **Storage hook webhook** — Cosmos Change Feed → Event Grid → SignalR. SQL
  deployments receive the same SignalR push events from the Resolver
  write-path (provider-neutral), so realtime UI updates work the same way for
  the operator. Both paths are coalesced per endpoint: the Resolver posts at most
  one update per endpoint per `NimBus:Flow:NotifyInterval` (default `00:00:01`)
  without holding up the message, sending up to `NimBus:Flow:NotifyMaxConcurrency`
  (default `4`) endpoints at once so a slow call for one endpoint does not delay the
  others, and the WebApp recounts and broadcasts at most
  once per endpoint per second. The last change in a burst is always pushed.

## Adding a new provider

A provider package implements `INimBusMessageStore`, which aggregates
`IMessageTrackingStore`, `ISubscriptionStore`, `IEndpointMetadataStore`, `IMetricsStore`,
`IEventSchemaStore`, `IAccessControlStore`, `IServiceHealthStore` and
`IEndpointAcknowledgementStore`. It also implements the stores the WebApp resolves
separately, such as `IHeartbeatHistoryStore`, `ISubscriptionNotificationStore`,
`IMonitorMetricsStore`, `IDashboardTokenStore`, `IOperatorOperationStore`, `IAlertRuleStore`,
`IAlertSignalStore` and `IApprovalRequestStore` (see
`SqlServerMessageStoreBuilderExtensions` for the full list), and registers an
`IStorageProviderRegistration`. Run the shared
`MessageTrackingStoreConformanceTests` (in `NimBus.Testing.Conformance`) against
your implementation.

See `NimBus.MessageStore.SqlServer` for a complete reference implementation.
