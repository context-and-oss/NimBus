# Approval requests (Spec 051 §3)

Date: 2026-12-01. Branch `feat/mcp-approval-requests`.

## Context

An unattended agent may not change a payload. [Spec 051](../spec/051-operations-agent-support/spec.md)
§3 lets it name the fields of a failed message it believes are wrong; a person enters the corrected
values in the Web UI and NimBus resubmits once. §4 (which fields, and which system value may be
shown as evidence) and §5 (record bindings) are built, so this is the part that makes them useful.

§3 was approved on 2026-12-01 (revision 7). The ops agent's phase 4 files these requests; the
contract in "The tools" below is what it builds against.

## Decisions

1. **A separate optional store**, `IApprovalRequestStore`, beside `IOperatorOperationStore`
   (ADR-018), on Cosmos DB, SQL Server and in memory, with its own conformance suite. Without one
   the tools answer `[FeatureUnavailable]` and the REST API 501. Approvals also need the operation
   journal, which every provider in this repository has.
2. **The request id is derived from the caller and its key**: 32 hex characters of SHA-256 over
   tenant, caller, client and idempotency key, like an operation id. A lookup by key is a read by
   that id, so it can only find the caller's own request, and a repeat finds the same row. The
   content hash stored with it refuses a key reused with other content.
3. **One pending request per message is the store's rule**, not a read-then-write in the WebApp:
   a filtered unique index on SQL Server, a lock in memory, and on Cosmos DB a slot document per
   message that the create must win (the adapter has no transactional batch). The create answers
   Created, Exists (the same key) or PendingExists (with that request).
4. **A request names the failed attempt by its message id** (revision 7), the `messageId`
   `nimbus_get_failure_evidence` returns, not the full message version.
5. **Access follows the other change tools.** A new `OperatorAction.RequestApproval`: a workload
   needs `Nimbus.Workload.RequestApproval` and the new Owner switch (and `AllowWorkloads`); a
   person's agent needs `nimbus.edit`. As for recording a classification, the caller's client must
   be allowed to change, the endpoint must be on the change list and not hidden, and the caller
   needs Contributor there, checked fresh. An MCP agent key (Spec 052) cannot request approvals:
   §3.8 names an app role only, and a key grant would be its own change.
6. **Free text is scrubbed like a classification rationale**: the summary, each reason and each
   evidence value are bounded, refused when they hold control characters or a stack trace, and have
   the message's sensitive values and credential-shaped values replaced. A text that cannot be
   checked is refused.
7. **The person's values become the JSON the field's type takes.** `EventPathInspector` also
   returns the value's CLR type; a number or boolean field takes a number or boolean, anything else
   a string, and a value the type cannot read is refused with the field's path. The stored payload
   is patched at the entered paths only and sent through the existing resubmit-with-changes
   command.
8. **The decision is one conditional update from Pending**, which also records the entered values
   and that the resubmit is owed. The resubmit is one journaled operation whose id is derived from
   the request id, so two runners cannot both send. It runs in the approver's request; a
   background task (`ApprovalRequestWorker`) runs an approved request that has no operation and
   whose two-minute lease ran out, expires pending requests, marks a pending request Stale when its
   message moved on, and deletes requests whose message is gone. An attempt the journal records as
   never sent is made again under its own operation, at most three times.
9. **The command runs for the person who decided.** `OperatorCommandContext` gains `DecidedBy`:
   the role was checked when the person decided (§3.6), so the coordinator does not check the
   current principal again and audits under that name. This is what lets the background task run
   it without a request principal. The audit row names the approver, the request, and the caller
   and client that asked.
10. **Outcomes.** Message changed before the claim: Stale, nothing sent. The command refused or
    never published: Failed, with the reason. Sent: Approved with the operation id, whose outcome
    `nimbus_get_operation` reports. A publish that may have left: Approved with the operation id,
    and the operation says OutcomeUnknown.
11. **Deleted with its message**, as a classification is: the worker deletes a request once neither
    the tracked row nor the failed attempt's history exists (purge, erasure, retention, TTL), and
    every request is purged 30 days after its expiry or decision, the journal's retention. Cosmos
    DB sets the item TTL to the same time.
12. **The expiry is `EndpointMetadata.ApprovalExpiryHours`**, 1 to 720, three days when unset,
    edited on the Ownership tab with the correction settings (SQL migration 0035, with the
    `ApprovalRequests` table).
13. **Notification.** Settings → MCP access gains the switch and an "approval notification
    webhook" address, stored with the MCP access settings (JSON on every provider, so no store
    member). NimBus posts an Adaptive Card with the endpoint, the event type and a link to the
    inbox through the alert webhook client (HTTPS, public addresses, no redirects). Without an
    address, or when the post fails, it mails the endpoint's mail subscribers through the alert
    mail sender, when mail is configured. Neither carries the summary, a payload or evidence.
14. **One pull request for §3**, with this plan first; the approval of §9 (Spec 051 revision 9) is
    a docs pull request of its own.

## The tools

`nimbus_request_approval` (not read-only; counts against the MCP request limit only)

