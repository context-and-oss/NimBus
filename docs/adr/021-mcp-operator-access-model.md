# ADR-021: The Operator MCP Server Lives in the WebApp, Under a Deployment Ceiling and a Live Owner Policy

## Status
Accepted (2026-10). The server shipped in v4.0.0, the Owner policy and the server prompts and
instructions in October 2026, and the recovery tools in November 2026.

## Context

Operators wanted AI agents to observe endpoint health, investigate failed messages and carry out
single-message recovery. NimBus already had an MCP server, `NimBus.Mcp`, a local stdio process. It
only worked against local-development authentication, and it talked to the bus directly.

Any channel that changes messages has to keep what the Web UI guarantees: the endpoint roles in the
access-control lists, payload redaction, the audit trail and the Resolver command path. It also has
to be something a site Owner can restrict, and switch off in a hurry, without Azure access.

## Decision

1. **The server runs inside the WebApp** as an opt-in `/mcp` Streamable HTTP endpoint
   (`src/NimBus.WebApp/Mcp/`). Its tools call the same services the REST API uses, so every call goes
   through the same authorization, redaction, audit and Resolver path. `NimBus.Mcp` was removed.
   In Azure it authenticates with its own Entra bearer scheme and `nimbus.*` scopes, bound to `/mcp`
   only; under Aspire it accepts the local-development caller.
2. **Two layers decide what an agent may do.** The deployment sets the ceiling and the trust anchor:
   whether `/mcp` exists, the Entra tenant, client and App ID URI, allowed origins and rate limits.
   Those are app settings and need a restart. A site Owner's policy in **Settings → MCP access**
   (`McpAccessSettings`) can only narrow that ceiling: switch tools off, restrict people, clients and
   endpoints, lower limits. A call proceeds only when the ceiling, the policy, the Entra scope or app
   role, the NimBus role on the endpoint and the message state all allow it.
3. **The policy applies live and fails closed.** Each instance re-reads it at most every 30 seconds
   (`McpAccessPolicyProvider`), and the instance that saved it applies it at once. A failed read
   keeps the last policy; before the first successful read `/mcp` answers `503 [Unavailable]`. The
   "turned off" check sits in `McpRequestGuardMiddleware`, before authentication.
4. **Guidance ships on the server.** Workflows are MCP prompts (`Mcp/Prompts/OperatorPrompts.cs`)
   and platform knowledge is the server instructions (`Mcp/OperatorInstructions.cs`). Prompts are
   static text, never data, and are hidden when the policy makes the tools they lead to unavailable.
   There is no client-side package.
5. **Only resubmit-shaped commands are journaled.** Resubmit, skip and resubmit with changes claim
   the message by archiving it and produce a response parented to the command, which is what the
   operation journal and its reconciler rely on. Settling a handoff, reprocessing deferred messages
   and skipping a deferred tracking row have neither property, so they return their result directly.
6. **Over MCP a handoff settlement is audited before it is sent:** claim, required audit, send; a
   failed send releases the claim and is audited as `CommandNotSent`. The Web UI and the agent API
   keep their older order (send, then best-effort audit).

## Alternatives considered

- **A standalone or local stdio MCP server.** Rejected. It would either bypass the Resolver command
  path, the access-control lists, redaction and audit, or it would only proxy `/mcp`. The hosted
  endpoint already runs in the customer's own subscription, with no NimBus-operated service in the
  data path.
- **Editable Entra settings in the WebApp.** Rejected. They are the trust anchor; changing who can
  obtain a token should need Azure access.
- **A policy that needs a restart,** like other WebApp features. Rejected: a kill switch must take
  effect at once.
- **Removing the `/mcp` route at runtime.** Rejected. Endpoint routing is built at startup; a gate in
  the existing guard middleware is simpler.
- **Failing open when the policy cannot be read.** Rejected. It could quietly undo a restriction, and
  the defaults may be wider than the saved policy. (Audit settings fail open; this deliberately does
  the opposite.)
- **Restricting people and clients only in Entra** (assignment required, pre-authorized clients).
  Still possible and combinable, but it needs Entra admin rights; the policy gives NimBus Owners a
  narrower control of their own.
- **A daily change budget per caller in the policy.** Deferred at the time: audit rows record the
  `name` claim, which is not unique. The operation journal later made per-agent budgets possible for
  unattended resubmits.
