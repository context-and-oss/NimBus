#Requires -Version 7.0
<#
.SYNOPSIS
    Zero-dependency unit tests for NpmAudit.Core.ps1.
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

Write-Host 'Running npm audit unit tests...'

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
    $props = @($valid.vulnerabilities.PSObject.Properties)
    Assert-Equal 0 $props.Count 'Vulnerability count'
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

Write-Host ''
Write-Host "Results: $script:Passed passed, $script:Failed failed."
if ($script:Failed -gt 0) {
    exit 1
}
exit 0
