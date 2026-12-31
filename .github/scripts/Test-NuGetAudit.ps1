#Requires -Version 7.2
<#
.SYNOPSIS
    Zero-dependency unit tests for NuGetAudit.Core.ps1 (scan validation, version ranges,
    finding classification, severity gate interaction, and report formatting).
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'NuGetAudit.Core.ps1')
. (Join-Path $PSScriptRoot 'NpmAudit.Core.ps1')

$script:Passed = 0
$script:Failed = 0
$script:Failures = [System.Collections.Generic.List[string]]::new()

function Invoke-Test {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Body
    )
    try {
        & $Body
        $script:Passed++
        Write-Host "  [PASS] $Name"
    }
    catch {
        $script:Failed++
        $msg = $_.Exception.Message
        $script:Failures.Add("${Name}: $msg")
        Write-Host "  [FAIL] $Name -- $msg"
    }
}

function Assert-Equal {
    param($Expected, $Actual, [string]$Message = '')
    if ($Expected -cne $Actual) {
        $prefix = if ($Message) { "$Message -- " } else { '' }
        throw "${prefix}Expected '$Expected' but got '$Actual'."
    }
}

function Assert-True {
    param([bool]$Condition, [string]$Message = 'Condition was false.')
    if (-not $Condition) { throw $Message }
}

function Assert-Throws {
    param(
        [Parameter(Mandatory)][scriptblock]$Body,
        [string]$MatchPattern = ''
    )
    $threw = $false
    $caught = ''
    try {
        & $Body | Out-Null
    }
    catch {
        $threw = $true
        $caught = $_.Exception.Message
    }
    if (-not $threw) {
        throw 'Expected an exception to be thrown, but none was thrown.'
    }
    if ($MatchPattern -and $caught -notmatch $MatchPattern) {
        throw "Expected exception matching '$MatchPattern', but got: $caught"
    }
}

function New-NuGetScanJson {
    param(
        [string]$ProjectPath = '/repo/src/App/App.csproj',
        [object[]]$TopLevel = @(),
        [object[]]$Transitive = @()
    )
    $framework = [ordered]@{ framework = 'net10.0' }
    if ($TopLevel.Count -gt 0) { $framework['topLevelPackages'] = $TopLevel }
    if ($Transitive.Count -gt 0) { $framework['transitivePackages'] = $Transitive }

    $project = [ordered]@{ path = $ProjectPath }
    if ($TopLevel.Count -gt 0 -or $Transitive.Count -gt 0) { $project['frameworks'] = @($framework) }

    return (ConvertTo-Json -InputObject @{
        version    = 1
        parameters = '--vulnerable --include-transitive'
        projects   = @($project)
    } -Depth 10)
}

function New-NuGetAdvisory {
    param(
        [Parameter(Mandatory)][string]$PackageId,
        [Parameter(Mandatory)][string]$Range,
        [string]$FirstPatchedVersion = ''
    )
    return [pscustomobject]@{
        vulnerabilities = @(
            [pscustomobject]@{
                package                  = [pscustomobject]@{ ecosystem = 'nuget'; name = $PackageId }
                vulnerable_version_range = $Range
                first_patched_version    = if ($FirstPatchedVersion) { $FirstPatchedVersion } else { $null }
            }
        )
    }
}

Write-Host 'Running NuGet audit unit tests...'

# ---------------------------------------------------------------------------
# 1. Scan report validation (invalid report = red)
# ---------------------------------------------------------------------------

Invoke-Test 'Invalid report: empty stdout throws naming target' {
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout '' -Stderr 'dotnet failed' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: non-JSON stdout throws naming target' {
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout 'error: unable to restore' -Stderr '' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: malformed JSON throws naming target' {
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout '{ broken json' -Stderr '' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: wrong version or missing projects throws naming target' {
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout '{"version":2,"projects":[]}' -Stderr '' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout '{"version":1}' -Stderr '' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout '{"version":1,"projects":[]}' -Stderr '' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: error problem in scan JSON throws naming target' {
    $errJson = '{"version":1,"problems":[{"level":"error","text":"Unable to load the service index"}],"projects":[{"path":"/repo/src/App/App.csproj"}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $errJson -Stderr '' -Target 'src/NimBus.slnx'
    } 'src/NimBus\.slnx'

    $projErrJson = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","problems":[{"level":"error","text":"Assets file not found"}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $projErrJson -Stderr '' -Target 'src/App/App.csproj'
    } 'src/App/App\.csproj'
}