- **A Claude Code plugin** carrying the knowledge and a connect skill. Built and dropped in October
  2026: Claude Code sent the plugin's `oauth.clientId` to Entra as the literal `${user_config…}`
  placeholder, and Entra has no dynamic client registration, so the plugin could not connect;
  installing from a marketplace cloned over SSH and failed without a GitHub SSH key. Server
  instructions reach every MCP client, ship with the tools they describe and cannot drift from them.

## Consequences

- An agent can do nothing over MCP that the Web UI would not let the same person do, and every
  change is audited under the person or workload that made it.
- A site Owner can turn MCP off or narrow it within 30 seconds on every instance; a command whose
  audit row was written before a turn-off still completes.
- Widening beyond the deployment ceiling needs an app-settings change, so a hijacked Owner session
  cannot change who may obtain a token.
- Connecting a client is documented in [the MCP server guide](../mcp-server.md) rather than packaged.
- See [ADR-022](022-agent-api-keys.md) for hosted agents that can send only a fixed secret.

## Update — 2026-12-29 — Endpoint setup, webhook signing secrets, and definition versions

Endpoint configuration for ownership, webhook alert subscriptions, and alert rules was added to `/mcp`
rather than split into a separate MCP server or REST-only client tooling, so configuration calls share
the WebApp's authorization, validation, and audit path under MCP's own per-caller mutation limit.

- **One opt-in switch and one delegated scope.** Endpoint setup requires a delegated caller holding
  `nimbus.setup` (supplementing the existing `nimbus.observe` permission under Entra, with no matching
  workload app role), endpoint Owner (or site Owner), and the site Owner's **Set up endpoints** switch
  (off by default). Unattended workloads and MCP agent keys are refused, and listing alert
  subscriptions is hidden alongside the write tools because it shows webhook addresses restricted to
  Owners. Access lists, policy summaries, and agent-key summaries are readable over MCP; managing
  access control, MCP policy, agent keys, and deployment webhook settings (`SigningKey`,
  `BearerTokens`) stays outside MCP.
- **No webhook signing secrets over MCP; destination and frequency fences.** An MCP server cannot
  enforce whether tool arguments or results enter a model's context, whether the caller is a person or
  a workload. No setup tool derives, returns, or accepts a webhook signing secret, and every webhook
  URL added or changed over MCP must fall under an administrator-configured
  `NimBus:Alerts:Webhook:BearerTokens` prefix so the receiver authenticates delivery with the sender's
  Entra bearer token; destinations outside those prefixes are refused because a receiver could not
  verify them without a signing secret. Creating mail subscriptions and adding or redirecting mail
  alert-rule targets stay Web UI only because mail addresses are personal data with no
  administrator-configured destination fence; MCP can still list and remove existing mail subscriptions
  and preserve existing mail rule targets by target ID during an update. Alert subscriptions created
  over MCP are restricted to the Web UI's fixed frequency set plus `0`, while REST continues to accept
  any non-negative number of seconds.
- **Required pre-write audit and target redaction.** Ownership, alert-subscription, and alert-rule
  writes record a required audit row before persisting, shared across REST and MCP; if the audit write
  fails, nothing is stored. For subscription creation, the store assigns the subscription ID after the
  audit and before storing the subscription, so the pre-write audit omits the store-assigned ID rather
  than introducing post-write compensating deletes or cross-provider ID-assignment changes. Subscription
  and alert-rule target audits record webhook scheme, host, and any non-default port only — omitting
  mail addresses, webhook signing secrets, and URL paths or query strings from stored audit records
  (only Owners receive audit data through the API). Ownership audits continue to record owner and
  technical-contact email addresses.
- **Definition hashes separate optimistic concurrency from background state writes.** Ownership
  (`ownershipVersion`) and alert rules (`ruleVersion`) expose a `base64url(SHA-256)` hash over the
  canonical definition rather than the raw store revision. Because the alert-rule evaluator increments
  an alert rule's store version on state writes and heartbeat or subscription probes update endpoint
  metadata revisions, exposing raw store revisions would cause routine background updates to reject
  confirmed edits. Store writes still check the store revision atomically, retrying when only
  non-definition state changed and returning `[StaleEndpoint]` when the definition itself changed.
- **Ownership fields consumed by other agents.** Ownership fields such as `adapterMcpUrl`,
  `repositoryUrl`, and `ticketLinkTemplate` direct downstream agent behavior. Changes to those fields
  are governed by the off-by-default **Set up endpoints** switch, delegated endpoint-Owner
  authorization, before-and-after required auditing, and server instructions requiring user
  confirmation with user-supplied values.
