#Requires -Version 7.2
<#
.SYNOPSIS
    Zero-dependency unit tests for NpmAudit.Core.ps1 (report validation, retry,
    known-advisory schema validation, via-graph traversal, expiry, unused reporting,
    and workflow gate decision).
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
        [string]$Reason = 'Docs portal build only.',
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

function New-AdvisoryObject {
    param(
        [string]$Package = 'domutils',
        [string]$Dependency = '',
        [string]$GhsaId = 'GHSA-42h4-gpjh-8xhf',
        [string]$Severity = 'high',
        [string]$Title = 'Test advisory',
        [string]$Url = ''
    )
    $resolvedUrl = if ($PSBoundParameters.ContainsKey('Url')) { $Url } else { "https://github.com/advisories/$GhsaId" }
    $resolvedDep = if ($PSBoundParameters.ContainsKey('Dependency')) { $Dependency } else { $Package }
    return [pscustomobject]@{
        name       = $Package
        dependency = $resolvedDep
        title      = $Title
        url        = $resolvedUrl
        severity   = $Severity
        range      = '<=4.0.2'
    }
}

function New-AuditReport {
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Vulnerabilities)
    $json = ConvertTo-Json -InputObject @{
        auditReportVersion = 2
        vulnerabilities    = $Vulnerabilities
        metadata           = @{
            vulnerabilities = @{
                total = $Vulnerabilities.Count
            }
        }
    } -Depth 12
    return $json | ConvertFrom-Json -NoEnumerate
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
$checkedInListPath = Join-Path $repoRoot '.github' 'known-npm-advisories.json'
$checkedInKnown = Import-KnownNpmAdvisories -Path $checkedInListPath
$fixturePath = Join-Path $PSScriptRoot 'fixtures' 'website-audit.json'
$websiteFixture = Get-Content -LiteralPath $fixturePath -Raw | ConvertFrom-Json -NoEnumerate
$beforeEnd = [DateOnly]::Parse('2027-01-31')
$afterEnd = [DateOnly]::Parse('2027-02-01')

Write-Host 'Running npm audit unit tests...'

# ---------------------------------------------------------------------------
# 1. Audit report validation (B2, B3, S4) & retry
# ---------------------------------------------------------------------------

Invoke-Test 'B2/B3: empty stdout throws with workspace name' {
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout '' -Stderr 'npm ERR! failed' -Workspace 'website'
    } 'website'
}

Invoke-Test 'B3: stderr containing valid JSON is never parsed as the report' {
    $fake = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout '' -Stderr "npm ERR! Response: $fake" -Workspace 'website'
    } 'website'
}

Invoke-Test 'B3: leading or trailing non-JSON text in stdout is rejected' {
    $valid = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout "npm warn noise`n$valid" -Stderr '' -Workspace 'website'
    } 'website'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout "$valid`nnpm warn trailing" -Stderr '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'B3: valid JSON on stdout succeeds even when stderr has warnings' {
    $valid = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'
    $parsed = ConvertFrom-NpmAuditOutput -Stdout $valid -Stderr 'npm warn deprecated foo' -Workspace 'website'
    Assert-True (Test-ValidNpmAuditReport -Report $parsed) 'Valid stdout with stderr warning must pass.'
}

Invoke-Test 'B2: vulnerabilities as singleton object array [{}] is rejected' {
    $bad = '{"auditReportVersion":2,"vulnerabilities":[{}],"metadata":{"vulnerabilities":{"total":0}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $bad -Stderr '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'B2: auditReportVersion other than 2 is rejected' {
    $bad = '{"auditReportVersion":1,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $bad -Stderr '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'B2: metadata.vulnerabilities.total mismatch is rejected' {
    $bad = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":1}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $bad -Stderr '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'B2: missing metadata.vulnerabilities.total is rejected' {
    $bad = '{"auditReportVersion":2,"vulnerabilities":{}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $bad -Stderr '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'S4: npm error object alongside valid-looking vulnerabilities map is rejected' {
    $bad = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}},"error":{"code":"E503","summary":"unavailable"}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $bad -Stderr '' -Workspace 'src/NimBus.WebApp/ClientApp'
    } 'src/NimBus\.WebApp/ClientApp'
}

Invoke-Test 'Valid empty report stays green' {
    $valid = ConvertFrom-NpmAuditOutput -Stdout '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}' -Stderr '' -Workspace 'website'
    Assert-True (Test-ValidNpmAuditReport -Report $valid) 'Expected empty vulnerabilities report to be valid.'
    $res = Resolve-NpmAuditFindings -Report $valid -Workspace 'website' -KnownAdvisories @() -TodayUtc $beforeEnd
    Assert-True $res.IsValidReport 'Expected IsValidReport to be true.'
    Assert-Equal 0 $res.Outstanding.Count 'Outstanding count'
    Assert-Equal 0 $res.Known.Count 'Known count'
    Assert-Equal 'none' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity'
}

Invoke-Test 'Retry: succeeds when second attempt returns a valid report (exit 0 or 1)' {
    $script:attempt = 0
    $report = Invoke-NpmAuditWithRetry -Workspace 'website' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
        $script:attempt++
        if ($script:attempt -eq 1) { return [pscustomobject]@{ Stdout = ''; Stderr = 'npm ERR! ECONNRESET'; ExitCode = 1 } }
        return [pscustomobject]@{ Stdout = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'; Stderr = ''; ExitCode = 0 }
    }
    Assert-Equal 2 $script:attempt 'Attempt count'
    Assert-True (Test-ValidNpmAuditReport -Report $report) 'Expected valid report on second attempt.'

    $report1 = Invoke-NpmAuditWithRetry -Workspace 'website' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
        return [pscustomobject]@{ Stdout = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'; Stderr = ''; ExitCode = 1 }
    }
    Assert-True (Test-ValidNpmAuditReport -Report $report1) 'Exit code 1 must be accepted.'
}

