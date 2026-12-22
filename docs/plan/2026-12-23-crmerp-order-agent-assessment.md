# CrmErpDemo: an agent assesses orders above a limit

An order above a limit waits for an AI agent, which approves it, advises refusing it or hands it to a
person. One order then shows people, systems and an agent working on the same process.

Base: `master` at `30a759e9` (#673 and #675 to #678 merged), and #679 and #680 taken as merged. Line
numbers are from that commit. Nothing here is built.

Paths are relative to `samples/CrmErpDemo/` unless they start with `src/`, `tests/` or `docs/`.
"WebApp" is `src/NimBus.WebApp/ClientApp/src/`.

## Decisions needed

| # | Question | Recommendation |
|---|---|---|
| 1 | NimBus shows the agent as `AgentZoneEndpoint`; its own name is only on the audit entry. Accept that (A), or make a small product change that shows `order-agent` beside the endpoint (B)? | **B**, as its own PR. It is a NimBus change, not a demo change ([details](#showing-the-agents-name)). The step works without it. |
| 2 | What is the limit? | **15,000**, a setting. No current e2e order waits for the agent, and 1 in 25 simulated orders does. |
| 3 | Is the order assessed before or after the stock is reserved? | **After.** Orders ERP cannot deliver are never assessed, and a refusal shows the existing compensation. |
| 4 | Which answers may the agent give? | **Approve, Refuse, HandToPerson.** |
| 5 | Does a person confirm a refusal? | **Yes.** The agent never cancels an order; it advises, and a person in CRM decides. |
| 6 | What if the agent does not answer? | **After 2 minutes a person decides.** Never approved automatically. This deadline is new scope ([cost](#the-deadline)). |
| 7 | Rule or model by default? | **The rule.** The model only when an Anthropic key is set, as the enrichment agent does today. |
| 8 | Which model? | **`claude-haiku-5-5`**: short classification, an estimated 0.03 cents per order. |

## What a viewer sees

### One order above the limit

In crm-web: **Orders → New order**, an account with an ERP customer number, *DESK-02*, quantity 5. The
total is 17,475. No new demo control is needed to get such an order.

In nimbus-ops: **Messages** with `session:<order id>` (the id is on the order's page). Every row of
the order is there. *From* and *To* are endpoints.

| Step | Endpoint | Message | Status | From | Who acted |
|---|---|---|---|---|---|
| 1 | OrderProcessEndpoint | `CrmOrderPlaced` | Completed | CrmEndpoint | order-process starts the workflow |
| 2 | ErpEndpoint | `ReserveOrderStock` | Completed | OrderProcessEndpoint | ERP holds 5 desks |
| 3 | OrderProcessEndpoint | `ErpStockReserved` | Completed | ErpEndpoint | order-process finds the order above the limit |
| 4 | CrmEndpoint | `OrderStatusChanged` (Assessing) | Completed | OrderProcessEndpoint | CRM shows **Being assessed** |
| 5 | AgentZoneEndpoint | `AssessOrder` | **Pending, Awaiting external** | OrderProcessEndpoint | parked for the agent, with the reason and the deadline |
| 6 | OrderProcessEndpoint | `OrderAssessed` (Approve) | Completed | **AgentZoneEndpoint** | the agent's answer |
| 7 | AgentZoneEndpoint | `AssessOrder` | Completed | OrderProcessEndpoint | hand-off completed **by order-agent** (audit) |
| 8 | ErpEndpoint | `IssueOrderInvoice` | Completed | OrderProcessEndpoint | ERP invoices |
| 9 | CrmEndpoint | `OrderStatusChanged` (Reserved) | Completed | OrderProcessEndpoint | CRM shows the agent's answer and reason |
| 10 | OrderProcessEndpoint | `ErpInvoiceIssued` | Completed | ErpEndpoint | the workflow ends |
| 11 | CrmEndpoint | `OrderStatusChanged` (Invoiced) | Completed | OrderProcessEndpoint | CRM shows the invoice number |

- Steps 6 and 7, and 8 and 9, can swap: they are on different endpoints.
- Steps 5 and 7 are one event. The Messages list has no status column: it shows a response row for each
  message (*Completed*, *Awaiting External*), and the event's page shows the status as a badge.
- The name `order-agent` appears on that event's **Flow** and **Audit** tabs
  (WebApp `components/event-details/flow-timeline.tsx:125`), not in the Messages list.
- The agent answers within about 5 seconds: it asks again 5 seconds after an empty receive
  (`src/NimBus.Agents/AgentOptions.cs:58`). To show the wait, stop `order-agent` in the Aspire
  dashboard, place the order, look at step 5, and start it again within 2 minutes.

crm-web shows four steps: *Order placed*, *Reserve stock*, *Agent assessment*, *Issue invoice*. A new
**Assessment** panel holds the answer, the reason, and who assessed: `rule` or the model id. erp-web
shows the sales order as **Reserved** while it waits, then **Invoiced**.

### Orders that take another path

| Order, new account | Agent's answer | Then |
|---|---|---|
| CHAIR-01 × 2, 2,590 (below) | not asked | Today's path: no `AssessOrder`, nothing on AgentZoneEndpoint, no new status |
| DESK-02 × 10, 34,950 | HandToPerson | CRM shows **Needs a decision** with **Approve** and **Refuse** |
| CHAIR-01 × 60, 77,700 | Refuse | The same, with "The agent advises refusing" and its reason |
| DESK-02 × 5, agent stopped | none | After 2 minutes: the same, with "The agent did not answer in time" |

**Approve** continues at step 8. **Refuse** releases the stock, as a refused invoice does today, and
the order ends as **Cancelled**.

### Reset

**Reset demo data** in crm-web and erp-web is enough: it clears the orders and puts the stock back. Two
limits exist today and stay: NimBus's history is kept, and so are the workflows in the `orders` database
(README.md:1204). Reset only when no order is being assessed. Otherwise its next status report finds no
CRM order and fails, as for any order in progress today (`Crm.Api/Endpoints/OrderEndpoints.cs:108`).

### Showing the agent's name

Forwarding overwrites `From` with the topic the message was published on
(`src/NimBus.ServiceBus/Provisioning/TopologyDescriptor.cs:380`). Agents all publish on the Agent Zone's
topic (`src/NimBus.WebApp/Services/AgentEventPublisher.cs:20`), so any agent is `AgentZoneEndpoint`.

Option B uses a field that exists, is stored and is already in the API: `OriginatingFrom`, the publisher
at publish time. Agent messages leave it empty today.

- The publish call stamps the agent's name there
  (`src/NimBus.WebApp/Controllers/ApiContract/AgentImplementation.cs:361`). Only for an agent, whose name
  comes from its key; never for a signed-in person, whose name must not end up in messages.
- The Messages list (WebApp `pages/messages-list.tsx:133`) and the Flow tab (`flow-timeline.tsx:73`) show
  `AgentZoneEndpoint · order-agent` on event requests where the two differ.
- The event page's header links the publisher to its endpoint page
  (WebApp `functions/event-details.functions.ts:101`), so it has to keep the endpoint for the link.
- Two readers take the field for an endpoint and need a look: the failure evidence
  (`src/NimBus.Extensions.IntegrationIntelligence/Evidence/FailureEvidenceBuilder.cs:172`) and the
  failure metrics (`src/NimBus.MessageStore.Abstractions/States/EndpointMetrics.cs:90`).

No schema change, no API change, no new setting. About 150 lines with tests. It benefits every agent,
the enrichment agent included.

## Where things stand today

**The order process** (#653). `order-process` is a process manager with its own endpoint and database.

- States: AwaitingStock, AwaitingInvoice, Releasing, Invoiced, Rejected, Cancelled
  (`OrderProcess/Workflow/OrderWorkflow.cs:9`). Every rule is a pure method there (lines 88 to 184).
- State, handled message id and outgoing messages commit in one SQL transaction
  (`OrderProcess/Workflow/SqlOrderWorkflowStore.cs:19`), with a `rowversion` check and three attempts
  (`OrderProcess/Workflow/OrderProcessManager.cs:29`).
- Every message is on the session of the order id. An unexpected message throws and shows as Failed
  (`OrderWorkflow.cs:188`).
- It has no deadline. There are no seeded orders, only simulated ones and those placed in crm-web.

**Waiting for an agent.**

- A handler calls `MarkPendingHandoff`, and the event stays Pending with sub-status Handoff. Settling it
  later does **not** run the handler again (`docs/pending-handoff.md:230`).
- The agent API serves one endpoint, by default `AgentZoneEndpoint`
  (`src/NimBus.WebApp/Services/AgentZone.cs:14`). `agent-zone` parks contacts there
  (`CrmErpDemo.Contracts/Handlers/AgentZoneParkHandler.cs:16`), and `enrichment-agent` picks them up.
- `NimBus.Agents` runs one agent per process (`src/NimBus.Agents/AgentServiceCollectionExtensions.cs:60`):
  receive, handle, publish, settle (`src/NimBus.Agents/Internal/AgentLoopWorker.cs:148`).
- Receiving claims nothing, so the same order can be handed out twice (`AgentImplementation.cs:211`).

## Which way to wait

| Candidate | What the order shows | New work | When the agent is down |
|---|---|---|---|
| **A message to the Agent Zone, answered by an event** (chosen) | Question, wait and answer on the order's session | Two messages, a park handler, the agent | Only this order waits; the deadline ends the wait |
| A hand-off on OrderProcessEndpoint | The wait only | Product change: agent API for a second endpoint, and a way to advance the workflow | This order's session on the process manager is blocked, a person's decision included |
| An approval request | Nothing for a healthy order | Product change | Does not apply |

- Subscribing to an endpoint and settling a hand-off are one candidate today: `NimBus.Agents` receives
  only parked hand-offs.
- Approval requests cover messages that are Failed, DeadLettered or Unsupported
  (`docs/mcp-server.md:494`). An order that waits is none of these.

## The step

### Limit and place in the process

`Assessment:Limit` in order-process, default 15,000, compared with quantity × unit price. The AppHost
passes `ORDER_ASSESSMENT_LIMIT` through when it is set. `0` turns the step off.

Simulated orders are one to five units (`Crm.Api/Traffic/CrmTrafficActions.cs:21`) of five products
(`CrmErpDemo.Contracts/Demo/ProductCatalog.cs:17`), so only five desks cross 15,000. At 10,000 three
combinations would cross, and so would the e2e order of three desks (10,485).

The order is assessed when `ErpStockReserved` arrives. The cost of that place: the stock stays held while
the order waits, also for a person who never decides. The demo accepts that, and Reset puts it back.
Assessing first would hold nothing, but it asks the agent about orders ERP then cannot deliver, and a
refusal would have nothing to undo.

### What each answer does

The workflow gets two states, AwaitingAssessment and AwaitingDecision. An order up to the limit goes from
AwaitingStock straight to AwaitingInvoice, as today.

| Answer | Workflow moves to | Sends | CRM status |
|---|---|---|---|
| (asked) | AwaitingAssessment | `AssessOrder`, `OrderStatusChanged` | `Assessing`, "Being assessed" |
| `Approve` | AwaitingInvoice | `IssueOrderInvoice`, `OrderStatusChanged` | `Reserved`, "Stock reserved" |
| `Refuse` | AwaitingDecision | `OrderStatusChanged` with the advice | `NeedsDecision`, "Needs a decision" |
| `HandToPerson` | AwaitingDecision | `OrderStatusChanged` with the reason | `NeedsDecision` |
| no answer in time | AwaitingDecision | `OrderStatusChanged`, "did not answer in time" | `NeedsDecision` |
| a person approves | AwaitingInvoice | `IssueOrderInvoice`, `OrderStatusChanged` | `Reserved` |
| a person refuses | Releasing | `ReleaseOrderStock`, `OrderStatusChanged` | `Cancelling`, then `Cancelled` |

The process manager limits what an approval can do: above `Assessment:ApprovalCeiling` (default 75,000)
an `Approve` is treated as `HandToPerson`. A wrong model answer can then never release a very large order.

### Messages

All carry `[SessionKey(nameof(OrderId))]` and a `[Description]`. None of the names is in use in the
repository.

| Message | Kind | Producer → consumer | Fields |
|---|---|---|---|
| `AssessOrder` | Command | OrderProcess → AgentZone | OrderId, AccountId, Sku, ProductName, Quantity, UnitPrice, Amount, Limit, EarlierInvoicedOrders, EarlierInvoicedAmount, AnswerBy |
| `OrderAssessed` | Event | AgentZone → OrderProcess | OrderId, Outcome, Reason (up to 400 characters), AssessedBy |
| `CrmOrderDecided` | Event | Crm → OrderProcess | OrderId, Approved, DecidedAt |
| `OrderStatusChanged` | Event, extended | OrderProcess → Crm | plus Assessment, AssessmentReason, AssessedBy (all optional) |

- `OrderStatus` gets `Assessing = 6` and `NeedsDecision = 7`, appended.
- `OrderAssessed` is a compiled event: `AgentZoneEndpoint` declares it as produced and
  `OrderProcessEndpoint` as consumed. Agent messages pass the ordinary forward filter
  (`TopologyDescriptor.cs:175`), so no `DynamicForward` is needed.
- The agent API publishes only types with a registered schema (`AgentImplementation.cs:322`). The agent
  registers it with `DefineOutput`. A registered schema cannot change, so it stays minimal.
- `CrmOrderDecided` names no person. In Azure the signed-in name is an email address.

### Waiting, repeats and late messages

- **Sessions.** `AssessOrder` is the only message of the order on AgentZoneEndpoint, so nothing queues
  behind it. The order's sessions on the other endpoints stay free, and other orders are not affected.
- **Repeats.** The agent API gives every answer a new message id (`AgentImplementation.cs:367`), so the
  handled-id check does not catch a second answer. The transition does: `OrderAssessed` in any state after
  AwaitingAssessment is logged and changes nothing. The same holds for `CrmOrderDecided` after
  AwaitingDecision. This is a deliberate exception to "an unexpected message fails", for these two only.
- **Two clicks.** crm-api publishes the decision with the id `{orderId}:decision:1`. The first one wins.
- **A person settles the hand-off in nimbus-ops.** That does not move the order, because no answer is
  published. The deadline does.

### Staying one process

The agent's answer gets a new correlation id (`AgentImplementation.cs:366`), and so does the person's
decision, because CRM does not store the order's. The order is still followable:

- All its messages have the order id as session id, on all four endpoints. That is the search above.
- order-process sends every later message with the correlation id it stored when the order started
  (`OrderProcessManager.cs:72`), so only those two messages stand outside it.

Passing a correlation id through the agent API would be a further product change. The plan leaves it out.

### The deadline

New scope: the process has had no deadline until now. A wait that depends on an agent needs one, or an
order hangs for as long as the agent is away.

- `Assessment:Timeout`, default 2 minutes, stored as `AssessmentDueAt` on the workflow.
- A background service in order-process looks every 15 seconds for orders in AwaitingAssessment past that
  time, and moves each through `OrderProcessManager` as any message does, with the id
  `{orderId}:assessment-overdue:1`. If an answer arrives at the same moment, the `rowversion` lets one win.
- **While it waits:** CRM "Being assessed", ERP "Reserved", `AssessOrder` Pending with a countdown.
- **After the hand-over:** CRM "Needs a decision". `AssessOrder` stays Pending and reads *overdue* until the
  agent returns and settles it. Its late answer changes nothing.
- **Cost:** about 200 lines with tests: the service, one column, two settings, one transition.

`docs/orchestration.md:421` recommends a scheduled message for a timeout. The outbox can store one
(`src/NimBus.Core/Outbox/OutboxSender.cs:50`), although README.md:1203 and `docs/orchestration.md:650` say
it cannot; the build corrects both sentences. The plan still uses the background service. A message the
endpoint sends to itself skips the forwarding that sets its event id, and that path is not used in the
demo today. This choice is a good subject for the design review.

## The agent

A new worker, `samples/CrmErpDemo/OrderAgent`, resource and agent id `order-agent`. It cannot share a
process with `enrichment-agent`. It uses `NimBus.Agents` from source and writes no URL itself, so the move
to `/api/v1/agent/*` (#679) needs nothing here.

**What it is shown:** the fields of `AssessOrder`. No company name, no contact and no text a user typed,
so real data entered in a demo never reaches the model, and nobody can give it instructions through an
order. The earlier orders come from order-process's own table: invoiced orders of the same account.

**The rule** (first match, limit 15,000):

1. Up to 2 × the limit: `Approve`. Every simulated order lands here, so none waits for a person.
2. Up to 5 × the limit: `Approve` when earlier invoiced orders add up to at least half this order,
   otherwise `HandToPerson`.
3. Above that: `Refuse` for an account with no invoiced order, otherwise `HandToPerson`.

**The model** gets the same policy as text, with the order's figures.

- Claude Messages API through the `Anthropic` package, as `EnrichmentAgent/Classification/ClaudeContactClassifier.cs`
  does. Model `claude-haiku-5-5`, effort low, 1,024 tokens at most.
- Structured output with two fields: `outcome` (one of the three) and `reason`. The code shortens the reason.
- A timeout of 15 seconds and one retry, so about 30 seconds at worst.
- An error, a refusal by the model or a cut-off answer becomes `HandToPerson`, "The model gave no usable
  answer". It must not throw: a parked order that keeps failing would hold up the orders behind it, since
  the API returns the oldest first. It does not switch to the rule silently either.

**Cost:** an estimated 700 tokens in and 400 out, at $0.10 and $0.50 per million: about $0.0003 per order.
Estimated from list prices, not measured.

**Logs:** order id, amount, outcome, `rule` or the model id, duration and token counts. Never the key, the
prompt or the raw answer.

### Keys, and running without them

| | Local | Deployed |
|---|---|---|
| Agent key for nimbus-ops | none; the development sign-in admits `order-agent` | `Parameters__order_agent_key`, issued under **Settings → Agent keys** |
| Anthropic key | `ANTHROPIC_API_KEY` in the AppHost's environment | `Parameters__anthropic_api_key`, shared with `enrichment-agent` |

- **Every redeploy must carry both**, or the app loses them (README.md:524).
- **Without the Anthropic key** the rule answers, with the same steps and statuses.
- **Without the agent key** in Azure the agent gets 401, and each order above the limit goes to a person
  after 2 minutes.
- So a live demonstration cannot hang: with the rule no model is called, a model call ends after
  about 30 seconds, and anything else ends at the deadline.

## Changes by part

One PR with a commit per part, except where noted. Sizes are estimated lines, tests included.

| Part | What | Size |
|---|---|---|
| **PR 1**, independent | Show the agent's name (decision 1, option B). NimBus only. | 150 |
| **PR 2**, the step | | |
| 1. Contracts | Three messages, the extended status, `Produces`/`Consumes` on four endpoints, the park handler and its registration in `CrmErpDemo.AgentZone` | 250 |
| 2. Process manager | States, transitions, history of the account, settings, new columns. `Program.cs:107` creates tables only when missing, so existing databases need an `ALTER TABLE` block, as crm-api has (`Crm.Api/Program.cs:116`) | 450 |
| 3. Deadline | As [above](#the-deadline) | 200 |
| 4. Agent | `OrderAgent` with the rule, AppHost resource, its tests | 300 |
| 5. CRM | Three columns, `POST /api/orders/{id}/decision` (409 unless a decision is needed), statuses, steps, panel, two buttons | 350 |
| 6. e2e and docs | Scenarios, README showcase, `docs/orchestration.md` | 300 |
| **PR 3**, after PR 2 is merged | The model behind the same interface; Azure wiring and README | 300 |

PR 2 cannot be split further: without the agent or the CRM buttons, orders above the limit get stuck.

**What can be cut, first to last:** PR 1 (the picture of option A remains), PR 3 (the rule remains; local
only). In PR 2 the deadline and the CRM buttons must stay.

## Tests

**Unit and integration** (`tests/CrmErpDemo.AppHost.Tests`, new `tests/OrderAgent.Tests`)

- Each transition with its message ids; exactly at the limit and just above; the ceiling; limit 0.
- An answer or a decision twice, late, and after the deadline; answer and deadline at the same time.
- The deadline with a fake clock: not early, once, and not after a restart that already handled it.
- The rule's three branches; the model's error, refusal and cut-off paths with a fake client.
- `CommandCatalogTests`: `AssessOrder` has one consumer; each new event one producer and one consumer.
- An existing `orders` and `crm` database gets the new columns.
- AppHost: `order-agent` is wired, has no Anthropic key in the E2E profile (`CrmErpDemo.AppHost/Program.cs:745`
  does that for `enrichment-agent`), and is in the list of `TelemetryPublishTests.cs:25`.

**End to end** (`e2e/tests/22-order-process.spec.ts`, always with the rule)

1. DESK-02 × 5: approved and invoiced. `AssessOrder` is Completed on AgentZoneEndpoint, and its audit names
   `order-agent`.
2. DESK-02 × 10: `NeedsDecision`, a person approves, invoiced.
3. CHAIR-01 × 60: `NeedsDecision` with the advice to refuse, a person refuses, cancelled, stock back.

- The current scenarios stay unchanged, which proves the path below the limit.
- `OrderAssessed` is checked as present, not counted: delivery to an agent is at least once.
- The deadline has no e2e scenario. It would wait 2 minutes, or need a shorter deadline that a slow runner
  could miss. The nightly run fails on any retried test.
- `order-agent` joins the resource lists in `e2e/scripts/run-live.ts:7` and `collect-diagnostics.mjs:27`.

**Three times in a row:** `npm run test:live -- 22-order-process --repeat-each=3 --retries=0`, green before
PR 2 is ready. Three rounds take 45 of the 60 desks, so the stock lasts without a reset. A manual rehearsal
follows [What a viewer sees](#what-a-viewer-sees), three times, with a reset between.

## Deployment

Described only; part of PR 3.

- One more container app, `order-agent`: one replica that is always on, a reference to nimbus-ops,
  Application Insights. No Service Bus role and no database.
- Two optional secrets, passed as `WithOptionalSecret` does today (`CrmErpDemo.AppHost/Program.cs:805`). It
  declares a parameter on each call, so `anthropic-api-key` has to be declared once and shared by both agents.
- `ORDER_ASSESSMENT_LIMIT` as an optional setting.
- `scripts/demo-power.ps1:70` leaves `enrichment-agent` off unless asked. `order-agent` needs the same, since
  without its key it only logs 401s.
- order-process sends its outbox every 10 seconds in Azure (`Program.cs:573`), so the step adds up to about
  15 seconds to an approved order.
- The topology is created by the provisioner on deploy. The databases get their columns at startup.

## Risks

- **The model answers differently from one run to the next.** The rule is the default, the ceiling and the
  confirmed refusal bound the effect, and the tests never use the model.
- **"Why is this an agent?"** The rule could live in order-process. What the demo shows is the mechanism, and
  the reason in words that the model writes. The README should say so plainly.

## To check before building

- #679 and #680 are merged, and the enrichment e2e scenario is green on top of them.
- `claude-haiku-5-5` with structured output, effort, timeout and retry in the `Anthropic` version the demo
  uses (13.5.0), and its current price.
- Whether the readers of `OriginatingFrom` accept a name that is not an endpoint (PR 1).

## Not included

- A free-text note on the order for the model to read. It would show more of what a model can do, but the
  rule could not read it, and it opens the prompt to whatever a user types.
- Several assessments of one order, or several agents.
- A deadline for the person's decision or for ERP's answers, and any change to the enrichment agent.
