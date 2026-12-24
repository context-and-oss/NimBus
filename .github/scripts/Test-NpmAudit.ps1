#Requires -Version 7.0
<#
.SYNOPSIS
    Zero-dependency unit tests for NpmAudit.Core.ps1 (report validation, retry,
    known-advisory schema validation, via-graph traversal, expiry, and unused reporting).
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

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

function New-KnownEntry {
    param(
        [string]$Advisory = 'GHSA-42h4-gpjh-8xhf',
        [string]$Package = 'domutils',
        [string]$Workspace = 'website',
        [string]$Reason = 'Build-time docs tooling only.',
        [string]$Expires = '2027-01-31'
    )
    $json = ConvertTo-Json -InputObject @(@{
        advisory  = $Advisory
        package   = $Package
        workspace = $Workspace
        reason    = $Reason
        expires   = $Expires
    }) -Depth 4
    return (ConvertFrom-KnownNpmAdvisoriesJson -Json $json)[0]
}

function New-SixDomutilsKnownEntries {
    $ids = @(
        'GHSA-42h4-gpjh-8xhf',
        'GHSA-67qx-9g9r-35qr',
        'GHSA-qx47-vpjg-465w',
        'GHSA-f3vc-4w2g-4762',
        'GHSA-5pwf-qwq7-cwxj',
        'GHSA-pvqx-4ghw-x6gp'
    )
    $raw = @($ids | ForEach-Object {
        @{
            advisory  = $_
            package   = 'domutils'
            workspace = 'website'
            reason    = 'Build-time docs portal only; forcing domutils 4.1.x breaks cheerio-select.'
            expires   = '2027-01-31'
        }
    })
    return ,(ConvertFrom-KnownNpmAdvisoriesJson -Json (ConvertTo-Json -InputObject $raw -Depth 4))
}

function New-AdvisoryObject {
    param(
        [string]$Package = 'domutils',
        [string]$GhsaId = 'GHSA-42h4-gpjh-8xhf',
        [string]$Severity = 'high',
        [string]$Title = 'Test advisory',
        [string]$Url = ''
    )
    $resolvedUrl = if ($PSBoundParameters.ContainsKey('Url')) { $Url } else { "https://github.com/advisories/$GhsaId" }
    return [pscustomobject]@{
        name       = $Package
        dependency = $Package
        title      = $Title
        url        = $resolvedUrl
        severity   = $Severity
        range      = '<=4.0.2'
    }
}

function New-AuditReport {
    param([Parameter(Mandatory)][hashtable]$Vulnerabilities)
    $json = ConvertTo-Json -InputObject @{
        auditReportVersion = 2
        vulnerabilities    = $Vulnerabilities
    } -Depth 10
    return $json | ConvertFrom-Json
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
$checkedInListPath = Join-Path $repoRoot '.github' 'known-npm-advisories.json'
$fixturePath = Join-Path $PSScriptRoot 'fixtures' 'website-audit.json'
$websiteFixture = Get-Content -LiteralPath $fixturePath -Raw | ConvertFrom-Json
$beforeEnd = [DateOnly]::Parse('2027-01-31')
$afterEnd = [DateOnly]::Parse('2027-02-01')

Write-Host 'Running npm audit unit tests...'

# ---------------------------------------------------------------------------
# 1. Audit report validation & retry
# ---------------------------------------------------------------------------

Invoke-Test 'Report validation: empty output throws with workspace name' {
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -OutputText '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'Report validation: unreadable text throws with workspace name' {
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -OutputText 'npm ERR! network timeout' -Workspace 'website'
    } 'website'
}

Invoke-Test 'Report validation: malformed JSON throws with workspace name' {
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -OutputText '{ not valid json' -Workspace 'website'
    } 'website'
}

Invoke-Test 'Report validation: npm error object throws with workspace name' {
    $errorJson = '{"error":{"code":"ENOTFOUND","summary":"request to registry failed","detail":""}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -OutputText $errorJson -Workspace 'src/NimBus.WebApp/ClientApp'
    } 'src/NimBus\.WebApp/ClientApp'
}