Invoke-Test 'Invalid report: unexpected exit code throws even if JSON looks valid' {
    $valid = New-NuGetScanJson
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $valid -Stderr 'Killed' -Target 'src/NimBus.slnx' -ExitCode 137
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: exit code 1 with otherwise clean JSON throws naming target' {
    $valid = New-NuGetScanJson
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $valid -Stderr 'restore warning' -Target 'src/NimBus.slnx' -ExitCode 1
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: incomplete project record projects:[{}] throws naming target' {
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout '{"version":1,"projects":[{}]}' -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: package missing vulnerability details throws naming target' {
    $missingUrl = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Contoso.Pkg","resolvedVersion":"1.0.0","vulnerabilities":[{"severity":"High"}]}]}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $missingUrl -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'

    $missingSev = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Contoso.Pkg","resolvedVersion":"1.0.0","vulnerabilities":[{"advisoryurl":"https://github.com/advisories/GHSA-1111-2222-3333"}]}]}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $missingSev -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'

    $missingPkgId = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"resolvedVersion":"1.0.0","vulnerabilities":[]}]}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $missingPkgId -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'
}

Invoke-Test 'Invalid report: package with missing, null, or empty vulnerabilities throws' {
    $missingVulns = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Contoso.Pkg","resolvedVersion":"1.0.0"}]}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $missingVulns -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'
    Assert-Throws {
        ConvertTo-NuGetFindings -Projects @(($missingVulns | ConvertFrom-Json -NoEnumerate).projects) -RepositoryRoot '/repo'
    } 'Contoso\.Pkg'

    $nullVulns = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Contoso.Pkg","resolvedVersion":"1.0.0","vulnerabilities":null}]}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $nullVulns -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'
    Assert-Throws {
        ConvertTo-NuGetFindings -Projects @(($nullVulns | ConvertFrom-Json -NoEnumerate).projects) -RepositoryRoot '/repo'
    } 'Contoso\.Pkg'

    $emptyVulns = '{"version":1,"projects":[{"path":"/repo/src/App/App.csproj","frameworks":[{"framework":"net10.0","topLevelPackages":[{"id":"Contoso.Pkg","resolvedVersion":"1.0.0","vulnerabilities":[]}]}]}]}'
    Assert-Throws {
        ConvertFrom-NuGetScanOutput -Stdout $emptyVulns -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    } 'src/NimBus\.slnx'
    Assert-Throws {
        ConvertTo-NuGetFindings -Projects @(($emptyVulns | ConvertFrom-Json -NoEnumerate).projects) -RepositoryRoot '/repo'
    } 'Contoso\.Pkg'
}

Invoke-Test 'Partial scan failure keeps earlier findings, marks report incomplete, and fails gate' {
    $criticalScan = ConvertFrom-NuGetScanOutput -Stdout (New-NuGetScanJson -ProjectPath '/repo/src/A/A.csproj' -TopLevel @(
        @{
            id              = 'Contoso.Critical'
            resolvedVersion = '1.0.0'
            vulnerabilities = @(
                @{ severity = 'Critical'; advisoryurl = 'https://github.com/advisories/GHSA-aaaa-1111-2222' }
            )
        }
    )) -Target 'src/A.slnx' -ExitCode 0

    $scanSet = Invoke-NuGetScanTargets -Targets @('src/A.slnx', 'src/Broken/Broken.csproj') -Scanner {
        param($target)
        if ($target -eq 'src/A.slnx') { return $criticalScan }
        throw "dotnet list package failed for '$target'"
    }

    Assert-True $scanSet.Incomplete 'Scan set must be marked incomplete when any target fails.'
    Assert-Equal 1 $scanSet.FailedTargets.Count 'FailedTargets count'
    Assert-Equal 'src/Broken/Broken.csproj' $scanSet.FailedTargets[0].Target 'Failed target name'
    Assert-Equal 1 $scanSet.Projects.Count 'Successful project scan must be retained'

    $findings = ConvertTo-NuGetFindings -Projects $scanSet.Projects -RepositoryRoot '/repo'
    $res = Resolve-NuGetAuditFindings -Findings $findings `
        -AdvisoryResolver { param($u) New-NuGetAdvisory -PackageId 'Contoso.Critical' -Range '< 1.0.1' -FirstPatchedVersion '1.0.1' } `
        -VersionPublishedChecker { param($p, $v) $true }

    Assert-Equal 1 $res.Outstanding.Count 'Critical finding from working scan must be preserved'
    Assert-Equal 'critical' $res.MaxSeverity 'Critical max severity must be preserved'

    $md = Format-NuGetAuditMarkdown -Resolution $res -FailedTargets $scanSet.FailedTargets
    Assert-True ($md -match 'incomplete') 'Markdown must mark the report incomplete.'
    Assert-True ($md -match 'src/Broken/Broken\.csproj') 'Markdown must name the failed target.'
    Assert-True ($md -match 'Contoso\.Critical') 'Markdown must still list findings from targets that succeeded.'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity $res.MaxSeverity -NpmMaxSeverity 'none' -NuGetOutcome 'failure' -NpmOutcome 'success'
    Assert-True (-not $gate.Passed) 'Incomplete NuGet scan must fail the gate.'
}

