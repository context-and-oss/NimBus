# Authentication and Identity

How the NimBus management WebApp decides who is signed in, what to enable
where, and how operators sign in and out.

This is the operator-facing reference. For the SDK-level
`AddNimBusIdentity` API surface, see
[`sdk-api-reference.md` § Identity Extension](sdk-api-reference.md);
for storage prerequisites and the local Aspire walk-through, see
[`storage-providers.md`](storage-providers.md#local-sign-in-via-nimbus_identity).

## The three auth providers

`src/NimBus.WebApp/Startup.cs` picks exactly one of these per request,
based on what's configured:

| Provider | When it kicks in | Best for |
|---|---|---|
| **Local-dev bypass** | `EnableLocalDevAuthentication=true` AND the host is Development | One-keystroke local runs; never use in production |
| **Username / password** ([`NimBus.Extensions.Identity`](sdk-api-reference.md#identity-extension)) | `NimBusIdentity:ConnectionString` is set | SQL-backed deployments where Entra registration isn't available, plus all local sign-in testing |
| **Microsoft Entra ID** | `AzureAd:ClientId` is set | Organisations already on Entra; recommended default for production |
| **Dual (Identity + Entra)** | Both Identity and Entra are configured | Not usable for Entra users yet, see below |

> **Use one mode.** With both Identity and Entra configured, sign-in with Microsoft does not work
> yet: the password scheme is the default, and an Entra session is not accepted. Configure either
> `NimBusIdentity:ConnectionString` or `AzureAd:ClientId`.

The selection ladder lives in `Startup.cs:60–165`. The fallback redirect
(`Startup.cs:400–412`) sends unauthenticated requests to
`/account/login` when Identity is present, otherwise `/login` for the
Entra OIDC flow.

> **Security guard.** `BypassEndpointAuthorization` and
> `EnableLocalDevAuthentication` throw `InvalidOperationException` at
> startup when set in a non-Development environment. There's no way to
> ship them to production accidentally.

## Agent API keys

Agents built on `NimBus.Agents` call the agent API (`/api/v1/agent/*`) without a person signed in. A site Owner issues each agent its own key in **Settings → Agent keys**, or through the admin API below. [ADR-022](adr/022-agent-api-keys.md) records the design choices behind the keys.

| Request | Does |
|---|---|
| `GET /api/v1/admin/agent-keys` | Lists the keys, without their secrets, and returns the `csrfToken` that the requests below must send as the `X-NimBus-CSRF` header |
| `POST /api/v1/admin/agent-keys` | Issues a key. Body: `agentId` (required), optional `name` and `expiresAtUtc`, and `use` with `mcp` for an MCP key (below). The response's `key` is the full key |
| `POST /api/v1/admin/agent-keys/{keyId}/rotate` | Issues a successor with the same agent, use and grant; both work until the old key is revoked |
| `POST /api/v1/admin/agent-keys/{keyId}/revoke` | Revokes a key |
| `DELETE /api/v1/admin/agent-keys/{keyId}` | Removes a revoked or expired key |

- **Works in every sign-in mode**, Identity-only included. The key travels in the `X-NimBus-Agent-Key` header and has a scheme of its own, `AgentApiKey`, which is never a default.
- **Admits only `/api/v1/agent/*`.** A key gets 401 on every other endpoint, and its principal carries no admin marker and no object id, so it cannot hold a site or endpoint role. A key caller is not role-checked on the agent API.
- **The key names the agent.** Schema definitions, subscriptions and the audit row of a settled hand-off record the key's agent. A request whose `X-Agent-Id` names a different agent gets 403.
- **Signed-in people need a role.** A person calling the agent API needs Reader on the Agent Zone endpoint to read (`catalog`, `subscribe`, `receive`) and Contributor to change anything (`event-types`, `publish`, `settle`); a site-wide role also counts. `receive` masks the payload unless the person is a PiiReader. A person is recorded under their own name, and their `X-Agent-Id` is ignored. Under the local development bypass, `X-Agent-Id` still names the agent.
- **Shown once, stored hashed.** The full key (`nbak_<keyId>_<secret>`) appears once, when it is issued. nimbus-ops stores only a SHA-256 of the secret. Issuing, revoking and removing are Owner-only and always audited, with the key id but never the key.
- **Revocation takes effect within 30 seconds** on every instance (at most 5 minutes when the store cannot be read, after which every key is refused), and at once on the instance that saved it. A key can also carry an expiry. "Last used" is updated at most every 5 minutes per instance.

Give the key to the agent through configuration, never source code:

```csharp
builder.Services.AddNimBusAgent<MyHandler, MyEvent>(o =>
{
    o.AgentId = "enrichment-agent";             // must match the key's agent
    o.ApiKey = builder.Configuration["NimBus:Agent:ApiKey"];
    o.Subscribe("MyEvent");
});
```

The local Aspire AppHost's development sign-in bypass admits agents without a key.

### Two uses

A key is issued for one use, fixed when it is issued:

| Use | Authenticates on | Sent as |
|---|---|---|
| `agentApi` (the default, and every key stored without a use) | `/api/v1/agent/*` | `X-NimBus-Agent-Key` |
| `mcp` | `/mcp`, as an unattended workload | `Authorization: Bearer nbak_…` or `X-NimBus-Agent-Key` |

Each scheme refuses a key of the other use. An MCP key needs an expiry at most 365 days ahead, carries
its own permissions, and works only while the deployment (`NimBus__Mcp__AgentKeys__Enabled`) and the
site Owner (**Settings → MCP access → Agent API keys**) allow keys. See
[Agent API keys on /mcp](mcp-server.md#agent-api-keys-on-mcp).

## Dashboard tokens

A wall display shows the Monitor without a person signed in. A site Owner issues each wall its own
token in **Settings → Dashboard tokens** and opens the link it gives, `/Monitor#token=nbdt_…`, on
the wall. See [The Monitor wall](webapp-monitor.md).

| Request | Does |
|---|---|
| `GET /api/v1/admin/dashboard-tokens` | Lists the tokens, without their secrets, and returns the `csrfToken` that the requests below must send as the `X-NimBus-CSRF` header |
| `POST /api/v1/admin/dashboard-tokens` | Issues a token. Body: `name` (required, up to 100 characters), optional `expiresAtUtc`. The response's `token` is the full token |
| `POST /api/v1/admin/dashboard-tokens/{tokenId}/revoke` | Revokes a token |
| `DELETE /api/v1/admin/dashboard-tokens/{tokenId}` | Removes a revoked or expired token |

- **Works in every sign-in mode.** The page sends the token in the `X-NimBus-Dashboard-Token`
  header, to a scheme of its own, `DashboardToken`, which is never a default.
- **Admits only the Monitor feed** (`/api/v1/monitor/feed/*`). A token gets 401 on every other
  endpoint, ACK included, and its principal carries no admin marker, email or object id, so it
  cannot hold a site or endpoint role.
- **The URL is the credential.** The token travels in the URL fragment, after the `#`, which a
  browser never sends to a server: it stays out of request logs, Application Insights and
  `Referer`. It does land in the wall browser's history and bookmarks, so issue one token per wall
  and revoke a wall's token when the screen is retired.
- **Shown once, stored hashed.** The full token (`nbdt_<tokenId>_<secret>`) appears once, as part of
  the link. nimbus-ops stores only a SHA-256 of the secret. Issuing, revoking and removing are
  Owner-only and always audited (`DashboardTokenCreated`, `DashboardTokenRevoked`,
  `DashboardTokenRemoved`), with the token id but never the token.
- **Revocation takes effect within 30 seconds** on every instance, and at once on the instance that
  saved it. While the store is unreachable an instance keeps trusting its last read for at most
  2 minutes, then refuses every token. A token can carry an expiry; Settings proposes one year.
- **Needs a storage provider that stores tokens.** Cosmos DB, SQL Server and the in-memory store
  do. Without one the admin API answers 501.

The local Aspire AppHost's development sign-in bypass signs every request in, so a token-only
wall can only be tried with `NIMBUS_IDENTITY=true`.

## Enabling username/password

The Identity provider needs three things: the package wired in (already
shipped via `NimBus.WebApp.csproj` ProjectReference), a SQL connection
string, and at least one user.

### Locally with Aspire

```powershell
$env:NIMBUS_IDENTITY = "true"
dotnet run --project src/NimBus.AppHost
```

Docker Desktop must be running — Aspire pulls the mssql container,
creates the `nimbusdb` database, applies the Identity schema, and seeds
the bootstrap admin on first run. No user-secrets configuration is
needed for the SQL side. The AppHost prints a banner with the default
credentials. See
[`storage-providers.md` § Local sign-in](storage-providers.md#local-sign-in-via-nimbus_identity)
for the full walk-through.

### On Azure (via the `nb` CLI)

```powershell
$env:NIMBUS_SQL_ADMIN_PASSWORD = '<sql-pwd>'
$env:NIMBUS_IDENTITY_ADMIN_PASSWORD = '<pwd>'
nb setup `
  --solution-id nimbus --environment dev `
  --resource-group rg-nimbus-dev --location northeurope `
  --storage-provider sqlserver --sql-mode provision `
  --sql-admin-login <sql-admin> `
  --identity-admin-email <admin-email>
Remove-Item Env:NIMBUS_SQL_ADMIN_PASSWORD
Remove-Item Env:NIMBUS_IDENTITY_ADMIN_PASSWORD
```

The bicep wires the WebApp app settings
(`deploy/bicep/deploy.webapp.bicep`), seeding `NimBusIdentity__*` from
the CLI input. `RequireEmailConfirmation` is forced to `false` so the
bootstrap admin can sign in without SMTP setup.

**Post-deploy hygiene.** Remove `NimBusIdentity__Bootstrap__Password`
from the WebApp app settings after the first sign-in. The hosted
service is idempotent — it no-ops once any user exists — so leaving
the settings in is functionally harmless, but the password sitting in
plain Azure config is a leak waiting to happen.

## Bootstrap admin

When `NimBusIdentity:Bootstrap:Email` and `Bootstrap:Password` are both
set AND the user store is empty,
`IdentityInitializerHostedService` (in `NimBus.Extensions.Identity`)
creates one `NimBusUser` with `EmailConfirmed=true` during host
start-up. The service also creates the Identity schema (default
`nimbus`) and the eight `AspNet*` tables if they're not there yet.

Idempotency means the bootstrap is fire-and-forget:

- Drop the `nimbus.AspNet*` tables and the next boot re-seeds.
- Change the password from the management UI after first sign-in;
  later boots no-op even with the original bootstrap env vars still set.

## Signing in and out

### Endpoints

| Method | Route | Purpose |
|---|---|---|
| GET | `/account/login` | Login form (Razor view from Identity package) |
| POST | `/account/login` | Submit credentials |
| GET | `/account/register` | Self-registration form |
| POST | `/account/register` | Create a user |
| GET | `/account/forgot-password` | Password-reset request form |
| POST | `/account/forgot-password` | Send a reset link (needs SMTP and `PublicBaseUrl`) |
| POST | `/account/reset-password` | Apply a reset token |
| GET | `/account/confirm-email` | Email verification callback |
| POST | `/account/logout` | Razor form-post logout |
| GET | `/api/v1/auth/me` | SPA-facing current-user JSON (200 + `isAuthenticated`) |
| POST | `/api/v1/auth/logout` | SPA-facing logout (204) |

The management WebApp's sidebar shows the signed-in user and a sign-out
icon button in its footer. `GET /api/v1/me` names the user and how they
signed in, and the sign-out follows from that. For a username/password
sign-in, the button POSTs to `/api/v1/auth/logout` and goes to
`/account/login`. For an Entra ID sign-in, it opens
`/MicrosoftIdentity/Account/SignOut`, a GET route of the Microsoft sign-in
library, which ends the NimBus session and the Entra session and then shows
`/signed-out`, a page that does not start a new sign-in. For Entra to return
there, add `https://<webapp-host>/signout-callback-oidc` as a web redirect URI
of the app registration, next to the sign-in callback: Microsoft requires the
return address to be registered. `AzureAd:SignedOutRedirectUri` sets another
landing page; with `/` the person is sent to sign in again. The local-dev bypass
has no session to end, so the footer is hidden.

### Cookie

| Property | Value |
|---|---|
| Name | `NimBus.Identity` |
| `HttpOnly` | true |
| `Secure` | always |
| `SameSite` | Lax (default) |
| Lifetime | 8 hours, sliding expiration |
| Login redirect | `/account/login` |
| Logout redirect | `/account/login` |

Configured at `src/NimBus.Extensions.Identity/ServiceCollectionExtensions.cs:54–64`.

### Password policy

Enforced by `AddIdentity` at registration time
(`ServiceCollectionExtensions.cs:39–50`):

- 12 characters minimum (existing accounts with a shorter password can
  still sign in; the rule applies when a password is set)
- one lowercase, one uppercase, one digit
- non-alphanumeric not required
- unique email required
- account locks after 5 failed attempts for 15 minutes

Password policies aren't configurable via `NimBusIdentityOptions`
today. If you need to relax or tighten them, fork the registration
call.

### The `Host` header

The confirm-email and password-reset links use `NimBusIdentity:PublicBaseUrl`, so a forged
`Host` header can no longer send a genuine reset mail to another site. Other code may still read
the request host, so a deployment should also accept only its real host names:

| Hosting mode | Can an arbitrary `Host` reach the WebApp? |
|---|---|
| Azure App Service (the Bicep in `deploy/bicep/deploy.webapp.bicep`) | No. The App Service front end routes by host name and only forwards requests for the site's default or bound custom domains. |
| Local Aspire stack (`src/NimBus.AppHost`) | Yes. Kestrel listens directly and `AllowedHosts` is `*`. |
| Self-hosted Kestrel, containers, Kubernetes or a reverse proxy that passes `Host` through | Yes, unless the proxy or ingress rejects unknown hosts. |

For self-hosted and proxied deployments, set `AllowedHosts` (for example
`AllowedHosts=nimbus.example.com;www.nimbus.example.com`) or configure `HostFilteringOptions` to
the real host names; the shipped `appsettings.json` allows every host. The WebApp does not call
`UseForwardedHeaders`, so `X-Forwarded-Host` is ignored and only the `Host` header itself matters.

## Cross-site request forgery

A write from a browser session must carry an antiforgery token in the `X-NimBus-CSRF` header. A
browser session here means a POST, PUT, PATCH or DELETE that carries a sign-in cookie: the Entra
cookie or `NimBus.Identity`. Those are the only requests a forged cross-site request can use,
because the browser attaches the cookie by itself. A missing or wrong token gets 400. This adds to
the cookie's `SameSite=Lax`, which already keeps it off cross-site POSTs in current browsers.

- **The SPA does it for you.** Every `GET /api/…` from a browser session returns the token in the
  readable `NimBus.CSRF` cookie (with the HttpOnly antiforgery cookie it pairs with), and the
  generated API client sends it on every write.
- **Header-authenticated callers need no token**: Entra bearer tokens, agent API keys
  (`X-NimBus-Agent-Key`), dashboard tokens (`X-NimBus-Dashboard-Token`, read-only) and the MCP
  endpoint. A browser can't attach their headers to a cross-site request.
- **Agent keys and MCP access are stricter.** Their writes need the token even without a cookie,
  and their `GET` returns it as `csrfToken`.
- **The local development bypass is not covered.** `EnableLocalDevAuthentication` signs every
  request in without a cookie. It works only in the Development environment.

The rule is applied by `CookieAntiforgeryConvention` to every generated API controller except the
anonymous storage hook (`src/NimBus.WebApp/Csrf/`). Why it is built this way:

- **A convention-applied filter, not `[AutoValidateAntiforgeryToken]`.** The controllers are
  generated by NSwag, so an attribute can't be added to them by hand. The framework attribute would
  also refuse every bearer and agent-key write, and it breaks test hosts that load the controllers
  with plain `AddControllers()`, where its services are not registered. The filter acts only on an
  unsafe method that carries a sign-in cookie.
- **Cookie names come from each registered cookie scheme's options**, so ASP.NET Identity's
  `NimBus.Identity` cookie and the Entra web app's chunked `.AspNetCore.Cookies` both make a write
  need the token. This check does not sign anyone in: see [the auth providers](#the-three-auth-providers)
  for which sessions are accepted.
- **The token cookie is issued on authenticated API `GET`s, not with `index.html`**, so it works under
  the Vite dev server, which serves the shell itself, and follows a change of user without a reload.
- **CodeQL's `cs/web/missing-token-validation` alerts stay open by design.** The query recognises
  antiforgery attributes, not a convention-applied filter; dismiss them with a reference to this
  section.

## Configuration reference

All `NimBusIdentity:*` keys (read from any standard ASP.NET Core
configuration provider — `appsettings.json`, env vars with `__`
separator, user-secrets, Azure App Service settings):

| Key | Default | Notes |
|---|---|---|
| `NimBusIdentity:ConnectionString` | (unset) | When set, opts the WebApp into the Identity-only auth branch. The same SQL DB can host both the message store and Identity (different schemas). |
| `NimBusIdentity:Schema` | `nimbus` | Schema for the eight `AspNet*` tables. Must be a SQL-safe identifier. |
| `NimBusIdentity:RequireEmailConfirmation` | `true` | `false` lets the bootstrap admin sign in without SMTP. |
| `NimBusIdentity:EnableEntraIdLogin` | `false` | Shows a *Sign in with Microsoft* button on `/account/login`. |
| `NimBusIdentity:PublicBaseUrl` | (unset) | Public URL of the WebApp, such as `https://nimbus.example.com` or `https://example.com/nimbus`. Confirm-email and password-reset links are built only from it, never from the request's `Host` header. When unset, no confirmation or reset mail is sent, an error naming the key is logged, and the page answers as usual. Startup fails with `ArgumentException` when the value is not an absolute `http`/`https` URL or contains a query (`?`) or fragment (`#`). See [The `Host` header](#the-host-header). |
| `NimBusIdentity:Bootstrap:Email` | (unset) | First-admin email — seeded once when the user store is empty. |
| `NimBusIdentity:Bootstrap:Password` | (unset) | First-admin password. |
| `NimBusIdentity:Bootstrap:DisplayName` | (unset) | Optional display name for the seeded admin. |
| `NimBusIdentity:Smtp:Host` | (unset) | SMTP server for confirmation / reset mail. Warns if empty. |
| `NimBusIdentity:Smtp:Port` | `587` | |
| `NimBusIdentity:Smtp:FromAddress` | (unset) | |
| `NimBusIdentity:Smtp:FromName` | `NimBus` | |
| `NimBusIdentity:Smtp:Username` | (unset) | Optional SMTP auth. |
| `NimBusIdentity:Smtp:Password` | (unset) | Optional SMTP auth. |
| `NimBusIdentity:Smtp:UseSsl` | `true` | |

### Authorization: storage-backed roles

Authorization (as opposed to authentication) uses storage-backed
access-control lists: **Reader < Contributor < Owner** site-wide and
per-endpoint, plus the orthogonal **PII Reader** capability (raw
payload reveal — not implied by Owner). Site Owners manage the lists on
the WebApp's **Access Control** page; entries are email addresses or
Entra object IDs. Grants are stored in the message store (Cosmos
container `accesscontrol` / SQL table `AccessControl`) and take effect
immediately on the mutating instance (≤45s elsewhere).

While the access store cannot be read, an instance keeps using the list it read last for ordinary
requests, unless access was changed on this instance since; then stored roles are refused until a
read succeeds. Live-update connections, and operator actions that check the role with a fresh read (such
as resubmit, skip, report and approval decisions), are refused for stored roles during that time. A
change made on another instance reaches it with its next successful read. Each failed read logs the
warning `Access-control list could not be read` with the read path (`ordinary` or `fresh`), whether
it was a store error or a timeout, the exception type (a timeout before the read started has none)
and, where available, the Cosmos DB status code or SQL Server error number.

Searching an endpoint's events by payload text requires PII Reader on every endpoint, for every role
(including Owners). Every other filter works without PII Reader. A site Owner can grant PII Reader on
the Access Control page.

To retire a sensitive member of an event class, keep it public with `[Sensitive]` and stop serializing
it (`[JsonIgnore]` from `Newtonsoft.Json`) for as long as stored payloads can hold it. Keep its JSON
name too: a `[JsonProperty("contact_email")]` stays next to `[JsonIgnore]`. A member that is removed,
made non-public or no longer has the stored name is not masked in those payloads.

Error text, stack traces and log lines can quote a payload. Without PII Reader, the values of the
event's `[Sensitive]` fields are replaced by `***` in them, credential-shaped values are redacted
and file paths in a stack trace are cut to the file name. The values are read from the event's stored
messages. Text that can't be checked is shown as `[REDACTED:unverified-text]`: the event type is
missing from the catalog, no payload is stored, the page needs the messages of more than 500
events, or the search takes too long: more than a second for one search, or ten for all the text of
one call. A page that reads its text in two calls, such as the occurrences in Insights, has ten
seconds for each. That is logged as a warning. Event types without `[Sensitive]` fields keep their
text, except for credential-shaped values, file paths in a stack trace, text that takes too long to
search, text with JSON in it that can't be checked, for example because it is cut off, and, for a type whose fields can't all be classified, text past those 500 events. The scrubber finds values as they
are in the payload: a value an adapter reformats (upper-cased, cut, a date in another format) is not
recognized, so keep personal data out of exceptions and logs. WebApp error, trace and log scrubbing
matches escaped spellings, equivalent ISO timestamps, equivalent numeric values, and in a post-pass
complete written ISO and `/Date(...)/` date strings surviving the first pass (including forms with
both slashes escaped as `\/`; a failed second read adds nothing); very short marked values such as
`0` or `1` can replace matching digits inside other numbers. Failure evidence, classification
rationales and approval texts match the parser's normalized values literally (for example, trailing
decimal zeros such as `19.90` and alternate exponent spellings such as `1e40` are not matched
verbatim), plus the same post-pass for surviving complete written ISO and `/Date(...)/` date strings
(both slashes escaped), without full JSON-escape or numeric-equivalence matching.
The reason of a [pending handoff](pending-handoff.md#operator-surface-nimbuswebapp) is shown under the same rule. It counts towards the same 500 events and ten seconds, and past either it is withheld before an error text is. Events of a type that is known to hold no `[Sensitive]` field need no read and don't count towards the 500. A type whose fields can't all be classified, such as one with an `object`, an interface that is not a collection, or a dictionary without text keys, is read even if it holds none.

Searching failed messages by error text requires PII Reader too, for every role, because the search
matches the text as stored. The other filters of the Failed page do not require it. Alert rules
follow the same rule: previewing a draft with an error text filter (in the WebApp or over the REST
API), and creating a rule with one or setting, changing, or altering the counting condition of a
rule that keeps one (over REST or MCP), require PII Reader. An Owner without PII Reader can still
rename, enable or disable, change timing or targets, delete, or clear the error text filter on an
existing rule. The filter text is readable rule configuration (seen by endpoint Readers and in rule
audit rows), so keep personal data out of it; outbound mail and webhook notices omit it.

The data of an audit row is shown to Owners. For the audit types whose data can hold message content
(`CompleteHandoff`, `FailHandoff`, `ResubmitWithChanges`, `Compose` and `SearchEvents`) an Owner
needs PII Reader as well; without it the row is shown without its data.

An email entry matches a user whose sign-in name or email is that
address: the `email`, `upn`, `preferred_username` and `unique_name`
claims of an Entra token, or the account's email for an Identity user.
The display name (`name`) is never matched, because whoever creates or
invites an account chooses it. An object ID entry matches the `oid`
claim and is the most precise way to grant an Entra user or workload.

**Bootstrap / compat.** The internal `EIP_Management` marker claim maps
to site Owner, so the first Owner never locks themselves out of an
empty store. The marker is materialized by any of:

| Source | How |
|---|---|
| `Authorization:AdminGroupObjectIds` | Entra group **object IDs** (array or comma-separated) whose members become site Owners — requires the app registration to emit group claims (`groupMembershipClaims: SecurityGroup`) |
| `Authorization:AdminUserObjectIds` | Individual Entra user object IDs (oid) that become site Owners |
| `LocalDevAuthHandler` | Local dev sign-ins are site Owners (but NOT PII Readers) |
| Identity role mapping | An Identity user in a role named `EIP_Management` |

On App Service, set e.g. `Authorization__AdminUserObjectIds` =
`<user-object-id>` (applied by `EntraAdminClaimsTransformation` on the
Entra-only auth branch). The deploy bicep preserves `Authorization__*`
app settings across infra re-applies, same as `AzureAd__*`.
Code-defined `endpoint.RoleAssignments` object IDs map to endpoint
Owner. `Authorization:GrantPiiReaderInDevelopment` grants PII Reader in
Development only (startup fail-fast elsewhere).

Entra ID configuration (when `AzureAd:ClientId` is set, the WebApp
takes the Entra branch — and the dual branch when Identity is also
configured):

| Key | Required | Notes |
|---|---|---|
| `AzureAd:Instance` | yes | Usually `https://login.microsoftonline.com/` |
| `AzureAd:TenantId` | yes | Tenant GUID |
| `AzureAd:ClientId` | yes | App-registration client ID — the trigger for the Entra branch |
| `AzureAd:Domain` | yes | `<tenant>.onmicrosoft.com` |
| `AzureAd:CallbackPath` | yes | `/.auth/login/aad/callback` (matches `appsettings.json`) |
| `AzureAd:ClientCredentials:0:SourceType` | recommended | Set to `SignedAssertionFromManagedIdentity` with a Managed Identity Federated Identity Credential on the Entra app registration for secretless OIDC (configured automatically by `nb auth entra` and `nb setup --auth entra-auto`). |
| `AzureAd:ClientSecret` | conditional | Confidential client secret; unnecessary when using `SignedAssertionFromManagedIdentity`. |

When no provider is configured (no local-dev bypass, no Identity and an
empty `AzureAd:ClientId`), the WebApp refuses to start with
`No sign-in method is configured for the NimBus WebApp`. Before this
check it started and then failed every request with `IDW10106: The
'ClientId' option must be provided`. The fix is to configure one
provider: Identity for SQL-backed deployments without an Entra
registration, otherwise Entra. The Aspire AppHosts turn on the local-dev
bypass themselves unless Identity is enabled.

## Application Insights log queries

The management API's event logs endpoint
(`GET /api/v1/event/details/{endpointId}/{id}/logs`) reads an event's traces
through the Application Insights query API
(`https://api.applicationinsights.io/v1/apps/{AppInsights:ApplicationId}/query`).
Microsoft retired API keys for that API on 2026-03-31
([announcement](https://learn.microsoft.com/answers/questions/2260881/api-keys-for-querying-data-from-azure-monitor-appl)),
so the WebApp sends a Microsoft Entra bearer token instead. It gets the
token from `DefaultAzureCredential` for the scope
`https://api.applicationinsights.io/.default`.

| Where the WebApp runs | Identity | Access it needs |
|---|---|---|
| App Service | The site's system-assigned managed identity | **Reader** on the Application Insights component. `deploy.webapp.bicep` grants it whenever `appInsightsAppId` is set, which `nb infra apply` always does. When the component is workspace-based and its workspace is in the deployment's resource group, the identity also gets **Log Analytics Reader** on the workspace; Microsoft documents Reader on the component as enough in resource-context access mode, which the NimBus workspace uses, so this is a safeguard until that is verified for this query path |
| Locally | Your developer credential (Azure CLI, Visual Studio, …) | Reader, or any role with `Microsoft.Insights/components/query/read`, on the component |

Reader is the role Microsoft documents for
[Entra-authenticated queries](https://learn.microsoft.com/azure/azure-monitor/app/azure-ad-authentication#query-application-insights-by-using-microsoft-entra-authentication).
Monitoring Reader works too, but it adds permissions the WebApp doesn't need.

- With `AppInsights:ApplicationId` empty (the local default), the WebApp
  requests no token and the endpoint returns no logs.
- Locally, if the token request fails with `ManagedIdentityCredential
  authentication failed`, set `AZURE_TOKEN_CREDENTIALS=dev` so
  `DefaultAzureCredential` skips managed identity and uses your developer
  credential.
- `AppInsights:ApiKey` is not read, and `deploy.webapp.bicep` takes no API key.
- An older deployment can still have a `management-app` API key on the
  component. It can't query any more, and `nb infra apply` leaves it in place.
  To remove it, run
  `az monitor app-insights api-key delete --app <component> --resource-group <rg> --api-key management-app`.
- When a query fails, the WebApp logs a `GetEventDetailsLogsIdAsync` warning
  and the endpoint returns an empty list. A 403 usually means the role assignment is missing or
  hasn't propagated yet (allow a few minutes after the deployment). If the
  component is workspace-based and its Log Analytics workspace uses the
  *Require workspace permissions* access control mode, Reader on the
  component isn't enough: also grant the identity read access to the
  workspace ([access control modes](https://learn.microsoft.com/azure/azure-monitor/logs/manage-access#access-control-mode)).

## Where things live (source pointers)

| Concern | File |
|---|---|
| Auth branch ladder | `src/NimBus.WebApp/Startup.cs:60–165` |
| Fallback redirect to login | `src/NimBus.WebApp/Startup.cs:400–412` |
| `AddNimBusIdentity` DI registration | `src/NimBus.Extensions.Identity/ServiceCollectionExtensions.cs` |
| Schema creation + bootstrap admin | `src/NimBus.Extensions.Identity/Services/IdentityInitializerHostedService.cs` |
| Razor login / register / reset views | `src/NimBus.Extensions.Identity/Controllers/AccountController.cs` |
| SPA-facing `/api/v1/auth/*` | `src/NimBus.Extensions.Identity/Controllers/AuthApiController.cs` |
| Sidebar user footer + sign-out | `src/NimBus.WebApp/ClientApp/src/components/sidebar-user-footer.tsx` |
| Aspire opt-in (`NIMBUS_IDENTITY`) | `src/NimBus.AppHost/Program.cs` |
| Bicep app-setting wiring | `deploy/bicep/deploy.webapp.bicep` |
| Application Insights query token | `src/NimBus.WebApp/Services/ApplicationInsights/ApplicationInsightsAuthenticationHandler.cs` |
| WebApp role assignments (incl. Reader on Application Insights) | `deploy/bicep/templates/roleAssignments.bicep` |
| CLI flags for the bootstrap admin | `src/NimBus.CommandLine/Commands/SetupCommand.cs` (search `--identity-admin-`) |

## See also

- [`webapp-rest-api.md`](webapp-rest-api.md)
  — how to *call* the management API once you have a credential; an Entra ID
  bearer token is not accepted there yet. This page covers credential setup only
- [`storage-providers.md` § Local sign-in via NIMBUS_IDENTITY](storage-providers.md#local-sign-in-via-nimbus_identity)
  — the click-by-click local walk-through
- [`sdk-api-reference.md` § Identity Extension](sdk-api-reference.md)
  — the underlying `AddNimBusIdentity` API
- [`extensions.md`](extensions.md) — the wider NimBus extensions catalogue