Invoke-Test 'Report validation: JSON without vulnerabilities property throws with workspace name' {
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -OutputText '{"auditReportVersion":2}' -Workspace 'website'
    } 'website'
}

Invoke-Test 'Report validation: valid empty report stays green' {
    $valid = ConvertFrom-NpmAuditOutput -OutputText '{"auditReportVersion":2,"vulnerabilities":{}}' -Workspace 'website'
    Assert-True (Test-ValidNpmAuditReport -Report $valid) 'Expected empty vulnerabilities report to be valid.'
    $res = Resolve-NpmAuditFindings -Report $valid -Workspace 'website' -KnownAdvisories @() -TodayUtc $beforeEnd
    Assert-True $res.IsValidReport 'Expected IsValidReport to be true.'
    Assert-Equal 0 $res.Outstanding.Count 'Outstanding count'
    Assert-Equal 0 $res.Known.Count 'Known count'
    Assert-Equal 'none' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity'
}

Invoke-Test 'Retry: succeeds when second attempt returns a valid report' {
    $script:attempt = 0
    $report = Invoke-NpmAuditWithRetry -Workspace 'website' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
        $script:attempt++
        if ($script:attempt -eq 1) { return 'npm ERR! ECONNRESET' }
        return '{"auditReportVersion":2,"vulnerabilities":{}}'
    }
    Assert-Equal 2 $script:attempt 'Attempt count'
    Assert-True (Test-ValidNpmAuditReport -Report $report) 'Expected valid report on second attempt.'
}

Invoke-Test 'Retry: fails after retry and names the workspace' {
    $script:attempt = 0
    Assert-Throws {
        Invoke-NpmAuditWithRetry -Workspace 'samples/CrmErpDemo/Crm.Web' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
            $script:attempt++
            return '{"error":{"code":"E503","summary":"Service Unavailable"}}'
        }
    } 'samples/CrmErpDemo/Crm\.Web'
    Assert-Equal 2 $script:attempt 'Should retry once before throwing.'
}

# ---------------------------------------------------------------------------
# 2. Checked-in list & real website fixture
# ---------------------------------------------------------------------------

Invoke-Test 'Checked-in known-npm-advisories.json parses cleanly and passes website fixture on 2027-01-31' {
    $checkedIn = Import-KnownNpmAdvisories -Path $checkedInListPath
    Assert-Equal 6 $checkedIn.Count 'Checked-in list must have exactly 6 entries'
    $res = Resolve-NpmAuditFindings -Report $websiteFixture -Workspace 'website' -KnownAdvisories $checkedIn -TodayUtc $beforeEnd
    Assert-True $res.IsValidReport 'Fixture must be a valid report.'
    Assert-Equal 0 $res.Outstanding.Count 'Outstanding count'
    Assert-Equal 34 $res.Known.Count 'Known count (domutils + 33 dependents)'
    Assert-Equal 'none' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity'
    Assert-Equal 0 $res.ExpiredEntries.Count 'Expired count'
    $unused = Get-UnusedKnownAdvisories -KnownAdvisories $checkedIn -WorkspaceResults @($res)
    Assert-Equal 0 $unused.Count 'Unused count'

    $md = Format-NpmAuditMarkdown -Before $res.Known -Resolved @() -Outstanding $res.Outstanding -Known $res.Known -ExpiredEntries $res.ExpiredEntries -UnusedEntries $unused
    Assert-True ($md -match 'GHSA-42h4-gpjh-8xhf') 'Markdown must include known advisory ID.'
    Assert-True ($md -match '2027-01-31') 'Markdown must include end date.'
    Assert-True ($md -match 'adapter\.isTag is not a function') 'Markdown must include reason.'
}

