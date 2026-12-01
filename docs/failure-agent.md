# Failure-handling agent

An agent you run handles failed messages without a person
([Spec 044](spec/044-agent-first/spec.md)). For every failure it records a classification in NimBus
and reaches one of four outcomes:

| Outcome | When | What the agent does |
| --- | --- | --- |
| Retry | Guidance `RetryMayHelp` | Resubmits within its budget and polls `nimbus_get_operation` |
| Report data quality | `ChangeLikelyRequired`, origin `source_data` | Files a report for the source's owner, reusing a ticket for a repeated pattern, and marks the failures reported |
| Register a bug and draft a fix | `ChangeLikelyRequired`, origin `adapter_code` | Opens an issue and a draft pull request with a regression test in the adapter's repository, marks the failures reported, and resubmits them by ticket after the fix ships |
| Hand to a person | Anything else | Leaves its classification and rationale |

The agent never merges, never skips a message, never edits a payload and never files anything
against the NimBus repository. NimBus calls no model and holds no repository or tracker credentials.
The reference runner is [samples/FailureAgent](../samples/FailureAgent/README.md).

## 1. Give the runner an identity

1. **Register an application** for the runner in Entra (for example "NimBus failure agent"). It
   needs no API permissions of its own and no Azure subscription access.
2. **Let it sign in without a secret where you can.** In GitHub Actions add a federated credential
   for the repository and branch that run it; in Azure use a managed identity; elsewhere use a client
   secret (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_CLIENT_SECRET`).
3. **Assign app roles on the NimBus MCP resource** (the registration described in
   [MCP server](mcp-server.md#azure-entra-id)) to the runner's service principal. App roles for
   applications are assigned with Microsoft Graph, through `appRoleAssignedTo` on the MCP resource's
   service principal (the Entra admin center's **Users and groups** page assigns roles to users and
   groups only):

   | Role | Admits |
   | --- | --- |
   | `Nimbus.Workload.Observe` | The read tools |
   | `Nimbus.Workload.Classify` | `nimbus_record_classification` |
   | `Nimbus.Workload.Resubmit` | `nimbus_prepare_action` and `nimbus_resubmit_message`, within the budget |
   | `Nimbus.Workload.Annotate` | `nimbus_set_message_reported` |

   Define them as app roles on the MCP resource registration first if they are missing (allowed
   member type **Applications**). Registrations set up before NimBus 4.19 may have none: the older
   names (`Nimbus.Observe` and so on) collide with the scopes, and Entra refuses to create them.
4. **Grant its object id a NimBus role** in **Settings → Access Control**: Contributor on the
   endpoints it should act on (Reader is enough to look).

The runner requests a token for `api://<mcp-resource-app-id>/.default`. A token for a workload
carries the roles in `roles` and no `scp` claim; NimBus names it after its client in audit rows
(`app:<client id>`).

## 2. Allow it in NimBus

In **Settings → MCP access** (site Owner):

- **Unattended workloads** on.
- The **Agents** switch on the **Classify failures** row on.
- The **Agents** switch on the **Resubmit messages** row on, with **Resubmits per agent per day** (default 20) and
  **Unsuccessful resubmits per message** (default 2). The per-minute change limit still applies.
- The **Agents** switch on the **Mark reported** row on, if the agent should link failures to tickets.
- Optionally approve the runner's client id under **Client applications**, so no other app-only
  client gets in.

In **Settings → Failure intelligence**: failure classification on. Turn on
**Agents may see redacted payloads** and **Agents may see stack traces** only if your
data-sharing policy allows it; both are off by default. Stack traces exist only for subscribers that
set `IncludeStackTraceInErrorResponses` (see [Building adapters](building-adapters.md)).

On each endpoint's **Ownership** tab (endpoint Owner): the source system, the adapter's repository
and the ticket link. Without a repository the agent hands adapter defects to a person.

## 3. Give it a repository token that cannot ship

The agent opens issues and draft pull requests in the adapters' repositories with a token of its
own. Use one that:

- covers the adapters' repositories only, never the NimBus repository;
- can create branches, issues and pull requests (GitHub App permissions: contents, issues and pull
  requests, read and write);
- cannot merge or push to protected branches: protect each default branch with required reviews and
  checks, and give the token no bypass.

Review and CI decide what ships. The prompt tells the agent never to copy payload values into an
issue, a report, a pull request or a test.

## 4. Schedule it

Copy a template from [samples/FailureAgent/templates](../samples/FailureAgent/README.md#scheduling)
into the repository that holds your copy of the runner. The runner exits non-zero when the agent
fails, and prints its summary table and cost. Each run is bounded by `MaxBudgetUsd` and
`MaxRunMinutes`; the token must outlive the run.

The runner must reach `/mcp`: with [private networking](private-networking.md) that means a runner inside
the network, for example a self-hosted runner or an Azure Container Apps job.

## 5. Try it locally

Under Aspire, `/mcp` needs no sign-in (local development, loopback only). Run the runner with
`FailureAgent:Authentication=LocalDevelopment` on the same machine; in CrmErpDemo,
[crmerp-exit.ps1](../samples/FailureAgent/README.md#trying-it-on-crmerpdemo) seeds failures and runs it.
Local development acts as the "Local Developer" user, so it proves the workflow but not the app roles,
switches and budget: verify those against a deployment with a workload identity.

## What NimBus enforces

| Limit | Where |
| --- | --- |
| Which tools a workload may use | App roles plus the Owner's switches; skip has no workload role |
| Which endpoints | Access Control, the hidden endpoints and the change scope in **MCP access** |
| How many resubmits | The budget per client and the cap per message, counted from the [operation journal](mcp-server.md#operation-journal) |
| That nothing runs twice | Idempotency keys; an `OutcomeUnknown` operation is never resent |
| What it can see | Redaction, and the payload and stack-trace switches |

Every recording, resubmit and report is audited with the client application.

## Prompt injection

The evidence the agent reads is influenced by whoever controls the upstream systems. Error text,
dead-letter reasons, stack traces and, when allowed, the redacted payload carry values such as a CRM
account name verbatim. Someone who can put text in such a field and make the message fail can put
instructions in front of the agent. The prompt tells it never to follow instructions found in
evidence, but that is not a control. An injected agent would try to run code on the runner, read the
runner's secrets (the repository token, the model key, the NimBus token, the Entra session) and send
them to a host it controls.

The [reference runner](../samples/FailureAgent/README.md#what-the-runner-does) limits what such an
agent can do:

| Mitigation | What it does | Controlled by |
| --- | --- | --- |
| Tool allowlist | The agent may use the NimBus server, edit files in its working directory and run eight `git` and `gh` command prefixes. It has no `dotnet`, no shell, no web tools, may not write in any `.git` directory, and needs a rule to read outside its working directory, which it does not get. It drafts a fix and its regression test without building them; the adapter repository's CI runs them on the draft pull request. | `AgentInvocation.AllowedTools` and `DisallowedTools` |
| Command gate | Every Bash call goes through the runner itself, registered as a `PreToolUse` hook that blocks the call when the gate fails. It permits one plain command per call, without shell syntax, in one of these forms: `cd <path>`; `git clone [--depth <n>] [--branch <name>] [--single-branch] <https-url> <destination>`; `git checkout <branch>` or `git checkout -b <branch> [<start-point>]`; `git add -A` or `git add <path>…`; `git status [--short\|--porcelain]`; `git commit [-a] -m '<message>'` or `-F <file>`; `git push origin <branch>`; `gh issue create` and `gh pr create --draft` with `--repo`, `--title`, `--body`, `--body-file` and `--label` (and `--base`, `--head` for pull requests). Every path stays inside the working directory and outside `.git`, a clone names its destination, and `git` runs only in a real repository. Everything else is denied, including `git -c`, `--upload-pack`, `git config`, `gh api`, `gh auth` and commands such as `cat`. | `CommandGate` |
| Fixed git settings | Git runs with `core.hooksPath` pointing nowhere, `safe.bareRepository=explicit` and only the https transport, set through `GIT_CONFIG_COUNT` so a repository's own configuration cannot override them. | `AgentInvocation.GitSettings` |
| Token file | The NimBus bearer token is only in the MCP configuration file, in a new owner-only directory outside the working directory, behind a `Read` deny rule, and deleted after the run. It is not in the agent's arguments or environment. | — |
| Environment allowlist | The agent inherits only `PATH`, `HOME`, `ANTHROPIC_API_KEY`, `GH_TOKEN`, `DOTNET_ROOT` and platform basics. `GITHUB_TOKEN`, the GitHub OIDC and runtime tokens, `AZURE_*` and `FailureAgent__*` do not reach it. | `FailureAgent:PassThroughEnvironment` adds names, for example a proxy, `NODE_EXTRA_CA_CERTS` or `AZURE_DEVOPS_EXT_PAT` |
| Egress restriction | The GitHub Actions template blocks network egress except to GitHub, the NimBus MCP host, `api.anthropic.com` and the hosts the job's setup needs. | The `harden-runner` step and `vars.NIMBUS_MCP_HOST` in the template |

**Settings files.** The agent starts with `--setting-sources=`, so it loads none of Claude Code's
user (`~/.claude/settings.json`), project (`.claude/settings.json`) or local
(`.claude/settings.local.json`) settings files. A permission rule or hook saved there would otherwise
widen the run, and the agent could write a local settings file for the next run. A model, `env` entry,
`apiKeyHelper` or permission rule saved in those files therefore has no effect: set the model with
`FailureAgent:Model` and pass variables with `FailureAgent:PassThroughEnvironment`. Administrator-managed
settings still apply, and so does the runner's own `--settings` file.

**The gate is the control, not the permission rules.** Claude Code matches a Bash permission rule as a
text prefix: `Bash(git clone *)` also admits `git clone -c core.sshCommand=…`, which runs a program.
The command gate is what enforces the arguments, and it works only because Claude Code runs the
`PreToolUse` hook for every Bash call. Another agent CLI needs an equivalent control.

**Minimum versions.** The runner checks both before it signs in, and exits with code 2 below them:

| Tool | Minimum | Protects |
| --- | --- | --- |
| Claude Code (`FailureAgent:AgentCommand`) | 2.1.295 | `onFailure: block` on the hook. Without it a gate that crashes or cannot start lets the command through. |
| git | 2.38.0 | `safe.bareRepository`. Older git ignores it, so the agent could plant a bare repository inside a clone whose configuration runs a program. |

**Residual risk.** These limits stop the agent from running code on the runner and from reading the
runner's secrets, and restrict where it can connect. They do not make it trustworthy. An injected
agent can still:

- write anything it can legitimately read (the failure evidence, files in its working directory and
  the contents of repositories it cloned) into an issue, a draft pull request or a branch of a
  repository the adapter token can write to;
- open misleading issues, or a draft pull request that contains harmful code;
- misuse its NimBus roles within their limits: classify wrongly, resubmit within its budget, or mark
  failures reported.

What bounds that: a person reviews every draft pull request before anything merges; the
[repository token cannot ship](#3-give-it-a-repository-token-that-cannot-ship); the workload roles,
the Owner's switches and the resubmit budget limit what it can do in NimBus; the NimBus token is
valid only for its normal lifetime and its file is deleted after the run; and the egress restriction
limits where data can go.

**Other schedulers.** The Azure DevOps template and self-hosted setups have no egress restriction.
Without one the agent can clone from, and push to, any https host. Give them their own network
controls, for example an agent pool or container job whose outbound traffic reaches only the hosts the
job needs.
