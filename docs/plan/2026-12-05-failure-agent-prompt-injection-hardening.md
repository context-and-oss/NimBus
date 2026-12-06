# FailureAgent sample: confine an agent that reads attacker-influenced evidence

Date: 2026-12-05. Branch: `fix/failure-agent-prompt-injection`. Source: finding M4 of the
2026-11-30 security review (AgentFactory task AF-246) and finding 2 of the 2026-12-05 review.

## Problem

`samples/FailureAgent` runs Claude Code unattended on failure evidence: error text, dead-letter
reasons, stack traces and, when enabled, redacted payloads. Upstream systems and their users
influence that text. The runner started the agent with:

- `Bash(dotnet *)`, `Bash(git *)`, `Bash(gh *)` and bare `Read`, `Edit`, `Write`, `Glob`, `Grep`
  pre-approved under `--permission-mode dontAsk`;
- the runner's whole environment: `GH_TOKEN`, `ANTHROPIC_API_KEY`, the GitHub OIDC request
  variables and the `azure/login` session;
- the NimBus MCP bearer token in a file directly in the temp directory, readable by the bare `Read`;
- no limit on network egress in the workflow template.

Text planted in a failing message could have the agent write a project and `dotnet run` it, run
`git -c alias.x='!sh …'`, or push the secrets to another host. The only defence was a sentence in
the prompt.

## Change

All in `samples/FailureAgent`, its tests, its templates and `docs/failure-agent.md`. The sample
keeps its four outcomes (retry, report data quality, register a bug with a draft fix, hand over).

1. **Tool allowlist.** `mcp__nimbus`, `Edit(./**)` and eight Bash prefixes: `git clone`,
   `git checkout`, `git add`, `git status`, `git commit`, `git push origin`, `gh issue create`,
   `gh pr create --draft`. No `dotnet`: the adapter repository's CI builds the draft. Denied in
   addition: `Edit(**/.git/**)` and a `Read` rule for the MCP configuration file.
2. **Inherited settings.** `--setting-sources=` keeps user, project and local Claude Code settings
   from adding permission rules or hooks.
3. **Command gate.** Claude Code matches a Bash rule as a text prefix, so `Bash(git clone *)` also
   admits `git clone -c core.sshCommand=…`. The runner registers itself as a fail-closed
   `PreToolUse` hook (`onFailure: block`) and checks every Bash command: one plain command, `cd`,
   `git` or `gh` only, the listed subcommands with their listed options, paths inside the working
   directory, no `.git` segment, an explicit clone destination, an https clone URL, a real
   repository directory.
4. **Token file.** The MCP configuration, holding the bearer token, goes in an owner-only directory
   outside the working directory and is deleted with it.
5. **Environment.** The agent gets an allowlisted environment (`PATH`, `HOME`,
   `ANTHROPIC_API_KEY`, `GH_TOKEN`, `DOTNET_ROOT`, temp and locale variables);
   `FailureAgent:PassThroughEnvironment` adds names. Fixed git settings through `GIT_CONFIG_*`:
   no hooks, `safe.bareRepository=explicit`, https only.
6. **Versions.** The runner refuses Claude Code older than 2.1.295 (`onFailure`) and git older than
   2.38.0 (`safe.bareRepository`).
7. **Workflow template.** An enforced egress allowlist (`step-security/harden-runner`, pinned to a
   commit), and a step that sets the git identity and credential helper the agent may no longer set.
8. **Docs.** A prompt-injection section in `docs/failure-agent.md` with the mitigations and the
   residual risk.

## Path resolution (last review finding)

The gate checked a path argument after `Path.GetFullPath`, which removes `link/..` as text. The
file system follows the link first. With a link `out` to a directory outside the working
directory, `--body-file out/../outside/secret.txt` therefore passed as `<work>/outside/secret.txt`
while `gh` read the file outside. A link whose own target contains `link/..` had the same flaw.

`PathRules.Resolve` now takes components in order and follows an existing link before the
components after it apply, in link targets too. `CheckPath` requires two readings to stay inside
the working directory and out of `.git`:

- the path as the file system reaches it, for programs that open it as written;
- the path with `..` removed as text and its links then followed, for a shell's `cd` and any
  program that tidies a path before opening it. Without this reading `cd deep/../../outside`, with
  `deep` a link two levels down, is inside on disk and outside for the shell.

## Not in this change

- No repository allowlist for `git clone` or `gh --repo`. The adapter token's installation and the
  egress allowlist bound where the agent can read and write; the docs name this as residual risk.
- The Azure DevOps template gets no egress restriction; the docs say it needs its own.
- The live agent check (`NIMBUS_FAILUREAGENT_LIVE_TEST=1`) needs a signed-in agent CLI and makes
  model calls, so it runs on request only.

## Verification

`dotnet build src/NimBus.slnx -c Release`, `dotnet test src/NimBus.slnx -c Release --no-build`
(`FailureAgent.Runner.Tests` covers the tool lists, the arguments, the gate, the settings file,
the version check and the child environment), and the docs portal build.