Invoke-Test 'Real website fixture: date 2027-02-01 expires all six entries and turns red' {
    $known = New-SixDomutilsKnownEntries
    $res = Resolve-NpmAuditFindings -Report $websiteFixture -Workspace 'website' -KnownAdvisories $known -TodayUtc $afterEnd
    Assert-Equal 34 $res.Outstanding.Count 'All 34 findings must count once expired'
    Assert-Equal 0 $res.Known.Count 'Zero findings may be known once expired'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity must be high'
    Assert-Equal 6 $res.ExpiredEntries.Count 'All 6 expired entries must be reported'

    $md = Format-NpmAuditMarkdown -Before $res.Outstanding -Resolved @() -Outstanding $res.Outstanding -Known $res.Known -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match 'expired') 'Markdown must state that entries have expired.'
    Assert-True ($md -match 'GHSA-42h4-gpjh-8xhf') 'Markdown must list expired advisory ID.'
}

Invoke-Test 'Seventh domutils advisory counts with its own severity' {
    $known = New-SixDomutilsKnownEntries
    $copy = ($websiteFixture | ConvertTo-Json -Depth 10) | ConvertFrom-Json
    $extra = New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-9999-aaaa-bbbb' -Severity 'moderate' -Title 'Seventh domutils issue'
    $copy.vulnerabilities.domutils.via = @($copy.vulnerabilities.domutils.via) + @($extra)

    $res = Resolve-NpmAuditFindings -Report $copy -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 34 $res.Outstanding.Count 'All 34 findings reach the unlisted 7th advisory'
    Assert-Equal 0 $res.Known.Count 'None known when 7th advisory is unlisted'
    Assert-Equal 'moderate' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Severity must come from unlisted 7th advisory (moderate), not known high'
}

Invoke-Test 'Same advisory in another package counts' {
    $known = New-SixDomutilsKnownEntries
    $report = New-AuditReport @{
        'other-pkg' = @{
            name = 'other-pkg'; severity = 'high'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'other-pkg' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Other package must count'
    Assert-Equal 0 $res.Known.Count 'Other package must not be known'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Severity'
}

Invoke-Test 'Same advisory in another workspace counts' {
    $known = New-SixDomutilsKnownEntries
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'src/NimBus.WebApp/ClientApp' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Different workspace must count'
    Assert-Equal 0 $res.Known.Count 'Different workspace must not be known'
}

# ---------------------------------------------------------------------------
# 3. Parent with unlisted cause, severity rules, cycles, and malformed findings
# ---------------------------------------------------------------------------

Invoke-Test 'Parent reaching both known high and unlisted moderate counts as moderate' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
        'other-leaf' = @{
            name = 'other-leaf'; severity = 'moderate'; isDirect = $false; range = '<1.0.0'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'other-leaf' -GhsaId 'GHSA-1111-2222-3333' -Severity 'moderate')
        }
        'parent' = @{
            name = 'parent'; severity = 'high'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @('domutils', 'other-leaf')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Known.Count 'domutils itself is known'
    Assert-Equal 'domutils' $res.Known[0].Name 'Known finding name'
    Assert-Equal 2 $res.Outstanding.Count 'parent and other-leaf count'
    $parent = $res.Outstanding | Where-Object { $_.Name -eq 'parent' }
    Assert-True ($null -ne $parent) 'parent must be outstanding'
    Assert-Equal 'moderate' $parent.Severity 'parent severity must be the unlisted cause (moderate), not known high'
    Assert-Equal 'moderate' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Overall max severity is moderate'
}

Invoke-Test 'Parent with its own unlisted advisory plus known dependency counts with own unlisted severity' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'critical'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'critical')
        }
        'parent' = @{
            name = 'parent'; severity = 'critical'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @('domutils', (New-AdvisoryObject -Package 'parent' -GhsaId 'GHSA-7777-8888-9999' -Severity 'low'))
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Known.Count 'domutils is known'
    Assert-Equal 1 $res.Outstanding.Count 'parent counts'
    Assert-Equal 'low' $res.Outstanding[0].Severity 'parent severity must be its own unlisted low, not known critical'
}

