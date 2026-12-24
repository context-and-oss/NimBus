#Requires -Version 7.0
<#
.SYNOPSIS
    Audits every npm workspace in the repository and, optionally, applies the
    non-breaking fixes npm can make on its own.

.DESCRIPTION
    Every tracked package-lock.json is one audit root (today: the WebApp ClientApp, the
    CrmErpDemo sample apps and Playwright suite, and the documentation website).

    Both the audit and the fix run with --package-lock-only, so nothing is installed and
    no postinstall script runs (which also keeps Playwright from downloading browsers).
    `npm audit fix` without --force stays inside the semver range declared in
    package.json; anything needing a major bump is reported for a human instead.

    Known advisories with an explicit UTC end date are loaded from
    .github/known-npm-advisories.json (or -KnownAdvisoriesPath). Known findings are
    still shown in the report with their reason and end date, while npm-outstanding and
    npm-max-severity reflect only unexempted findings.

.PARAMETER Fix
    Apply `npm audit fix` and leave the updated lockfiles in the working tree.

.PARAMETER KnownAdvisoriesPath
    Path to the JSON file listing approved known npm advisories.

.PARAMETER TodayUtc
    UTC date (YYYY-MM-DD) used to evaluate entry end dates. Defaults to today's UTC date.

.EXAMPLE
    pwsh .github/scripts/Invoke-NpmAudit.ps1
    pwsh .github/scripts/Invoke-NpmAudit.ps1 -Fix -JsonOut npm.json -MarkdownOut npm.md
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot,
    [switch]$Fix,
    [string]$JsonOut,
    [string]$MarkdownOut,
    [string]$KnownAdvisoriesPath,
    [string]$TodayUtc
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# `npm audit` exits 1 whenever it finds anything, which is the normal case here.
$PSNativeCommandUseErrorActionPreference = $false

if (-not $RepositoryRoot) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
}
$RepositoryRoot = (Resolve-Path $RepositoryRoot).Path

if (-not $KnownAdvisoriesPath) {
    $KnownAdvisoriesPath = Join-Path $RepositoryRoot '.github' 'known-npm-advisories.json'
}

if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
    throw 'npm was not found on PATH.'
}

. (Join-Path $PSScriptRoot 'NpmAudit.Core.ps1')

$evaluationDate = if ($TodayUtc) {
    $parsedDate = [DateOnly]::MinValue
    $ok = [DateOnly]::TryParseExact(
        $TodayUtc,
        'yyyy-MM-dd',
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::None,
        [ref]$parsedDate
    )
    if (-not $ok) {
        throw "TodayUtc '$TodayUtc' must be a valid YYYY-MM-DD date."
    }
    $parsedDate
}
else {
    [DateOnly]::FromDateTime([DateTime]::UtcNow)
}

# Validate the known-advisories list up front so a broken or unreadable list always fails red.
$knownAdvisories = Import-KnownNpmAdvisories -Path $KnownAdvisoriesPath

# npm audit exits 1 when it finds anything, so the exit code is not an error signal here;
# only a missing, unparsable, or error report is. One retry handles transient registry hiccups.
function Invoke-NpmAudit {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string]$Workspace
    )

    return Invoke-NpmAuditWithRetry -Workspace $Workspace -MaxAttempts 2 -RetryDelaySeconds 2 -Runner {
        Push-Location $Directory
        try { & npm audit --json --package-lock-only 2>&1 }
        finally { Pop-Location }
    }
}

