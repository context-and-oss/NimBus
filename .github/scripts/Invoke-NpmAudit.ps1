#Requires -Version 7.2
<#
.SYNOPSIS
    Audits every npm workspace in the repository and reports findings against the
    checked-in known-advisories list.

.DESCRIPTION
    Every tracked package-lock.json is one audit root (today: the WebApp ClientApp, the
    CrmErpDemo sample apps and Playwright suite, and the documentation website).

    The audit runs with --package-lock-only, so nothing is installed, no postinstall
    script runs (which also keeps Playwright from downloading browsers), and no files
    are modified.

    Known advisories with an explicit UTC end date are loaded from
    .github/known-npm-advisories.json. Known findings remain visible in the report with
    their reason and last valid day, while npm-outstanding and npm-max-severity reflect
    only unexempted findings.

.EXAMPLE
    pwsh .github/scripts/Invoke-NpmAudit.ps1
    pwsh .github/scripts/Invoke-NpmAudit.ps1 -JsonOut npm.json -MarkdownOut npm.md
#>
[CmdletBinding()]
param(
    [string]$RepositoryRoot,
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

$outstanding = [System.Collections.Generic.List[object]]::new()
$known = [System.Collections.Generic.List[object]]::new()
$matchedEntries = [System.Collections.Generic.List[object]]::new()
$expired = [System.Collections.Generic.List[object]]::new()
$workspaceResults = [System.Collections.Generic.List[object]]::new()
$failedWorkspaces = [System.Collections.Generic.List[object]]::new()

foreach ($root in $roots) {
    $directory = Join-Path $RepositoryRoot $root
    Write-Host "  auditing $root"

    $lockVersions = Import-NpmLockfileVersions -Path (Join-Path $directory 'package-lock.json')
    try {
        $auditReport = Invoke-NpmAudit -Directory $directory -Workspace $root
        $resolution = Resolve-NpmAuditFindings -Report $auditReport -Workspace $root -KnownAdvisories $knownAdvisories -TodayUtc $evaluationDate -LockfileVersions $lockVersions
        $workspaceResults.Add($resolution)

        foreach ($finding in $resolution.Outstanding) { $outstanding.Add($finding) }
        foreach ($finding in $resolution.Known) { $known.Add($finding) }
        foreach ($matched in $resolution.MatchedEntries) { $matchedEntries.Add($matched) }
        foreach ($entry in $resolution.ExpiredEntries) { $expired.Add($entry) }
    }
    catch {
        $errMsg = $_.Exception.Message
        Write-Host "::error::npm audit failed for ${root}: $errMsg"
        $failedWorkspaces.Add([pscustomobject]@{ Workspace = $root; Error = $errMsg })
        $workspaceResults.Add([pscustomobject]@{ Workspace = $root; IsValidReport = $false; MatchedEntryKeys = @() })
    }
}

$totalCount = $outstanding.Count + $known.Count
$fixableCount = @($outstanding | Where-Object { [bool](Get-Property $_ 'HasFix') }).Count
$expiredEntries = @($expired | Sort-Object Workspace, Package, Advisory -Unique)
$unusedEntries = Get-UnusedKnownAdvisories -KnownAdvisories $knownAdvisories -WorkspaceResults $workspaceResults.ToArray()

foreach ($entry in $unusedEntries) {
    Write-Host "::warning::Known npm advisory $($entry.Advisory) for $($entry.Package) in $($entry.Workspace) matched nothing; remove this entry."
}

$markdown = Format-NpmAuditMarkdown `
    -Outstanding $outstanding.ToArray() `
    -Known $known.ToArray() `
    -MatchedEntries $matchedEntries.ToArray() `
    -ExpiredEntries $expiredEntries `
    -UnusedEntries $unusedEntries `
    -FailedWorkspaces $failedWorkspaces.ToArray()

$report = [pscustomobject]@{
    ecosystem        = 'npm'
    incomplete       = ($failedWorkspaces.Count -gt 0)
    failedWorkspaces = $failedWorkspaces
    total            = $totalCount
    fixable          = $fixableCount
    known            = $known.Count
    outstanding      = $outstanding.Count
    findings         = $outstanding
    knownFindings    = $known
    matchedEntries   = $matchedEntries
    expiredEntries   = $expiredEntries
    unusedEntries    = $unusedEntries
}

if ($JsonOut) { $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $JsonOut }
if ($MarkdownOut) { $markdown | Set-Content -LiteralPath $MarkdownOut }

if ($env:GITHUB_OUTPUT) {
    $worstSeverity = Get-NpmMaxSeverity -Findings $outstanding.ToArray()
    @(
        "npm-total=$totalCount"
        "npm-fixable=$fixableCount"
        "npm-known=$($known.Count)"
        "npm-outstanding=$($outstanding.Count)"
        "npm-max-severity=$worstSeverity"
        "npm-incomplete=$($failedWorkspaces.Count -gt 0)"
    ) | Add-Content -LiteralPath $env:GITHUB_OUTPUT
}

Write-Host $markdown
if ($failedWorkspaces.Count -gt 0) {
    exit 1
}
exit 0