Invoke-Test 'Parent reaching multiple unlisted advisories gets the highest unlisted severity' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'critical'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'critical')
        }
        'low-leaf' = @{
            name = 'low-leaf'; severity = 'low'; isDirect = $false; range = '*'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'low-leaf' -GhsaId 'GHSA-1111-2222-3333' -Severity 'low')
        }
        'high-leaf' = @{
            name = 'high-leaf'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'high-leaf' -GhsaId 'GHSA-4444-5555-6666' -Severity 'high')
        }
        'parent' = @{
            name = 'parent'; severity = 'critical'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @('domutils', 'low-leaf', 'high-leaf')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    $parent = $res.Outstanding | Where-Object { $_.Name -eq 'parent' }
    Assert-Equal 'high' $parent.Severity 'parent severity must be highest unlisted (high), not known critical'
}

Invoke-Test 'Advisory whose package name mismatches vulnerability key counts' {
    $known = New-SixDomutilsKnownEntries
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'different-pkg' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Mismatched advisory name must count'
    Assert-Equal 0 $res.Known.Count 'Must not be exempted'
}

Invoke-Test 'Unreadable severity on an unlisted advisory counts as high' {
    $report = New-AuditReport @{
        'mystery' = @{
            name = 'mystery'; severity = 'low'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @([pscustomobject]@{
                name = 'mystery'; title = 'Missing sev'; url = 'https://github.com/advisories/GHSA-1111-2222-3333'; severity = 'weird-level'
            })
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories @() -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Must count'
    Assert-Equal 'high' $res.Outstanding[0].Severity 'Unreadable severity must default to high'
}

Invoke-Test 'Cycle with mixed causes: both members count with unlisted severity in both orders' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')

    foreach ($order in @('AB', 'BA')) {
        $vulns = [ordered]@{}
        if ($order -eq 'AB') {
            $vulns['alpha'] = @{
                name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
                via = @('beta', (New-AdvisoryObject -Package 'alpha' -GhsaId 'GHSA-1111-2222-3333' -Severity 'moderate'))
            }
            $vulns['beta'] = @{
                name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
                via = @('alpha', 'domutils')
            }
        }
        else {
            $vulns['beta'] = @{
                name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
                via = @('alpha', 'domutils')
            }
            $vulns['alpha'] = @{
                name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
                via = @('beta', (New-AdvisoryObject -Package 'alpha' -GhsaId 'GHSA-1111-2222-3333' -Severity 'moderate'))
            }
        }
        $vulns['domutils'] = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }

        $report = (@{ auditReportVersion = 2; vulnerabilities = $vulns } | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
        Assert-Equal 1 $res.Known.Count "Order ${order}: domutils is known"
        Assert-Equal 2 $res.Outstanding.Count "Order ${order}: both alpha and beta must count"
        foreach ($name in @('alpha', 'beta')) {
            $f = $res.Outstanding | Where-Object { $_.Name -eq $name }
            Assert-True ($null -ne $f) "Order ${order}: $name must be outstanding"
            Assert-Equal 'moderate' $f.Severity "Order ${order}: $name severity must be moderate"
        }
    }
}

Invoke-Test 'Cycle reaching only known advisories: both members are known in both orders' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')

    foreach ($order in @('AB', 'BA')) {
        $vulns = [ordered]@{}
        if ($order -eq 'AB') {
            $vulns['alpha'] = @{ name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('beta') }
            $vulns['beta'] = @{ name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('alpha', 'domutils') }
        }
        else {
            $vulns['beta'] = @{ name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('alpha', 'domutils') }
            $vulns['alpha'] = @{ name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('beta') }
        }
        $vulns['domutils'] = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }

        $report = (@{ auditReportVersion = 2; vulnerabilities = $vulns } | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
        Assert-Equal 0 $res.Outstanding.Count "Order ${order}: none outstanding"
        Assert-Equal 3 $res.Known.Count "Order ${order}: alpha, beta, domutils all known"
    }
}