Invoke-Test 'Retry: unexpected exit code (e.g. 137) retries and fails naming workspace even with valid JSON' {
    $script:attempt = 0
    Assert-Throws {
        Invoke-NpmAuditWithRetry -Workspace 'website' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
            $script:attempt++
            return [pscustomobject]@{ Stdout = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'; Stderr = 'Killed'; ExitCode = 137 }
        }
    } 'website'
    Assert-Equal 2 $script:attempt 'Should retry once on unexpected exit code.'
}

Invoke-Test 'Retry: warnings on stderr with valid stdout succeed; empty stdout with JSON on stderr fails' {
    $valid = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"total":0}}}'
    $ok = Invoke-NpmAuditWithRetry -Workspace 'website' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
        return [pscustomobject]@{ Stdout = $valid; Stderr = 'npm warn deprecated something'; ExitCode = 0 }
    }
    Assert-True (Test-ValidNpmAuditReport -Report $ok) 'Warnings on stderr with valid stdout must succeed.'

    $script:attempt = 0
    Assert-Throws {
        Invoke-NpmAuditWithRetry -Workspace 'website' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
            $script:attempt++
            return [pscustomobject]@{ Stdout = ''; Stderr = "npm ERR! Response: $valid"; ExitCode = 1 }
        }
    } 'website'
    Assert-Equal 2 $script:attempt 'Empty stdout with JSON on stderr must retry then throw.'
}

Invoke-Test 'Retry: fails after retry and names the workspace' {
    $script:attempt = 0
    Assert-Throws {
        Invoke-NpmAuditWithRetry -Workspace 'samples/CrmErpDemo/Crm.Web' -MaxAttempts 2 -RetryDelaySeconds 0 -Runner {
            $script:attempt++
            return [pscustomobject]@{ Stdout = '{"error":{"code":"E503","summary":"Service Unavailable"}}'; Stderr = ''; ExitCode = 1 }
        }
    } 'samples/CrmErpDemo/Crm\.Web'
    Assert-Equal 2 $script:attempt 'Should retry once before throwing.'
}

# ---------------------------------------------------------------------------
# 2. Checked-in list on both boundary dates (S4), B1, S2
# ---------------------------------------------------------------------------

Invoke-Test 'Checked-in list passes real website fixture on 2027-01-31 (all 14 matched, 0 unused)' {
    Assert-Equal 14 $checkedInKnown.Count 'Checked-in list must have exactly 14 entries'
    $res = Resolve-NpmAuditFindings -Report $websiteFixture -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-True $res.IsValidReport 'Fixture must be a valid report.'
    Assert-Equal 0 $res.Outstanding.Count 'Outstanding count'
    Assert-Equal 35 $res.Known.Count 'Known count'
    Assert-Equal 'none' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity'
    Assert-Equal 0 $res.ExpiredEntries.Count 'Expired count'
    $unused = Get-UnusedKnownAdvisories -KnownAdvisories $checkedInKnown -WorkspaceResults @($res)
    Assert-Equal 0 $unused.Count 'Unused count'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries $unused
    Assert-True ($md -match 'Last valid day \(UTC\)') 'Column must be named Last valid day (UTC).'
    Assert-True ($md -match 'GHSA-42h4-gpjh-8xhf') 'Markdown must include known domutils advisory ID.'
    Assert-True ($md -match 'GHSA-8hjf-fpv2-qp3w') 'Markdown must include known html-minifier-terser advisory ID.'
    Assert-True ($md -match 'html-minifier-terser') 'Markdown must include html-minifier-terser package.'
    Assert-True ($md -match '2027-01-31') 'Markdown must include last valid day.'
    Assert-True ($md -match 'adapter\.isTag is not a function') 'Markdown must include reason.'
}

Invoke-Test 'Checked-in list expires all 14 entries on 2027-02-01 and turns red' {
    $res = Resolve-NpmAuditFindings -Report $websiteFixture -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $afterEnd
    Assert-Equal 35 $res.Outstanding.Count 'All 35 findings must count once expired'
    Assert-Equal 0 $res.Known.Count 'Zero findings may be known once expired'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity must be high'
    Assert-Equal 14 $res.ExpiredEntries.Count 'All 14 checked-in entries must expire on 2027-02-01'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match 'expired') 'Markdown must state that entries have expired.'
    foreach ($entry in $checkedInKnown) {
        Assert-True ($md -match [regex]::Escape($entry.Advisory)) "Markdown must list expired advisory $($entry.Advisory)."
    }
}

Invoke-Test 'B1 & S2: seventh moderate domutils advisory gives high (red gate) and still renders matched known entries' {
    $copy = ($websiteFixture | ConvertTo-Json -Depth 12) | ConvertFrom-Json -NoEnumerate
    $extra = New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-9999-aaaa-bbbb' -Severity 'moderate' -Title 'Seventh domutils issue'
    $copy.vulnerabilities.domutils.via = @($copy.vulnerabilities.domutils.via) + @($extra)

    $res = Resolve-NpmAuditFindings -Report $copy -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 34 $res.Outstanding.Count 'All 34 findings reaching domutils must count'
    Assert-Equal 1 $res.Known.Count 'Only html-minifier-terser (not depending on domutils) remains known'
    Assert-Equal 'html-minifier-terser' $res.Known[0].Name 'Remaining known finding must be html-minifier-terser'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Counts with npm reported severity (high), turning gate red'
    Assert-Equal 14 $res.MatchedEntries.Count 'All 14 matched known entries must still be tracked'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding) -NpmOutcome 'success'
    Assert-True (-not $gate.Passed) 'Gate must fail red when seventh moderate domutils advisory appears.'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match '### Known advisories') 'Matched known entries must still appear in report when package counts.'
    Assert-True ($md -match 'GHSA-42h4-gpjh-8xhf') 'Matched known advisory ID must appear.'
    Assert-True ($md -match '2027-01-31') 'Matched known advisory end date must appear.'
}

