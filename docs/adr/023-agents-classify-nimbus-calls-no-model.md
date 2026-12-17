# ADR-023: Customer Agents Classify and Act; NimBus Calls No Model

## Status
Accepted (2026-11). Agent recording shipped in v4.12.0, and the built-in provider was removed in
v5.0.0.

## Context

Integration Intelligence started as failure classification by a model NimBus called itself: it sent
redacted evidence for one failed message to one provider (TypeSafe), stored a category and three
likelihoods, and derived guidance with fixed rules. To support that one call, NimBus carried a
provider client, a sealed API key in shared storage, a Settings panel, and paid-call idempotency
with unknown-outcome handling. It could label a failure. It could not retry it, read the adapter's
code or open an issue.

Meanwhile the operator MCP server ([ADR-021](021-mcp-operator-access-model.md)) let a customer's own
agent use NimBus under the same roles, redaction and audit as the Web UI. Such an agent already has
what NimBus cannot provide: a model the customer has approved, the customer's repositories and
tracker, and the ability to write code.

## Decision

The model moves out of NimBus. NimBus provides evidence, a trusted record and safe execution on the
bus; the customer's agent does the reasoning.

1. **NimBus calls no model and stores no model credentials.** The TypeSafe provider, its key storage
   and the analyze route were deprecated in 4.x and removed in v5.0.0. Stored classifications, the
   question set, the guidance rules and the Insights groupings stay.
2. **Agents record classifications over MCP** (`nimbus_get_failure_evidence`,
   `nimbus_record_classification`). A result is stored as data with its provenance (caller, client,
   provider `Agent`), labelled advisory; anything NimBus groups by or recommends is derived from it by
   fixed rules on the server (`FailureGuidanceRules`).
3. **Agent input is untrusted.** Free text is bounded, scrubbed, stored as plain text and returned to
   other agents marked untrusted.
4. **Recording is not gated on the operation journal.** It changes no message, so a workload may
   record once it holds the classify app role, the Owner's switch is on and it has Contributor on the
   endpoint.
5. **Unattended changes are limited.** A workload may resubmit only through the operation journal,
   within a per-agent budget and a per-message cap. It may never skip: a skip releases the later
   messages in the session, and that decision stays with a person. Nor does an agent repair a payload;
   it can only ask a person through an approval request.
6. **The agent runs outside NimBus.** NimBus ships the workflow as an MCP prompt (`handle-failures`)
   and a reference runner (`samples/FailureAgent`). Code changes are draft pull requests in the
   failing adapter's repository only, never in the NimBus repository, and NimBus never holds
   repository or tracker credentials.

Integration Intelligence itself stays an **optional extension in this repository**
(`src/NimBus.Extensions.IntegrationIntelligence`), MIT-licensed, released with the other packages and
off by default. Only the WebApp references it, and among NimBus projects it references only
`NimBus.Core` and `NimBus.MessageStore.Abstractions`. When disabled it registers no services and no
routes and creates no schema; its storage has its own schema journal and Cosmos container. Its
output is advisory: it never retries, skips, resubmits or changes message state, which architecture
tests in `tests/NimBus.Extensions.IntegrationIntelligence.Tests` pin.

## Alternatives considered

- **Keep the built-in provider as an optional extension.** Rejected: it kept the key storage, the
  paid-call idempotency and the Settings panel for a capability the customer's agent already has.
- **A provider abstraction** so customers plug their own model into NimBus. Rejected for the same
  reason; NimBus would still hold model credentials and make the call.
- **Unattended skip.** Rejected; see decision 5.
- **A proof that the evidence was read** (a short-lived token from the evidence tool) before
  recording. Rejected: it adds state and does not stop a careless agent.
- **Storing the outcome** (retried, reported, bug filed, handed over) as its own field. Rejected: the
  resubmit audit, the reported marker with its ticket and the classification already say it.
- **A commercial package in a private repository** with licence entitlement and a WebApp plug-in
  loader. Rejected in favour of one repository, one build and one release train; "optional" means
  default-off, no registrations or schema when off, and a separate package a custom host can omit.

## Consequences

- Upgrading to v5.0.0 removed the provider settings; a deployment that still carries them starts in
  Recordable mode and logs a warning naming the keys. See
  [Integration Intelligence](../integration-intelligence.md#upgrading-from-4x).
- Classification quality depends on the customer's agent; the Web UI shows who recorded a result.
- No NimBus code path sends operational data to a model provider.