Invoke-Test 'Clean report passes gate (green)' {
    $parsed = ConvertFrom-NuGetScanOutput -Stdout (New-NuGetScanJson) -Stderr '' -Target 'src/NimBus.slnx' -ExitCode 0
    $findings = ConvertTo-NuGetFindings -Projects @($parsed.projects) -RepositoryRoot '/repo'
    $res = Resolve-NuGetAuditFindings -Findings $findings -AdvisoryResolver { param($u) $null } -VersionPublishedChecker { param($p, $v) $true }
    Assert-Equal 0 $res.Outstanding.Count 'Outstanding count'
    Assert-Equal 'none' $res.MaxSeverity 'Max severity'
    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity $res.MaxSeverity -NpmMaxSeverity 'none'
    Assert-True $gate.Passed 'Clean NuGet scan must pass gate.'
}

# ---------------------------------------------------------------------------
# 2. Serious with a fix = red; moderate with a fix = green and listed
# ---------------------------------------------------------------------------

Invoke-Test 'Serious (high) with a fix fails the gate (red)' {
    $json = New-NuGetScanJson -TopLevel @(
        @{
            id              = 'Contoso.Serializer'
            resolvedVersion = '4.5.0'
            vulnerabilities = @(
                @{ severity = 'High'; advisoryurl = 'https://github.com/advisories/GHSA-1111-2222-3333' }
            )
        }
    )
    $parsed = ConvertFrom-NuGetScanOutput -Stdout $json -Target 'src/NimBus.slnx'
    $findings = ConvertTo-NuGetFindings -Projects @($parsed.projects) -RepositoryRoot '/repo'
    $res = Resolve-NuGetAuditFindings -Findings $findings `
        -AdvisoryResolver { param($u) New-NuGetAdvisory -PackageId 'Contoso.Serializer' -Range '>= 4.0.0, < 4.5.1' -FirstPatchedVersion '4.5.1' } `
        -VersionPublishedChecker { param($p, $v) $true }

    Assert-Equal 1 $res.Fixable.Count 'Fixable count'
    Assert-Equal 1 $res.Outstanding.Count 'Fixable finding must still count as outstanding on master'
    Assert-Equal 'high' $res.MaxSeverity 'Fixable high advisory must drive NuGet max severity'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity $res.MaxSeverity -NpmMaxSeverity 'none'
    Assert-True (-not $gate.Passed) 'High advisory with a fix must fail the gate until merged.'

    $md = Format-NuGetAuditMarkdown -Resolution $res
    Assert-True ($md -match '### Fix available') 'Markdown must have a Fix available section.'
    Assert-True ($md -match 'Contoso\.Serializer') 'Markdown must list package name.'
    Assert-True ($md -match '4\.5\.0') 'Markdown must list from version.'
    Assert-True ($md -match '4\.5\.1') 'Markdown must list to version.'
}

