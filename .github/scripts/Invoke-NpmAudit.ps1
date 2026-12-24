#Requires -Version 7.2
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
    .github/known-npm-advisories.json. Known findings remain visible in the report with
    their reason and last valid day, while npm-outstanding and npm-max-severity reflect
    only unexempted findings.

.PARAMETER Fix
    Apply `npm audit fix` and leave the updated lockfiles in the working tree.

.EXAMPLE
    pwsh .github/scripts/Invoke-NpmAudit.ps1
    pwsh .github/scripts/Invoke-NpmAudit.ps1 -Fix -JsonOut npm.json -MarkdownOut npm.md
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot,
    [switch]$Fix,
    [string]$JsonOut,
    [string]$MarkdownOut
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
$knownAdvisoriesPath = Join-Path $RepositoryRoot '.github' 'known-npm-advisories.json'

if (-not (Get-Command npm -ErrorAction SilentlyContinue)) {
    throw 'npm was not found on PATH.'
}

. (Join-Path $PSScriptRoot 'NpmAudit.Core.ps1')

$evaluationDate = [DateOnly]::FromDateTime([DateTime]::UtcNow)
# Validate the known-advisories list up front so a broken or unreadable list always fails red.
$knownAdvisories = Import-KnownNpmAdvisories -Path $knownAdvisoriesPath

# Captures stdout and stderr separately so stderr diagnostics can never be parsed as JSON.
# One retry handles transient registry hiccups before throwing with the workspace name.
function Invoke-NpmAudit {
    param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$Workspace)

    return Invoke-NpmAuditWithRetry -Workspace $Workspace -MaxAttempts 2 -RetryDelaySeconds 2 -Runner {
        $npmCmd = if ($IsWindows) {
            $cmd = Get-Command npm.cmd -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($cmd) { $cmd.Source } else { (Get-Command npm -ErrorAction Stop | Select-Object -First 1).Source }
        }
        else {
            (Get-Command npm -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        }

        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        if ($IsWindows -and $npmCmd -match '\.(cmd|bat)$') {
            $psi.FileName = 'cmd.exe'
            foreach ($arg in @('/d', '/c', $npmCmd, 'audit', '--json', '--package-lock-only')) { $psi.ArgumentList.Add($arg) }
        }
        else {
            $psi.FileName = $npmCmd
            foreach ($arg in @('audit', '--json', '--package-lock-only')) { $psi.ArgumentList.Add($arg) }
        }
        $psi.WorkingDirectory = $Directory
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
        $psi.UseShellExecute = $false

        $proc = [System.Diagnostics.Process]::Start($psi)
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        [pscustomobject]@{
            Stdout   = $stdoutTask.GetAwaiter().GetResult()
            Stderr   = $stderrTask.GetAwaiter().GetResult()
            ExitCode = $proc.ExitCode
        }
    }
}

$lockFiles = & git -c core.quotepath=off ls-files --full-name '*package-lock.json'
if ($LASTEXITCODE -ne 0) { throw 'git ls-files failed.' }
$roots = @($lockFiles |
        Where-Object { $_ -and $_ -notmatch '(^|/)node_modules/' } |
        ForEach-Object { (Split-Path $_ -Parent).Replace('\', '/') })

Write-Host "Auditing $($roots.Count) npm workspace(s) (UTC date: $($evaluationDate.ToString('yyyy-MM-dd')))..."

$before = [System.Collections.Generic.List[object]]::new()
$outstanding = [System.Collections.Generic.List[object]]::new()
$known = [System.Collections.Generic.List[object]]::new()
$matchedEntries = [System.Collections.Generic.List[object]]::new()
$expired = [System.Collections.Generic.List[object]]::new()
$workspaceResults = [System.Collections.Generic.List[object]]::new()
$fixedRoots = [System.Collections.Generic.List[string]]::new()

foreach ($root in $roots) {
    $directory = Join-Path $RepositoryRoot $root
    Write-Host "  auditing $root"

    $initialReport = Invoke-NpmAudit -Directory $directory -Workspace $root
    $initialVulns = @((Get-Property $initialReport 'vulnerabilities').PSObject.Properties)
    foreach ($prop in $initialVulns) {
        $before.Add((New-NpmFinding -Root $root -Name $prop.Name -Vulnerability $prop.Value))
    }

    $finalReport = $initialReport
    if ($Fix -and $initialVulns.Count -gt 0) {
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
    foreach ($matched in $resolution.MatchedEntries) { $matchedEntries.Add($matched) }
    foreach ($entry in $resolution.ExpiredEntries) { $expired.Add($entry) }
}

$allRemaining = @($outstanding) + @($known)
$remainingKeys = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@($allRemaining | ForEach-Object { "$($_.Root)/$($_.Name)" }), [StringComparer]::Ordinal)
$resolved = @($before | Where-Object { -not $remainingKeys.Contains("$($_.Root)/$($_.Name)") })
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
    -MatchedEntries $matchedEntries.ToArray() `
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
    matchedEntries = $matchedEntries
    expiredEntries = $expiredEntries
    unusedEntries  = $unusedEntries
}

if ($JsonOut) { $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $JsonOut }
if ($MarkdownOut) { $markdown | Set-Content -LiteralPath $MarkdownOut }

if ($env:GITHUB_OUTPUT) {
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
exit 0