$lockFiles = & git -c core.quotepath=off ls-files --full-name '*package-lock.json'
if ($LASTEXITCODE -ne 0) { throw 'git ls-files failed.' }
$roots = @($lockFiles |
        Where-Object { $_ -and $_ -notmatch '(^|/)node_modules/' } |
        # Forward slashes so the report reads the same whether it ran on Windows or CI.
        ForEach-Object { (Split-Path $_ -Parent).Replace('\', '/') })

Write-Host "Auditing $($roots.Count) npm workspace(s) (UTC date: $($evaluationDate.ToString('yyyy-MM-dd')))..."

$before = [System.Collections.Generic.List[object]]::new()
$outstanding = [System.Collections.Generic.List[object]]::new()
$known = [System.Collections.Generic.List[object]]::new()
$expired = [System.Collections.Generic.List[object]]::new()
$workspaceResults = [System.Collections.Generic.List[object]]::new()
$fixedRoots = [System.Collections.Generic.List[string]]::new()

foreach ($root in $roots) {
    $directory = Join-Path $RepositoryRoot $root
    Write-Host "  auditing $root"

    $initialReport = Invoke-NpmAudit -Directory $directory -Workspace $root
    $initialRaw = ConvertTo-RawNpmFindings -Report $initialReport -Root $root
    foreach ($finding in $initialRaw) { $before.Add($finding) }

    $finalReport = $initialReport
    if ($Fix -and $initialRaw.Count -gt 0) {
        $lockPath = Join-Path $directory 'package-lock.json'
        $hashBefore = (Get-FileHash -LiteralPath $lockPath).Hash

        Push-Location $directory
        try { & npm audit fix --package-lock-only 2>&1 | ForEach-Object { Write-Host "    $_" } }
        finally { Pop-Location }

        if ((Get-FileHash -LiteralPath $lockPath).Hash -ne $hashBefore) {
            $fixedRoots.Add($root)
            Write-Host "  updated $root/package-lock.json"
        }

        $finalReport = Invoke-NpmAudit -Directory $directory -Workspace $root
    }

    $resolution = Resolve-NpmAuditFindings -Report $finalReport -Workspace $root -KnownAdvisories $knownAdvisories -TodayUtc $evaluationDate
    $workspaceResults.Add($resolution)

    foreach ($finding in $resolution.Outstanding) { $outstanding.Add($finding) }
    foreach ($finding in $resolution.Known) { $known.Add($finding) }
    foreach ($entry in $resolution.ExpiredEntries) { $expired.Add($entry) }
}

$allRemaining = @($outstanding) + @($known)
$remainingKeys = @($allRemaining | ForEach-Object { "$($_.Root)/$($_.Name)" })
$resolved = @($before | Where-Object { "$($_.Root)/$($_.Name)" -notin $remainingKeys })
$expiredEntries = @($expired | Sort-Object Workspace, Package, Advisory -Unique)
$unusedEntries = Get-UnusedKnownAdvisories -KnownAdvisories $knownAdvisories -WorkspaceResults $workspaceResults.ToArray()

foreach ($entry in $unusedEntries) {
    Write-Host "::warning::Known npm advisory $($entry.Advisory) for $($entry.Package) in $($entry.Workspace) matched nothing; remove this entry."
}

$markdown = Format-NpmAuditMarkdown `
    -Before $before.ToArray() `
    -Resolved $resolved `
    -Outstanding $outstanding.ToArray() `
    -Known $known.ToArray() `
    -ExpiredEntries $expiredEntries `
    -UnusedEntries $unusedEntries `
    -FixedRoots $fixedRoots.ToArray() `
    -Fix:$Fix

$report = [pscustomobject]@{
    ecosystem      = 'npm'
    total          = $before.Count
    fixed          = $resolved.Count
    known          = $known.Count
    outstanding    = $outstanding.Count
    roots          = $fixedRoots
    findings       = $outstanding
    knownFindings  = $known
    expiredEntries = $expiredEntries
    unusedEntries  = $unusedEntries
}

if ($JsonOut) { $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $JsonOut }
if ($MarkdownOut) { $markdown | Set-Content -LiteralPath $MarkdownOut }

if ($env:GITHUB_OUTPUT) {
    # The gate cares only about unexempted findings that remain after the run.
    $worstSeverity = Get-NpmMaxSeverity -Findings $outstanding.ToArray()

    @(
        "npm-total=$($before.Count)"
        "npm-fixed=$($resolved.Count)"
        "npm-known=$($known.Count)"
        "npm-outstanding=$($outstanding.Count)"
        "npm-max-severity=$worstSeverity"
    ) | Add-Content -LiteralPath $env:GITHUB_OUTPUT
}

Write-Host $markdown

# Finding vulnerabilities is a successful run, not a failed one - the workflow's own gate
# step decides whether they are bad enough to fail the job. Without this the script inherits
# $LASTEXITCODE from `npm audit`, which exits 1 whenever it reports anything, and a
# `shell: pwsh` step propagates that. An uncaught error still exits non-zero: the script
# terminates before reaching this line.
exit 0