Invoke-Test 'B1 & S2: ninth moderate html-minifier-terser advisory gives high (red gate) and still renders matched known entries' {
    $copy = ($websiteFixture | ConvertTo-Json -Depth 12) | ConvertFrom-Json -NoEnumerate
    $extra = New-AdvisoryObject -Package 'html-minifier-terser' -GhsaId 'GHSA-9999-cccc-dddd' -Severity 'moderate' -Title 'Ninth html-minifier-terser issue'
    $copy.vulnerabilities.'html-minifier-terser'.via = @($copy.vulnerabilities.'html-minifier-terser'.via) + @($extra)

    $res = Resolve-NpmAuditFindings -Report $copy -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 18 $res.Outstanding.Count 'All 18 findings reaching html-minifier-terser must count'
    Assert-Equal 17 $res.Known.Count 'The 17 domutils-only findings remain known'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Counts with npm reported severity (high), turning gate red'
    Assert-Equal 14 $res.MatchedEntries.Count 'All 14 matched known entries must still be tracked'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding) -NpmOutcome 'success'
    Assert-True (-not $gate.Passed) 'Gate must fail red when ninth moderate html-minifier-terser advisory appears.'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match '### Known advisories') 'Matched known entries must still appear in report when package counts.'
    Assert-True ($md -match 'GHSA-8hjf-fpv2-qp3w') 'Matched known html-minifier-terser advisory ID must appear.'
    Assert-True ($md -match '2027-01-31') 'Matched known advisory end date must appear.'
}

Invoke-Test 'B1 & S2: unlisted advisories on both domutils and html-minifier-terser leave 35 outstanding, 0 known, and render all 14 matched entries' {
    $copy = ($websiteFixture | ConvertTo-Json -Depth 12) | ConvertFrom-Json -NoEnumerate
    $extraDom = New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-9999-aaaa-bbbb' -Severity 'moderate' -Title 'Seventh domutils issue'
    $extraHmt = New-AdvisoryObject -Package 'html-minifier-terser' -GhsaId 'GHSA-9999-cccc-dddd' -Severity 'moderate' -Title 'Ninth html-minifier-terser issue'
    $copy.vulnerabilities.domutils.via = @($copy.vulnerabilities.domutils.via) + @($extraDom)
    $copy.vulnerabilities.'html-minifier-terser'.via = @($copy.vulnerabilities.'html-minifier-terser'.via) + @($extraHmt)

    $res = Resolve-NpmAuditFindings -Report $copy -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 35 $res.Outstanding.Count 'All 35 findings must count when both packages carry unlisted advisories'
    Assert-Equal 0 $res.Known.Count 'Zero findings may be known when both packages carry unlisted advisories'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Counts with npm reported severity (high), turning gate red'
    Assert-Equal 14 $res.MatchedEntries.Count 'All 14 matched known entries must still be tracked'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding) -NpmOutcome 'success'
    Assert-True (-not $gate.Passed) 'Gate must fail red when unlisted advisories appear on both packages.'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match '### Known advisories') 'Known advisories table must still appear when zero findings are known.'
    Assert-True ($md -match '2027-01-31') 'Matched known advisory end date must appear.'
    foreach ($entry in $checkedInKnown) {
        Assert-True ($md -match [regex]::Escape($entry.Advisory)) "Markdown must display matched known advisory $($entry.Advisory) when zero findings are known."
    }
}

Invoke-Test 'B1: standalone unlisted moderate finding stays moderate under Needs a human' {
    $report = New-AuditReport @{
        'other-pkg' = @{
            name = 'other-pkg'; severity = 'moderate'; isDirect = $true; range = '<1.0.0'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'other-pkg' -GhsaId 'GHSA-1111-2222-3333' -Severity 'moderate')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $res.Outstanding.Count 'Must count'
    Assert-Equal 'moderate' $res.Outstanding[0].Severity 'Keeps npm reported moderate severity'
    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding) -NpmOutcome 'success'
    Assert-True $gate.Passed 'General high threshold remains unchanged for standalone moderate findings.'
}

