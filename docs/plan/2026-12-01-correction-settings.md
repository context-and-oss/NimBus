# Correction settings (Spec 051 §4)

Date: 2026-12-01. Branch `feat/correction-settings`.

## Context

An unattended agent may not change a payload. Spec 051 §3 lets it name the wrong fields of a
failed message in an approval request, so a person enters the values and NimBus resubmits once.
§4 is what limits such a request: per endpoint and event type, the Owner lists the fields that
may be named, and for each one may bind the system value shown as evidence. §3 is the next
change; nothing can be filed until an Owner has listed a field, so §4 goes first.

§3 and §4 were approved on 2026-12-01, with two choices recorded in the spec's revision 7: the
role is `Nimbus.Workload.RequestApproval`, and the request expiry is set per endpoint.

## Decisions

1. **Stored with the endpoint's metadata**, like the record bindings (#463): a
   `CorrectionSettings` list on `EndpointMetadata`, `CorrectionSettingsJson` on SQL Server
   (migration 0034), the document on Cosmos DB and in memory. One Owner-only, audited write with
   the other ownership fields. The POST replaces the record, so a body without the list stores
   none; the WebApp always sends it.
2. **A path names one value that is not sensitive.** `EventPathInspector` (NimBus.Core, next to
   the masker) resolves a dotted path against the event class through its JSON contract, so each
   segment must be a name the payload carries (any case), and with the masker's inheritance of
   `[Sensitive]` from a class or an ancestor property. A path is stored in the payload's spelling. It answers
   `Value`, `Sensitive`, `NotAValue` (an object, list or dictionary) or `Unknown` (no such
   property, a custom converter, a JSON token). Only `Value` is accepted; an event type this
   WebApp does not know is refused, as its fields cannot be checked.
3. **An evidence source is a record binding and a field.** `EvidenceRecordPath` is the payload
   path of a binding of the same event type, in the same write; `EvidenceField` the field of that
   record. Both or neither. The record path is stored in the binding's spelling.
4. **The agent sees the settings in the evidence.** `nimbus_get_failure_evidence` returns
   `correctionSettings`: each path with `evidence: {entity, field, recordPath}` or null, read in
   the same metadata read as `recordBindings`.
5. **One PR.** The approval requests themselves (§3) follow in their own.

## Changes

| Part | Files |
|---|---|
| Model and storage | `States/CorrectionSetting.cs`, `EndpointMetadata.cs`, `0034_CorrectionSettings.sql`, `SqlServerEndpointMetadataStore.cs`, conformance tests |
| Path check | `NimBus.Core/Messages/PII/EventPathInspector.cs`, `EventPathInspectorTests` |
| Validation and write | `Services/EndpointCorrectionSettings.cs`, `EndpointImplementation.PostMetadataEndpointAsync` (validate, normalise, audit), `Mapper.cs`, `api-spec.yaml` (`CorrectionSetting`, `Metadata.correctionSettings`) |
| MCP | `OperatorInsightTools.GetFailureEvidenceAsync` |
| WebApp | `metadata/correction-settings.ts` (mirrors the server's checks that need no event class), the *Correctable fields* table in `information-modal.tsx`, the read-only list in `metadata-column.tsx` |
| Docs | `docs/mcp-server.md`, Spec 051 revision 7 |

## Verification

- `EventPathInspectorTests`: values, sensitive paths (property, nested, under a sensitive
  property, in a sensitive class or event), objects and collections, unresolvable paths.
- Conformance on the three providers: settings round trip with and without evidence, and empty.
- `EndpointMetadataWriteTests`: stored trimmed, none when absent, every refusal leaves the store
  untouched, audited before and after.
- `AgentClassificationToolsTests`: the evidence returns its event type's settings only, with the
  evidence source.
- Vitest for `correction-settings.ts`; the full client suite and build.
- `dotnet build -c Release` and `dotnet test -c Release --no-build`. Live SQL Server and Cosmos DB
  conformance runs in CI.
