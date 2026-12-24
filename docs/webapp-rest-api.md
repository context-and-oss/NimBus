# NimBus WebApp REST API

The HTTP control plane for a NimBus installation. Used by the management SPA
that ships in `NimBus.WebApp`, and intended for external callers
(CI scripts, automation, partner integrations) over time.

This page is the human-readable companion to the machine-readable contract at
[`src/NimBus.WebApp/api-spec.yaml`](../src/NimBus.WebApp/api-spec.yaml). The
spec is the source of truth; this page exists to orient external integrators
and to be honest about which parts of "external use" work today versus which
are still on the roadmap.

## At a glance

- **Title** in the spec: *NimBus Management API*.
- **Spec version:** `1.0.0` — see [Versioning + stability](#versioning--stability) below.
- **Route prefix:** every operation lives under `/api/v1/…`, the only prefix. The unversioned `/api/…` routes were removed in NimBus 6.0.0.
- **Surface size:** 169 operations on 151 paths, across 22 tags (Admin, Event, Endpoint, AccessControl, Agent, AgentKeys, AlertRules, Approvals, Cost, DashboardTokens, McpAccess, Metrics, Monitor, MonitorFeed, EventType, Failed, Simulation, StorageHook, Application, Message, Audit, Heartbeat).
- **Auth:** ASP.NET Identity cookie or Microsoft Entra ID (interactive browser flow; [a bearer token is not accepted yet](#4-external--entra-id-bearer-token)). Effectively all `/api/…` endpoints require an authenticated principal. Four are reachable without one by design: `GET /api/v1/app/stats` (a liveness shape that discloses nothing to an anonymous caller — see [Application](#application)) and the three `POST /api/v1/storagehook/…` hooks (gated by a shared webhook key rather than a principal — see [StorageHook](#storagehook)). With NimBus Identity on, the WebApp also serves `GET /api/v1/auth/me` and `POST /api/v1/auth/logout`, which come from that extension and are not in the spec — see [Authentication](authentication.md). The agent API (`/api/v1/agent/*`) also accepts an agent API key in `X-NimBus-Agent-Key`, which admits nothing else — see [Agent API keys](authentication.md#agent-api-keys). Beyond `/api/…`, `/health`, `/alive` and `/ready` are anonymous.
- **Schema generation:** NSwag reads `api-spec.yaml` pre-build and emits server contracts (`Controllers/ApiContract.g.cs`) plus a TypeScript client (`ClientApp/src/api-client/index.ts`) — see [Code generation](#code-generation).

## Audience

Two distinct audiences share the same surface:

1. **Operators driving the WebApp SPA.** The React app under
   `src/NimBus.WebApp/ClientApp/` calls every endpoint here, authenticated by
   the cookie the user's sign-in gives.

2. **External HTTP callers.** CI scripts, partner automation, internal tools
   reaching across service boundaries. Without a browser session, they can authenticate on the routes
   that take a key or token of their own; an Entra ID access token is not accepted yet. See
   [Calling from outside the SPA](#calling-from-outside-the-spa) and
   [What's not external-ready yet](#whats-not-external-ready-yet).

## Authentication

Authentication is configured in
[`src/NimBus.WebApp/Startup.Security.cs`](../src/NimBus.WebApp/Startup.Security.cs). Which
branch runs depends on configuration. There are four shapes, and not all of them work yet:

### 1. Operator — Identity cookie

When `NimBusIdentity:ConnectionString` is configured and `AzureAd:ClientId` is
not, the WebApp runs in *Identity-only* mode: users
sign in with email + password, the server issues a cookie named
`NimBus.Identity` with an 8-hour sliding expiry, and every `/api/…` request
must carry that cookie.

This is the operator path. See [`docs/authentication.md`](authentication.md)
for password-policy, email-confirmation, and bootstrap-admin details.

### 2. Operator — Entra ID (interactive)

When `AzureAd:ClientId` is set, the WebApp uses
Microsoft Identity Web. Browser sign-in goes through OpenID Connect;
authenticated browsers carry the standard ASP.NET cookie.

### 3. Dual — Identity *and* Entra ID

Both schemes are registered, but the password scheme is the default, so only a password session is
accepted. The limit described under
[the auth providers](authentication.md#the-three-auth-providers) applies.

A policy scheme named `"Az"` is registered to forward each request to the JWT bearer, Identity or
OpenID Connect handler. It is not the default scheme, so the REST API does not use it yet.

### 4. External — Entra ID bearer token

> **Not accepted yet.** With Entra ID sign-in configured, a protected request that relies only on an
> Entra ID bearer token gets 401, because the interactive sign-in scheme is the default one. This holds
> with Entra ID alone and with both modes configured. The examples in this guide that send
> `Authorization: Bearer` show the intended use and get 401 today.

What works today on protected routes:

- the web UI's session;
- an [agent API key](authentication.md#agent-api-keys), on the agent routes (`/api/v1/agent/*`);
- a [dashboard token](authentication.md#dashboard-tokens), on the Monitor feed (`/api/v1/monitor/feed/*`).

For the MCP server, see [its own guide](mcp-server.md).

This is the intended shape, for when bearer tokens are accepted. The caller acquires an Entra
ID access token via the OAuth 2.0 client-credentials flow (or on-behalf-of for
delegated automation), then attaches it to every request:

```http
GET /api/v1/endpoint/status/count HTTP/1.1
Host: nimbus.example.com
Authorization: Bearer <access-token>
```

Audience and scope come from the WebApp's `AzureAd` registration — see
[`docs/authentication.md`](authentication.md) for the app-registration setup.
The bearer arm is `JwtBearerDefaults.AuthenticationScheme`, validated by
`Microsoft.Identity.Web`.

### Local dev shortcut

For local development *only*, setting `EnableLocalDevAuthentication=true`
installs a `"LocalDev"` scheme that authenticates every
request as a fixed test user. Startup fails fast if this flag is enabled
outside the Development environment. Never use it in
production.

## Calling from outside the SPA

The REST API [does not accept an Entra ID bearer token yet](#4-external--entra-id-bearer-token): the
call below is answered 401. It shows the intended server-to-server shape:

```bash
TOKEN=$(curl -s -X POST \
  "https://login.microsoftonline.com/$TENANT/oauth2/v2.0/token" \
  -d "client_id=$CLIENT_ID" \
  -d "client_secret=$CLIENT_SECRET" \
  -d "scope=$NIMBUS_API_AUDIENCE/.default" \
  -d "grant_type=client_credentials" \
  | jq -r .access_token)

curl -H "Authorization: Bearer $TOKEN" \
     https://nimbus.example.com/api/v1/endpoint/status/count
```

A bearer-token caller needs no antiforgery token. A script that instead reuses a browser's sign-in
cookie is treated as a browser session: it must `GET` an `/api/…` route first, and then send the
`NimBus.CSRF` cookie's value as the `X-NimBus-CSRF` header on writes, together with the
antiforgery cookie that came back. Otherwise writes get 400. See
[Cross-site request forgery](authentication.md#cross-site-request-forgery).

If you need a TypeScript / Python / Go client, point an OpenAPI generator at
[`src/NimBus.WebApp/api-spec.yaml`](../src/NimBus.WebApp/api-spec.yaml) — see
[Code generation](#code-generation).

## Versioning + stability

The REST API is versioned in its path. Version 1 is the contract:

- Every operation is served at **`/api/v1/…`**, the paths in `api-spec.yaml`,
  whose `info.version` is `1.0.0`.
- `/api/v1` is the only prefix. The unversioned **`/api/…`** routes that
  existed before 1.0.0 were deprecated in NimBus 4.12.0 and removed in 6.0.0.
  A call to one gets a 404 [problem](#errors) whose `detail` points to
  `/api/v1`: insert `/v1` after `/api`, the rest of the path, the query and
  the body are the same. A WebApp from 4.12.0 on serves `/api/v1`, so a client
  can move before the WebApp is upgraded.
- An agent host built on `NimBus.Agents` calls `/api/v1/agent/*` from 6.0.0 on.
  Version 5.x calls the removed routes, so upgrade the agent hosts before the
  WebApp. The Resolver calls the [storage hooks](#storagehook) of the same API:
  deploy it before the WebApp too.

What may change within v1, without notice beyond the release notes:

- **Additive changes only.** New operations, new optional request members, new
  response members, new `code` values on an operation's errors, and new
  members on a problem body. Clients must ignore members they don't know.
- **Never in v1:** removing or renaming an operation, a path or a member;
  making an optional request member required; changing a member's type or
  meaning; changing an operation's success status code; tightening which role
  an operation requires, except to fix a security defect (called out in the
  release notes' Compatibility section).
- Enum values are added only where an operation documents that its enum is
  open; treat an unknown value as "other".

A breaking change ships as **`/api/v2/…`**, with `/api/v1/…` deprecated but
still served for at least one major release. The `info.version` of the spec
follows SemVer: the minor rises with additive changes, the major with a new
path version. Pin your client to a released spec version rather than to
`master`.

The `/hubs/*` SignalR hub, `/mcp`, the health probes and the sign-in pages
(`/account/*`, `/login`) are not part of the versioned REST API.

## Conventions

- **Format:** every request and response body is JSON. The TS client
  serialises with `JSON.stringify`; server-side serialisation uses
  `System.Text.Json` with camelCase property names.
- **Content-Type:** `application/json` on every body-bearing request.
- **Pagination:** several endpoints use a cursor-style `continuationToken` +
  `maxItemCount` pair (e.g. `/api/v1/messages/search`,
  `/api/v1/audits/search`). Pass the value from the previous response back in to
  fetch the next page; an empty/null token means "no more pages."
- **Errors:** every `/api/…` error response is an
  [RFC 7807](https://www.rfc-editor.org/rfc/rfc7807) problem with media type
  `application/problem+json` — see [Errors](#errors).
- **HTTPS only:** redirected by `app.UseHttpsRedirection()`
  (`Startup.Pipeline.cs`).

## Errors

Every error from `/api/…` (any 4xx or 5xx status) carries the same body, the
`ProblemDetails` schema in `api-spec.yaml`:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10",
  "title": "Conflict",
  "status": 409,
  "detail": "Revoke the key before removing it.",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
  "code": "StillActive",
  "errors": ["Revoke the key before removing it."]
}
```

- **Branch on `status`**, then on `code` where the operation documents its codes
  (agent keys, dashboard tokens, MCP access, intelligence settings, antiforgery).
  `title` is the status's reason phrase and `detail` is text for a person; don't
  parse either.
- **`errors`** lists the reasons when there are several (validation, simulator
  refusals). `detail` then holds the same messages joined.
- **`traceId`** matches the server's logs and traces; quote it in a support request.
- **Other members** can appear: a contract body that some operations return on an
  error keeps its members at the top level of the problem (the session-state 409
  carries the current `SessionStateView`, a 429 carries `policy` and
  `retryAfterSeconds`). Ignore members you don't know.
- **Where the body comes from:** an operation's own error, the sign-in handlers
  (401, 403), the antiforgery check (400, `code: InvalidAntiforgeryToken`), the
  rate limiter (429, plus a `Retry-After` header), an unknown `/api/…` route (404)
  and unhandled exceptions (500; the message is shown only in the Development
  environment). Paths outside `/api/…` keep their own bodies.

The generated TypeScript client throws `SwaggerException` for every error, with
the parsed problem on `.result` and the raw body on `.response`.

## Domain reference

One subsection per OpenAPI tag, with a representative endpoint. The full
operation list lives in [`api-spec.yaml`](../src/NimBus.WebApp/api-spec.yaml);
this section is a tour, not an exhaustive enumeration.

### Endpoint

Endpoint status, sessions, and per-endpoint inspection. Example:

```bash
curl -H "Authorization: Bearer $TOKEN" \
     https://nimbus.example.com/api/v1/endpoint/status/count
```

Returns an array of `EndpointStatusCount` rows (`api-spec.yaml:10-25`).

`POST /api/v1/metadata/{endpointId}` replaces an endpoint's ownership fields while keeping its
heartbeat and subscription state. It returns **409** (`The endpoint's ownership was changed while
saving. Reload and try again.`) if another writer changes the endpoint's ownership between the
request's read and write, and **503** when the required `UpdateEndpointMetadata` audit row cannot be
written.

### Event

Inspect, resubmit, skip, and re-compose messages flowing through endpoints.
Example — resubmit a failed event by its id pair:

```bash
curl -X POST \
     -H "Authorization: Bearer $TOKEN" \
     "https://nimbus.example.com/api/v1/event/resubmit/evt-123/msg-456"
```

(Operation id `post-resubmit-event-ids`.)

Resubmit, skip and resubmit-with-changes act on the event's latest attempt: `messageId` must be the
event's `lastMessageId`. They return **409** and send nothing when it no longer is, because the
event was resubmitted or skipped meanwhile (from the Web UI or an MCP agent) or failed again; reload
the event and retry. They return **503** when the audit row cannot be written. These commands share
one guarded path with the operator MCP tools: the caller's Contributor role is re-read from the
store, the event is claimed at the version loaded, the audit row is written, and only then is the
command published.

`POST /api/v1/event/{endpointId}/getByFilter` searches events on an endpoint (requires Reader on
that endpoint). A non-blank `eventFilter.payload` requires **PiiReader** on every endpoint,
whatever the caller's role on it. Without it the answer is 403 with `code`
`PayloadSearchRequiresPiiReader`. A blank `payload` counts as absent, and every other filter
works without PiiReader. The audit row of a search records the SHA-256 of the term as
`payloadHash`, never the term.

### EventType

Catalog of registered event types and per-endpoint event-type listings.
Example:

```bash
curl -H "Authorization: Bearer $TOKEN" \
     https://nimbus.example.com/api/v1/event-types
```

#### Server-side schema-valid fake payloads

`GET /api/v1/event-types/{eventtypeid}/fake` (operation id
`get-eventtypes-eventtypeid-fake`) reflects over the registered CLR type and
returns a randomized JSON payload that is guaranteed to deserialize as the
type and pass the type's own `IEvent.TryValidate` rules (the same gate the
Compose / Resubmit-with-changes submit path applies). The WebApp's
"Generate fake data" button in the Compose dialog calls this endpoint
instead of guessing values in the browser.

Request:

```bash
curl -H "Authorization: Bearer $TOKEN" \
     https://nimbus.example.com/api/v1/event-types/CustomerRegistered/fake
```

Response shape (`200 OK`):

```json
{
  "payload": "{\n  \"CustomerId\": \"…\",\n  \"Email\": \"alex.hansen@example.com\",\n  \"FullName\": \"Alex Hansen\"\n}"
}
```

The `payload` field is a fully-formed JSON string (indented), not a
structured object — the client inserts it verbatim into the textarea. When
the type cannot be constructed (abstract, interface, or no accessible
parameterless constructor) the field is `null` and the client surfaces a
non-blocking toast. When `eventtypeid` is not registered in
`IPlatform.EventTypes` the endpoint returns `404 Not Found` with body
`"EventType not found"`. The generator strategy (seed from the authored
`static T Example`, deep-clone, randomize, validate, retry up to 5 times,
fall back to the example) lives in
`src/NimBus.WebApp/Services/FakeEventPayloadGenerator.cs`; the singleton
registration is in `Startup.cs`.

### Application

Process-wide platform stats and metadata about the running installation.

`GET /api/v1/app/stats` is reachable without credentials so liveness probes and
status monitors keep working, but its **payload is authenticated-only** (GH#93):
environment name, exact platform version and backend topology would otherwise let
an unauthenticated scanner fingerprint the deployment.

Signed in with the web UI's session — the full shape. A request with only an Entra ID bearer token gets
the anonymous shape today.

```json
{
  "env": "Production",
  "platformVersion": "1.4.2",
  "storageProvider": "Cosmos DB",
  "ticketLinkTemplate": "https://support.example.com/browse/{ticket}"
}
```

Anonymous — 200 with an empty status object (every field null or absent):

```bash
curl https://nimbus.example.com/api/v1/app/stats
```

```json
{ "env": null, "platformVersion": null, "storageProvider": null, "ticketLinkTemplate": null }
```

All four fields are declared optional/nullable in `api-spec.yaml`, so generated
clients accept either shape.

### Admin

Platform configuration and destructive maintenance operations (delete-by-To,
platform-config rotation, stale-Pending reconcile). The largest tag — 42
operations. Treat with appropriate care; most operations require operator
privileges.

### McpAccess

Settings → MCP access: `GET`/`PUT /api/v1/admin/mcp/settings`,
`POST /api/v1/admin/mcp/turn-off` and `GET /api/v1/admin/mcp/activity`. Site Owner only; every
route but `GET /settings` is under the `nimbus-admin` rate limit. The writes require the `X-NimBus-CSRF` antiforgery token that `GET`
returns, and `PUT` is fenced by the policy revision (409 when stale). See
[docs/mcp-server.md](mcp-server.md#managing-access-in-the-webapp).

### DashboardTokens

Settings → Dashboard tokens: `GET`/`POST /api/v1/admin/dashboard-tokens`,
`POST /api/v1/admin/dashboard-tokens/{tokenId}/revoke` and `DELETE /api/v1/admin/dashboard-tokens/{tokenId}`.
Site Owner only; the writes are under the `nimbus-admin` rate limit and require the `X-NimBus-CSRF`
token that `GET` returns. 501 when the storage provider cannot store tokens. See
[Authentication → Dashboard tokens](authentication.md#dashboard-tokens).

### Cost

Manage → Cost (opt-in, off by default): `GET /api/v1/admin/cost/status`,
`GET /api/v1/admin/cost/summary`, `POST /api/v1/admin/cost/refresh`, and
`PUT /api/v1/admin/cost/filter`. Site Owner only (`AccessRole.Owner`), under the
`nimbus-admin` rate limit; `POST /refresh` and `PUT /filter` require the `X-NimBus-CSRF`
token for cookie sessions. `POST /refresh` returns `409 Conflict` with
`nextRefreshAllowedAtUtc` while the 15-minute cooldown or an Azure throttle backoff is active.
`PUT /filter` persists the platform-wide list of excluded ARM resource IDs (shared across all
Site Owners) and returns the re-projected summary from the cached snapshot without issuing
extra Azure Cost Management queries; when exclusions are active, `forecastMonthEnd` is omitted.
Results are pre-tax estimates cached per WebApp instance for 6 hours by default
(`NimBus:AzureCost:CacheTtlHours`, 1–24).

### MonitorFeed

The Monitor wall's read API, for a site Reader or a dashboard token (`X-NimBus-Dashboard-Token`).
Every caller gets the same fleet-wide payload, unfiltered, composed once per cache window:

| Operation | Refresh | Holds |
|---|---|---|
| `GET /api/v1/monitor/feed/status` | 5 s | Every endpoint's status counts, estimated blocked sessions, heartbeat and acknowledgement; the environment and platform name; `tokenAccess` |
| `GET /api/v1/monitor/feed/metrics` | 30 s | 60 minute buckets of published, handled and failed; per endpoint and fleet-wide counts and average queue and processing time over the last 60 minutes |
| `GET /api/v1/monitor/feed/history` | 5 min | 72 hour buckets of the same counts; queue and processing time per hour for 24 hours; each endpoint's 24-hour average processing time |

Each response carries `generatedAtUtc` and `stale`: when the store cannot be read, the previous
result is returned with `stale: true` and the store is tried again once per refresh interval. With
nothing earlier to return the answer is 503. Responses are `Cache-Control: no-store`. A signed-in
caller without the site Reader role gets 403. The Monitor's existing ACK operations
(`/api/v1/monitor/acknowledgements`) are unchanged and do not admit a token. See
[The Monitor wall](webapp-monitor.md).

### Message

Search the message history (`/api/v1/messages/search`). Cursor-paginated.

### Failed

Unresolved failures (`Failed`, `DeadLettered`, `Unsupported`) across the endpoints the caller
holds Reader on. Three operations, each taking a `FailedSearchFilter` (endpoints, statuses,
event types, IDs, From/To, error text, UpdatedAt range):

- `POST /api/v1/failed/search` — newest first, cursor-paginated (`maxSearchItemsCount` clamped
  to 500).
- `POST /api/v1/failed/histogram` — counts per time bucket by status and endpoint, zero-filled.
  The bucket follows `period` (5 minutes for `1h` … one day for `30d`), or a custom
  `from`/`to` of up to 90 days with at most 60 buckets. `classificationsAvailable` is true
  when failure intelligence is on, so `error-groups` can group by saved classification.
- `POST /api/v1/failed/error-groups` — groups, then normalized patterns, then each pattern's
  failures; up to 5,000 failures, `truncated` beyond that. `groupBy` picks the top level:
  `errorPattern` (the default: the error category), `cause`, `guidance` or `faultOrigin`, from
  the saved classification of each failure's latest failed attempt (`lastMessageId`). Reading
  it never starts an analysis.
  - `enrichment` is `available`, `disabled`, `unavailable`, `unsupported` or `limitExceeded`
    (more failures than `NimBus:Insights:EnrichmentCeiling`). Every value except `available`
    leaves `coverage` null and returns error-category groups whatever `groupBy` asks for.
  - With classifications, the response, each group and each pattern carry `coverage`
    (`classified`, `uncertain`, `notAnalyzed`, `notEligible`), and each failure carries
    `analysisState` and, when it has a result, `category`, `guidance` and `faultOrigin`.
  - Each group has a `groupKey` and a `label`; `errorCategory` holds the label too.
  - `analysisAvailable` is false when agents can't record new classifications.

Naming an endpoint the caller cannot read returns 403.

A non-blank `errorText` requires **PiiReader** on all three operations, whatever the endpoints
searched and whatever the caller's role on them. Without it the answer is 403 with `code`
`ErrorTextSearchRequiresPiiReader`. A blank `errorText` counts as absent, and every other filter
works without PiiReader. The audit row of a search records the SHA-256 of the term as
`errorTextHash`, never the term. See
[Failed messages page](webapp-failed-messages.md).

### Audit

Search the per-event audit trail (`/api/v1/audits/search`). Same pagination
shape as Message. A row's `data` is returned to Owners only; for `completeHandoff`,
`failHandoff`, `resubmitWithChanges`, `compose` and `searchEvents`, whose data can hold
message content, the Owner needs [PII Reader](authentication.md#authorization-storage-backed-roles)
as well. `GET /api/v1/admin/mcp/activity` can show three of them, `completeHandoff`,
`failHandoff` and `resubmitWithChanges`, and returns their `reason` under the same rule.

### Metrics

Aggregations over the configurable period window (`1h`, `12h`, `1d`, `3d`,
`7d`, `30d`). Four operations: `overview`, `latency`, `failed-insights`,
`timeseries`. Example:

```bash
curl -H "Authorization: Bearer $TOKEN" \
     "https://nimbus.example.com/api/v1/metrics/overview?period=1d"
```

#### Failed insights

> **Deprecated.** The Insights page that used these three operations was folded into the
> [Failed page](webapp-failed-messages.md#grouping-by-saved-classification). They remain
> deprecated and available for as long as `/api/v1` is served; a future `/api/v2` may leave
> them out. For unresolved failures, use
> `POST /api/v1/failed/error-groups` with `groupBy`.

`GET /api/v1/metrics/failed-insights` groups failure occurrences (one per failed attempt) by error
pattern. When saved failure classifications are readable it also groups them by likely cause
and by recovery guidance, and reports coverage: `classified`, `uncertain`, `notAnalyzed` and
`notEligible`. Reading it
never starts an analysis.

- `endpointId` narrows the scope to one endpoint. `refresh=true` re-reads saved
  classifications; new failures can still lag by the 30 s metrics cache. The answer comes from a
  read that began after the request. Requests that refresh the same scope at the same time
  share that read, so they cost at most one read beyond the one already running.
- The response returns the resolved `from` and `to`, in whole milliseconds (a custom window's
  bounds are truncated to the millisecond too). Send them back unchanged to page through the same
  occurrences.
- `enrichment` is `available`, `disabled`, `unavailable`, `unsupported` or `limitExceeded`.
  Every value except `available` leaves `coverage`, `causeGroups` and `guidanceGroups` null; it
  is never reported as zero coverage. When it is `unavailable`, the WebApp log has a warning
  from `FailureClassificationReader` with the storage exception.
- `analysisAvailable` is false when agents can't record new classifications: intelligence is
  off, or only saved classifications can be read (read-only mode).
- `totalFailed` stays for existing clients and always equals `totalOccurrences`.

Two read-only routes page one group of the overview. Both take the overview's `from` and `to`,
the same `endpointId`, a `perspective` (`errorPattern`, `cause` or `guidance`), a `groupKey` from
that perspective, `pageSize` (1–100, default 50) and `continuationToken`:

- `GET /api/v1/metrics/failed-insights/occurrences`: the group's failed attempts, newest first, each
  with its analysis state, saved cause and guidance when there are any, an `operationMarker`
  (`analysisRunning`, `outcomeUnknown`, `lastAnalysisFailed` or `identityMismatch`) and the event's
  `currentStatus`, which is null when unavailable. Cause and guidance groups need saved
  classifications; error-pattern groups page without them.
- `GET /api/v1/metrics/failed-insights/patterns`: a cause or guidance group's error patterns, most
  frequent first.

Group keys are valid only for the scope that issued them and are not durable across releases; a
key with no occurrences in the requested scope is a `400`, in every perspective. A continuation
token is bound to its window, endpoint and group; reusing it elsewhere is a `400`.
Pages are live reads, not a snapshot: new classifications can move occurrences between groups.

Limits, under `NimBus:Insights`:

| Setting | Default | Range | Meaning |
|---|---|---|---|
| `EnrichmentCeiling` | 10000 | 100–100000 | Largest scope, after the endpoint filter, that is enriched; above it the response is `limitExceeded` |
| `EnrichmentCacheSeconds` | 15 | 0–30 | Lifetime of a cached classification read. 0 turns the cache off: every request, including each drill-down page, reads classifications again |
| `BulkReadBatchSize` | 500 | 50–1000 | Failures per classification-store call |
| `BulkReadConcurrency` | 4 | 1–8 | Classification-store calls in flight |
| `TopPatternsPerGroup` | 10 | 1–50 | Error patterns embedded in each cause or guidance group |

Out-of-range values stop the WebApp at startup.

The defaults suit SQL Server. Measured on a cold 10,000-failure scope (500 per call), SQL Server
took about 1.9 s with 4 calls in flight and was slower with 8 (2.8 s), while a live Cosmos DB account
took about 1.9 s with 4 and 1.45 s with 8. A Cosmos DB deployment may therefore set
`BulkReadConcurrency` to 8. A cold 10,000-failure read cost about 3,600 RU on Cosmos DB, and the
time grows linearly with the scope.

On SQL Server, the occurrence read for a long window (30 days) is dominated by reading each failed
message's error text out of its stored JSON, so no index on the existing columns speeds it up; only
a persisted or computed error-text column would. The occurrence cache bounds that cost to one read
per window every 30 seconds.

### AccessControl

Site-wide and endpoint-scoped role grants: `GET /api/v1/access-control`,
`POST`/`DELETE /api/v1/access-control/roles`, the endpoint forms under
`/api/v1/access-control/endpoint/{endpointId}`, and `GET /api/v1/access-control/me` for the
caller's resolved access. See
[Authorization: storage-backed roles](authentication.md#authorization-storage-backed-roles).

### Agent and AgentKeys

The agent API (`/api/v1/agent/*`: `catalog`, `event-types`, `subscribe`, `receive`, `publish`,
`settle`) and the Owner-only key management under `/api/v1/admin/agent-keys` (issue, rotate,
revoke, remove, `anomalies`). See [Agent API keys](authentication.md#agent-api-keys).

### AlertRules

Per-endpoint alert rules: `GET`/`POST /api/v1/endpoint/{endpointId}/alert-rules`,
`POST …/alert-rules/preview`, `PUT`/`DELETE …/alert-rules/{ruleId}`, and
`GET /api/v1/alert-rules/firing` for the endpoints with a firing rule. Setting, changing, or
previewing a non-blank `condition.errorTextContains` on a counted condition — or changing the
counting condition of a rule that retains one — requires `PiiReader`, returning `403` with code
`ErrorTextSearchRequiresPiiReader` (refused attempts record only `errorTextHash`, never the term).
Creating, updating, or deleting a rule writes a required `AlertRuleCreated`, `AlertRuleUpdated`, or `AlertRuleDeleted`
audit row before modifying the store; when the audit row cannot be written, the API returns `503`
without modifying the rule. See
[Alert rules](notifications.md#alert-rules-alerts-tab).

### Approvals

The approval inbox: `GET /api/v1/approvals`, `GET /api/v1/approvals/{requestId}` and
`POST /api/v1/approvals/{requestId}/approve` or `/reject`. Requests are filed through the MCP
server; see [Approval requests](mcp-server.md#approval-requests).

### Heartbeat

`GET /api/v1/heartbeat/page`: fleet heartbeat history and current liveness. See
[Heartbeat history page](heartbeat.md#heartbeat-history-page).

### Monitor

Monitor wall acknowledgements: `GET /api/v1/monitor/acknowledgements` and
`PUT`/`DELETE /api/v1/monitor/acknowledgements/{endpointId}`. See
[The Monitor wall](webapp-monitor.md).

### Simulation

The traffic simulator under `/api/v1/admin/simulation`: status, `settings`, `config`, `start`,
`pause` and `stop`. See [Simulating traffic from the WebApp](webapp-simulate.md).

### StorageHook

Three webhooks that tell the WebApp something changed, so it updates the pages people have open:

- `POST /api/v1/storagehook/cosmos/{endpointId}`: an endpoint's messages changed. The path
  says "cosmos" for historical reasons; it serves every storage provider.
- `POST /api/v1/storagehook/heartbeat/{endpointId}`: an endpoint's heartbeat changed.
- `POST /api/v1/storagehook/servicehealth/{serviceId}`: a platform service's liveness changed.
  Only the Resolver is accepted.

The Resolver calls all three when `NimBus:Flow:WebAppUrl` is set. An Event Grid subscription you
created on the Cosmos DB change feed can call the first. Instead of a sign-in, a call carries the
value of the `EventGrid:WebhookKey` setting:

- Send it in the `X-Webhook-Key` header. The query string (`?key=…`) still works, for existing
  Event Grid subscriptions, and is read only when the header is absent or empty.
- A missing or wrong key gets 401. So does every call when the setting is empty, except in the
  Development environment, where calls are then let through with a warning in the log.

A call that fails loses only the live update; no message is affected. Internal infrastructure
surface; not for external callers.

## Code generation

The spec is authoritative; both sides of the wire are generated from it.

- **Server contracts:** NSwag emits `Controllers/ApiContract.g.cs` pre-build
  via the `NSwag` MSBuild target in `NimBus.WebApp.csproj`. The generated
  interfaces are implemented by hand under
  `Controllers/ApiContract/*Implementation.cs`.
- **Reference TypeScript client:** the same NSwag run emits
  `ClientApp/src/api-client/index.ts` (~338 KB; not published to npm).
  Manual overrides for auth/headers live in
  [`ClientApp/src/api-client/index.extensions.ts`](../src/NimBus.WebApp/ClientApp/src/api-client/index.extensions.ts).
- **External clients:** point any OpenAPI generator at
  `src/NimBus.WebApp/api-spec.yaml` to produce a client in your preferred
  language. The TS client in this repo is a usable reference. The spec's
  first `servers` entry is `https://{host}` with a `host` variable: set it to
  your WebApp's host name (generators that support server variables expose it
  as a setting; others take the default `nimbus.example.com`, which you then
  override with the client's base-URL option). The second entry is the local
  development URL, `https://localhost:18443`. The build copies the spec to
  `wwwroot/`, but the WebApp does not serve that copy.

Swagger UI is exposed only in the Development environment
(`Startup.Pipeline.cs`), via `app.UseOpenApi(); app.UseSwaggerUi();`, and shows
a document NSwag builds from the controllers rather than `api-spec.yaml`.
Production hosts do not expose `/swagger` anonymously.

## CORS

By default the WebApp answers no cross-origin requests, so browser code on
another origin cannot call the API. Server-to-server callers are not affected
by CORS at all: call `https://<your-nimbus-host>/api/v1/…` with a credential that
[works today](#4-external--entra-id-bearer-token).

To let browser code on approved origins call the REST API, list the origins
in `Cors:AllowedOrigins` (app settings `Cors__AllowedOrigins__0`,
`Cors__AllowedOrigins__1`, …):

```json
{
  "Cors": {
    "AllowedOrigins": [ "https://portal.example.com", "https://ops.example.com:8443" ]
  }
}
```

- **Scope:** only `/api/…`. The SPA, the SignalR hub, `/mcp` and the sign-in
  pages never answer cross-origin requests.
- **No credentials:** responses never carry
  `Access-Control-Allow-Credentials`, so the browser does not send the
  WebApp's sign-in cookies. A cross-origin caller authenticates with a header:
  an agent key (`X-NimBus-Agent-Key`) on the agent routes. An Entra ID bearer
  token (`Authorization`) is not accepted yet. Cross-site request forgery therefore stays out of
  reach.
- **What is allowed:** methods `GET`, `POST`, `PUT`, `PATCH` and `DELETE`;
  request headers `Authorization`, `Content-Type`, `Accept`,
  `Idempotency-Key`, `X-NimBus-Agent-Key` and `X-Agent-Id`. The browser may
  read `Retry-After`, `Location` and `Content-Disposition`. Preflights are
  cached for 10 minutes and answered before sign-in is checked.
- **Validation:** startup fails on an empty entry, `*`, a value that is not
  a bare origin (`scheme://host[:port]`, no path or trailing slash), or an
  `http://` origin outside the Development environment.
- **Redeploys:** `nb infra apply` and the Bicep template carry `Cors__*`
  settings forward (see [Deployment](deployment.md)).

## What's not external-ready yet

One gap remains before this API can be offered to external integrators
without caveats:

1. **API-key / service-principal auth — agents only.** Agents have
   Owner-issued, revocable API keys for `/api/v1/agent/*`.
   Apart from the Monitor feed's dashboard tokens, the other protected routes
   still need a signed-in person: an Entra ID token
   [is not accepted yet](#4-external--entra-id-bearer-token). A general integrator key
   with a role and endpoint scope is planned.

Closed since the first version of this list: the
[problem error envelope](#errors), a [global rate limit](rate-limiting.md) on
every `/api/…` route, a production `servers` entry in the spec,
[`/api/v1` versioning with a compatibility policy](#versioning--stability), and
a [configuration-driven CORS allow-list](#cors). Rate limits are still
enforced per process; see [Rate Limiting](rate-limiting.md#scope).

## Audit

The centralized audit log service requires every privileged-action
handler in the WebApp to call `IAuditLogService.LogAuditAsync(...)` exactly
once, on both the success and access-denied branches. The service writes the
audit row to two independent sinks:

1. **Durable** — the configured `IMessageTrackingStore` (Cosmos DB or SQL
   Server). Surfaced by the existing audit-list endpoints
   (`GetMessageAudits`, `SearchAudits`) and the WebApp Audits page.
2. **Short-term operational** — Application Insights, via a structured
   `ILogger` scope. The well-known message string is
   `"Webapp AuditEvent occurred"` so KQL queries can pivot on it directly.

Both writes are best-effort: a failure to either sink is logged as a warning
and absorbed — the user's action proceeds either way. The commands that change
a message are the exception: resubmit, resubmit-with-changes, skip, report and
deferred reprocess use `IAuditLogService.LogRequiredAuditAsync`, which writes
the durable row before the command runs and refuses the command (503) if it
cannot.

### Choosing which actions are recorded

A site Owner can switch individual audit types off in **Settings → Audit logging**
(`GET`/`PUT /api/v1/admin/audit/settings`) — for example `SearchEvents`, which
fires on every list refresh. A disabled type is skipped by both sinks. Some
rows are always written regardless: access-denied attempts;
`UpdateAuditSettings`, which records every change to the selection; and the
commands that change a message (`Resubmit`, `ResubmitWithChanges`, `Skip`,
`ReportEvent`, `CommandNotSent` and `ReprocessDeferred`), which are not offered
in the selection.

The selection is one record per platform (`IEndpointMetadataStore.GetAuditSettings`),
cached by each WebApp instance for 30 seconds; a save takes effect at once on
the instance that saved it. If the record cannot be read, every type is
recorded. `Comment` and `Retry` rows — event history written directly by the
event trail and the Resolver — are not governed by the setting.

### Actions audited

The `MessageAuditType` enum enumerates the audit-worthy actions and the
controller method that fires each one:

| `AuditType`           | Triggered by                                              |
|-----------------------|-----------------------------------------------------------|
| `Resubmit`            | `EventImplementation.PostResubmitEventIdsAsync`           |
| `ResubmitWithChanges` | `EventImplementation.PostResubmitWithChangesEventIdsAsync` — the event type, the payload's SHA-256 and the JSON paths the edit adds, removes or changes as `Data`, never the payload's values |
| `Skip`                | `EventImplementation.PostSkipEventIdsAsync`               |
| `CompleteHandoff`     | `EventImplementation.PostHandoffCompleteAsync`            |
| `FailHandoff`         | `EventImplementation.PostHandoffFailAsync`                |
| `SearchEvents`        | `EventImplementation.PostApiEventEndpointIdGetByFilterAsync`, `FailedImplementation.PostFailedSearchAsync` / `PostFailedErrorGroupsAsync`, a refused `PostFailedHistogramAsync`, and a refused `AlertRulesImplementation.PostEndpointAlertRulePreviewAsync` — filter or preview refusal passed as `Data`, with the payload or error text term replaced by its SHA-256 (`payloadHash`, `errorTextHash`) |
| `GetEventDetails`     | `EventImplementation.GetEventDetailsIdAsync`              |
| `GetEndpointDetails`  | `EndpointImplementation.GetEndpointStatusCountIdAsync`    |
| `EnableEndpoint`      | `EndpointImplementation.PostEndpointSubscriptionstatusAsync` (body="enable")  |
| `DisableEndpoint`     | `EndpointImplementation.PostEndpointSubscriptionstatusAsync` (body="disable") |
| `PurgeMessages`       | `EndpointImplementation.PostEndpointPurgeAsync`, `AdminImplementation.PostAdminSessionPurgeAsync`, `AdminImplementation.PostAdminPurgeAsync` |
| `Compose`             | `EventImplementation.PostComposeNewEventAsync` — the event type, the payload's SHA-256 and its top-level property names as `Data`, never the payload's values |
| `ReconcileStalePending` | `AdminImplementation.PostAdminStalePendingReconcileAsync` — one row per invocation (request + counts as `Data`) plus one per repaired event |
| `UpdateAuditSettings` | `AdminImplementation.PutAdminAuditSettingsAsync` — the disabled types as `Data`; always recorded |
| `CommandNotSent`      | `OperatorCommandCoordinator` — a resubmit or skip was audited but publishing it failed, so the event was restored; always recorded |
| `UpdateMcpSettings`   | `McpAccessImplementation.PutAdminMcpSettingsAsync` / `PostAdminMcpTurnOffAsync` — the revisions and the list of changes as `Data`; always recorded |
| `McpAccessRefused`    | The operator MCP endpoint — a call refused by the MCP access policy or for a missing scope, with `AccessDenied` set; deduplicated per caller, client, reason and tool for 5 minutes per instance |
| `DashboardTokenCreated` / `DashboardTokenRevoked` / `DashboardTokenRemoved` | `DashboardTokensImplementation` — the token id, name and expiry as `Data`, never the token; always recorded |
| `UpdateEndpointMetadata` | `EndpointImplementation.PostMetadataEndpointAsync` and the MCP tool `nimbus_set_endpoint_ownership` — the endpoint ownership fields before and after as `Data` (over MCP also `channel`, `clientId` and `reason`); always recorded, and the change is refused (503 over REST, `[AuditUnavailable]` over MCP) when the row can't be written |
| `AlertSubscriptionCreated` / `AlertSubscriptionDeleted` | `EndpointImplementation.PostEndpointSubscribeAsync` / `DeleteEndpointSubscribeAsync` and the MCP tools `nimbus_subscribe_endpoint_alerts` / `nimbus_unsubscribe_endpoint_alerts` — endpoint id, subscription id (delete only), type, frequency, event types, webhook URL scheme and host only (never the full URL path or a mail address), `channel` (`ui` or `mcp`), and over MCP `clientId` and `reason`; always recorded before the store write, refusing with 503 (or `[AuditUnavailable]` over MCP) if the row can't be written. Refused calls are audited with `AccessDenied` set |
| `AlertRuleCreated` / `AlertRuleUpdated` / `AlertRuleDeleted` | `AlertRulesImplementation` (`POST` / `PUT` / `DELETE …/alert-rules`) and the MCP tools `nimbus_create_endpoint_alert_rule` / `nimbus_update_endpoint_alert_rule` / `nimbus_delete_endpoint_alert_rule` — rule audit view (or `{ before, after }` on update) with each target recorded as `{ id, type, urlHost }` (scheme and host only for webhooks, `null` for mail; never a mail address, URL path/query, or signing secret), `channel` (`ui` or `mcp`), and over MCP `clientId` and `reason`; always recorded before the store write, refusing with 503 (or `[AuditUnavailable]` over MCP) if the row can't be written. Refused calls are audited with `AccessDenied` set (error-text refusals record `errorTextHash`, never the term) |
| `ReprocessDeferred`   | `EventImplementation.PostReprocessDeferredAsync` and the MCP tool `nimbus_reprocess_deferred` — the channel and session id as `Data` (over MCP also the reason and the deferred count); always recorded, and the reprocess is refused (503) when the row can't be written. The Web UI's row is filed under the endpoint, with no event id |

Resubmit, skip and resubmit-with-changes run through `OperatorCommandCoordinator`, shared with the
operator MCP tools. Their `Data` records the channel (`WebApp` or `Mcp`), the reason and idempotency
key an MCP caller gave, the client application, the prior status and the message version. A
resubmit-with-changes row adds the event type, the SHA-256 of the edited payload and the changed
JSON paths, on both channels and on refused attempts too; the edited values are not stored. Rows
written before this change may still hold the request body.

`Retry` and `Comment` remain on the enum for backward compatibility with rows
written before the audit log service.

### Audit row shape

Each row is a `MessageAuditEntity`:

```
AuditorName     // resolved from "name" → ClaimTypes.Name → preferred_username → "anonymous"
AuditTimestamp  // DateTime.UtcNow at the moment LogAuditAsync was called
AuditType       // enum value (stored as string for forward compatibility)
Comment         // operator-typed free text (null on the new code path)
AccessDenied    // true when the authorization layer rejected the attempt
Data            // structured action context (e.g. search filter JSON), truncated to ~4 KB
EventId         // mirrors the eventId argument; null for endpoint-scoped actions
EndpointId      // mirrors the endpointId argument
```

### App Insights query template

```kql
traces
| where message == "Webapp AuditEvent occurred"
| project timestamp,
          AuditType        = tostring(customDimensions.AuditType),
          AuditorName      = tostring(customDimensions.AuditorName),
          EventId          = tostring(customDimensions.EventId),
          EndpointId       = tostring(customDimensions.EndpointId),
          AccessDenied     = tobool(customDimensions.AccessDenied),
          Data             = tostring(customDimensions.Data)
| order by timestamp desc
```

### Guarantees and non-goals

- **Best-effort, not transactional.** A failure to write the audit row does
  not fail the user action.
- **One row per event for bulk actions.** Not one row per batch — matches
  the audit-list UI's per-event granularity.
- **No PII masking inside the service.** Callers MUST pass already-masked
  content via the `Data` parameter; masking is an upstream concern.

## See also

- [`docs/architecture.md`](architecture.md) — system-level shape and where
  the WebApp sits.
- [`docs/authentication.md`](authentication.md) — credential plumbing,
  Identity / Entra setup, bootstrap admin.
- [`src/NimBus.WebApp/api-spec.yaml`](../src/NimBus.WebApp/api-spec.yaml) —
  the machine-readable contract this page describes.
- [`src/NimBus.WebApp/Startup.cs`](../src/NimBus.WebApp/Startup.cs) — auth,
  CORS, and Swagger-UI configuration.