| Argument | |
|---|---|
| `endpointId`, `eventId` | The message |
| `messageId` | The failed attempt the caller read: `messageId` from `nimbus_get_failure_evidence` |
| `fields` | 1 to 20 of `{ path, reason, evidence? }`. `path` is a correctable path from the evidence's `correctionSettings`; `reason` 1 to 500 characters; `evidence` is `{ value, readAtUtc }`, the value read from the path's bound evidence source (at most 500 characters) and when (ISO 8601) |
| `summary` | 1 to 1000 characters |
| `idempotencyKey` | A GUID |

Result: `requestId`, `endpointId`, `eventId`, `messageId`, `state`, `expiresAtUtc`, `replayed`
(the key had already filed this request), `detail`, `webUiUrl`.

`nimbus_get_approval` (read-only): `requestId` or `idempotencyKey`, exactly one.

Result: `found`, `requestId`, `endpointId`, `eventId`, `messageId`, `state` (Pending, Approved,
Rejected, Expired, Stale, Failed), `createdAtUtc`, `expiresAtUtc`, `decidedAtUtc`, `note`,
`operationId`, `detail`, `next`. A key under which the caller filed nothing gives `found: false`
and "No request under this key." Approved without an `operationId` means the resubmit is under way.

| Refusal | Text holds |
|---|---|
| Role, switch, scope or Contributor missing (audited) | `[PermissionDenied]` |
| Malformed request; key reused with other content; unknown request id | `[InvalidArgument]` |
| No longer Failed, DeadLettered or Unsupported, or a later attempt exists | `[StaleMessage]` |
| Path not listed, sensitive or not one value | `[ActionNotAllowed] reason=path_not_correctable; path=<path>;` |
| Evidence for a path with no bound source | `[ActionNotAllowed] reason=evidence_not_bound; path=<path>;` |
| The message has a pending request | `[ActionNotAllowed] reason=request_pending; requestId=<id>; clientId=<client>; yours=<true or false>;` |
| No approval store or no journal | `[FeatureUnavailable]` |

`nimbus_get_capabilities` gains `caller.canRequestApprovals`, and `request_approval` in
`permittedActions`.

## Changes

| Part | Files |
|---|---|
| Model and store | `States/ApprovalRequest.cs`, `IApprovalRequestStore.cs`, `ApprovalRequestStoreConformanceTests`, `InMemoryApprovalRequestStore`, `SqlServerApprovalRequestStore` with `0035_ApprovalRequests.sql`, `CosmosDbApprovalRequestStore` (container `approvalrequests`, also in the Bicep template and the reserved ids), the three aggregate stores and their registrations |
| Metadata and settings | `EndpointMetadata.ApprovalExpiryHours`; `McpAccessSettings.AllowWorkloadApprovalRequests` and `ApprovalWebhookUrl`, with the policy, rules, mapper and `api-spec.yaml` |
| Path type | `EventPathInspector` returns the value's type |
| Service | `Services/Approvals/`: `ApprovalRequestService` (file, read, decide, run), `ApprovalPayload` (read and patch values), `ApprovalText` (scrub), `ApprovalNotifier`, `ApprovalRequestWorker`; `OperatorCommandContext.DecidedBy` and a third channel in `OperatorCommandCoordinator` |
| MCP | `Mcp/Tools/OperatorApprovalTools.cs`, `OperatorAction.RequestApproval`, the role and its checks, `McpToolAccess`, `nimbus_get_capabilities`, audit types `ApprovalRequested` and `ApprovalDecided` |
| REST | Tag `Approvals`: `GET /api/v1/approvals`, `GET /api/v1/approvals/{requestId}`, `POST …/approve`, `POST …/reject`; `ApprovalsImplementation`. Listing and reading need Contributor on the request's endpoint, as deciding does. `ApprovalDetail` repeats the members of `ApprovalSummary`: the generated client leaves an inherited date as text |
| WebApp | `pages/approvals.tsx` with a side panel per request (value in the message, evidence labelled unverified, an empty input and a copy action per field, note, Approve and Reject), the sidebar item with the pending count, the switch and webhook address in MCP access, the expiry on the Ownership tab |
| Docs | `docs/mcp-server.md`, Spec 051 revision 10 (§3 built) |

## Verification

- Conformance on the three providers: create, the same key again, a second pending request for the
  message refused and allowed after a decision, the conditional update, the listings the worker and
  the inbox use, delete and purge.
- `OperatorApprovalToolsTests`: every refusal of §3.3 with its reason and nothing stored, the key
  lookup of §3.2 (own, another client's, none), the capability flag, and the audited refusals for
  the role, the switch and Contributor.
- `ApprovalDecisionTests` (§3.9): a corrected message is resubmitted with the entered values only
  and the audit names the person and the caller; an empty input changes nothing; two approvals at
  once send one command; an approval interrupted before the resubmit sends one command when the
  worker runs; a changed message becomes Stale and an expired request Expired, and neither sends.
- `ApprovalsApiTests`: who may list, read and decide; the problem codes.
- Vitest for the page's logic and the settings; the full client suite and build. A screenshot of the
  inbox for the pull request.
- `dotnet build -c Release` and `dotnet test -c Release --no-build`. Live SQL Server and Cosmos DB
  conformance runs locally where a container is available, and in CI.