Invoke-Test 'Same advisory in another package or workspace counts (including case mismatch)' {
    $otherPkg = New-AuditReport @{
        'other-pkg' = @{
            name = 'other-pkg'; severity = 'high'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'other-pkg' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
    }
    $r1 = Resolve-NpmAuditFindings -Report $otherPkg -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r1.Outstanding.Count 'Other package must count'

    $samePkg = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
    }
    $r2 = Resolve-NpmAuditFindings -Report $samePkg -Workspace 'src/NimBus.WebApp/ClientApp' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r2.Outstanding.Count 'Other workspace must count'

    $r3 = Resolve-NpmAuditFindings -Report $samePkg -Workspace 'Website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r3.Outstanding.Count 'Case-mismatched workspace must count'

    $upperPkg = New-AuditReport @{
        'DomUtils' = @{
            name = 'DomUtils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'DomUtils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
    }
    $r4 = Resolve-NpmAuditFindings -Report $upperPkg -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r4.Outstanding.Count 'Case-mismatched package must count'
}

# ---------------------------------------------------------------------------
# 3. Identity, malformed fields (B4, S4), and cycles / dead branches (B5)
# ---------------------------------------------------------------------------

Invoke-Test 'B4: ordinal identity check rejects other name or soft hyphen on node.name, advisory.name, and advisory.dependency' {
    $softHyphen = "dom$([char]0x00AD)utils"
    foreach ($badName in @('another-package', $softHyphen)) {
        $rNode = Resolve-NpmAuditFindings -Report (New-AuditReport @{
            'domutils' = @{
                name = $badName; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
                via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
            }
        }) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 1 $rNode.Outstanding.Count "node.name='$badName' must count"

        $rAdvName = Resolve-NpmAuditFindings -Report (New-AuditReport @{
            'domutils' = @{
                name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
                via = @(New-AdvisoryObject -Package $badName -Dependency 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
            }
        }) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 1 $rAdvName.Outstanding.Count "advisory.name='$badName' must count"

        $rAdvDep = Resolve-NpmAuditFindings -Report (New-AuditReport @{
            'domutils' = @{
                name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
                via = @(New-AdvisoryObject -Package 'domutils' -Dependency $badName -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
            }
        }) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 1 $rAdvDep.Outstanding.Count "advisory.dependency='$badName' must count"
    }
}

Invoke-Test 'B4: scalar via, nested singleton array via, singleton array name, and trailing newline GHSA URL all count' {
    $scalarViaJson = '{"auditReportVersion":2,"vulnerabilities":{"domutils":{"name":"domutils","severity":"high","isDirect":false,"range":"<=4.0.2","fixAvailable":false,"via":{"name":"domutils","dependency":"domutils","title":"t","url":"https://github.com/advisories/GHSA-42h4-gpjh-8xhf","severity":"high"}}},"metadata":{"vulnerabilities":{"total":1}}}'
    $r1 = Resolve-NpmAuditFindings -Report ($scalarViaJson | ConvertFrom-Json -NoEnumerate) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r1.Outstanding.Count 'Scalar via must count'

    $nestedViaJson = '{"auditReportVersion":2,"vulnerabilities":{"domutils":{"name":"domutils","severity":"high","isDirect":false,"range":"<=4.0.2","fixAvailable":false,"via":[[{"name":"domutils","dependency":"domutils","title":"t","url":"https://github.com/advisories/GHSA-42h4-gpjh-8xhf","severity":"high"}]]}},"metadata":{"vulnerabilities":{"total":1}}}'
    $r2 = Resolve-NpmAuditFindings -Report ($nestedViaJson | ConvertFrom-Json -NoEnumerate) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r2.Outstanding.Count 'Nested singleton array via must count'

    $arrayNameJson = '{"auditReportVersion":2,"vulnerabilities":{"domutils":{"name":"domutils","severity":"high","isDirect":false,"range":"<=4.0.2","fixAvailable":false,"via":[{"name":["domutils"],"dependency":"domutils","title":"t","url":"https://github.com/advisories/GHSA-42h4-gpjh-8xhf","severity":"high"}]}},"metadata":{"vulnerabilities":{"total":1}}}'
    $r3 = Resolve-NpmAuditFindings -Report ($arrayNameJson | ConvertFrom-Json -NoEnumerate) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r3.Outstanding.Count 'Singleton array advisory.name must count'

    $newlineUrlJson = '{"auditReportVersion":2,"vulnerabilities":{"domutils":{"name":"domutils","severity":"high","isDirect":false,"range":"<=4.0.2","fixAvailable":false,"via":[{"name":"domutils","dependency":"domutils","title":"t","url":"https://github.com/advisories/GHSA-42h4-gpjh-8xhf\n","severity":"high"}]}},"metadata":{"vulnerabilities":{"total":1}}}'
    $r4 = Resolve-NpmAuditFindings -Report ($newlineUrlJson | ConvertFrom-Json -NoEnumerate) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r4.Outstanding.Count 'GHSA URL ending in newline must count'
}

Invoke-Test 'S4: each malformed or missing advisory field alone counts' {
    foreach ($field in @('name', 'dependency', 'url', 'severity')) {
        $adv = [ordered]@{
            name       = 'domutils'
            dependency = 'domutils'
            title      = 'Test'
            url        = 'https://github.com/advisories/GHSA-42h4-gpjh-8xhf'
            severity   = 'high'
        }
        $adv.Remove($field)
        $report = New-AuditReport @{
            'domutils' = @{
                name = 'domutils'; severity = 'low'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
                via = @([pscustomobject]$adv)
            }
        }
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 1 $res.Outstanding.Count "Missing advisory.$field alone must count"
        Assert-Equal 0 $res.Known.Count "Missing advisory.$field alone must not be known"
        Assert-Equal 'low' $res.Outstanding[0].Severity "Missing advisory.$field keeps npm package severity (low)"
    }

    $noPkgSev = New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'unknown-sev'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-9999-aaaa-bbbb' -Severity 'moderate')
        }
    }
    $resNoPkgSev = Resolve-NpmAuditFindings -Report $noPkgSev -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $resNoPkgSev.Outstanding.Count 'Unreadable package severity must count'
    Assert-Equal 'high' $resNoPkgSev.Outstanding[0].Severity 'Unreadable package severity defaults to high'
}

Invoke-Test 'B5: known branch cannot mask an unresolved cycle (parent -> [domutils, a], a <-> b)' {
    foreach ($order in @('parentFirst', 'cycleFirst')) {
        $vulns = [ordered]@{}
        $dom = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
        $a = @{ name = 'a'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('b') }
        $b = @{ name = 'b'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('a') }
        $parent = @{ name = 'parent'; severity = 'high'; isDirect = $true; range = '*'; fixAvailable = $false; via = @('domutils', 'a') }

        if ($order -eq 'parentFirst') {
            $vulns['parent'] = $parent; $vulns['domutils'] = $dom; $vulns['a'] = $a; $vulns['b'] = $b
        }
        else {
            $vulns['a'] = $a; $vulns['b'] = $b; $vulns['domutils'] = $dom; $vulns['parent'] = $parent
        }

        $report = New-AuditReport $vulns
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 1 $res.Known.Count "Order ${order}: only domutils is known"
        Assert-Equal 'domutils' $res.Known[0].Name "Order ${order}: known finding name"
        Assert-Equal 3 $res.Outstanding.Count "Order ${order}: parent, a, and b must all count"
        $outNames = @($res.Outstanding | ForEach-Object { $_.Name } | Sort-Object) -join ','
        Assert-Equal 'a,b,parent' $outNames "Order ${order}: outstanding names"
    }
}

Invoke-Test 'Cycle with mixed causes: both members count with npm severity in both orders' {
    foreach ($order in @('AB', 'BA')) {
        $vulns = [ordered]@{}
        $alpha = @{
            name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
            via = @('beta', (New-AdvisoryObject -Package 'alpha' -GhsaId 'GHSA-1111-2222-3333' -Severity 'moderate'))
        }
        $beta = @{
            name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false
            via = @('alpha', 'domutils')
        }
        if ($order -eq 'AB') { $vulns['alpha'] = $alpha; $vulns['beta'] = $beta }
        else { $vulns['beta'] = $beta; $vulns['alpha'] = $alpha }
        $vulns['domutils'] = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }

        $report = New-AuditReport $vulns
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 1 $res.Known.Count "Order ${order}: domutils is known"
        Assert-Equal 2 $res.Outstanding.Count "Order ${order}: both alpha and beta count"
        Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) "Order ${order}: npm reported high severity preserved"
    }
}

