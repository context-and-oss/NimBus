# GitHub repository metadata audit

Housekeeping task 9 of 9 (AF-296). A read-only audit of the branches, pull requests, issues, labels and milestones of the NimBus GitHub repository, with cleanup recommendations for a maintainer to review and run. Nothing in this report has been executed: every command below is a recommendation.

## 1. Executive summary

| Item | Value |
|---|---|
| Repository | `context-and-oss/NimBus` (the old name `akakaule/NimBus` redirects to it; the repository was transferred) |
| Snapshot | 2026-12-15T22:01:50Z (UTC) |
| `master` commit audited | `5c682490daf2fd5d2bc6577dc33108a2af887a2f` (committed 2026-12-15T21:58:31Z) |
| Remote branches | 36: `master`, 18 under `pr-assets/`, 17 others |
| Open pull requests | 2 (#629, #630); 520 merged, 14 closed unmerged, 536 total |
| Open issues | 2 (#9, #149); 91 closed, 93 total |
| Labels | 12 (9 GitHub defaults, 3 created by Dependabot) |
| Milestones | 0 (open and closed) |

Overall hygiene is good. There are no stale or abandoned branches, no draft or idle pull requests, no duplicate or stale issues and no milestones to tidy. Every non-asset branch had a commit within the last 5 days, so under this audit's rules all of them are **active** and kept; 13 of them are the heads of already merged pull requests and become deletion candidates once they age past 14 days (from 2026-12-29). The findings that need action are small:

- **Labels:** the `backlog` label that `.github/ISSUE_TEMPLATE/backlog-item.yml` applies does not exist, so the 11 issues filed from that template carry no `backlog` label (recommendation L1).
- **Asset branches:** 14 `pr-assets/*` branches are not yet consolidated into `pr-assets/archive` (recommendation B3).
- **Follow-up for a separate task:** `deps/security-audit` holds an unmerged security-fix commit from 2026-12-10 with no open pull request (recommendation B2).

## 2. Findings and recommendations

Priority is High / Medium / Low; effort is a maintainer's time to review and run the commands.

### 2.1 Branches

The inventory comes from `git ls-remote --heads origin` and the branches API (36 heads, both sources agree), not from the local clone's tracking refs. Classes follow the spec's ordered rules: asset branch, then active, then merged, then abandoned, then stale, with any remaining branch active. Ages are whole days between the tip's committer date and the snapshot date (2026-12-15), in UTC. "Ahead/behind" is from `GET repos/context-and-oss/NimBus/compare/master...<branch>`.

#### Inventory: non-asset branches (17)

| Branch | Tip | Last commit (UTC) | Age (days) | Associated PR (state) | Tip = PR head? | Ahead/behind `master` | Class |
|---|---|---|---|---|---|---|---|
| `deps/security-audit` | `2dde42c9` | 2026-12-10 | 5 | #184 (merged 2026-09-30); also #179, #123, #117, #115, #111 | No (PR head `ce1925f5`) | 1 / 34 | Active |
| `feat/aspire-deploy` | `5543e458` | 2026-12-15 | 0 | #616 (merged) | Yes | 4 / 11 | Active |
| `feat/frictionless-onboarding` | `47f332ed` | 2026-12-15 | 0 | #614 (merged) | No (PR head `f7bbef49`) | 5 / 14 | Active |
| `feat/homepage-recovery` | `28c62bdb` | 2026-12-15 | 0 | #619 (merged) | Yes | 1 / 9 | Active |
| `feat/mcp-message-volume` | `cfb2163b` | 2026-12-15 | 0 | #617 (merged) | Yes | 2 / 13 | Active |
| `feat/site-consistent-pages` | `18a2a66d` | 2026-12-15 | 0 | #624 (merged) | Yes | 6 / 5 | Active |
| `feat/site-mcp-agents` | `ef7a4ff2` | 2026-12-15 | 0 | #623 (merged) | Yes | 3 / 7 | Active |
| `feature/AF-298-housekeeping-4-clean-gitignore-leftovers` | `10630762` | 2026-12-15 | 0 | #629 (open) | Yes | 1 / 4 | Active |
| `feature/AF-300-housekeeping-7-pin-global-json-sdk-acros` | `c8be0438` | 2026-12-15 | 0 | #625 (merged) | Yes | 1 / 4 | Active |
| `feature/AF-301-housekeeping-8-consolidate-48-kb-memory` | `9f8af883` | 2026-12-15 | 0 | #626 (merged) | Yes | 1 / 4 | Active |
| `feature/AF-302-housekeeping-2a-remove-unreachable-legac` | `b63dacd8` | 2026-12-15 | 0 | #627 (merged) | Yes | 1 / 4 | Active |
| `feature/AF-303-housekeeping-2b-remove-unused-react-type` | `8f64403e` | 2026-12-15 | 0 | #628 (merged) | Yes | 1 / 4 | Active |
| `feature/AF-304-housekeeping-1-remove-dead-core-files-de` | `b297b203` | 2026-12-15 | 0 | #630 (open) | Yes | 1 / 4 | Active |
| `fix/allow-events-without-session-key` | `1cc880fd` | 2026-12-15 | 0 | #622 (merged) | Yes | 1 / 7 | Active |
| `fix/init-aspire-config` | `86eb7bbc` | 2026-12-15 | 0 | #615 (merged) | Yes | 1 / 12 | Active |
| `fix/pages-playwright-runner` | `ad8a06a8` | 2026-12-15 | 0 | #620 (merged) | Yes | 1 / 8 | Active |
| `fix/webapp-flow-report-audit-label` | `d866166e` | 2026-12-14 | 1 | #613 (merged) | Yes | 2 / 14 | Active |

No branch is a GitHub merge-queue branch (`gh-readonly-queue/*`). No branch tip is an ancestor of `master` (every branch reports `diverged`), which is expected because the repository squash-merges. This task's own branch, `feature/AF-296-housekeeping-9-audit-github-repository-m`, did not exist on GitHub at the snapshot; it is pushed only when this report is delivered.

Counts by class: 17 active, 0 merged, 0 abandoned, 0 stale (plus 18 asset branches below). None of the 14 closed-unmerged pull requests still has its head branch on GitHub.

#### Inventory: asset branches (18)

Each `pr-assets/*` branch holds screenshots that a pull request description links to. "Referenced by" was found by searching every pull request body, issue body, issue comment and review comment for the branch name, the branch tip SHA and each file name in the branch tree. "Link form" says whether the description links the image by branch name (`.../pr-assets/<name>/<file>`, which breaks if the branch is deleted) or by commit SHA (which keeps working as long as the commit stays reachable from some branch). "In archive" says whether the tip is already a parent of the `pr-assets/archive` commit.

| Branch | Tip | Last commit (UTC) | Age (days) | Associated PR | Referenced by | Link form | In archive | Class |
|---|---|---|---|---|---|---|---|---|
| `pr-assets/archive` | `95789a52` | 2026-12-05 | 10 | none | n/a (holds 75 parent commits) | n/a | n/a | Asset branch |
| `pr-assets/agent-id-trailing-newline` | `79092888` | 2026-12-10 | 5 | none | PR #591 | Commit SHA | No | Asset branch |
| `pr-assets/assessment-confidence-bars` | `14912bb2` | 2026-12-09 | 6 | none | PR #588 | Commit SHA | No | Asset branch |
| `pr-assets/assessment-reasoning-bullets` | `0f427214` | 2026-12-09 | 6 | none | PR #590 | Commit SHA | No | Asset branch |
| `pr-assets/azure-cost-throttling` | `ec4994d3` | 2026-12-11 | 4 | none | PR #601 | Commit SHA | No | Asset branch |
| `pr-assets/azure-cost-visibility` | `46b3f889` | 2026-12-11 | 4 | none | PR #600 | Branch name | No | Asset branch |
| `pr-assets/correction-settings` | `0f8d048c` | 2026-12-01 | 14 | none | PR #506 | Branch name | Yes | Asset branch |
| `pr-assets/crmerp-traffic` | `7f498be8` | 2026-12-02 | 13 | none | PR #521 | Branch name | Yes | Asset branch |
| `pr-assets/flow-report-ticket` | `5c22011e` | 2026-12-14 | 1 | none | PR #613 | Commit SHA | No | Asset branch |
| `pr-assets/heartbeat-30d` | `9c51e05a` | 2026-12-09 | 6 | none | PR #586 | Commit SHA | No | Asset branch |
| `pr-assets/homepage-recovery` | `e114a543` | 2026-12-15 | 0 | none | PR #619 | Commit SHA | No | Asset branch |
| `pr-assets/insights-into-failed` | `745787b2` | 2026-11-24 | 21 | none | PR #449 | Branch name | Yes | Asset branch |
| `pr-assets/site-consistent-pages` | `6164a440` | 2026-12-15 | 0 | none | PR #624 | Commit SHA | No | Asset branch |
| `pr-assets/site-mcp-agents` | `45991f0a` | 2026-12-15 | 0 | none | PR #623 | Commit SHA | No | Asset branch |
| `pr-assets/webapp-agent-api-anomaly-warnings` | `23bb491c` | 2026-12-09 | 6 | none | PR #585 | Commit SHA | No | Asset branch |
| `pr-assets/webapp-assessment-details-layout` | `15cebc5d` | 2026-12-10 | 5 | none | PR #592 | Commit SHA | No | Asset branch |
| `pr-assets/webapp-failure-cards` | `39822248` | 2026-12-08 | 7 | none | PR #579 | Commit SHA | No | Asset branch |
| `pr-assets/webapp-metrics-time-range-pill` | `82f04ab4` | 2026-12-08 | 7 | none | PR #578 | Commit SHA | No | Asset branch |

`pr-assets/archive` is an empty-tree commit with 75 parents. Its commit message documents the convention: it keeps the screenshot commits of deleted per-PR asset branches reachable, so that descriptions linking an image by commit SHA keep working; a later asset branch is added by creating a new commit whose parents are the archive tip and the branch tip, and moving the archive branch to it. Every one of the 17 per-PR asset branches is referenced by a pull request body, so **no asset branch is recommended for deletion**.

#### B1. Keep all 17 non-asset branches

- **Description:** Every non-asset branch is classed active: two carry open pull requests (#629, #630) and all 17 had a commit 0–5 days before the snapshot. The 13 whose tip equals the head of a merged pull request (#613, #615, #616, #617, #619, #620, #622, #623, #624, #625, #626, #627, #628) will be classed merged by these rules once their last commit is more than 14 days old, that is from 2026-12-29 at the earliest; re-run this audit then before deleting any of them.
- **Affected resource:** the 17 branches in the first table; evidence is the last-commit date and PR state per row.
- **Expected benefit:** in-flight and just-merged work is not disrupted.
- **Priority:** Low. **Risk:** None. **Estimated effort:** None.
- No command needed.

#### B2. Keep `deps/security-audit`; investigate its unmerged commit in a separate task

- **Description:** `deps/security-audit` is owned by `.github/workflows/dependency-security.yml`, which rebuilds it from `master` and force-pushes it on every run, then opens or refreshes a pull request. Its tip `2dde42c9` ("chore(deps): fix 1 security advisory in third-party packages", 2026-12-10) is 1 commit ahead of `master`, but no pull request is open for it (the last pull request from this branch, #184, merged on 2026-09-30 at head `ce1925f5`). A security fix appears to be sitting unreviewed. Deleting the branch would gain nothing, since the workflow recreates it. Whether the fix should be merged, and why no pull request was opened (for example a manual run without `create-pull-request`), is outside metadata cleanup and should be a separate task.
- **Affected resource:** branch `deps/security-audit`, tip `2dde42c9`, compare `master...deps/security-audit` ahead 1 / behind 34.
- **Expected benefit:** a pending dependency security fix gets reviewed.
- **Priority:** Medium. **Risk:** None for keeping. **Estimated effort:** about 30 minutes for the follow-up investigation.
- No command needed.

`feat/frictionless-onboarding` is similar but harmless: its tip `47f332ed` (2026-12-15) is one commit beyond its merged PR #614 and carries the same subject as the separately merged PR #615 ("fix(cli): generate aspire.config.json in nb init and use plain aspire run"). It is active and kept under B1; at the next audit it will fall to the stale rule only after 60 days, so a maintainer may prefer to confirm the commit is already on `master` via #615 and delete the branch manually then.

#### B3. Consolidate 14 asset branches into `pr-assets/archive`

- **Description:** 14 asset branches are not yet parents of `pr-assets/archive`: `agent-id-trailing-newline`, `assessment-confidence-bars`, `assessment-reasoning-bullets`, `azure-cost-throttling`, `azure-cost-visibility`, `flow-report-ticket`, `heartbeat-30d`, `homepage-recovery`, `site-consistent-pages`, `site-mcp-agents`, `webapp-agent-api-anomaly-warnings`, `webapp-assessment-details-layout`, `webapp-failure-cards` and `webapp-metrics-time-range-pill` (all under `pr-assets/`). Following the archive's documented procedure, add their tips as parents of a new archive commit. The per-PR branches are **kept**: each is referenced by a pull request body (table above), so this audit does not recommend deleting them. Once consolidated, a maintainer may separately decide to delete the 10 whose descriptions link by commit SHA, but never the ones linked by branch name (`azure-cost-visibility`, plus the already archived `correction-settings`, `crmerp-traffic` and `insights-into-failed`), whose images would break.
- **Affected resource:** `pr-assets/archive` (moves from `95789a52` to a new commit) and the 14 branch tips listed in the asset table.
- **Expected benefit:** screenshot commits stay reachable from one branch, so a later branch cleanup cannot silently break SHA-linked images in historical pull request descriptions.
- **Priority:** Low. **Risk:** Low: the push is a fast-forward of `pr-assets/archive` (the old tip stays a parent) and touches no other ref; a mistyped SHA makes `git commit-tree` fail before anything is pushed. **Estimated effort:** about 10 minutes.
- Commands (run from any clone; they write only `refs/heads/pr-assets/archive`):

```bash
REPO=https://github.com/context-and-oss/NimBus.git
git fetch "$REPO" \
  refs/heads/pr-assets/archive \
  refs/heads/pr-assets/agent-id-trailing-newline \
  refs/heads/pr-assets/assessment-confidence-bars \
  refs/heads/pr-assets/assessment-reasoning-bullets \
  refs/heads/pr-assets/azure-cost-throttling \
  refs/heads/pr-assets/azure-cost-visibility \
  refs/heads/pr-assets/flow-report-ticket \
  refs/heads/pr-assets/heartbeat-30d \
  refs/heads/pr-assets/homepage-recovery \
  refs/heads/pr-assets/site-consistent-pages \
  refs/heads/pr-assets/site-mcp-agents \
  refs/heads/pr-assets/webapp-agent-api-anomaly-warnings \
  refs/heads/pr-assets/webapp-assessment-details-layout \
  refs/heads/pr-assets/webapp-failure-cards \
  refs/heads/pr-assets/webapp-metrics-time-range-pill
NEW=$(git commit-tree 4b825dc642cb6eb9a060e54bf8d69288fbee4904 \
  -p 95789a520f39d30a006d864af19ee4381c666fc1 \
  -p 7909288870686ccef1203f0dec739c779d0e5602 \
  -p 14912bb20fbd98158ec744b386be61e7a1ecd8a5 \
  -p 0f42721405b71bedd1f014494bc5971af6301462 \
  -p ec4994d38aefd063aa4e494e2ef88d73869521ae \
  -p 46b3f889a622d8b32d6d3788f8adbb7be57c8426 \
  -p 5c22011ed1ae7597186edddf28876cda74a9a319 \
  -p 9c51e05a04b05776483bdd34dd0b2f862daee618 \
  -p e114a543a7cfa56622157a379a888045e7427986 \
  -p 6164a440b7dafa29fc7939dd3f0ea47e8b3c1468 \
  -p 45991f0ad6be29b86ab4597ebdeb2ec9460bdd26 \
  -p 23bb491c74aa004c059c35cd1bc548100509aa48 \
  -p 15cebc5dd5a798b4176b0411091e2a49a6851dcd \
  -p 3982224856388782a4afc3173682fb8f872ae757 \
  -p 82f04ab4bf20664f320dabbfdd5a90c047a4ba52 \
  -m "chore: archive 14 more PR screenshot branches")
git push "$REPO" "$NEW:refs/heads/pr-assets/archive"
```

If `pr-assets/archive` has moved since the snapshot, replace `95789a52…` with its current tip (`git ls-remote "$REPO" refs/heads/pr-assets/archive`); the push is then still a fast-forward.

### 2.2 Pull requests

Found: 2 open pull requests, 0 drafts, 0 with no update for 30 or more days, 0 superseded, 0 with merge conflicts.

| PR | Head branch | Draft | Last updated (UTC) | Mergeable | Review decision |
|---|---|---|---|---|---|
| #629 AF-298: Housekeeping 4: Clean .gitignore leftovers, … | `feature/AF-298-housekeeping-4-clean-gitignore-leftovers` | No | 2026-12-15T21:58:16Z | MERGEABLE | none yet |
| #630 AF-304: Housekeeping 1: Remove dead core files, … | `feature/AF-304-housekeeping-1-remove-dead-core-files-de` | No | 2026-12-15T21:58:27Z | MERGEABLE | none yet |

#### P1. Keep both open pull requests

- **Description:** Both are sibling housekeeping tasks opened minutes before the snapshot, mergeable, and awaiting review. Neither is superseded by another pull request.
- **Affected resource:** #629, #630 (evidence: updated 2026-12-15, `mergeable: MERGEABLE`).
- **Expected benefit:** none to gain from closing; they are in-flight work.
- **Priority:** Low. **Risk:** None. **Estimated effort:** None.
- No command needed.

### 2.3 Issues

Found: 2 open issues, 0 duplicates, 0 demonstrably resolved by merged work, 0 stale (no update for 90 or more days without a clear next action).

| Issue | Title | Created | Last updated | Days since update | Recommendation |
|---|---|---|---|---|---|
| #9 | [Backlog] Claim-Check Pattern — Large Payload Offload to Blob Storage | 2026-05-01 | 2026-10-24 | 52 | Keep |
| #149 | feat(sdk): TypeScript and Python client SDKs wire-compatible with the .NET Resolver | 2026-09-25 | 2026-10-09 | 67 | Keep |

#### I1. Keep #9 and #149 open

- **Description:** Both are current roadmap proposals with explicit acceptance criteria and a stated next step (#9: a design review and ADR once a concrete workload exists; #149: a Phase 0 wire-protocol spec and golden fixtures). Neither is resolved: `master` has no `sdk/` directory, no client wire-protocol spec under `docs/spec/`, and no claim-check code under `src/`; no merged pull request title matches either. Their timelines reference only commits `af31adc3` and `48c10731` and closed items #32 and #597, none of which implements them. They are not duplicates of each other or of any closed issue. Both were updated within 90 days.
- **Affected resource:** #9 (updated 2026-10-24), #149 (updated 2026-10-09).
- **Expected benefit:** the backlog keeps its two live proposals.
- **Priority:** Low. **Risk:** None. **Estimated effort:** None.
- No command needed.

### 2.4 Labels

Usage counts come from `gh issue list` / `gh pr list` (all states) and are confirmed by `GET search/issues?q=repo:context-and-oss/NimBus label:"<name>"`.

| Label | Colour | Origin | Issues | PRs | Assessment |
|---|---|---|---|---|---|
| `bug` | `#d73a4a` | GitHub default | 13 | 0 | Used; keep |
| `documentation` | `#0075ca` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `duplicate` | `#cfd3d7` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `enhancement` | `#a2eeef` | GitHub default | 52 | 2 | Used; keep |
| `good first issue` | `#7057ff` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `help wanted` | `#008672` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `invalid` | `#e4e669` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `question` | `#d876e3` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `wontfix` | `#ffffff` | GitHub default | 0 | 0 | Unused; keep (L2) |
| `dependencies` | `#0366d6` | Dependabot | 0 | 24 | Used; keep |
| `javascript` | `#168700` | Dependabot | 0 | 20 | Used; keep (L3) |
| `.NET` | `#7121c6` | Dependabot | 0 | 4 | Used; keep (L3) |

No duplicate labels exist (no two names differ only in case, spacing or punctuation).

#### L1. Create the missing `backlog` label and apply it to the open backlog issue

- **Description:** `.github/ISSUE_TEMPLATE/backlog-item.yml` sets `labels: ["backlog"]`, but no `backlog` label exists, so GitHub drops it: all 11 issues titled `[Backlog] …` carry only `enhancement`. Creating the label makes future template issues filterable; labelling the one open backlog issue (#9) makes the current backlog filterable too. Relabelling the 10 closed backlog issues is optional and not included.
- **Affected resource:** label `backlog` (missing), issue #9; evidence: `gh label list` has no `backlog`, and `.github/ISSUE_TEMPLATE/backlog-item.yml` line 4.
- **Expected benefit:** backlog items become filterable by label, as the template intends.
- **Priority:** Medium. **Risk:** Low (adds a label; removable with `gh label delete backlog -R context-and-oss/NimBus`). **Estimated effort:** about 2 minutes.

```bash
gh label create backlog -R context-and-oss/NimBus --color c5def5 --description "Roadmap item proposed through the Backlog item template"
gh issue edit 9 -R context-and-oss/NimBus --add-label backlog
```

#### L2. Keep the seven unused GitHub default labels

- **Description:** `documentation`, `duplicate`, `good first issue`, `help wanted`, `invalid`, `question` and `wontfix` have never been used. They are GitHub's standard triage vocabulary for a public repository (`good first issue` also feeds GitHub's contributor discovery), cost nothing to keep, and `duplicate`, `invalid` and `wontfix` are exactly what a maintainer needs when closing issues as this audit's categories describe.
- **Affected resource:** the seven labels above; evidence: 0 issues and 0 PRs each.
- **Expected benefit:** a consistent triage vocabulary stays available.
- **Priority:** Low. **Risk:** None. **Estimated effort:** None.
- No command needed.

#### L3. Keep the Dependabot ecosystem labels `.NET` and `javascript` as they are

- **Description:** `.NET` (with a leading dot and upper case) and `javascript` do not follow the lower-case, word-style naming of the other labels, and their colours are Dependabot's defaults. Dependabot creates and applies these names itself when it opens a pull request; the repository has no `.github/dependabot.yml` that could configure other label names, so renaming them (for example to `dotnet`) would only make Dependabot recreate the original names on its next pull request, leaving duplicates. Leave them until a Dependabot configuration with explicit `labels:` is introduced, which is a separate task.
- **Affected resource:** labels `.NET` (4 PRs), `javascript` (20 PRs); last labelled PR created 2026-12-05.
- **Expected benefit:** avoids duplicate labels from a rename that Dependabot would undo.
- **Priority:** Low. **Risk:** None. **Estimated effort:** None.
- No command needed.

### 2.5 Milestones

Found: 0 milestones (0 open, 0 closed), so there are no empty, past-due or superseded milestones. No action needed.

## 3. Audit method and limitations

### Commands run

All commands were read-only: `gh` list/view commands and `gh api` GET requests, plus non-mutating `git` commands. `R=context-and-oss/NimBus`.

```bash
date -u +%Y-%m-%dT%H:%M:%SZ                                   # snapshot time
git remote -v
gh repo view akakaule/NimBus --json nameWithOwner,defaultBranchRef   # confirms the redirect
git ls-remote origin refs/heads/master                         # audited master SHA
git ls-remote --heads origin                                   # 36 heads
gh api --paginate "repos/$R/branches?per_page=100" --jq '.[] | [.name,.commit.sha] | @tsv'
gh api "repos/$R/commits/<sha>" --jq '.commit.committer.date'  # once per branch tip
gh pr list -R $R --state all --limit 1000 --json number,state,headRefName,headRefOid,createdAt,updatedAt,mergedAt,closedAt,isDraft,title,mergeable,reviewDecision,labels,baseRefName
gh pr list -R $R --state all --limit 1000 --json number,body
gh issue list -R $R --state all --limit 1000 --json number,state,title,createdAt,updatedAt,closedAt,labels,body,milestone
gh label list -R $R --limit 200 --json name,color,description,isDefault
gh api "repos/$R/milestones?state=all&per_page=100"
gh api "repos/$R/compare/master...<branch or sha>"              # ahead/behind, once per non-asset branch
gh api "repos/$R/compare/f7bbef49...feat/frictionless-onboarding"
gh api "repos/$R/git/trees/<sha>?recursive=1"                  # files in each pr-assets branch
gh api "repos/$R/commits/95789a520f39d30a006d864af19ee4381c666fc1"   # archive message, parents, tree
gh api --paginate "repos/$R/issues/comments?per_page=100"
gh api --paginate "repos/$R/pulls/comments?per_page=100"
gh api "repos/$R/issues/9/comments";   gh api "repos/$R/issues/9/timeline"
gh api "repos/$R/issues/149/comments"; gh api "repos/$R/issues/149/timeline"
gh api -X GET search/issues -f q='repo:context-and-oss/NimBus label:"<name>"' --jq .total_count   # once per label
git log -1 --format='%H %cI'
git log -1 --format='%h %cI' -- .github/ISSUE_TEMPLATE/backlog-item.yml
```

The JSON responses were filtered locally with `jq` (for example, matching `headRefName` to branch names, comparing `headRefOid` with branch tips, and searching bodies and comments for asset branch names, tip SHAs and file names).

### Snapshot

2026-12-15T22:01:50Z, `master` at `5c682490daf2fd5d2bc6577dc33108a2af887a2f`. The repository was changing while the audit ran (parallel housekeeping tasks merged #625–#628 and opened #629 and #630 shortly before the snapshot); the report describes the snapshot, not the state at delivery.

### Limitations

- The tree of `pr-assets/archive` could not be read with `GET git/trees/95789a52…` (HTTP 404): the archive commit has the empty tree `4b825dc6…`, which the API does not serve. Its contents were established from the commit's parents and message instead.
- Pull request and issue lists used `--limit 1000`, above the totals (536 and 93), so they are complete. Comment lists were fully paginated (121 comments).
- Asset references were searched only within this repository's pull request and issue bodies and comments. Links from outside the repository (other repositories, chat, documentation sites) to `pr-assets/*` images could not be checked; this is one more reason no asset branch deletion is recommended.
- "Resolved by merged work" for issues was judged from merged pull request titles, issue timelines and the absence of the proposed artefacts on `master`; a resolution merged under an unrelated title without referencing the issue would not be detected.
- No rate limit or permission error was hit.
