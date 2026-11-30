# Alert rules: fire only after the condition has held for a time

Date: 2026-11-30. Branch `feat/alert-rule-fire-after`. Spec: [Spec 053](../spec/053-alert-rules/spec.md)
(revision 8 records the design below).

## Context

An alert rule fires on the first evaluation that finds its condition true (spec §5.4). A short
spike therefore opens an incident: three failures that an automatic retry clears a minute later
still send an *opened* notice and, after the resolve time, a *resolved* one.

The repo owner asked (2026-11-30) for a rule whose threshold must hold for a period before it
fires, as in Azure Monitor alert rules (a log alert's "number of violations" over its evaluation
periods) and Prometheus (`for:`).

Rules already have the mirror image: `resolveAfterMinutes`, the time the condition must stay false
before a Firing rule resolves.

## Design

- **`fireAfterMinutes`** on the rule, 0–60, default 0. The rule fires when its condition has been
  true for that long, continuously. 0 fires on the first true evaluation, which is today's
  behaviour, so stored rules and API clients that don't send the field are unchanged.
- **`state.conditionTrueSinceUtc`**: while Ok, the first evaluation of an unbroken run that found
  the condition true. The state machine mirrors the resolve side:
  - A true evaluation starts the run. The rule fires at the first evaluation at least
    `fireAfterMinutes` after it.
  - A false evaluation ends the run.
  - A gap of more than two intervals since the evaluator's last completed tick restarts the run:
    two true samples an hour apart don't prove the condition held in between.
  - A reading the evaluator skips (§5.1) leaves the run as it is, as it leaves the resolve run.
  - Firing, and an edit of the condition or a disable, clear it.
- **Every condition kind** takes the setting, like the resolve time. For `blocked_session` and
  `silence` it adds to the kind's own minutes; the docs say so.
- **Notices** are unchanged in shape. `sinceUtc` stays the time the rule fired, which is now after
  the hold. The mail's condition line adds "held for N min". The webhook body is not changed.
- **Preview.** The draft carries `fireAfterMinutes`; the 24-hour replay already runs the evaluator's
  state machine, so its periods honour the hold. `holdsNow` keeps meaning "the condition is true
  now".
- **Page.** The form gets **Fire after (minutes)** beside **Resolve after**. The rules table says
  "Fires after N min" under the condition, and an Ok rule whose run has started shows a
  **Pending since HH:mm** badge.
- **Storage.** No schema change: Cosmos DB stores the rule document, SQL Server the definition and
  state as JSON. The Cosmos evaluator projection and the SQL definition list their fields by name,
  so both gain the new ones. The conformance suite checks the round trip, through
  `ListAlertRulesToEvaluate` too.

Not included: "M of the last N evaluations" (Azure's violation count). A continuous hold covers
the request with one field; a count can follow if a flapping signal needs it.

## Steps

1. Model: `AlertRule.FireAfterMinutes`, `AlertRuleState.ConditionTrueSinceUtc`.
2. Evaluator: the Ok branch of `Apply`; `Transition` clears the run.
3. Stores: Cosmos projection and row, SQL definition, `Normalize` on both; conformance.
4. API: `api-spec.yaml` (`AlertRuleRequest`, `AlertRuleModel`, `AlertRulePreviewRequest`,
   `AlertRuleStateModel`), validation, mapping, the audit view, the edit reset.
5. Previewer and mail text.
6. ClientApp: draft, validation, requests, the form field, the table text, the Pending badge.
7. Docs: `docs/notifications.md`, spec revision 8, the CrmErpDemo e2e helper's request type.

## Tests

- Evaluator: a rule with a hold doesn't fire before it and fires after it; a false evaluation and
  an evaluator gap each restart the hold; 0 fires at once; a quiet pending rule is not written each
  tick; an edit of the condition clears the run.
- Evaluator, found by running the WebApp: a rule with fire after 2 fired after 3 minutes, because
  the ticks were 59.9986 s apart and two of them fell 3 ms short of two minutes. The fire-after and
  resolve comparisons now allow the claim slack (5 s); a test with jittered ticks covers both.
- Preview: a replayed spike shorter than the hold opens no period.
- API: `fireAfterMinutes` outside 0–60 is refused on create, update and preview; the model returns
  it and `conditionTrueSinceUtc`.
- Conformance (in-memory, SQL Server, Cosmos DB): both fields round-trip.
- Mail: the condition line names the hold.
- ClientApp: validation, the request, the table text, the Pending badge, the form field.