Invoke-Test 'Cycle reaching only known advisories: both members are known in both orders' {
    foreach ($order in @('AB', 'BA')) {
        $vulns = [ordered]@{}
        $alpha = @{ name = 'alpha'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('beta') }
        $beta = @{ name = 'beta'; severity = 'high'; isDirect = $false; range = '*'; fixAvailable = $false; via = @('alpha', 'domutils') }
        if ($order -eq 'AB') { $vulns['alpha'] = $alpha; $vulns['beta'] = $beta }
        else { $vulns['beta'] = $beta; $vulns['alpha'] = $alpha }
        $vulns['domutils'] = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }

        $report = New-AuditReport $vulns
        $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
        Assert-Equal 0 $res.Outstanding.Count "Order ${order}: none outstanding"
        Assert-Equal 3 $res.Known.Count "Order ${order}: alpha, beta, domutils all known"
    }
}

Invoke-Test 'Advisory without a GHSA id or dangling via name counts' {
    $r1 = Resolve-NpmAuditFindings -Report (New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -Severity 'high' -Url 'https://npmjs.com/advisories/12345')
        }
    }) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r1.Outstanding.Count 'Advisory without GHSA id must count'

    $r2 = Resolve-NpmAuditFindings -Report (New-AuditReport @{
        'domutils' = @{
            name = 'domutils'; severity = 'high'; isDirect = $false; range = '<=4.0.2'; fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'domutils' -GhsaId 'GHSA-42h4-gpjh-8xhf' -Severity 'high')
        }
        'parent' = @{
            name = 'parent'; severity = 'high'; isDirect = $true; range = '*'; fixAvailable = $false
            via = @('domutils', 'ghost-package')
        }
    }) -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    Assert-Equal 1 $r2.Known.Count 'domutils is known'
    Assert-Equal 1 $r2.Outstanding.Count 'parent with dangling via must count'
}

# ---------------------------------------------------------------------------
# 4. Unused entry reporting & workflow gate (S1, S4)
# ---------------------------------------------------------------------------

Invoke-Test 'Unused entry reported after valid audit report' {
    $known = @(New-KnownEntry)
    $res = Resolve-NpmAuditFindings -Report (New-AuditReport @{}) -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    $unused = Get-UnusedKnownAdvisories -KnownAdvisories $known -WorkspaceResults @($res)
    Assert-Equal 1 $unused.Count 'Expected 1 unused entry'

    $md = Format-NpmAuditMarkdown -Outstanding @() -Known @() -MatchedEntries @() -ExpiredEntries @() -UnusedEntries $unused
    Assert-True ($md -match 'remove this entry') 'Markdown must tell user to remove this entry'
    Assert-True ($md -match 'GHSA-42h4-gpjh-8xhf') 'Markdown must name the unused advisory'
}

Invoke-Test 'No unused message without a valid audit report' {
    $known = @(New-KnownEntry)
    $resNull = Resolve-NpmAuditFindings -Report $null -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-True (-not $resNull.IsValidReport) 'Null report must have IsValidReport = false'
    Assert-Equal 0 (Get-UnusedKnownAdvisories -KnownAdvisories $known -WorkspaceResults @($resNull)).Count 'No unused without valid report'

    $errReport = '{"error":{"code":"ENOTFOUND","summary":"offline"}}' | ConvertFrom-Json -NoEnumerate
    $resErr = Resolve-NpmAuditFindings -Report $errReport -Workspace 'website' -KnownAdvisories $known -TodayUtc $beforeEnd
    Assert-True (-not $resErr.IsValidReport) 'Error report must have IsValidReport = false'
    Assert-Equal 0 (Get-UnusedKnownAdvisories -KnownAdvisories $known -WorkspaceResults @($resErr)).Count 'No unused on error report'
}

