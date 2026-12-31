#Requires -Version 7.2
<#
.SYNOPSIS
    Audits every NuGet package the repository restores and reports vulnerable packages
    and the lowest patched version published for each top-level finding.

.DESCRIPTION
    Scanning uses `dotnet list package --vulnerable --include-transitive`, which reports
    both top-level and transitive packages carrying GitHub Security Advisories.

    For top-level findings, the GitHub Advisory API is asked which version range is
    affected and what the first patched version is, and nuget.org is checked to verify
    the version is published. Transitive advisories include the dependency path from
    `dotnet nuget why`.

    This script is report-only: it never modifies repository files. Every finding on the
    scanned tree counts toward `nuget-outstanding` and `nuget-max-severity` until a fix
    is merged.

.PARAMETER JsonOut
    Path to write the machine-readable findings to.

.PARAMETER MarkdownOut
    Path to write the human-readable report fragment to (used in the job summary).

.EXAMPLE
    pwsh .github/scripts/Invoke-NuGetAudit.ps1
    pwsh .github/scripts/Invoke-NuGetAudit.ps1 -JsonOut nuget.json -MarkdownOut nuget.md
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
$PSNativeCommandUseErrorActionPreference = $false

if (-not $RepositoryRoot) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
}
$RepositoryRoot = (Resolve-Path $RepositoryRoot).Path

. (Join-Path $PSScriptRoot 'NuGetAudit.Core.ps1')

function Get-TrackedFile {
    param([Parameter(Mandatory)][string[]]$Pattern)

    Push-Location $RepositoryRoot
    try {
        $files = & git ls-files @Pattern
        if ($LASTEXITCODE -ne 0) { throw "git ls-files failed for $($Pattern -join ', ')" }
        return @($files | Where-Object { $_ -and $_ -notmatch '(^|/)node_modules/' })
    }
    finally { Pop-Location }
}

# Captures stdout and stderr separately so stderr diagnostics can never corrupt JSON.
function Invoke-VulnerabilityScan {
    param([Parameter(Mandatory)][string]$Target)

    Write-Host "  scanning $Target"
    $dotnetCmd = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source

    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $dotnetCmd
    foreach ($arg in @('list', $Target, 'package', '--vulnerable', '--include-transitive', '--format', 'json', '--output-version', '1')) {
        $psi.ArgumentList.Add($arg)
    }
    $psi.WorkingDirectory = $RepositoryRoot
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.UseShellExecute = $false

    $proc = [System.Diagnostics.Process]::Start($psi)
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()

    return ConvertFrom-NuGetScanOutput `
        -Stdout ($stdoutTask.GetAwaiter().GetResult()) `
        -Stderr ($stderrTask.GetAwaiter().GetResult()) `
        -Target $Target `
        -ExitCode $proc.ExitCode
}

$advisoryCache = @{}

function Get-Advisory {
    param([Parameter(Mandatory)][string]$Url)

    $id = $Url.TrimEnd('/').Split('/')[-1]
    if ($advisoryCache.ContainsKey($id)) { return $advisoryCache[$id] }

    $headers = @{ 'User-Agent' = 'nimbus-dependency-audit'; 'Accept' = 'application/vnd.github+json' }
    if ($env:GITHUB_TOKEN) { $headers['Authorization'] = "Bearer $env:GITHUB_TOKEN" }

    try {
        $advisory = Invoke-RestMethod -Uri "https://api.github.com/advisories/$id" -Headers $headers -MaximumRetryCount 3 -RetryIntervalSec 5
    }
    catch {
        Write-Warning "Could not read advisory ${id}: $($_.Exception.Message)"
        $advisory = $null
    }

    $advisoryCache[$id] = $advisory
    return $advisory
}

# Guard against advisories naming a version that was never published.
function Test-PackageVersionPublished {
    param([Parameter(Mandatory)][string]$PackageId, [Parameter(Mandatory)][string]$Version)

    try {
        $index = Invoke-RestMethod -Uri "https://api.nuget.org/v3-flatcontainer/$($PackageId.ToLowerInvariant())/index.json" -MaximumRetryCount 3 -RetryIntervalSec 5
        $published = @(Get-NuGetPropertyItem $index 'versions')   # the feed normalises these to lower case
        return $published -contains $Version.ToLowerInvariant()
    }
    catch {
        Write-Warning "Could not list published versions of ${PackageId}: $($_.Exception.Message)"
        return $true   # do not hide a patched version on a transient registry hiccup
    }
}

