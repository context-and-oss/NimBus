#Requires -Version 7.0
Set-StrictMode -Version Latest

function Get-Property {
    param($InputObject, [Parameter(Mandatory)][string]$Name)

    if ($null -eq $InputObject) { return $null }
    if ($InputObject -is [System.Collections.IDictionary]) {
        if ($InputObject.Contains($Name)) { return $InputObject[$Name] }
        return $null
    }
    $property = $InputObject.PSObject.Properties[$Name]
    if ($null -eq $property) { return $null }
    return $property.Value
}

function Test-JsonObject {
    param($Value)

    return ($null -ne $Value) -and (
        ($Value -is [pscustomobject]) -or ($Value -is [System.Collections.IDictionary])
    )
}

function Test-ValidNpmAuditReport {
    param($Report)

    if (-not (Test-JsonObject $Report)) { return $false }
    if ($null -ne (Get-Property $Report 'error')) { return $false }

    $vulnerabilities = Get-Property $Report 'vulnerabilities'
    if (-not (Test-JsonObject $vulnerabilities)) { return $false }

    return $true
}

function ConvertFrom-NpmAuditOutput {
    param(
        [AllowEmptyString()][AllowNull()][string]$OutputText,
        [Parameter(Mandatory)][string]$Workspace
    )

    if ([string]::IsNullOrWhiteSpace($OutputText)) {
        throw "npm audit produced empty output for workspace '$Workspace'."
    }

    $start = $OutputText.IndexOf('{')
    if ($start -lt 0) {
        throw "npm audit produced no JSON for workspace '$Workspace': $OutputText"
    }

    try {
        $report = $OutputText.Substring($start) | ConvertFrom-Json -NoEnumerate
    }
    catch {
        throw "Could not parse the npm audit JSON for workspace '$Workspace': $($_.Exception.Message)"
    }

    if (-not (Test-JsonObject $report)) {
        throw "npm audit did not return a JSON object for workspace '$Workspace'."
    }

    $errorObj = Get-Property $report 'error'
    if ($null -ne $errorObj) {
        $code = [string](Get-Property $errorObj 'code')
        $summary = [string](Get-Property $errorObj 'summary')
        $detail = @($code, $summary) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
        $message = if ($detail) { $detail -join ': ' } else { [string]$errorObj }
        throw "npm audit returned an error for workspace '$Workspace': $message"
    }

    $vulnerabilities = Get-Property $report 'vulnerabilities'
    if (-not (Test-JsonObject $vulnerabilities)) {
        throw "npm audit report for workspace '$Workspace' is missing a valid 'vulnerabilities' object."
    }

    return $report
}

function Invoke-NpmAuditWithRetry {
    param(
        [Parameter(Mandatory)][string]$Workspace,
        [Parameter(Mandatory)][scriptblock]$Runner,
        [int]$MaxAttempts = 2,
        [int]$RetryDelaySeconds = 2
    )

    if ($MaxAttempts -lt 1) {
        throw 'MaxAttempts must be at least 1.'
    }

    $lastError = $null
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            $raw = & $Runner
            $text = ($raw | ForEach-Object { if ($null -ne $_) { $_.ToString() } }) -join "`n"
            return ConvertFrom-NpmAuditOutput -OutputText $text -Workspace $Workspace
        }
        catch {
            $lastError = $_.Exception.Message
            if ($attempt -lt $MaxAttempts) {
                Write-Warning "npm audit attempt $attempt of $MaxAttempts failed for workspace '$Workspace': $lastError Retrying..."
                if ($RetryDelaySeconds -gt 0) {
                    Start-Sleep -Seconds $RetryDelaySeconds
                }
            }
        }
    }

    throw "npm audit failed for workspace '$Workspace' after $MaxAttempts attempt(s): $lastError"
}