Invoke-Test 'S1/S4: gate names the failed step (NuGet vs npm) and enforces severity threshold' {
    $gNuget = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity '' -NpmMaxSeverity '' -NuGetOutcome 'failure' -NpmOutcome 'skipped'
    Assert-True (-not $gNuget.Passed) 'Gate must fail when NuGet outcome is failure.'
    Assert-True ($gNuget.Message -match 'NuGet audit failed') 'Must name NuGet audit failure, not npm.'
    Assert-True ($gNuget.Message -notmatch 'npm audit') 'Must not blame skipped npm step when NuGet failed.'

    $g1 = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity '' -NuGetOutcome 'success' -NpmOutcome 'failure'
    Assert-True (-not $g1.Passed) 'Gate must fail when npm outcome is failure.'
    Assert-True ($g1.Message -notmatch 'No unfixed vulnerabilities') 'Must never print No unfixed vulnerabilities on failed audit.'
    Assert-True ($g1.Message -match 'npm audit') 'Must name npm audit failure.'

    $g2 = Test-DependencyAuditGate -Threshold 'none' -NuGetMaxSeverity 'none' -NpmMaxSeverity '' -NuGetOutcome 'success' -NpmOutcome 'failure'
    Assert-True (-not $g2.Passed) 'Gate must still fail on npm audit failure even when threshold is none.'

    $g3 = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity 'none' -NuGetOutcome 'success' -NpmOutcome 'success'
    Assert-True $g3.Passed 'Gate passes when both ecosystems are clean.'
    Assert-True ($g3.Message -match "No unfixed vulnerabilities at or above 'high'") 'Expected clean gate message.'

    $g4 = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'high' -NpmMaxSeverity 'none' -NuGetOutcome 'success' -NpmOutcome 'success'
    Assert-True (-not $g4.Passed) 'Gate fails when NuGet has high severity.'
}

# ---------------------------------------------------------------------------
# 5. Broken known-advisories list validation
# ---------------------------------------------------------------------------

Invoke-Test 'Broken list: unreadable/missing file, corrupt JSON, and non-array root throw' {
    Assert-Throws { Import-KnownNpmAdvisories -Path (Join-Path $PSScriptRoot 'does-not-exist-known.json') }
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json '[{ invalid json' }
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json '{"advisory":"GHSA-42h4-gpjh-8xhf"}' }
}

foreach ($requiredField in @('advisory', 'package', 'workspace', 'reason', 'expires')) {
    Invoke-Test "Broken list: missing required field '$requiredField' throws" {
        $entry = @{
            advisory  = 'GHSA-42h4-gpjh-8xhf'
            package   = 'domutils'
            workspace = 'website'
            reason    = 'Docs portal build only.'
            expires   = '2027-01-31'
        }
        $entry.Remove($requiredField)
        Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json (ConvertTo-Json -InputObject @($entry) -Depth 4) }
    }
}

Invoke-Test 'Broken list: blank field, singleton array field, unknown field, duplicate, non-GHSA, and wildcard throw' {
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{"advisory":"GHSA-42h4-gpjh-8xhf","package":"domutils","workspace":"website","reason":"   ","expires":"2027-01-31"}]'
    }
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{"advisory":["GHSA-42h4-gpjh-8xhf"],"package":"domutils","workspace":"website","reason":"r","expires":"2027-01-31"}]'
    }
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{"advisory":"GHSA-42h4-gpjh-8xhf","package":"domutils","workspace":"website","reason":"r","expires":"2027-01-31","extra":"x"}]'
    }
    $dup = '[{"advisory":"GHSA-42h4-gpjh-8xhf","package":"domutils","workspace":"website","reason":"r","expires":"2027-01-31"},{"advisory":"GHSA-42h4-gpjh-8xhf","package":"domutils","workspace":"website","reason":"r","expires":"2027-01-31"}]'
    Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $dup }
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{"advisory":"CVE-2026-12345","package":"domutils","workspace":"website","reason":"r","expires":"2027-01-31"}]'
    }
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{"advisory":"GHSA-42h4-gpjh-8xhf","package":"*","workspace":"website","reason":"r","expires":"2027-01-31"}]'
    }
    Assert-Throws {
        ConvertFrom-KnownNpmAdvisoriesJson -Json '[{"advisory":"GHSA-42h4-gpjh-8xhf","package":"domutils","workspace":"web*","reason":"r","expires":"2027-01-31"}]'
    }
}

foreach ($badDate in @('2027-02-30', '2027-13-01', '2027-1-31', 'not-a-date', '2027-01-31T00:00:00Z')) {
    Invoke-Test "Broken list: invalid date '$badDate' throws" {
        $json = ConvertTo-Json -InputObject @(@{
            advisory  = 'GHSA-42h4-gpjh-8xhf'
            package   = 'domutils'
            workspace = 'website'
            reason    = 'Docs portal build only.'
            expires   = $badDate
        }) -Depth 4
        Assert-Throws { ConvertFrom-KnownNpmAdvisoriesJson -Json $json }
    }
}

Invoke-Test 'Valid empty list [] is allowed' {
    $list = ConvertFrom-KnownNpmAdvisoriesJson -Json '[]'
    Assert-Equal 0 $list.Count 'Empty list should parse as 0 entries'
}

# ---------------------------------------------------------------------------
# 6. Report-only behavior: fixable findings (high = red, moderate = green + listed)
# ---------------------------------------------------------------------------