# Scan the solutions first, then any tracked project they do not cover (today that is
# deploy/package/NimBus.Deploy.csproj, but discovering it keeps the audit honest as the tree changes).
$solutions = @(Get-TrackedFile @('*.sln', '*.slnx'))
$projects = @(Get-TrackedFile @('*.csproj'))

Write-Host "Scanning $($solutions.Count) solution(s) and $($projects.Count) project(s) for vulnerable NuGet packages..."

$solutionScan = Invoke-NuGetScanTargets -Targets $solutions -Scanner { param($t) Invoke-VulnerabilityScan $t }

$covered = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($project in $solutionScan.Projects) {
    $path = Get-NuGetProperty $project 'path'
    if ($path) { [void]$covered.Add(((Resolve-Path -LiteralPath $path -ErrorAction SilentlyContinue)?.Path ?? $path)) }
}

$uncoveredProjects = @($projects | Where-Object {
    $full = (Resolve-Path -LiteralPath (Join-Path $RepositoryRoot $_)).Path
    -not $covered.Contains($full)
})

$projectScan = Invoke-NuGetScanTargets -Targets $uncoveredProjects -Scanner { param($t) Invoke-VulnerabilityScan $t }

$allProjects = @($solutionScan.Projects) + @($projectScan.Projects)
$failedTargets = @($solutionScan.FailedTargets) + @($projectScan.FailedTargets)

foreach ($failure in $failedTargets) {
    Write-Host "::error::NuGet scan failed for $($failure.Target): $($failure.Error)"
}

$findings = ConvertTo-NuGetFindings -Projects $allProjects -RepositoryRoot $RepositoryRoot
Write-Host "Found $($findings.Count) vulnerable package version(s)."

$resolution = Resolve-NuGetAuditFindings `
    -Findings $findings `
    -AdvisoryResolver { param($url) Get-Advisory $url } `
    -VersionPublishedChecker { param($pkg, $ver) Test-PackageVersionPublished -PackageId $pkg -Version $ver }

# Show reviewers how a transitive package got in, so the summary is actionable.
foreach ($finding in $resolution.Manual | Where-Object { $_.Status -eq 'manual-transitive' }) {
    $project = $finding.Projects | Select-Object -First 1
    if (-not $project) { continue }
    Push-Location $RepositoryRoot
    try {
        # `dotnet nuget why` highlights the package with ANSI colour codes, which are
        # noise once the output is embedded in a markdown code fence.
        $why = & dotnet nuget why $project $finding.Id 2>&1 |
            Select-Object -First 25 |
            ForEach-Object { [regex]::Replace($_.ToString(), '\x1b\[[0-9;]*m', '').TrimEnd() }
        $finding.Detail = $finding.Detail + "`n`n" + '```text' + "`n" + ($why -join "`n") + "`n" + '```'
    }
    catch { Write-Warning "dotnet nuget why failed for $($finding.Id): $($_.Exception.Message)" }
    finally { Pop-Location }
}

$markdown = Format-NuGetAuditMarkdown -Resolution $resolution -FailedTargets $failedTargets

$report = [pscustomobject]@{
    ecosystem     = 'nuget'
    incomplete    = ($failedTargets.Count -gt 0)
    failedTargets = $failedTargets
    total         = $resolution.Findings.Count
    fixable       = $resolution.Fixable.Count
    outstanding   = $resolution.Outstanding.Count
    findings      = $resolution.Findings
}

if ($JsonOut) { $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $JsonOut }
if ($MarkdownOut) { $markdown | Set-Content -LiteralPath $MarkdownOut }

if ($env:GITHUB_OUTPUT) {
    @(
        "nuget-total=$($resolution.Findings.Count)"
        "nuget-fixable=$($resolution.Fixable.Count)"
        "nuget-outstanding=$($resolution.Outstanding.Count)"
        "nuget-max-severity=$($resolution.MaxSeverity)"
        "nuget-incomplete=$($failedTargets.Count -gt 0)"
    ) | Add-Content -LiteralPath $env:GITHUB_OUTPUT
}

Write-Host $markdown

if ($failedTargets.Count -gt 0) {
    exit 1
}

# Finding vulnerabilities is a successful scan, not a script crash - the workflow's own gate
# step decides whether they are bad enough to fail the job. An incomplete scan exited 1 above.
exit 0
