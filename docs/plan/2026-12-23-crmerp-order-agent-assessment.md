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
| 1 | Is a step decided by a fixed rule enough to show "an AI agent as participant", or must the model be in the first version that is shown? | **The model must be in it**, without purchasing history ([costs](#rule-or-model)) |
| 1b | If the model: today's Anthropic key also makes `enrichment-agent` send contact names, e-mail addresses and phone numbers to the model. Accept that, or switch the two agents on separately? | **Separately**: `order-agent` gets its own key setting ([why](#rule-or-model)) |
| 2 | NimBus lists the agent as `AgentZoneEndpoint` and names `order-agent` only on the audit entry. Accept, or change NimBus? | **Accept** ([the alternative](#the-agents-name)) |
| 3 | The limit above which an order is assessed | **15,000**, a setting |
| 4 | Assess before or after ERP reserves the stock? | **After**: only orders that can be delivered are assessed |
| 5 | The stock stays held while a person decides, with no end. Accept? | **Yes**, in a demo. **Reset demo data** puts it back. |
| 6 | The agent's answers | **Approve, Refuse, HandToPerson** |
| 7 | Must a person confirm a refusal? | **Yes.** The agent never cancels an order. |
| 8 | No answer from the agent | **An answer counts for 2 minutes. After that a person decides.** Never approved automatically. |
| 9 | A ceiling above which the agent's approval does not count and a person decides | **75,000**, a setting |
| 10 | Any agent key in the Agent Zone could answer for `order-agent`. Rely on that not happening, or add a check to NimBus? | **Rely on it** ([why](#who-may-do-what-in-the-agent-zone)) |
| 11 | Who may approve or refuse in CRM? Today's sign-in admits any demo user, and any program with the demo service key | **A signed-in person only**, any demo user ([how](#who-wins)) |

If the model is chosen, it is `claude-haiku-5-5`, at an estimated $0.00027 per call. An order normally takes one call.

### Rule or model

| First version shown | Extra cost | What it shows |
|---|---|---|
| The rule only | none | How an agent takes part. The decision is three amounts in code, so "AI" would not be true. |
| **The model, no history** (recommended) | PR 4, about 500 lines; an Anthropic key; up to 20 seconds; the wording differs between runs | An AI agent that decides and gives its reason in words. The policy it gets is the rule as text, so do not claim better judgement. |
| The model, with the account's purchasing history | about 300 lines more, in the workflow, the message and the tests | A reason that uses facts about the customer. Every rehearsal then needs an account with the right past. |

The rule is built in each case: it answers when there is no key, and in every automated test. History can be
added later as optional fields if the model's reasons read thin.

**One key or two (1b).** `ANTHROPIC_API_KEY` goes to `enrichment-agent` today (`CrmErpDemo.AppHost/Program.cs:669`
and `:674`), and its prompt holds the contact's name, e-mail and phone
(`EnrichmentAgent/Classification/ClaudeContactClassifier.cs:91`). Sharing it costs nothing to build, but showing
the order step would then send every new contact to the model too, at a cost of its own. A separate setting,
`ORDER_AGENT_ANTHROPIC_API_KEY`, is about 20 lines in PR 4 and changes nothing for contacts. The same key can
be put in both.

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
**Stock reserved** while the order waits, then **Invoiced**. A status that is soon replaced may never be seen:
the order page reads every second (`Crm.Web/src/pages/OrderForm.tsx:123`), the lists every three
(`Erp.Web/src/pages/SalesOrdersList.tsx:19`). The messages in nimbus-ops show every step.

### How long it takes

Nominal budgets from the settings, not measured. A backlog, a slow dispatch or a retry adds to them.

| | Local | Azure |
|---|---|---|
| Placed to invoiced, with the rule | 11 s | 65 s |
| Placed to invoiced, with the model | 31 s | 85 s |
| Agent away: placed to **Needs a decision** | 2 min 20 s | 2 min 45 s |

The order crosses the outboxes six times, once more than today. They are read every second locally and every
10 seconds in Azure (`CrmErpDemo.AppHost/Program.cs:570`). Up to 5 seconds pass until the agent asks again
(`src/NimBus.Agents/AgentOptions.cs:58`), and the model gets 20 seconds.

To show the wait, stop `order-agent` in the Aspire dashboard, place the order, open `AssessOrder`, and
start the agent again within about a minute. The page counts in whole minutes, once a minute, and can read
*overdue* from 30 seconds before the deadline (WebApp `components/event-details/handoff-hero.tsx:94`). It does
not follow the agent: reload it to see the hand-off completed (WebApp `pages/event-details.tsx:125`).

### The other paths

| Order | With the rule, after `ErpStockReserved` | Ends as |
|---|---|---|
| CHAIR-01 × 2, 2,590 | Today's path: no `AssessOrder`, no new status | Invoiced |
| BOARD-05 × 500, 324,500 | Never assessed: ERP answers `ErpStockRejected` instead | Rejected |
| DESK-02 × 10, 34,950 | HandToPerson. CRM shows **Needs a decision**, the reason, **Approve** and **Refuse** | the person's choice |
| CHAIR-01 × 60, 77,700 | Refuse. The same page with "The agent advises refusing" | the person's choice |
| DESK-02 × 5, agent stopped | The same page with "The agent did not answer in time" | the person's choice |
| DESK-02 × 5, customer on credit hold | The agent approves, then ERP refuses the invoice | Cancelled |

**A person approves:** `CrmOrderDecided`, then rows 7 to 10. **Both cancellations release the stock**, and
CRM must show them differently:

| | A person refuses | ERP refuses the invoice, whoever approved |
|---|---|---|
| Starts with | `CrmOrderDecided` | `IssueOrderInvoice`, `ErpInvoiceRefused` |
| Then | `OrderStatusChanged` (Cancelling), `ReleaseOrderStock`, `ErpStockReleased`, `OrderStatusChanged` (Cancelled) | the same |
| crm-web steps | *Refused by a person*, *Release stock*. No invoice step. | *Invoice refused*, *Release stock* |
| erp-web | *Stock reserved*, *Stock released* | *Stock reserved*, *Invoice refused* (may be missed), *Stock released* |

### Repeat and reset

- The rule looks only at the order, so the same account can be used again. Watch the stock: DESK-02 starts
  at 60, CHAIR-01 at 120.
- **Reset demo data** in crm-web and erp-web clears the orders and refills the stock. NimBus's history and
  the workflows in the `orders` database stay (README.md:1204), as today.
- Reset when no order is moving and nothing is parked on AgentZoneEndpoint. A later status report for a
  deleted order fails (`Crm.Api/Endpoints/OrderEndpoints.cs:109`), as today. An order that waits for a
  person may be reset, unless a decision is accepted and not yet sent: the reset would delete it.

### The agent's name

Forwarding sets `From` to the topic a message was published on
(`src/NimBus.ServiceBus/Provisioning/TopologyDescriptor.cs:380`), and all agents publish on the Agent
Zone's topic. The audit entry names the agent that settled the question,
from its key. **Settings → Audit logging** can turn that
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
| `Approve` above the ceiling, `Refuse`, `HandToPerson`, or any answer about [other figures](#edited-messages-the-order-and-the-amount) | AwaitingDecision | nothing else | NeedsDecision |
| No answer handled within 2 minutes, at the next scan | AwaitingDecision | nothing else | NeedsDecision |
| A person approves | AwaitingInvoice | `IssueOrderInvoice` | Reserved |
| A person refuses | Releasing | `ReleaseOrderStock` | Cancelling, then Cancelled |

The limit and the ceiling are compared with quantity × price **from the stored workflow**, never with
numbers in the agent's answer. Settings in order-process: `Assessment:Limit`, `Assessment:ApprovalCeiling` and
`Assessment:Timeout`. In code the limit is 0, which turns the step off; the AppHost sets 15,000.

At 15,000 only five desks among the simulated orders cross the limit: 1 combination in 25
(`Crm.Api/Traffic/CrmTrafficActions.cs:108`). The rule approves them, so none waits for a person. With a key
the model assesses them too.

### Messages

All carry `[SessionKey(nameof(OrderId))]`. None of the names is in use in the repository.

| Message | Producer → consumer | Fields |
|---|---|---|
| `AssessOrder`, command | OrderProcess → AgentZone | OrderId, Sku, Quantity, UnitPrice, Amount, Limit, AnswerBy |
| `OrderAssessed`, event | AgentZone → OrderProcess | OrderId, Outcome (text), Reason (up to 400 characters), AssessedBy, and the figures assessed: Sku, Quantity, UnitPrice, Amount, Limit |
| `CrmOrderDecided`, event | Crm → OrderProcess | OrderId, Approved, DecidedAt. No name of the person: in Azure it is an email address. |
| `OrderStatusChanged`, extended | OrderProcess → Crm | plus Assessment (an answer, or `NoAnswer`), AssessmentReason, AssessedBy |

Agent messages pass the ordinary forward filter (`TopologyDescriptor.cs:175`), so `OrderAssessed` is a
compiled event and needs no `DynamicForward`. It does need a registered schema: see [the agent](#the-agent).

### Who wins

**An answer against the deadline: order-process decides, by its own clock.** The due time is stored on the
workflow. `OrderAssessed` counts only when it is handled before that time. At or after it, the transition
does what the deadline does: AwaitingDecision with `NoAnswer`. So a late approval cannot win in the seconds
before the next scan. Whichever of the two commits first moves the order; the other finds it moved, changes
nothing and sends nothing. The `rowversion` settles a simultaneous write, and the loser reads again.

**Two people deciding: crm-api decides, in its database.** The first accepted decision wins:

1. `POST /api/orders/{id}/decision` stores the decision when the order is NeedsDecision and has none yet. It
   saves through Entity Framework with a concurrency check, so two clicks cannot both win and CRM keeps its
   audit rows (`Crm.Api/CrmDbContext.cs:107`). The status route retries when it meets that check.
2. The first decision, and the same one again, return 200 with the order. The opposite one returns 409, and
   the page then loads the order and shows the decision that won.
3. Then `CrmOrderDecided` is published, with a fixed id, `{orderId}:decision:approve` or `:refuse`, and
   marked as sent. A failed publish does not change the 200: the page shows "Approved, being sent".
4. crm-api has no outbox (`Crm.Api/Program.cs:36`), so a background check repeats an unsent decision until it
   is sent, always with the stored decision, time and id. order-process ignores repeats.

Without Service Bus crm-api runs with a publisher that sends nothing and reports success
(`Crm.Api/Program.cs:42`). The route then returns 503 and stores nothing, and the background check is not
registered. A decision stored earlier stays unsent, and goes out at the first start with Service Bus.

**Who may decide:** crm-api's sign-in admits a demo user or the demo service key
(`CrmErpDemo.Contracts/Security/DemoSignIn.cs:53`), which the adapters and the partner portal hold. The
decision route gets a policy of its own, for a signed-in user only: about 40 lines in PR 2. No role is
added. Locally there is no sign-in, and whoever opens the page decides. The alternative is to accept today's
access, and then a program with the key could answer as "a person".

### Repeats, failures and resubmits

- The agent API gives each answer a new message id (`AgentImplementation.cs:367`), so the handled-id check
  misses a repeat. The state catches it: `OrderAssessed` outside AwaitingAssessment and `CrmOrderDecided`
  outside AwaitingDecision are logged and change nothing. The first answer handled wins. This is a deliberate
  exception to "an unexpected message fails" (`OrderWorkflow.cs:188`).
- `Outcome` is text, and an unknown value counts as HandToPerson. As an enum it would fail before the handler
  runs (`src/NimBus.SDK/EventHandlers/EventJsonHandler.cs:33`).
- **An edited resubmit** keeps the session but can carry any JSON (`src/NimBus.Manager/ManagerClient.cs:124`),
  and every handler acts on the order id in it. See [Edited messages](#edited-messages-the-order-and-the-amount).
- **An edited decision** must not contradict CRM. The id a message was first published with stays on a resubmit
  as its originating id, which the editor cannot change. order-process compares `Approved` with the
  `approve` or `refuse` in that id, and fails the message when they differ or when no such id came along. The
  way out is **Send again**, below. An edited `OrderAssessed` counts as the operator's word, up to the ceiling.
- **A failed `OrderAssessed`** blocks the order's session on OrderProcessEndpoint. The deadline still moves the
  order to a person, but their `CrmOrderDecided` waits as Deferred until an operator resubmits or skips the
  failed message.
- **A failed `CrmOrderDecided`** blocks the session too. Resubmit it, or skip it. While CRM still shows
  NeedsDecision, the page offers **Send again**, which publishes the stored decision with the same id. That
  helps only when the failed message is resubmitted or skipped: until then the new one waits behind it.
- **A failed `OrderStatusChanged` (NeedsDecision)** leaves CRM without the buttons, and the stock held.
  Resubmit it, do not skip it: NimBus does not resubmit a skipped message
  (`src/NimBus.WebApp/Services/Operations/OperatorCommandCoordinator.cs:53`). If it was skipped, publish
  `OrderStatusChanged` again with the same content, with **Compose** on its event type page in nimbus-ops
  (`src/NimBus.WebApp/Controllers/ApiContract/EventImplementation.OperatorActions.cs:147`). The README says so.
- **Someone settles `AssessOrder` in nimbus-ops.** *Complete* or *Fail* does not move the order; the
  deadline does. After *Fail* the message is Failed, and a resubmit parks it again.
- **The agent receives `AssessOrder` after `AnswerBy`:** it settles with `AgentResult.Done` and a note, with
  no model call and no answer.

### Edited messages: the order and the amount

Both gaps exist in the demo today, without this step. PR 1 closes them, unless a separate fix does so first.

**The order.** The order id in a message must equal its session id. Otherwise the message fails and nothing
changes. One shared check, in:

| Where | Messages |
|---|---|
| `OrderProcessManager`, start and advance | everything order-process receives |
| ERP adapter: the reserve, invoice and release handlers (`Erp.Adapter.Functions/Handlers/IssueOrderInvoiceHandler.cs:24`, `Erp.Adapter.Functions/Handlers/ReleaseOrderStockHandler.cs:23`) | the three commands |
| CRM adapter (`Crm.Adapter/Handlers/OrderStatusChangedHandler.cs:18`) | `OrderStatusChanged` |
| `agent-zone`'s park handler, PR 1, and the agent, PR 3 | `AssessOrder`. The agent settles it as failed, without an answer. |

**The amount.** ERP invoices the quantity it reserved times the price in the message
(`Erp.Api/Endpoints/SalesOrderEndpoints.cs:159`), and the workflow compares neither with the order
(`OrderProcess/Workflow/OrderWorkflow.cs:120`). Three checks make reserved, assessed and invoiced the same:

- **Before the assessment, in the workflow.** `ErpStockReserved` must have the order's SKU and quantity.
  Otherwise the workflow goes to Releasing, with both quantities in the reason. ERP puts back what it holds,
  and the order is cancelled. Nothing is assessed. crm-web shows the reason and no invoice step.
- **When the answer is handled, in the workflow.** An edited `AssessOrder` can lower quantity and amount
  together, or raise the limit. The agent finds nothing wrong, since it gets the edited question
  (`src/NimBus.WebApp/Controllers/ApiContract/AgentImplementation.cs:264`), and approves five desks where ERP
  holds ten. So `OrderAssessed` repeats the figures the agent assessed. The workflow compares all five with
  the order it stored and the limit it sent, which it also stores. If one differs, no outcome counts: a
  person decides, and CRM shows "The agent assessed other figures than the order's" instead of its reason.
- **Before the invoice, in ERP.** The adapter also passes the SKU and quantity of `IssueOrderInvoice`. ERP
  compares them with its reservation, and the price with `ProductCatalog`, where CRM took it from
  (`Crm.Api/Endpoints/OrderEndpoints.cs:78`). A difference is answered with `ErpInvoiceRefused`, and today's
  path releases the stock.

These checks catch a wrong edit. They do not stop an operator who composes a whole new command, such as
`IssueOrderInvoice` for an order that still waits. That needs Contributor on OrderProcessEndpoint, as today.

### The deadline

New scope, about 250 lines with tests. A background service in order-process:

- reads every 15 seconds which orders are in AwaitingAssessment past their due time. The due time is in the
  row, so a restart loses nothing;
- moves each one through `OrderProcessManager`, in the same transaction as any message, with a context built
  for it: message id `{orderId}:assessment-overdue:1`, the order id as session, and the correlation id
  stored on the workflow (`OrderProcess/Workflow/OrderProcessManager.cs:72`). A failure is logged and tried
  at the next scan.

So two minutes is the cutoff for an answer, not the moment the person is asked. That follows with the next scan
that succeeds and the dispatch of the status to CRM.

After the hand-over `AssessOrder` stays Pending and *overdue* until the agent returns and settles it.

**The deadline NimBus shows** has to be wired: `MarkPendingHandoff` takes a duration
(`src/NimBus.SDK/EventHandlers/IEventHandlerContext.cs:68`), counted from the moment of parking
(`src/NimBus.Core/Messages/ResponseService.cs:179`). The park handler passes `AnswerBy` minus
now, also when that is negative. Then a resubmit shows the original deadline, not a new one.

**Why not a scheduled message,** as `docs/orchestration.md:421` recommends: a timeout is a message to
oneself. NimBus addresses a published message by its event type (`src/NimBus.SDK/PublisherClient.cs:463`),
and the topology never forwards an endpoint's own event back to it (`TopologyDescriptor.cs:614`). It would
need a hand-addressed message that nothing else in the demo uses.

### One process: the session, not the correlation id

The agent's answer gets a new correlation id (`AgentImplementation.cs:366`), so an approved order has two. A
person's decision adds one, and resubmits can add more. order-process sends its own messages with the id
stored when the order started, and a response carries the id of the message it answers. What holds the order
together is the **session**, on all four endpoints: the search above.

## The agent

A new worker, `OrderAgent`, resource and agent id `order-agent`, built on `NimBus.Agents`. Like
`EnrichmentAgent/Program.cs:19` it declares what it takes and gives:

- `Subscribe("AssessOrder")`;
- `DefineOutput("OrderAssessed", <JSON schema>)`, with the fields above and the three outcomes. NimBus refuses to
  publish a type without a registered schema (`AgentImplementation.cs:322`), and a compiled event is not
  registered by itself. The SDK registers it on the first message.

A registered schema cannot be changed. A different one is refused with 409
(`src/NimBus.Agents/Internal/RestAgentBusGateway.cs:40`), and the agent would then answer nothing: every
order above the limit goes to a person. So the schema is kept in one constant, with a test against the class.

**The rule:** up to 2 × the limit (30,000) `Approve`, up to 5 × (75,000) `HandToPerson`, above that `Refuse`.

**The model** gets the same policy as text. Its input and output are not trusted:

- **In:** the numbers of `AssessOrder` and the product name, which the agent takes from `ProductCatalog` by
  SKU. An operator can resubmit a message with changed JSON, so the agent first checks the SKU, the ranges
  and the sum; a mismatch is `HandToPerson` without a model call. No company, contact or typed text.
- **Tools and credentials:** none.
- **Out:** structured output with `outcome` and `reason`. The code checks the outcome against the three
  values and cuts the reason to 400 characters. crm-web shows it as text. The code, not the model, sets the
  event type, the order id, the session, the figures assessed and `AssessedBy`.
- **Time:** 20 seconds for the whole call, retries included.
- **An error, a refusal, a cut-off or a timeout** becomes `HandToPerson`, "The model gave no usable answer".
  The agent does not throw: the API hands out the oldest message first, so one that keeps failing would hold
  up the rest. It does not switch to the rule silently either.

`claude-haiku-5-5`, effort low, at most 1,024 tokens. An estimated 700 tokens in and 400 out cost about
$0.00027 per call, from list prices, not measured. A resubmit or a question handed out twice is another call.
The agent logs order id, amount, outcome, assessor, duration and token counts; never a key, the prompt or the
raw answer.

### Who may do what in the Agent Zone

NimBus has no permission per message type here. That is how the product works, for every agent:

| | An agent API key | A signed-in person |
|---|---|---|
| Read a parked message | any, never masked (`AgentImplementation.cs:231`) | with Reader on the zone. Fields marked `[Sensitive]` are masked without PiiReader, which no other role includes, not even Owner. |
| Define and publish types, settle | any defined type, any parked message (`:311`, `:387`, `:551`) | with Contributor on the zone |

`AssessOrder` has no sensitive field, so every reader sees the whole question. A parked contact shows its email
and phone masked to a person without PiiReader, and in full to any agent key.

A published message can leave the zone only as a declared type: `OrderAssessed` or the enriched contact.
**The audit names who settled the question. It does not prove who published the answer.**

`order-agent` gets a key of its own, for the agent API only, without MCP access
(`src/NimBus.WebApp/Services/AgentApiKeys/AgentApiKeyService.cs:89`). Its app gets no Service Bus and no
database access.

**The plan relies on this and adds no check.** The demo has two agents, both from this repository, and the
ceiling limits a false approval to 75,000 of demo money. A real check would be a NimBus feature: the message
types a key may receive and publish.

## Order of work

Four PRs, each started when the one before it is merged. Lines include tests and are rough; #653, which
added the whole order process, was 4,400.

| PR | What | Lines | The step is |
|---|---|---|---|
| 1. Process | Contracts and topology, park handler, workflow, deadline, session, amount and decision checks (also in ERP and both adapters), columns in `orders`, catalog and event docs | 2,000 | off (limit 0) |
| 2. CRM | Adapter, storage and index upgrade, decision route for signed-in people, repeat until sent, order page | 1,500 | off |
| 3. Agent | `OrderAgent` with the rule, AppHost for local and Azure, e2e, README | 1,300 | on locally; in Azure only with the agent's key |
| 4. Model | Claude behind the same interface; the agent's own Anthropic key | 500 | unchanged |

**The last PR that implements this plan removes this file:** PR 4, or PR 3 if decision 1 is "the rule only".

**Azure cannot be on too early.** When publishing, the AppHost adds `order-agent` and sets the limit only if
`Parameters__order_agent_key` is given. Without it the limit is 0 and every order takes today's path.

**What can be cut:** PR 4, but only with "the rule only" in decision 1. The deadline and the person's
decision cannot: without them an order can wait for good.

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
- **README.** The order showcase gets the assessment, and says plainly when the rule answers and when the model.

## Tests the implementation must have

Workflow and deadline, with the injected clock (`OrderProcessManager.cs:104`):

- Exactly at the limit and the ceiling, and just above; limit 0; every message id.
- `Approve` before the due time, then the deadline: AwaitingInvoice, one invoice command, the deadline does nothing.
- The deadline first, then `Approve`: AwaitingDecision with `NoAnswer`, one status report, no invoice.
- `Approve` exactly at the due time, and after it but before the scan: the same as the deadline first.
- Repeated and contradicting answers and decisions: at most one invoice or one release.
- A restart between the due time and the scan; a scan that fails once.

Recovery and edits:

- A failed `OrderAssessed`, then a deferred `CrmOrderDecided`, then resubmit, and the same with skip: one
  invoice or one release.
- A failed `CrmOrderDecided`: resubmitted; skipped, then **Send again**; and **Send again** first, which waits
  until the failed one is skipped.
- A failed `OrderStatusChanged` (NeedsDecision): resubmitted; and skipped, then composed again. CRM offers the
  decision, and the order ends with an invoice or a release.
- `AssessOrder` resubmitted before and after the deadline: the shown deadline stays `AnswerBy`, and there is no
  model call after it.
- Another order's id in each message of the process, in every handler of the table above: neither order changes.
- An edited quantity in `ReserveOrderStock` or `ErpStockReserved`: no assessment, no invoice, stock back.
- An edited quantity, SKU or price in `IssueOrderInvoice`: refused, stock back.
- An edited `AssessOrder`: quantity and amount lowered together (ten desks to five), the SKU and price changed
  to match, and the limit raised. The agent approves each, and each goes to a person, with no invoice before
  they decide. ERP then invoices the ten. An answer with one figure missing goes to a person too.
- An edited `Approved`; an unknown `Outcome`.

CRM, against SQL Server where it matters:

- Two opposite decisions at once: one stored, one 409, audit rows kept.
- Publishing fails several times, then works; crm-api restarts in between.
- No Service Bus: 503, no background check, and an unsent decision is still unsent after a restart. With Service
  Bus back it is sent.
- With sign-in on: the service key is refused on the decision route, and a demo user is not.
- Existing `orders` and `crm` databases get the columns and the index.

Agent and AppHost:

- An empty schema registry, the same schema again, and a different existing one.
- The rule's three branches; the model's error, refusal, cut-off, timeout and unknown outcome, with a fake client.
- With and without the agent key when publishing; no Anthropic key in the E2E profile. The order agent's
  Anthropic key does not reach `enrichment-agent`, and the other way round.

End to end (`e2e/tests/22-order-process.spec.ts`, with the rule):

1. DESK-02 × 5: approved, invoiced. The audit of `AssessOrder` names `order-agent`.
2. DESK-02 × 10: a person approves, invoiced.
3. CHAIR-01 × 60: the agent advises refusing, a person refuses, cancelled, stock back, no invoice step on the page.
4. DESK-02 × 5 with `order-agent` stopped: a person refuses after the deadline. Then the agent starts, settles
   the old question, and the order does not change. It waits up to 180 seconds of its own, since the usual 120
   (`e2e/scripts/run-live.ts:22`) are the deadline alone. `e2e/helpers/aspire-control.ts:23` must allow
   `order-agent`, and a `finally` starts it again.
5. The current scenarios stay as they are. The one that orders one whiteboard more than the stock (41, 26,609)
   is above the limit and must still be rejected without an assessment.

`OrderAssessed` is checked as present, not counted. The nightly run fails on any retried test.

**Three times in a row:** `npm run test:live -- 22-order-process --repeat-each=3 --retries=0`, green before
PR 3 is ready. With clean stock and simulated traffic off, three rounds use 45 of the 60 desks. Then reset, and
rehearse [What a viewer sees](#what-a-viewer-sees) by hand three times, with a reset after each.

## Running it without keys, and in Azure

**Locally** no key is needed: the development sign-in admits `order-agent`, and without
`ORDER_AGENT_ANTHROPIC_API_KEY` the rule answers. With `NIMBUS_IDENTITY` on there is no such sign-in, and the
AppHost passes no agent key, so neither agent works today. The order then goes to a person.

**In a live demonstration** a model call ends after 20 seconds, and an answer counts for two minutes. The order
then goes to a person as soon as order-process, its database and Service Bus work. What can still wait is what
waits today, a failed message until an operator acts, and an order until a person decides.

**First time in Azure:**

1. Deploy. The step is off.
2. Start the `provisioner` job: the topology changed, and Azure does not do this by itself (README.md:491).
3. Issue a key for `order-agent` under **Settings → Agent keys**.
4. Deploy again with `Parameters__order_agent_key`. The step is on.

**Every later deploy carries** `Parameters__order_agent_key`, `Parameters__enrichment_agent_key`,
`Parameters__order_agent_anthropic_api_key` and `Parameters__anthropic_api_key` when used, and
`ORDER_ASSESSMENT_LIMIT` when it is not 15,000. Without the order agent's Anthropic key the rule answers.
Without the agent's key the step is off for new orders.

- `WithOptionalSecret` declares a parameter on each call (`CrmErpDemo.AppHost/Program.cs:805`), so the two
  Anthropic keys are two parameters. If decision 1b is "accept", one must be declared once and shared.
- An expired or revoked key needs a new one and another deploy. A restart alone does not help.
- `scripts/demo-power.ps1 on` starts every app except `enrichment-agent`, so `order-agent` too. Check that it
  runs before a demonstration.
- One more app with one replica that is always on.

## Before building

- v6.0.0 is released, and there is an issue for this work (`CONTRIBUTING.md:9`).
- If decision 1 is the model: `claude-haiku-5-5` with structured output and effort works in the `Anthropic`
  package version the demo uses.

## Not included

- A free-text note on the order for the model to read. It would show more of what a model can do, but opens
  the prompt to whatever a user types.
- A deadline for the person's decision or for ERP's answers.
- Correcting three lines that say the outbox cannot schedule a message, which it can
  (`src/NimBus.Core/Outbox/OutboxSender.cs:50`): README.md:323, README.md:1203 and `docs/orchestration.md:651`.
  That is a separate docs fix.