Invoke-Test 'Report-only: serious (high) npm advisory with a fix fails gate (red) and lists installed from and to' {
    $lockJson = '{"lockfileVersion":3,"packages":{"node_modules/fast-pkg":{"version":"3.1.4"},"node_modules/other-fix":{"version":"1.2.0"}}}'
    $lockVersions = ConvertFrom-NpmLockfileVersionsJson -Json $lockJson

    $report = New-AuditReport @{
        'fast-pkg' = @{
            name = 'fast-pkg'; severity = 'high'; isDirect = $true; range = '<3.1.5'
            nodes = @('node_modules/fast-pkg')
            fixAvailable = $true
            via = @(New-AdvisoryObject -Package 'fast-pkg' -GhsaId 'GHSA-aaaa-bbbb-cccc' -Severity 'high' -Title 'High fixable issue')
        }
        'other-fix' = @{
            name = 'other-fix'; severity = 'high'; isDirect = $true; range = '<1.2.1'
            nodes = @('node_modules/other-fix')
            fixAvailable = @{ name = 'other-fix'; version = '1.2.1'; isSemVerMajor = $false }
            via = @(New-AdvisoryObject -Package 'other-fix' -GhsaId 'GHSA-dddd-eeee-ffff' -Severity 'high' -Title 'Second high fixable issue')
        }
    }

    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'src/NimBus.WebApp/ClientApp' -KnownAdvisories @() -TodayUtc $beforeEnd -LockfileVersions $lockVersions
    Assert-Equal 2 $res.Outstanding.Count 'Both fixable findings must count as outstanding'
    Assert-Equal 'high' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity must be high'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding)
    Assert-True (-not $gate.Passed) 'High npm advisory with a fix must fail the gate until merged.'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match '### Fix available') 'Markdown must have a Fix available section.'
    Assert-True ($md -match 'fast-pkg' -and $md -match '3\.1\.4' -and $md -match 'fix available') 'Boolean fixAvailable must show package, installed version, and fix available.'
    Assert-True ($md -match 'other-fix' -and $md -match '1\.2\.0' -and $md -match '1\.2\.1') 'Object fixAvailable must show package, installed from, and patched to.'
}

Invoke-Test 'Report-only: moderate npm advisory with a fix stays green and is listed with package, from, and to' {
    $lockJson = '{"lockfileVersion":3,"packages":{"node_modules/glob":{"version":"15.0.3"},"node_modules/rimraf":{"version":"6.1.4"}}}'
    $lockVersions = ConvertFrom-NpmLockfileVersionsJson -Json $lockJson

    $report = New-AuditReport @{
        'glob' = @{
            name = 'glob'; severity = 'moderate'; isDirect = $false; range = '9.2.0 - 15.0.13'
            nodes = @('node_modules/glob')
            fixAvailable = $true
            via = @(New-AdvisoryObject -Package 'glob' -GhsaId 'GHSA-ph72-6qx5-m2gq' -Severity 'moderate' -Title 'Glob issue')
        }
        'rimraf' = @{
            name = 'rimraf'; severity = 'moderate'; isDirect = $true; range = '6.0.0 - 6.1.4'
            nodes = @('node_modules/rimraf')
            fixAvailable = @{ name = 'rimraf'; version = '6.1.5'; isSemVerMajor = $false }
            via = @('glob')
        }
    }

    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'src/NimBus.WebApp/ClientApp' -KnownAdvisories @() -TodayUtc $beforeEnd -LockfileVersions $lockVersions
    Assert-Equal 2 $res.Outstanding.Count 'Both moderate fixable findings count as outstanding'
    Assert-Equal 'moderate' (Get-NpmMaxSeverity -Findings $res.Outstanding) 'Max severity is moderate'

    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding)
    Assert-True $gate.Passed 'Moderate fixable npm advisory must pass the high gate.'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match '### Fix available') 'Markdown must have a Fix available section.'
    Assert-True ($md -match 'glob' -and $md -match '15\.0\.3' -and $md -match '9\.2\.0 - 15\.0\.13' -and $md -match 'fix available') 'glob row must show installed version, vulnerable range, and fix available.'
    Assert-True ($md -match 'rimraf' -and $md -match '6\.1\.4' -and $md -match '6\.1\.5') 'rimraf row must show installed version and patched version.'
    Assert-True ($md -notmatch '\[\]\(\)') 'Transitive findings without direct advisory objects must render - rather than empty markdown links.'
    Assert-True ($md -notmatch '### Needs a human') 'Non-breaking fixable-only findings must not render Needs a human.'

    $realLock = Import-NpmLockfileVersions -Path (Join-Path $repoRoot 'src' 'NimBus.WebApp' 'ClientApp' 'package-lock.json')
    Assert-True ($realLock -is [System.Collections.Generic.IDictionary[string, string]]) 'Import-NpmLockfileVersions must return a dictionary without unrolling.'
    Assert-True ($realLock.Count -gt 0) 'Real ClientApp package-lock.json must contain package versions.'
}