Invoke-Test 'Pure cycle with no advisories counts both members in both orders' {
    foreach ($order in @('AB', 'BA')) {
        $vulns = [ordered]@{}
        if ($order -eq 'AB') {
            $vulns['alpha'] = @{ name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('beta') }
            $vulns['beta'] = @{ name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('alpha') }
        }
        else {
            $vulns['beta'] = @{ name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('alpha') }
            $vulns['alpha'] = @{ name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('beta') }
        }
        $report = (@{ auditReportVersion = 2; vulnerabilities = $vulns } | ConvertTo-Json -Depth 10) | ConvertFrom-Json
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories @() -TodayUtc $beforeEnd
        Assert-Equal 2 $res.Outstanding.Count "Order ${order}: pure cycle must count both members"
        Assert-Equal 0 $res.Known.Count "Order ${order}: pure cycle cannot be known"
    }
}

Invoke-Test 'Advisory without a GHSA id counts' {
    $known = New-SixDomutilsKnownEntries
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -Severity 'high' -Url 'https://npmjs.com/advisories/12345')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Advisory without GHSA id must count'
    Assert-Equal 0 $res.Known.Count 'Must not be exempted'
}

Invoke-Test 'Advisory missing a required field (name or severity) counts as high' {
    $known = New-SixDomutilsKnownEntries
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'low'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @([pscustomobject]@{
                url = 'https://github.com/advisories/GHSA-42h4-gpjh-8xhf'; title = 'Missing name and severity'
            })
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Missing field must count'
    Assert-Equal 'high' $res.Outstanding[0].Severity 'Missing severity must count as high'
}

Invoke-Test 'via name not in the report counts' {
    $known = New-SixDomutilsKnownEntries
    $report = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
        'parent' = @{
            name = 'parent'; severity = 'high'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @('domutils', 'ghost-package')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Known.Count 'domutils is known'
    Assert-Equal 1 $res.Outstanding.Count 'parent with missing via target must count'
    Assert-Equal 'parent' $res.Outstanding[0].Name 'parent must be outstanding'
}

# ---------------------------------------------------------------------------
# 4. Unused entry reporting
# ---------------------------------------------------------------------------

Invoke-Test 'Unused entry reported after valid audit report' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')
    $emptyReport = New-AuditReport @{}
    $res = Resolve-NpmAuditFindings -Report $emptyReport -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    $unused = Get-UnusedKnownAdvisories -KnownAdvisories $known -WorkspaceResults @($res)
    Assert-Equal 1 $unused.Count 'Expected 1 unused entry'
    Assert-Equal 'GHSA-42h4-gpjh-8xhf' $unused[0].Advisory 'Unused advisory id'

    $md = Format-NpmAuditMarkdown -Before @() -Resolved @() -Outstanding @() -Known @() -ExpiredEntries @() -UnusedEntries $unused
    Assert-True ($md -match 'remove this entry') 'Markdown must tell user to remove this entry'
    Assert-True ($md -match 'GHSA-42h4-gpjh-8xhf') 'Markdown must name the unused advisory'
}

Invoke-Test 'No unused message without a valid audit report' {
    $known = @(New-KnownEntry -Advisory 'GHSA-42h4-gpjh-8xhf' -Package 'domutils' -Workspace 'website')
    $resNull = Resolve-NpmAuditFindings -Report $null -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-True (-not $resNull.IsValidReport) 'Null report must have IsValidReport = false'
    $unused = Get-UnusedKnownAdvisories -KnownAdvisories $known -WorkspaceResults @($resNull)
    Assert-Equal 0 $unused.Count 'Must not report unused entries without a valid report'

    $errReport = '{"error":{"code":"ENOTFOUND","summary":"offline"}}' | ConvertFrom-Json
    $resErr = Resolve-NpmAuditFindings -Report $errReport -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-True (-not $resErr.IsValidReport) 'Error report must have IsValidReport = false'
    $unusedErr = Get-UnusedKnownAdvisories -KnownAdvisories $known -WorkspaceResults @($resErr)
    Assert-Equal 0 $unusedErr.Count 'Must not report unused entries for an error report'
}

