# Dependency security audit

The [`Dependency security audit`](../.github/workflows/dependency-security.yml) workflow runs
daily at 04:17 UTC (and on demand via **Actions → Dependency security audit → Run workflow**).
It scans every third-party NuGet and npm package the repository pulls in, writes the findings
to the workflow job summary, and uploads the processed JSON findings (`audit-nuget.json` and
`audit-npm.json`) as a workflow artifact.

The workflow is **report-only** (`contents: read`): it never modifies repository files, pushes
branches, or opens pull requests. Dependency update pull requests for both NuGet and npm are
opened by Dependabot.

## What it covers

| Ecosystem | Scanner | Scope |
| --- | --- | --- |
| NuGet | `dotnet list package --vulnerable --include-transitive` | Every tracked solution, plus any tracked `.csproj` no solution covers (today `deploy/package/NimBus.Deploy.csproj`). Top-level and transitive packages. |
| npm | `npm audit --package-lock-only` | Every tracked `package-lock.json`: `src/NimBus.WebApp/ClientApp`, `samples/CrmErpDemo/{Crm.Web,Erp.Web,e2e}`, `website`. |

Targets are discovered from `git ls-files` on every run, so a new project or SPA is picked up
without editing the workflow.

`src/NimBus.WebApp/ClientApp/src/api-client` has no lockfile and is therefore not audited; it is
a generated client whose dependencies are not installed by any build.

## How the report and gate work

The audit evaluates the checked-out commit as it stands — it does not apply trial fixes before
judging severity:

- **NuGet.** For each top-level finding, the script asks the GitHub Advisory API for the lowest
  patched version across all advisories on that package and verifies it is published on
  nuget.org. Fixable packages appear under **Fix available** with package, severity, installed
  version (`From`), patched version (`To`), and advisory links. Transitive packages (with their
  `dotnet nuget why` dependency path) and advisories with no published fix appear under **Needs
  a human**.
- **npm.** Upgrades to `npm@11` (Node 22 ships npm 10, whose audit graph and `fixAvailable`
  flags diverge from npm 11 on the tracked lockfiles), runs `npm audit --json --package-lock-only`
  (no install and no postinstall scripts, which also keeps Playwright from downloading browsers),
  and reads installed versions from each workspace's `package-lock.json`. Non-breaking fixable
  findings appear under **Fix available** with package, workspace, severity, installed version,
  vulnerable range, the patched version reported by npm (or `fix available`), and advisory links.
  Findings with no published fix or requiring a breaking major bump appear under **Needs a
  human**.
- **Severity gate.** The run fails when any unexempted vulnerability in NuGet or npm meets or
  exceeds **high** — including fixable advisories — so a serious advisory stays visible until a
  fix is merged. Fixable advisories below the gate (such as `moderate` or `low`) leave the run
  green and are listed under **Fix available** in the job summary. The threshold can be
  overridden on manual runs via the `fail-on` input (`none`/`low`/`moderate`/`high`/`critical`).
- **Fail closed while keeping partial findings.** Missing, malformed, or error scan output,
  incomplete NuGet project or vulnerability records, non-zero NuGet exit codes, contradictory
  npm severity totals, or a missing severity output from a scanner step fail the job even when
  `fail-on` is `none`. If one scan target or workspace fails while others succeed, the scripts
  still write the findings from the scans that worked, mark the report incomplete, and exit
  non-zero so the gate fails the job. Both scanners run with `continue-on-error` so a failure
  in one ecosystem does not hide the other ecosystem's report in the job summary.

## Known npm advisories

When an npm advisory has no viable patch (for example, a build-time docs dependency whose only
patched release breaks the docs build) and keeping the nightly check red would hide new
findings, it can be listed in [`.github/known-npm-advisories.json`](../.github/known-npm-advisories.json)
with an explicit end date. **Only the repository owner approves a new or extended entry.**

Each entry is a JSON object with five required fields and no extra fields:

| Field | Meaning |
| --- | --- |
| `advisory` | Exact GitHub Security Advisory identifier (`GHSA-xxxx-xxxx-xxxx`). |
| `package` | Exact npm package name that carries the advisory (no wildcards). Transitive parent packages that only depend on it do not need to be listed: the audit follows `via` edges and exempts a parent only when every advisory it reaches is listed and active. |
| `workspace` | Exact forward-slash workspace path relative to the repository root (for example `website`; no wildcards). |
| `reason` | Why the advisory cannot be patched today, where the package is used, and what inputs it processes. |
| `expires` | Inclusive UTC end date in `YYYY-MM-DD` format. |

How the audit handles entries:

- **Before or on `expires` (UTC):** matching findings are still shown in the **Known advisories**
  section of the report with their reason and last valid day (UTC), and their count appears in
  the summary table, while `npm-outstanding` and `npm-max-severity` are computed only over
  unexempted findings. A finding is known only when every advisory it reaches is listed and
  valid; otherwise it counts with npm's own reported severity, while any matched known entries
  still appear in the **Known advisories** section.
- **After `expires` (UTC):** the entry expires automatically, exempts nothing, and is called out
  as expired in the report; matching findings count again under the configured severity threshold
  until the dependency is fixed or the owner re-evaluates the exemption.
- **When an entry no longer matches anything:** after a valid audit report, the workflow prints a
  `::warning::` and lists the entry in the summary as unused (`remove this entry`) without
  failing the run.
- **Fail closed:** an unreadable or invalid list (missing or unknown fields, duplicates,
  wildcards, bad dates), or an unreadable/error `npm audit` report (after one retry), marks the
  npm step failed. When an individual workspace fails while other workspaces succeed, the script
  still writes an incomplete report retaining findings from the workspaces that worked and exits
  non-zero; the "no valid report" warning is only the fallback when no npm markdown report was
  produced (for example when `.github/known-npm-advisories.json` itself fails validation). In
  either case, the final gate step fails the job with its own error message.

**Re-checking before an end date:** test in a clean branch on Node 22 whether upgrading the
parent packages (or adding an `overrides` entry in `website/package.json`) clears
`npm audit --package-lock-only` and passes `npm run build` with the same page count and search
index. If it does, apply the fix and delete the entries from
[`.github/known-npm-advisories.json`](../.github/known-npm-advisories.json); otherwise only the
repository owner may approve an extension.

## Running it locally

Both scripts are read-only and work on Windows and Linux under PowerShell 7.2+:

```powershell
pwsh .github/scripts/Invoke-NuGetAudit.ps1
pwsh .github/scripts/Invoke-NpmAudit.ps1 -MarkdownOut npm.md
```

Set `GITHUB_TOKEN` before running the NuGet script to avoid the unauthenticated GitHub Advisory
API rate limit (60 requests/hour); `gh auth token` produces a usable value.

Run the audit script unit tests locally with:

```powershell
pwsh .github/scripts/Test-NuGetAudit.ps1
pwsh .github/scripts/Test-NpmAudit.ps1
```

## Dropped rather than patched: the Postman collection generator

`GHSA-qxc2-j82w-r537` (`@faker-js/faker`, high) held the daily run red for weeks. It reached the
WebApp SPA only as `openapi-to-postmanv2` (devDependency) -> `postman-collection@5.3.1` ->
`@faker-js/faker`, pinned there at the exact version `5.5.3`. The only fix npm offered was a
semver-major downgrade of the converter to `4.18.0`.

Overriding the transitive pin does not work, and the failure is worth recording so nobody
retries it: the advisory covers `<=10.4.0`, so an override has to reach `10.5.0` or later, and
`postman-collection` is written against the faker 5 API — `lib/superstring/dynamic-variables.js`
reads `faker.address.city` off `require('@faker-js/faker/locale/en')` at module load, which
throws `TypeError: Cannot read properties of undefined` on every faker release that clears the
advisory. Verified against `postman-collection@5.3.1` with `@faker-js/faker@^10.5.0`.

The converter was removed instead. It was never part of the build: `NimBus.WebApp.csproj` hooked
its `GenPostmanCollection` target to `AfterTargets="NpmRunBuild"`, a target no project defines,
so it had never run — the generated `api.postman_collection.json` was weeks stale and never
appears in a build log. The output is gitignored and nothing consumes it. So the dead target is
gone and `npm run gen-postman` now fetches the converter on demand:

```bash
cd src/NimBus.WebApp/ClientApp && npm run gen-postman
```

which runs `npx --yes --package openapi-to-postmanv2@6.3.3`. The tool is no longer installed into
an audited workspace, nothing from it ships in the SPA bundle or any NuGet package, and its only
input is our own checked-in `api-spec.yaml`. Anyone running that script should know they are
pulling a package with a known-high advisory onto their machine for the length of one conversion.
Revisit if `postman-collection` ever moves off faker 5 — track
[postman-collection](https://github.com/postmanlabs/postman-collection) and
[openapi-to-postman](https://github.com/postmanlabs/openapi-to-postman).

Removing the converter also retired two overrides that existed only for its subtree: the scoped
`ajv` pin, and a repository-wide `yaml: ^1.10.3` that was quietly forcing Vite and Tailwind onto
yaml 1.x.

## Relationship to the build-time audit

`Directory.Build.props` sets `NuGetAudit`/`NuGetAuditMode=all`/`NuGetAuditLevel=moderate`, which
raises NU1901-NU1904 at restore time. That gate only fires when someone triggers a build and
only covers packages restored by that build. This workflow runs on a clock, so an advisory
published against a dependency nobody touched is still caught, and it covers npm as well.