Invoke-Test 'Report-only: breaking major npm fix appears under Needs a human with installed version' {
    $lockJson = '{"lockfileVersion":3,"packages":{"node_modules/major-pkg":{"version":"6.2.0"}}}'
    $lockVersions = ConvertFrom-NpmLockfileVersionsJson -Json $lockJson

    $report = New-AuditReport @{
        'major-pkg' = @{
            name = 'major-pkg'; severity = 'high'; isDirect = $true; range = '<7.0.0'
            nodes = @('node_modules/major-pkg')
            fixAvailable = @{ name = 'major-pkg'; version = '7.0.1'; isSemVerMajor = $true }
            via = @(New-AdvisoryObject -Package 'major-pkg' -GhsaId 'GHSA-1234-5678-9abc' -Severity 'high' -Title 'Breaking fix issue')
        }
    }

    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'website' -KnownAdvisories @() -TodayUtc $beforeEnd -LockfileVersions $lockVersions
    Assert-Equal 1 $res.Outstanding.Count 'Breaking fix finding counts as outstanding'
    $gate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $res.Outstanding)
    Assert-True (-not $gate.Passed) 'High breaking fix advisory must fail gate.'

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @()
    Assert-True ($md -match '### Needs a human') 'Breaking major fix must appear under Needs a human.'
    Assert-True ($md -notmatch '### Fix available') 'Breaking major fix must not appear under Fix available.'
    Assert-True ($md -match '6\.2\.0' -and $md -match '7\.0\.1 \(breaking\)') 'Breaking fix row must show installed version and breaking target.'
}

Invoke-Test 'Report-only: known passes gate (green), expired fails gate (red), invalid report fails gate (red)' {
    $knownRes = Resolve-NpmAuditFindings -Report $websiteFixture -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $beforeEnd
    $knownGate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $knownRes.Outstanding)
    Assert-True $knownGate.Passed 'Known advisories before expiry must pass gate (green).'

    $expiredRes = Resolve-NpmAuditFindings -Report $websiteFixture -Workspace 'website' -KnownAdvisories $checkedInKnown -TodayUtc $afterEnd
    $expiredGate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity (Get-NpmMaxSeverity -Findings $expiredRes.Outstanding)
    Assert-True (-not $expiredGate.Passed) 'Expired advisories must fail gate (red).'

    $invalidGate = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity 'none' -NuGetOutcome 'success' -NpmOutcome 'failure'
    Assert-True (-not $invalidGate.Passed) 'Invalid audit report outcome must fail gate (red).'
}

Invoke-Test 'Contradictory npm metadata severity totals are rejected' {
    $sumMismatch = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"info":0,"low":0,"moderate":0,"high":1,"critical":0,"total":0}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $sumMismatch -Stderr '' -Workspace 'website'
    } 'website'

    $sevMismatch = '{"auditReportVersion":2,"vulnerabilities":{"pkg":{"name":"pkg","severity":"high","isDirect":true,"range":"*","fixAvailable":false,"via":[]}},"metadata":{"vulnerabilities":{"info":0,"low":0,"moderate":1,"high":0,"critical":0,"total":1}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $sevMismatch -Stderr '' -Workspace 'website'
    } 'website'

    $negativeBucket = '{"auditReportVersion":2,"vulnerabilities":{},"metadata":{"vulnerabilities":{"info":0,"low":-1,"moderate":1,"high":0,"critical":0,"total":0}}}'
    Assert-Throws {
        ConvertFrom-NpmAuditOutput -Stdout $negativeBucket -Stderr '' -Workspace 'website'
    } 'website'
}

Invoke-Test 'Gate fails red when a step reports success without a valid severity output' {
    $gMissingNuget = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity '' -NpmMaxSeverity 'none' -NuGetOutcome 'success' -NpmOutcome 'success'
    Assert-True (-not $gMissingNuget.Passed) 'Missing NuGet severity with success outcome must fail red.'
    Assert-True ($gMissingNuget.Message -match 'NuGet') 'Error must name NuGet.'

    $gMissingNpm = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'none' -NpmMaxSeverity '' -NuGetOutcome 'success' -NpmOutcome 'success'
    Assert-True (-not $gMissingNpm.Passed) 'Missing npm severity with success outcome must fail red.'
    Assert-True ($gMissingNpm.Message -match 'npm') 'Error must name npm.'

    $gMissingEvenAtNone = Test-DependencyAuditGate -Threshold 'none' -NuGetMaxSeverity '' -NpmMaxSeverity 'none' -NuGetOutcome 'success' -NpmOutcome 'success'
    Assert-True (-not $gMissingEvenAtNone.Passed) 'Missing severity output must fail red even when threshold is none.'

    $gBogus = Test-DependencyAuditGate -Threshold 'high' -NuGetMaxSeverity 'bogus' -NpmMaxSeverity 'none' -NuGetOutcome 'success' -NpmOutcome 'success'
    Assert-True (-not $gBogus.Passed) 'Unrecognized severity output with success outcome must fail red.'
}

Invoke-Test 'Partial npm failure keeps findings from working workspaces and marks report incomplete' {
    $report = New-AuditReport @{
        'crit-pkg' = @{
            name = 'crit-pkg'; severity = 'critical'; isDirect = $true; range = '<1.0.0'
            nodes = @('node_modules/crit-pkg'); fixAvailable = $false
            via = @(New-AdvisoryObject -Package 'crit-pkg' -GhsaId 'GHSA-1111-aaaa-bbbb' -Severity 'critical' -Title 'Critical issue')
        }
    }
    $res = Resolve-NpmAuditFindings -Report $report -Workspace 'src/NimBus.WebApp/ClientApp' -KnownAdvisories @() -TodayUtc $beforeEnd
    $failed = @([pscustomobject]@{ Workspace = 'website'; Error = 'npm audit failed for website' })

    $md = Format-NpmAuditMarkdown -Outstanding $res.Outstanding -Known $res.Known -MatchedEntries $res.MatchedEntries -ExpiredEntries $res.ExpiredEntries -UnusedEntries @() -FailedWorkspaces $failed
    Assert-True ($md -match 'incomplete') 'Markdown must mark the npm report incomplete.'
    Assert-True ($md -match 'website') 'Markdown must name the failed workspace.'
    Assert-True ($md -match 'crit-pkg') 'Markdown must still list findings from workspaces that succeeded.'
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
