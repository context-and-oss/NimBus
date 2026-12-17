# ADR-022: Agent API Keys for Agents That Cannot Use Entra Tokens

## Status
Accepted (2026-10). Keys for the agent API (`/api/v1/agent/*`) shipped in v4.8.0; keys issued for
`/mcp` were added in November 2026.

## Context

Agents built on `NimBus.Agents` called the agent API with only an `X-Agent-Id` header. Once the
WebApp required sign-in, every agent call returned 401, and the header was free text: any caller
could claim to be any agent in the audit trail. Later, hosted agents such as Azure SRE Agent needed
the operator MCP server but could send only a fixed secret; an Entra access token pasted into a
connector expires within about an hour.

## Decision

A site Owner issues **agent API keys** in **Settings → Agent keys**. The secret is shown once and
only a hash is stored. A key has a **use**, fixed at issue: `AgentApi` opens `/api/v1/agent/*`, `Mcp`
opens `/mcp` as an unattended workload. Implementation: `src/NimBus.WebApp/Services/AgentApiKeys/`.

- **Format.** `nbak_<keyId>_<secret>`: a 12-character key id for lookup and display, and 32 random
  bytes. The prefix makes a leaked key recognisable to secret scanners. Both uses share the format,
  the record, the cache and the Settings panel; the use is enforced on the server, and each scheme
  refuses a key of the other use as unknown.
- **Hashing.** The store keeps `SHA-256(secret)` and compares in constant time. A slow KDF adds
  nothing to a 256-bit random secret.
- **Header on the agent API.** `X-NimBus-Agent-Key`, not `Authorization: Bearer`, because the WebApp's
  Entra policy schemes forward every bearer header to JwtBearer.
- **Routing on `/mcp`.** Both `Authorization: Bearer nbak_…` and `X-NimBus-Agent-Key` are accepted. A
  policy scheme used only by the MCP policy forwards to the key handler by the `nbak_` prefix, which
  no JWT can start with, and to JwtBearer otherwise. A request may carry one credential only, so a
  key principal and an Entra principal are never merged.
- **Principal.** The key's identity has `agent:<agentId>` as its name and no `oid`, `groups`, `scp`,
  `roles` or email claim. It can never match an access-control entry for a person or the
  platform-admin marker. On `/mcp` its endpoint access comes from Access Control entries for
  `agent:<agentId>`, which are allowed on the Reader and Contributor lists only.
- **Hard limits for MCP keys.** A key never skips, never reads payloads, never uses the
  delegated-only recovery tools and never opens anything but `/mcp`. Its grant (classify, annotate,
  resubmit) is fixed at issue; a different grant means a rotated key. MCP keys must expire within
  365 days, and both the deployment (`NimBus:Mcp:AgentKeys:Enabled`) and the Owner's policy must allow
  them.
- **Revocation** applies at once on the instance that saved it and within 30 seconds elsewhere. An
  instance that has not read the key list for 5 minutes refuses every MCP key.

## Alternatives considered

- **Entra client credentials for agents.** Still a possible second scheme. It does not help an agent
  that can send only a fixed secret, and keys were needed first.
- **One key opening both surfaces** (an MCP capability on existing keys). Rejected. The agent API's
  receive returns payloads and its publish sends events, so it would break the payload limit, and it
  would widen secrets already deployed in agents without the Owner issuing anything new.
- **A separate store, format and panel for MCP keys.** Rejected: no security gain, since the use is
  enforced on the server.
- **The custom header only, on `/mcp`.** Rejected: many connectors offer only a bearer field, and
  logging tools redact `Authorization` by default but not custom headers.
- **Detecting JWTs by shape** (three dot-separated segments). Rejected: it identifies keys only by
  what they are not; a JWE has five segments and an opaque token from another issuer would reach the
  key handler.
- **Entra-style `roles` claims on the key principal.** Rejected: a claim NimBus minted would be
  indistinguishable from an app role Entra issued.
- **A failed-key rate limiter.** Not built: keys carry 256 bits, failures are logged with key id and
  client IP, and `UseRateLimiter` runs after authentication.
- **`/mcp` with keys only, without an Entra registration.** Not built; it needs a new MCP
  authentication mode.
- **A per-key source IP allowlist.** Not built; connector egress addresses are often unpublished.
- **The key id on the operation journal.** Not built, since it is a store change on every provider;
  the command's audit row names the key.

## Consequences

- An agent's audit rows name the agent and, on `/mcp`, the key id; `X-Agent-Id` can no longer be
  spoofed by a key holder.
- A leaked, unrevoked key can do what its grant and the Owner's switches allow until it expires. That
  is the exposure of a leaked Entra workload client secret, except that NimBus can revoke the key
  itself.
- Rotation issues a successor with the same agent, use and grant; both work until the old one is
  revoked, and the per-agent resubmit budget is not refilled.
- Setup is in [Authentication](../authentication.md#agent-api-keys) and
  [the MCP server guide](../mcp-server.md#agent-api-keys-on-mcp).
