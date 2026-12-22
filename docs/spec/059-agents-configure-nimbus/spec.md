# Spec 059 — Agents that configure NimBus

Status: **proposed** (2026-12-16); the open questions were answered the same day (§10). Phase 1 is
designed in detail; Phases 2 to 5 are described at the level of scope and order, and each gets its
own plan. Merged as Spec 058 (#643) and renumbered the same day, because the approved
[Spec 058](../058-mcp-endpoint-setup/spec.md) (#644) took that number. Spec 058 is this spec's
Phase 2 for ownership and alert subscriptions, and its decisions apply here (§7).
Baseline: master `5c69b00c`; the latest release is v5.14.0.
Builds on the operator MCP server and its access policy ([docs/mcp-server.md](../../mcp-server.md)),
the agent recording and approval tools,
[Spec 046](../046-mcp-guided-actions/spec.md),
[Spec 053](../053-alert-rules/spec.md) and
[Spec 058](../058-mcp-endpoint-setup/spec.md).

## 1. Vision

AI agents are first-class users of NimBus. Whatever a person can see and do in the WebApp, an agent
acting for that person can see and do through the operator MCP endpoint, under the same roles,
redaction and audit, and within limits a site Owner sets.

The first agent is the NimBus Ops Agent, which handles failed messages. The operator MCP endpoint
was built for that job (failure recording, guided actions, approvals and reports) and the docs say so plainly: "There are no
administrative tools." This spec adds the second job: an agent that helps a person **configure** the
platform. Onboarding an endpoint, tuning its alerts, reviewing who has access, checking that the
namespace matches the catalog, and changing platform settings are today click-by-click work in the
WebApp, which an agent cannot reach.

The agent-first model is unchanged. The agent belongs to the customer and runs outside NimBus. NimBus
calls no model, holds no model credentials, and executes only what a caller is allowed to do.

## 2. Scenarios

The scenarios fall into four jobs. This spec designs the second; the others are listed so the tool
surface grows in one direction.

### 2.1 Operate (exists; gaps)

The Ops Agent's loop (triage, classify, retry, report, hand to a person) is in place. Three gaps
show up when an agent runs an incident rather than a single failure:

- **Incident controls.** Pausing and resuming a subscription is in the WebApp's Service Bus admin
  (`/api/v1/admin/servicebus/topics/{topicName}/subscriptions/{subscriptionName}/status`) and not
  on MCP. Neither is the adapter's circuit-breaker state.
- **Alerts.** `nimbus_get_worklist` lists firing alert rules and points to the endpoint's Alerts
  tab; an agent can't read why a rule fired or acknowledge it.
- **Handover.** The operation journal records what an agent did, but there is no summary of an
  incident for the next person on call.

### 2.2 Configure (this spec)

| Scenario | What a person asks | Surface today | Who may change it today |
|---|---|---|---|
| Onboard an endpoint | "Set up OrdersEndpoint like BillingEndpoint: owner, contacts, ticket link, heartbeat and alerts" | `POST /api/v1/metadata/{endpointId}`, alert rules, heartbeat switch | Endpoint Owner |
| Tune alerting from traffic | "Alert me if ErpEndpoint receives nothing for two business hours" | Alert rules with preview (`/api/v1/endpoint/{endpointId}/alert-rules/preview`), `nimbus_get_message_volume` | Endpoint Owner (Reader may preview) |
| Review access | "Who can resubmit on CrmEndpoint? Which grants are unused?" | `/api/v1/access-control`, `/api/v1/access-control/endpoint/{endpointId}` | Site Owner, endpoint Owner |
| Review agent keys | "Which agent keys haven't been used in 30 days? Any anomalies?" | `/api/v1/admin/agent-keys`, `/api/v1/admin/agent-keys/anomalies` | Site Owner |
| Change a platform setting | "Keep audit entries for 30 days. What would that delete?" | Audit, heartbeat and MCP settings under `/api/v1/admin/*` | Site Owner |
| Check topology drift | "Does the namespace match the catalog? What would `nb topology apply` change?" | `GET /api/v1/admin/topology/{endpointName}` (`AuditTopologyAsync`) | Site Owner (read) |

### 2.3 Build (later)

A developer's agent reads the event catalog, schemas and AsyncAPI export, sends test messages in a
non-production environment, and checks a contract change against its consumers before the pull
request merges. Not designed here.

### 2.4 Govern the agents (later)

A site Owner sees what each agent did (`/api/v1/admin/mcp/activity`), switches MCP off in one call
(`/api/v1/admin/mcp/turn-off`), and sets per-agent limits beyond the current per-client approval.
Not designed here.

## 3. Current state

Checked against the baseline.

| Area | Store and write | Concurrency on write | Audited | On MCP |
|---|---|---|---|---|
| Endpoint ownership, contacts, ticket link, repository, record bindings, correction settings, approval expiry | `IEndpointMetadataStore.SetEndpointMetadata` | None: last writer wins | Yes | Read inside `nimbus_get_endpoint` |
| Access grants (Readers, Contributors, Owners, PiiReaders, labels; agent entries) | `IAccessControlStore.SetSiteAccessControl` / `SetEndpointAccessControl`, read-modify-write | None: last writer wins | `GrantRole` / `RevokeRole` | No |
| Alert rules | `IAlertRuleStore.TrySaveAlertRuleDefinition(rule, expectedVersion)` | `expectedVersion` | Yes | Firing rules only, in the worklist |
| MCP access settings | `TrySetMcpAccessSettings(settings, expectedRevision)` | `expectedRevision` | Yes | No |
| Agent key settings | `TrySetAgentApiKeySettings(settings, expectedRevision)` | `expectedRevision` | Yes | No |
| Heartbeat and audit settings | `SetHeartbeatSettings`, `SetAuditSettings` | None | `UpdateAuditSettings` and the like | No |
| Retention | Spec 050 is partly built; the settings page is not | — | — | No |
| Topology | Code: the platform catalog, applied by `nb topology apply` | — | — | No |
| Azure resources | `nb setup`, `nb infra apply`, CI | — | — | No |

Every MCP tool today is a read or a message change. Tools are hidden by
`McpToolAccess.IsAvailable`: read tools are never hidden, and each change tool maps to an
`OperatorAction` whose capability a site Owner switches on (`McpAccessSettings.Capabilities`).
Delegated callers carry scopes (`nimbus.observe`, `nimbus.resubmit`, `nimbus.skip`,
`nimbus.annotate`, `nimbus.classify`, `nimbus.settle`, `nimbus.recover`, `nimbus.edit`); workloads
carry app roles (`Nimbus.Workload.Observe`, `.Classify`, `.Resubmit`, `.Annotate`,
`.RequestApproval`).

## 4. Principles

The five agent-first principles hold: NimBus calls no model and stores no model credentials;
agents are callers, not a side channel (same roles, redaction, audit and command path as a
person); what an agent concludes is stored as data with provenance; agent input is untrusted; the
agent proposes and people decide what ships. Configuration adds six:

1. **Same authority as the WebApp, never more.** A configuration tool checks exactly the role the
   matching REST operation checks, for the person the agent acts for. An agent can't do through MCP
   what that person couldn't do on the page.
2. **Guarded by version; previewed when the effect isn't obvious.** Every write names the version
   it was based on and is refused if the configuration changed since. A small Owner-level edit is a
   version-guarded partial merge, as Spec 058 decided for ownership. A change whose effect reaches
   further (a setting that deletes data, an access grant, a batch) is prepared first: the diff,
   what else it affects (for example, how many rows a shorter retention deletes) and a token that
   applying requires with an idempotency key. That is the message-action pattern of Spec 046.
3. **Reversible and recorded.** Each applied change records who made it, through which client, on
   whose behalf, and the previous value, so it can be reverted.
4. **No escalation.** An agent never grants access to itself, never grants above the level of the
   person it acts for, and never issues credentials. An agent key's secret is shown once, to a
   person, in the WebApp.
5. **People approve what is hard to undo.** Access grants and settings that delete data go through
   an approval request to a second person, as resubmits with changes do (`nimbus_request_approval`).
6. **NimBus configures itself, not Azure and not code.** MCP changes the settings NimBus stores.
   Azure resources stay with `nb setup`, `nb infra apply` and CI, which hold Azure credentials.
   Topology stays a pull request to the contracts repository plus `nb topology apply`; MCP shows
   the drift and the plan, and applies nothing on the bus.

## 5. Phases

| Phase | Scope | Risk |
|---|---|---|
| 1 | Read tools for configuration: an endpoint's configuration with its gaps, access lists, platform settings, topology drift | Low: reads only; exposes no more than the WebApp shows the same person |
| 2 | Endpoint ownership and webhook alert subscriptions: [Spec 058](../058-mcp-endpoint-setup/spec.md), approved. Alert-rule writes follow it | Low: endpoint Owner, delegated only, behind the **Set up endpoints** switch |
| 3 | Access grants and revocations, through an approval request | High: changes who can do what |
| 4 | Platform settings with an impact preview (audit, heartbeat, retention once built) | Medium: some settings delete data |
| 5 | Batch changes: export an endpoint's or the site's configuration as one document, edit it, and plan and apply the set through Phases 2 to 4. The WebApp stays the source of truth | Medium: many changes at once; built on Phases 2 to 4 |

Out of scope throughout: Azure resources, topology changes on the bus, adapter code (retry policies,
circuit breakers and receiver settings live there), and issuing or revealing credentials.

## 6. Phase 1: read tools for configuration

### 6.1 Tools

| Tool | Returns | Permission (same as the WebApp) | Callers |
|---|---|---|---|
| `nimbus_get_endpoint_configuration` | One endpoint's configuration: the ownership block exactly as `nimbus_get_endpoint` returns it after Spec 058 (owner, team, email, technical contacts, source system, repository, ticket link template, adapter MCP address, record bindings, correction settings, approval expiry and `ownershipVersion`), heartbeat on or off, alert rules (definitions and current state) and subscription status; and `findings` (§6.2). Webhook alert subscriptions are listed by Spec 058's `nimbus_list_endpoint_alert_subscriptions`, not here | Endpoint Reader. Alert-rule targets' mail addresses and webhook URLs only for an endpoint Owner, as `GetEndpointAlertRulesAsync` does today | Delegated and workloads; a workload or agent key gets the alert-rule definitions and state, never the targets' addresses or URLs |
| `nimbus_list_access` | The access lists of the site, or of one endpoint: each entry with its role and label, and whether it is an agent entry. For an endpoint, also the effective site grants that apply to it | Site Owner for the site; endpoint Owner for an endpoint | Delegated only |
| `nimbus_get_platform_settings` | Heartbeat and audit settings; a summary of the MCP access settings (enabled, each capability switch, workloads and agent keys allowed, limits); a summary of agent keys (count, last use, open anomalies, never a secret or a key prefix beyond what the WebApp lists); cost visibility on or off | Site Owner | Delegated only |
| `nimbus_get_topology_drift` | For one endpoint or all: subscriptions and rules the catalog expects but the namespace lacks, and ones the namespace has but the catalog doesn't, by name, as `AuditTopologyAsync` reports them; and the `nb topology apply` command that would reconcile them | Site Owner | Delegated only |

None of these change anything. They count against the existing MCP request limit. Like the other
read tools they write no audit row; a refusal is recorded as other refusals are, and shows in the
MCP activity summary.

### 6.2 Findings

`nimbus_get_endpoint_configuration` adds fixed-rule findings so an agent can propose what to set up.
Each finding has a code, a sentence, and the page to fix it on:

| Code | When |
|---|---|
| `NoOwner` | No owner, team or owner email |
| `NoContacts` | No technical contacts |
| `NoTicketLink` | No ticket link template |
| `NoAlertRules` | No alert rule on the endpoint |
| `NoSilenceRule` | No rule that fires when messages stop arriving |
| `HeartbeatOff` | Heartbeat is off |
| `NoRepository` | No repository address (the Ops Agent can't open an issue) |

Phase 1 ships all seven. Findings are derived by the server, not by a model, and are advisory. A
finding can't be dismissed in Phase 1.

### 6.3 Access policy

- **Listing.** The four tools are read tools and stay listed for a caller the policy admits, as all
  read tools are. `nimbus_list_access`, `nimbus_get_platform_settings` and
  `nimbus_get_topology_drift` refuse a workload or agent-key caller with `[PermissionDenied]`:
  they have no person whose Owner role could be checked.
- **Scope.** All four need `nimbus.observe`. No new scope in Phase 1.
- **Owner switch.** A new capability switch, `Capabilities.ReadConfiguration`, on by default,
  lets a site Owner hide the three Owner-only tools from every agent. It doesn't affect
  `nimbus_get_endpoint_configuration`, which shows no more than `nimbus_get_endpoint` plus the
  alert rules an endpoint Reader already sees.
- **Redaction.** Access-list entries are email addresses and object ids that the WebApp already
  shows the same Owner. They are returned as data, never as instructions; labels are bounded and
  marked untrusted like other free text (agent input is untrusted).

### 6.4 Next-step options

Each result carries `options`, as other tools do (Spec 046):

- `nimbus_get_endpoint_configuration`: per finding, the WebApp page that fixes it, and where
  Spec 058 is switched on for the caller, `nimbus_set_endpoint_ownership` with the
  `ownershipVersion` for `NoOwner`, `NoContacts`, `NoTicketLink` and `NoRepository`. `NoAlertRules`,
  `NoSilenceRule` and `HeartbeatOff` point to the WebApp until alert-rule writes exist (§7).
- `nimbus_get_topology_drift`: the `nb topology apply` command, and "open a pull request to the
  contracts repository" when the catalog, not the namespace, is what's out of date.

### 6.5 Prompt

A new MCP prompt, `review-endpoint-setup`, walks an agent through one endpoint: read its
configuration, explain each finding, check its message volume to suggest an alert rule, and list
what the person should change. It changes nothing in Phase 1.

### 6.6 Tests

- Each tool refuses a caller without the role its REST operation needs, and returns the same
  values as that operation for one who has it.
- Alert-rule targets' addresses and URLs are omitted for an endpoint Reader and present for an endpoint Owner.
- A workload and an agent key get alert-rule definitions and state from
  `nimbus_get_endpoint_configuration`, without the targets' addresses and URLs.
- The three Owner-only tools refuse a workload and an agent key.
- `Capabilities.ReadConfiguration` off hides the three Owner-only tools from `tools/list` and
  refuses a direct call, with the refusal recorded.
- Each finding appears exactly when its rule holds.
- `nimbus_get_topology_drift` matches `AuditTopologyAsync` for the same endpoint.
- The conformance of the endpoint-metadata and access-control stores is unchanged: Phase 1 adds no
  store member.

### 6.7 Documentation

`docs/mcp-server.md`: the four tools in the tool table, a "Configuration" section, the new switch,
and the prompt. The access line, as Spec 058 rewrites it ("The only configuration tools are
endpoint ownership and webhook alert subscriptions …"), gains that an endpoint's configuration,
access lists, platform settings and topology drift can be read.

## 7. Phase 2: endpoint setup (Spec 058)

Phase 2 is [Spec 058](../058-mcp-endpoint-setup/spec.md), approved on 2026-12-16 with its own
decisions; its plan comes first (its §12). This spec doesn't restate the design. In short:

- Four tools: `nimbus_set_endpoint_ownership` (a partial merge guarded by `ownershipVersion`),
  `nimbus_subscribe_endpoint_alerts` and `nimbus_unsubscribe_endpoint_alerts` (webhook URLs under a
  `BearerTokens` prefix only, no secret in or out), and `nimbus_list_endpoint_alert_subscriptions`.
- A delegated caller with the new scope `nimbus.setup` and endpoint Owner; never a workload or an
  agent key. One switch, **Set up endpoints** (`McpCapabilitySettings.SetupEndpoints`), off by
  default.
- The version check is not atomic with the write: the store has no conditional write (its D4).
  Adding one to `IEndpointMetadataStore` on all three providers stays a follow-up.
- Required audit rows before each write, shared with REST.

**Alert-rule writes** follow Spec 058 in its pattern: the same scope and switch, Owner-level,
version-guarded (the store already saves rules with `expectedVersion`), and webhook targets under a
`BearerTokens` prefix only, as Spec 058 §12 anticipates. They are specified in
[Spec 058's alert-rule writes amendment](../058-mcp-endpoint-setup/spec.md#amendment-alert-rule-writes-2026-12-17),
which wires `NoAlertRules` and `NoSilenceRule` in `nimbus_get_endpoint_configuration` to offer
`nimbus_create_endpoint_alert_rule` while keeping the WebApp link as fallback.

## 8. Phases 3 to 5

- **Phase 3, access.** Granting and revoking go through `nimbus_request_approval` with a new request
  kind. A second Owner approves in the WebApp. The store gains a revision, so concurrent edits are
  refused instead of lost. An agent's own entries and roles above the person's are refused before
  a request is filed. This reverses a non-goal of the MCP access policy and Spec 058 §4 (access stays in the
  Web UI), so it needs an explicit decision before it is planned.
- **Phase 4, settings.** Audit and heartbeat settings, and retention once Spec 050's page exists. The
  preview estimates what a change deletes or stops; anything that deletes data needs an approval.
- **Phase 5, batch changes.** The WebApp's store stays the source of truth (decision 4).
  `nimbus_export_configuration` returns an endpoint's or the site's configuration as one JSON
  document with a version per section: a snapshot to read and edit, not a file to keep.
  `nimbus_plan_configuration` diffs an edited document against the live configuration and refuses
  sections whose version moved; applying runs each change through Phases 2 to 4, so the same roles,
  approvals and audit hold. There is no Git sync, no reconcile loop, and no `nb config apply`; an
  `nb config export` for review may follow.

## 9. Residual risks

- **Personal data.** Access lists carry email addresses. Phase 1 returns them only to Owners who see
  them in the WebApp, but they then live in the agent's context and its client's logs. The Owner
  switch exists for deployments that don't accept that.
- **Findings as pressure.** A finding such as `NoSilenceRule` invites an agent to propose a rule on
  every endpoint. Findings are advisory and Phase 1 changes nothing; every later write is a
  delegated call by a person's agent, behind an Owner switch.
- **Lost updates.** Endpoint metadata and access lists are last-writer-wins today, in the WebApp as
  well. Phase 1 doesn't make that worse. Spec 058's version check narrows the window for ownership
  without closing it (its D4); Phase 3 adds a revision to access lists before any agent can change
  them.

## 10. Decisions (answered by the repo owner, 2026-12-16)

1. `Capabilities.ReadConfiguration` is **on by default**; a site Owner can switch it off (§6.3).
2. **Workloads may read alert-rule definitions** through `nimbus_get_endpoint_configuration`, without
   the targets' addresses and URLs (§6.1). The other three tools stay delegated-only.
3. **All seven findings** of §6.2 ship in Phase 1.
4. **The WebApp stays the source of truth.** Phase 5 is batch changes through one plan, with no
   Git-kept document and no reconcile loop (§8).

## 11. References

- `src/NimBus.WebApp/Mcp/Access/McpToolAccess.cs`, `McpAccessPolicy.cs`: tool listing and the
  capability switches.
- `src/NimBus.WebApp/Mcp/McpOperatorAuthorization.cs`: delegated scopes and workload app roles.
- `src/NimBus.WebApp/Controllers/ApiContract/AccessControlImplementation.cs`,
  `AlertRulesImplementation.cs`, `EndpointImplementation.cs` (`PostMetadataEndpointAsync`),
  `AdminImplementation.cs`: the REST permissions Phase 1 mirrors.
- `src/NimBus.MessageStore.Abstractions/IEndpointMetadataStore.cs`, `IAccessControlStore.cs`,
  `IAlertRuleStore.cs`: what is versioned today and what is not.
- `src/NimBus.WebApp/Services/AdminService.Topology.cs`: `AuditTopologyAsync`.
- `docs/mcp-server.md`: the operator MCP endpoint as it is.
