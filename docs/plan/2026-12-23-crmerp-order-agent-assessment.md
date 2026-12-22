# CrmErpDemo: an agent assesses orders above a limit

An order above a limit waits for an AI agent, which approves it, advises refusing it or hands it to a
person. One order then shows systems, an agent and a person working on the same process.

Base: `master` at `004b8b35` (#673 and #675 to #680 merged). Line numbers are from that commit. Building
starts after v6.0.0 is released. Nothing here is built, and nothing below was observed in a running demo.

Paths are relative to `samples/CrmErpDemo/` unless they start with `src/`, `tests/` or `docs/`.
"WebApp" is `src/NimBus.WebApp/ClientApp/src/`.

## Decisions needed

| # | Question | Recommendation |
|---|---|---|
| 1 | NimBus lists the agent as `AgentZoneEndpoint` and names `order-agent` only on the audit entry. Accept, or change NimBus? | **Accept.** The audit entry shows who acted ([the alternative](#the-agents-name)). |
| 2 | The limit above which an order is assessed | **15,000**, a setting |
| 3 | Assess before or after ERP reserves the stock? | **After**: only orders that can be delivered are assessed |
| 4 | The stock stays held while a person decides, with no end. Accept? | **Yes**, in a demo. **Reset demo data** puts it back. |
| 5 | The agent's answers | **Approve, Refuse, HandToPerson** |
| 6 | Must a person confirm a refusal? | **Yes.** The agent never cancels an order. |
| 7 | No answer from the agent | **After 2 minutes a person decides.** Never approved automatically. |
| 8 | An upper ceiling above which the agent's approval does not count and a person decides | **75,000**, a setting |
| 9 | Any agent key in the Agent Zone could answer for `order-agent`. Rely on that not happening, or add a check to NimBus? | **Rely on it** ([why](#what-an-agent-key-may-do)) |
| 10 | Rule or model by default? | **The rule**; the model only when an Anthropic key is set |

Implementation choice, no decision needed: the model is `claude-haiku-5-5`, at an estimated 0.03 cents per order.

## What a viewer sees

### One order above the limit

In crm-web: **Orders → New order**, an account with an ERP customer number, *DESK-02*, quantity 5. The
total is 17,475. In nimbus-ops: **Messages** with `session:<order id>` (the id is on the order's page).

| # | Endpoint | Message | From | What happens |
|---|---|---|---|---|
| 1 | OrderProcessEndpoint | `CrmOrderPlaced` | CrmEndpoint | order-process starts the workflow |
| 2 | ErpEndpoint | `ReserveOrderStock` | OrderProcessEndpoint | ERP holds 5 desks |
| 3 | OrderProcessEndpoint | `ErpStockReserved` | ErpEndpoint | order-process finds the order above the limit |
| 4 | CrmEndpoint | `OrderStatusChanged` | OrderProcessEndpoint | CRM shows **Being assessed** |
| 5 | AgentZoneEndpoint | `AssessOrder` | OrderProcessEndpoint | parked for the agent |
| 6 | OrderProcessEndpoint | `OrderAssessed` | **AgentZoneEndpoint** | the agent's answer: Approve |
| 7 | ErpEndpoint | `IssueOrderInvoice` | OrderProcessEndpoint | ERP invoices |
| 8 | CrmEndpoint | `OrderStatusChanged` | OrderProcessEndpoint | CRM shows **Stock reserved** and the agent's reason |
| 9 | OrderProcessEndpoint | `ErpInvoiceIssued` | ErpEndpoint | the workflow ends |
| 10 | CrmEndpoint | `OrderStatusChanged` | OrderProcessEndpoint | CRM shows **Invoiced** and the number |

Each message has two rows in the list: the *Event Request* above, and the endpoint's answer to the
Resolver, *Completed*. `AssessOrder` has four:

| Row | From → To | Meaning |
|---|---|---|
| Event Request | OrderProcessEndpoint → AgentZoneEndpoint | the question |
| Awaiting External | AgentZoneEndpoint → Resolver | parked; its page shows **Pending**, the reason and the deadline |
| Handoff Completed | Manager → AgentZoneEndpoint | the agent settled it |
| Completed | AgentZoneEndpoint → Resolver | done |

- The page of `AssessOrder` has the audit entry **by order-agent**, on its **Flow** and **Audit** tabs
  (WebApp `components/event-details/flow-timeline.tsx:125`).
- Rows on different endpoints can swap: 4 with 5, and 7 with 8. The agent publishes its answer before it
  settles (`src/NimBus.Agents/Internal/AgentLoopWorker.cs:186`), but the list can show them reversed.

crm-web shows the steps *Order placed*, *Reserve stock*, *Agent assessment*, *Issue invoice*, and a panel
with the answer, the reason and `order-agent (rule)` or `order-agent (claude-haiku-5-5)`. erp-web shows
**Reserved** while the order waits, then **Invoiced**.

### How long it takes

Upper bounds from the settings, for an order that meets no backlog. Not measured.

| | Local | Azure |
|---|---|---|
| Placed to invoiced, with the rule | 11 s | 65 s |
| Placed to invoiced, with the model | 31 s | 85 s |
| Agent away: placed to **Needs a decision** | 2 min 20 s | 2 min 45 s |

The order crosses the outboxes six times, once more than today. They are read every second locally and every
10 seconds in Azure (`CrmErpDemo.AppHost/Program.cs:570`). Up to 5 seconds pass until the agent asks again
(`src/NimBus.Agents/AgentOptions.cs:58`), and the model gets 20 seconds.

To show the wait, stop `order-agent` in the Aspire dashboard, place the order, open `AssessOrder`, and
start the agent again. The page counts in whole minutes and reads *overdue* from 30 seconds before the
deadline (WebApp `components/event-details/handoff-hero.tsx:101`), so start it within about a minute.

### The other paths

"New" is an account with an ERP customer number and no invoiced order.

| Order | What happens after `ErpStockReserved` | Ends as |
|---|---|---|
| CHAIR-01 × 2, 2,590, new | Today's path: no `AssessOrder`, no new status | Invoiced |
| BOARD-05 × 500 | Never assessed: ERP answers `ErpStockRejected` instead | Rejected |
| DESK-02 × 10, 34,950, new | HandToPerson. CRM shows **Needs a decision**, the reason, **Approve** and **Refuse** | the person's choice |
| CHAIR-01 × 60, 77,700, new | Refuse. The same page with "The agent advises refusing" | the person's choice |
| DESK-02 × 5, agent stopped | The same page with "The agent did not answer in time" | the person's choice |
| DESK-02 × 5, customer on credit hold | The agent approves, then ERP refuses the invoice | Cancelled |

**A person approves:** `CrmOrderDecided`, then rows 7 to 10. **Both cancellations release the stock**, and
CRM must show them differently:

| | A person refuses | ERP refuses the invoice, whoever approved |
|---|---|---|
| Starts with | `CrmOrderDecided` | `IssueOrderInvoice`, `ErpInvoiceRefused` |
| Then | `OrderStatusChanged` (Cancelling), `ReleaseOrderStock`, `ErpStockReleased`, `OrderStatusChanged` (Cancelled) | the same |
| crm-web steps | *Refused by a person*, *Release stock*. No invoice step. | *Invoice refused*, *Release stock* |
| erp-web | Reserved → Released | Reserved → Invoice refused → Released |

### Repeat and reset

- Run it again with a new account and wait for its ERP customer number: the rule looks at earlier orders.
- **Reset demo data** in crm-web and erp-web clears the orders and refills the stock. NimBus's history and
  the workflows in the `orders` database stay (README.md:1204), as today.
- Reset when no order is moving and nothing is parked on AgentZoneEndpoint. A later status report for a
  deleted order fails (`Crm.Api/Endpoints/OrderEndpoints.cs:109`), as today. An order that waits for a
  person may be reset; its workflow then just stays.

### The agent's name

Forwarding sets `From` to the topic a message was published on
(`src/NimBus.ServiceBus/Provisioning/TopologyDescriptor.cs:380`), and all agents publish on the Agent
Zone's topic. The audit entry names the agent, from its key. **Settings → Audit logging** can turn that
entry off (`src/NimBus.WebApp/Services/AuditLogService.cs:61`), so keep hand-off completion on.

The alternative is a NimBus change that shows `AgentZoneEndpoint · order-agent` in the Messages list. The
obvious field, `OriginatingFrom`, is read as an endpoint: the event page links to it
(WebApp `functions/event-details.functions.ts:61`), responses overwrite it
(`src/NimBus.Core/Messages/ResponseService.cs:259`), and the failure evidence and metrics group by it. It
would need a field of its own in the message, three stores, the API and the UI: 400 lines or more, with a
risk for every deployment. It would serve all agents, so it deserves its own issue, not this demo.

## Where things stand today

- `order-process` (#653) keeps one workflow per order (`OrderProcess/Workflow/OrderWorkflow.cs:9`, rules
  in lines 88 to 184). State, handled message id and outgoing messages commit in one transaction
  (`OrderProcess/Workflow/SqlOrderWorkflowStore.cs:19`), with a `rowversion` check. It has no deadline.
- A handler parks a message with `MarkPendingHandoff`: it stays Pending until someone settles it, and
  settling does **not** run the handler again (`docs/pending-handoff.md:230`).
- The agent API serves one endpoint, `AgentZoneEndpoint` (`src/NimBus.WebApp/Services/AgentZone.cs:14`).
  `agent-zone` parks new contacts there and `enrichment-agent` handles them. `NimBus.Agents` runs one
  agent per process. Receiving claims nothing, so a message can be handed out twice
  (`src/NimBus.WebApp/Controllers/ApiContract/AgentImplementation.cs:211`).

| Way to wait | What the order shows | When the agent is down |
|---|---|---|
| **A command to the Agent Zone, answered by an event** (chosen) | Question, wait and answer, on the order's session | Only this order waits, until the deadline |
| A hand-off on OrderProcessEndpoint | The wait only. Needs a NimBus change: the agent API serves another endpoint, and settling does not move the workflow | The order's session is blocked, for a person's decision too |
| An approval request | Nothing: it covers only failed, dead-lettered or unsupported messages (`docs/mcp-server.md:494`) | Does not apply |

## The step

### States and answers

Two new workflow states, AwaitingAssessment and AwaitingDecision, and two new CRM statuses, `Assessing` (6)
and `NeedsDecision` (7). An order up to the limit goes from AwaitingStock to AwaitingInvoice as today.

| Event | Workflow moves to | Sends, with `OrderStatusChanged` | CRM status |
|---|---|---|---|
| Stock reserved, above the limit | AwaitingAssessment | `AssessOrder` | Assessing |
| `Approve`, up to the ceiling | AwaitingInvoice | `IssueOrderInvoice` | Reserved |
| `Approve` above the ceiling, `Refuse`, `HandToPerson` | AwaitingDecision | nothing else | NeedsDecision |
| No answer before the deadline | AwaitingDecision | nothing else | NeedsDecision |
| A person approves | AwaitingInvoice | `IssueOrderInvoice` | Reserved |
| A person refuses | Releasing | `ReleaseOrderStock` | Cancelling, then Cancelled |

The limit and the ceiling are compared with quantity × price **from the stored workflow**, never with
numbers in the agent's answer. Settings in order-process: `Assessment:Limit`, `Assessment:ApprovalCeiling` and
`Assessment:Timeout`. In code the limit is 0, which turns the step off; the AppHost sets 15,000.

At 15,000 only five desks among the simulated orders cross the limit: 1 combination in 25
(`Crm.Api/Traffic/CrmTrafficActions.cs:108`). The rule approves them, so none waits for a person. The
largest current e2e order is 10,485.

### Messages

All carry `[SessionKey(nameof(OrderId))]`. None of the names is in use in the repository.

| Message | Producer → consumer | Fields |
|---|---|---|
| `AssessOrder`, command | OrderProcess → AgentZone | OrderId, Sku, Quantity, UnitPrice, Amount, Limit, EarlierInvoicedOrders, EarlierInvoicedAmount, AnswerBy |
| `OrderAssessed`, event | AgentZone → OrderProcess | OrderId, Outcome, Reason (up to 400 characters), AssessedBy |
| `CrmOrderDecided`, event | Crm → OrderProcess | OrderId, Approved, DecidedAt. No name of the person: in Azure it is an email address. |
| `OrderStatusChanged`, extended | OrderProcess → Crm | plus Assessment (an answer, or `NoAnswer`), AssessmentReason, AssessedBy |

Agent messages pass the ordinary forward filter (`TopologyDescriptor.cs:175`), so `OrderAssessed` is a
compiled event and needs no `DynamicForward`.

### Who wins

**An answer against the deadline: order-process decides, by its own clock.** The due time is stored on the
workflow. `OrderAssessed` counts only when it is handled before that time. At or after it, the transition
does what the deadline does: AwaitingDecision with `NoAnswer`. So a late approval cannot win in the seconds
before the next scan. Whichever of the two commits first moves the order; the other finds it moved, changes
nothing and sends nothing. The `rowversion` settles a simultaneous write, and the loser reads again.

**Two people deciding: crm-api decides, in its database.** The first accepted decision wins:

1. One conditional `UPDATE` stores the decision where the order is NeedsDecision and has none yet. The same
   decision again returns 200, the opposite one 409.
2. Only then is `CrmOrderDecided` published, with the fixed id `{orderId}:decision:1`, and marked as sent.
3. crm-api publishes directly, without an outbox (`Crm.Api/Program.cs:36`). A background check therefore
   publishes a stored decision that is not marked as sent. At worst it goes out twice with the same id, and
   order-process ignores the second.

The page shows the accepted decision and no buttons from step 1 on.

### Repeats, failures and resubmits

- The agent API gives each answer a new message id (`AgentImplementation.cs:367`), so the handled-id check
  misses a repeat. The state catches it: `OrderAssessed` outside AwaitingAssessment and `CrmOrderDecided`
  outside AwaitingDecision are logged and change nothing. The first answer handled wins, also when a repeat
  says something else. This is a deliberate exception to "an unexpected message fails"
  (`OrderWorkflow.cs:188`): a failed `OrderAssessed` would hold back the person's decision behind it.
- For the same reason an unknown `Outcome` counts as HandToPerson. An `OrderAssessed` that fails for a
  technical reason holds the decision back until an operator resubmits or skips it, like any failed message.
- **Someone settles `AssessOrder` in nimbus-ops.** *Complete* or *Fail* does not move the order; the
  deadline does. After *Fail* the message is Failed, and a resubmit parks it again.
- **The agent receives `AssessOrder` after `AnswerBy`** (it was away, or the message was resubmitted): it
  settles with `AgentResult.Done` and a note, with no model call and no answer.
- Outgoing ids come from the order and the step, so an order gets at most one invoice or one release.

### The deadline

New scope, about 250 lines with tests. A background service in order-process:

- reads every 15 seconds which orders are in AwaitingAssessment past their due time. The due time is in the
  row, so a restart loses nothing;
- moves each one through `OrderProcessManager`, in the same transaction as any message, with a context built
  for it: message id `{orderId}:assessment-overdue:1`, the order id as session, and the correlation id
  stored on the workflow (`OrderProcess/Workflow/OrderProcessManager.cs:72`). A failure is logged and tried
  at the next scan.

After the hand-over `AssessOrder` stays Pending and *overdue* until the agent returns and settles it.

**Why not a scheduled message,** as `docs/orchestration.md:421` recommends: a timeout is a message to
oneself. NimBus addresses a published message by its event type (`src/NimBus.SDK/PublisherClient.cs:463`),
and the topology never forwards an endpoint's own event back to it (`TopologyDescriptor.cs:614`). It would
need a hand-addressed message that nothing else in the demo uses.

### One process, three correlation ids

The agent's answer gets a new correlation id (`AgentImplementation.cs:366`), and so does the person's
decision. order-process sends everything else with the id stored when the order started. A response carries
the id of the message it answers. So the correlation id does not hold an order together; the **session**
does, on all four endpoints, and that is the search above.

## The agent

A new worker, `OrderAgent`, resource and agent id `order-agent`, built on `NimBus.Agents`.

**The rule** (first match):

1. Up to 2 × the limit: `Approve`.
2. Up to 5 × the limit: `Approve` when the account's earlier invoiced orders add up to at least half of this
   one, otherwise `HandToPerson`.
3. Above that: `Refuse` when the account has no invoiced order, otherwise `HandToPerson`.

**The model** gets the same policy as text. Its input and output are not trusted:

- **In:** the numbers of `AssessOrder` and the product name, which the agent takes from `ProductCatalog` by
  SKU. An operator can resubmit a message with changed JSON, so the agent first checks the SKU, the ranges
  and the sum; a mismatch is `HandToPerson` without a model call. No company, contact or typed text.
- **Tools and credentials:** none.
- **Out:** structured output with `outcome` and `reason`. The code checks the outcome against the three
  values and cuts the reason to 400 characters. crm-web shows it as text. The code, not the model, sets the
  event type, the order id, the session and `AssessedBy`.
- **Time:** 20 seconds for the whole call, retries included.
- **An error, a refusal, a cut-off or a timeout** becomes `HandToPerson`, "The model gave no usable answer".
  The agent does not throw: the API hands out the oldest message first, so one that keeps failing would hold
  up the rest. It does not switch to the rule silently either.

`claude-haiku-5-5`, effort low, at most 1,024 tokens. An estimated 700 tokens in and 400 out cost about
$0.0003, from list prices, not measured. The agent logs order id, amount, outcome, assessor, duration and
token counts; never a key, the prompt or the raw answer.

### What an agent key may do

An agent API key identifies an agent. NimBus has no permission per message type: by design, every agent key
may do the following in the Agent Zone (`AgentImplementation.cs:231`, `:311`, `:387`, `:551`):

- receive any parked message, with its payload unmasked;
- define an event type and publish any defined type;
- settle any parked message. The audit names the key's agent.

A person with the Contributor role on the zone may do the same.

What it may not do is reach another endpoint: the topology forwards only declared types out of the zone.
Those are `OrderAssessed` and the enriched contact.

`order-agent` gets a key of its own, for the agent API only, without MCP access
(`src/NimBus.WebApp/Services/AgentApiKeys/AgentApiKeyService.cs:89`). Its app gets no Service Bus and no
database access.

**The plan relies on this and adds no check.** The demo has two agents, both from this repository. With
either key one could answer an order, or read a new contact. The ceiling limits a false approval to 75,000
of demo money. A real check would be a NimBus feature: the message types a key may receive and publish.

## Order of work

Four PRs, each started when the one before it is merged. Lines include tests and are rough; #653, which
added the whole order process, was 4,400.

| PR | What | Lines | The step is |
|---|---|---|---|
| 1. Process | Contracts and topology, park handler, workflow, deadline, columns in `orders`, catalog and event docs | 1,300 | off (limit 0) |
| 2. CRM | Adapter, storage, decision endpoint, order page | 900 | off |
| 3. Agent | `OrderAgent` with the rule, AppHost for local and Azure, e2e, README | 1,200 | on locally; in Azure only with the agent's key |
| 4. Model | Claude behind the same interface; the shared Anthropic key. Removes this plan. | 400 | unchanged |

**Azure cannot be on too early.** When publishing, the AppHost adds `order-agent` and sets the limit only if
`Parameters__order_agent_key` is given. Without it the limit is 0 and every order takes today's path.

**What can be cut:** PR 4. The deadline and the person's decision cannot: without them an order can hang.

Easy to miss:

- **CRM drops new fields today.** Four places need them: `Crm.Adapter/Handlers/OrderStatusChangedHandler.cs:20`,
  the payload in `Crm.Adapter/Clients/ICrmApiClient.cs:20`, the status route and the `Order` entity.
- **Order page.** `Crm.Web/src/components/OrderStatus.tsx:60` shows every cancellation as "Invoice refused";
  the steps must use the stored decision. Both new statuses must count as running, or the page stops
  refreshing (`Crm.Web/src/pages/OrderForm.tsx:122`).
- **Existing databases.** `orders` creates tables only when missing (`OrderProcess/Program.cs:110`), so new
  columns need an `ALTER TABLE` block, as in `Crm.Api/Program.cs:118`. The orders index in CRM must include
  every column (`Crm.Api/CrmDbContext.cs:27`, checked by
  `tests/CrmErpDemo.AppHost.Tests/ListSortIndexTests.cs:63`), so an existing index
  has to be rebuilt.
- **Lists of projects and services.** `src/NimBus.slnx:117`, the build list in
  `.github/workflows/crm-erp-e2e.yml:100`, `e2e/scripts/run-live.ts:7`, `e2e/scripts/collect-diagnostics.mjs:27`
  and `tests/CrmErpDemo.AppHost.Tests/TelemetryPublishTests.cs:25`. `order-process` is missing from the
  workflow's, run-live's and the telemetry test's list today; add both.
- **README.** The order showcase gets the assessment, and says plainly that a rule could live in
  order-process: the demo shows the mechanism, and a model that gives its reason in words.

## Tests

**Unit and integration**

- Every transition with its message ids; the limit, the ceiling and each just above; limit 0.
- Answer then deadline, deadline then answer, and an answer after the due time but before the scan: one
  AwaitingDecision, one status report.
- Repeated and contradicting answers and decisions: exactly one invoice or one release.
- `AssessOrder` resubmitted before and after the deadline; no model call after it.
- Two opposite decisions at once against SQL Server: one stored, one 409. A failed publish is sent later.
- The rule's branches; the model's error, refusal, cut-off, timeout and unknown outcome with a fake client.
- Upgrade of existing `orders` and `crm` databases.
- The AppHost with and without the agent key, and no Anthropic key in the E2E profile.

**End to end** (`e2e/tests/22-order-process.spec.ts`, with the rule, each scenario with a new account)

1. DESK-02 × 5: approved, invoiced. The audit of `AssessOrder` names `order-agent`.
2. DESK-02 × 10: a person approves, invoiced.
3. CHAIR-01 × 60: the agent advises refusing, a person refuses, cancelled, stock back. The page shows no
   invoice step (Crm.Web has no test runner of its own).
4. DESK-02 × 5 with `order-agent` stopped (as `e2e/helpers/aspire-control.ts:23` does for the adapters):
   after the real 2 minutes a person refuses. Then the agent starts, settles the old message, and the order
   does not change. No race, because the agent is off; it adds about 3 minutes to the nightly run.

The current scenarios stay as they are and prove the path below the limit. `OrderAssessed` is checked as
present, not counted. The nightly run fails on any retried test.

**Three times in a row:** `npm run test:live -- 22-order-process --repeat-each=3 --retries=0`, green before
PR 3 is ready. It needs clean stock and simulated traffic off: three rounds then use 45 of the 60 desks.
Then rehearse [What a viewer sees](#what-a-viewer-sees) by hand three times, with the stopped agent.

## Running it without keys, and in Azure

**Locally** no key is needed: the development sign-in admits `order-agent`, and without `ANTHROPIC_API_KEY`
the rule answers. With `NIMBUS_IDENTITY` on there is no such sign-in, and the AppHost passes no agent key, so
neither agent works today. The order then goes to a person.

**A live demonstration cannot hang:** the rule calls nothing outside, a model call ends after 20 seconds, and
everything else ends at the deadline.

**First time in Azure:**

1. Deploy. The step is off.
2. Start the `provisioner` job: the topology changed, and Azure does not do this by itself (README.md:491).
3. Issue a key for `order-agent` under **Settings → Agent keys**.
4. Deploy again with `Parameters__order_agent_key`. The step is on.

**Every later deploy carries** `Parameters__order_agent_key`, `Parameters__enrichment_agent_key`,
`Parameters__anthropic_api_key` when used, and `ORDER_ASSESSMENT_LIMIT` when it is not 15,000. Without the
Anthropic key the rule answers. Without the agent's key the step is off for new orders.

- `WithOptionalSecret` declares a parameter on each call (`CrmErpDemo.AppHost/Program.cs:805`), so the
  Anthropic key must be declared once and shared by both agents.
- After an expired or revoked key the agent tries again only every 5 minutes
  (`src/NimBus.Agents/AgentOptions.cs:51`): restart it.
- `scripts/demo-power.ps1 on` starts every app except `enrichment-agent`, so `order-agent` too. Check that it
  runs before a demonstration.
- One more app with one replica that is always on.

## Before building

- v6.0.0 is released, and there is an issue for this work (`CONTRIBUTING.md:9`).
- `claude-haiku-5-5` with structured output and effort works in the `Anthropic` package version the demo uses.

## Not included

- A free-text note on the order for the model to read. It would show more of what a model can do, but opens
  the prompt to whatever a user types.
- A deadline for the person's decision or for ERP's answers.
- Correcting three lines that say the outbox cannot schedule a message, which it can
  (`src/NimBus.Core/Outbox/OutboxSender.cs:50`): README.md:323, README.md:1203 and `docs/orchestration.md:651`.
  That is a separate docs fix.