Invoke-Test 'Moderate with a fix stays green and is listed with package, from, and to' {
    $json = New-NuGetScanJson -TopLevel @(
        @{
            id              = 'Contoso.Parser'
            resolvedVersion = '2.1.0'
            vulnerabilities = @(
                @{ severity = 'Moderate'; advisoryurl = 'https://github.com/advisories/GHSA-4444-5555-6666' }
            )
        }
    )
    $parsed = ConvertFrom-NuGetScanOutput -Stdout $json -Target 'src/NimBus.slnx'
    $findings = ConvertTo-NuGetFindings -Projects @($parsed.projects) -RepositoryRoot '/repo'
    $res = Resolve-NuGetAuditFindings -Findings $findings `
        -AdvisoryResolver { param($u) New-NuGetAdvisory -PackageId 'Contoso.Parser' -Range '>= 2.0.0, < 2.1.3' -FirstPatchedVersion '2.1.3' } `
        -VersionPublishedChecker { param($p, $v) $true }

    Assert-Equal 1 $res.Fixable.Count 'Fixable count'
    Assert-Equal 1 $res.Outstanding.Count 'Moderate fixable counts as outstanding'
    Assert-Equal 'moderate' $res.MaxSeverity 'Max severity is moderate'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity $res.MaxSeverity -NpmMaxSeverity 'none'
    Assert-True $gate.Passed 'Moderate fixable advisory must stay green under high gate.'

    $md = Format-NuGetAuditMarkdown -Resolution $res
    Assert-True ($md -match '### Fix available') 'Markdown must have a Fix available section.'
    Assert-True ($md -match '\|\s*Package\s*\|\s*Severity\s*\|\s*From\s*\|\s*To\s*\|\s*Advisories\s*\|') 'Fix available table must have Package, Severity, From, To, Advisories columns.'
    Assert-True ($md -match '\|\s*Contoso\.Parser\s*\|\s*moderate\s*\|\s*2\.1\.0\s*\|\s*2\.1\.3\s*\|') 'Fix available row must show package, severity, from, and to.'
    Assert-True ($md -match 'GHSA-4444-5555-6666') 'Fix available row must link advisory.'
    Assert-True ($md -notmatch '### Needs a human') 'Fixable-only findings must not render an empty Needs a human section.'
}

Invoke-Test 'Transitive high advisory fails gate and appears under Needs a human' {
    $json = New-NuGetScanJson -Transitive @(
        @{
            id              = 'Contoso.Transitive'
            resolvedVersion = '1.0.0'
            vulnerabilities = @(
                @{ severity = 'High'; advisoryurl = 'https://github.com/advisories/GHSA-7777-8888-9999' }
            )
        }
    )
    $parsed = ConvertFrom-NuGetScanOutput -Stdout $json -Target 'src/NimBus.slnx'
    $findings = ConvertTo-NuGetFindings -Projects @($parsed.projects) -RepositoryRoot '/repo'
    $res = Resolve-NuGetAuditFindings -Findings $findings `
        -AdvisoryResolver { param($u) $null } `
        -VersionPublishedChecker { param($p, $v) $true }

    Assert-Equal 0 $res.Fixable.Count 'Fixable count'
    Assert-Equal 1 $res.Manual.Count 'Manual count'
    Assert-Equal 'high' $res.MaxSeverity 'Max severity'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity $res.MaxSeverity -NpmMaxSeverity 'none'
    Assert-True (-not $gate.Passed) 'Transitive high advisory must fail the gate.'

    $md = Format-NuGetAuditMarkdown -Resolution $res
    Assert-True ($md -match '### Needs a human') 'Transitive advisory must appear under Needs a human.'
    Assert-True ($md -match 'Contoso\.Transitive') 'Package name must appear.'
}

Invoke-Test 'NuGet version comparison handles 4-part versions and prereleases' {
    Assert-Equal 1 (Compare-NuGetVersion '10.19.0.132793' '10.19.0.132792') '4th segment comparison'
    Assert-Equal 1 (Compare-NuGetVersion '1.0.0' '1.0.0-preview.1') 'Release outranks prerelease'
    Assert-True (Test-VersionInRange '4.5.0' '>= 4.0.0, < 4.5.1') 'Version in range'
    Assert-True (-not (Test-VersionInRange '4.5.1' '>= 4.0.0, < 4.5.1')) 'Patched version outside range'
}

Write-Host ''
Write-Host "Results: $script:Passed passed, $script:Failed failed."
if (($script:Passed + $script:Failed) -eq 0) {
    Write-Error 'No tests were executed.'
    exit 1
}
if ($script:Failed -gt 0) {
    exit 1
}
exit 0