# ---------------------------------------------------------------------------
# 5. Broken known-advisories list validation (must always throw / fail red)
# ---------------------------------------------------------------------------

Invoke-Test 'Broken list: unreadable/missing file throws' {
    Assert-Throws {
        Import-KnownNpmAdvisories -Path (Join-Path $PSScriptRoot 'does-not-exist-known.json')
    }
}

Invoke-Test 'Broken list: corrupt JSON throws' {
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{ invalid json'
    }
}

Invoke-Test 'Broken list: non-array root throws' {
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '{"advisory":"GHSA-42h4-gpjh-8xhf"}'
    }
}

foreach ($requiredField in @('advisory', 'package', 'workspace', 'reason', 'expires')) {
    Invoke-Test "Broken list: missing required field '$requiredField' throws" {
        $entry = @{
            advisory  = 'GHSA-42h4-gpjh-8xhf'
            package   = 'domutils'
            workspace = 'website'
            reason    = 'Build-time only.'
            expires   = '2027-01-31'
        }
        $entry.Remove($requiredField)
        $json = ConvertTo-Json -InputObject @($entry) -Depth 4
        Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
    }
}

Invoke-Test 'Broken list: blank field value throws' {
    $json = ConvertTo-Json -InputObject @(@{
        advisory  = 'GHSA-42h4-gpjh-8xhf'
        package   = 'domutils'
        workspace = 'website'
        reason    = '   '
        expires   = '2027-01-31'
    }) -Depth 4
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
}

Invoke-Test 'Broken list: unknown field throws' {
    $json = ConvertTo-Json -InputObject @(@{
        advisory  = 'GHSA-42h4-gpjh-8xhf'
        package   = 'domutils'
        workspace = 'website'
        reason    = 'Build-time only.'
        expires   = '2027-01-31'
        extra     = 'not-allowed'
    }) -Depth 4
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
}

Invoke-Test 'Broken list: duplicate entry throws' {
    $e = @{
        advisory  = 'GHSA-42h4-gpjh-8xhf'
        package   = 'domutils'
        workspace = 'website'
        reason    = 'Build-time only.'
        expires   = '2027-01-31'
    }
    $json = ConvertTo-Json -InputObject @($e, $e) -Depth 4
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
}

foreach ($badDate in @('2027-02-30', '2027-13-01', '2027-1-31', 'not-a-date', '2027-01-31T00:00:00Z')) {
    Invoke-Test "Broken list: invalid date '$badDate' throws" {
        $json = ConvertTo-Json -InputObject @(@{
            advisory  = 'GHSA-42h4-gpjh-8xhf'
            package   = 'domutils'
            workspace = 'website'
            reason    = 'Build-time only.'
            expires   = $badDate
        }) -Depth 4
        Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
    }
}

Invoke-Test 'Broken list: non-GHSA advisory id throws' {
    $json = ConvertTo-Json -InputObject @(@{
        advisory  = 'CVE-2026-12345'
        package   = 'domutils'
        workspace = 'website'
        reason    = 'Build-time only.'
        expires   = '2027-01-31'
    }) -Depth 4
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
}

Invoke-Test 'Broken list: wildcard in package or workspace throws' {
    foreach ($field in @('package', 'workspace')) {
        $entry = @{
            advisory  = 'GHSA-42h4-gpjh-8xhf'
            package   = 'domutils'
            workspace = 'website'
            reason    = 'Build-time only.'
            expires   = '2027-01-31'
        }
        $entry[$field] = '*'
        $json = ConvertTo-Json -InputObject @($entry) -Depth 4
        Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
    }
}

Invoke-Test 'Valid empty list [] is allowed' {
    $list = ConvertFrom-KnownNpmAdvisoriesJson -Json '[]'
    Assert-Equal 0 $list.Count 'Empty list should parse as 0 entries'
}

Write-Host ''
Write-Host "Results: $script:Passed passed, $script:Failed failed."
if ($script:Failed -gt 0) {
    exit 1
}
exit 0
