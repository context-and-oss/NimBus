#Requires -Version 7.0
Set-StrictMode -Version Latest

$script:NpmSeverityRank = @{
    'info'     = 0
    'low'      = 1
    'moderate' = 2
    'high'     = 3
    'critical' = 4
}

$script:KnownAdvisoryAllowedFields = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@('advisory', 'package', 'workspace', 'reason', 'expires'),
    [StringComparer]::Ordinal
)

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

function ConvertFrom-KnownNpmAdvisoriesJson {
    param([AllowEmptyString()][AllowNull()][string]$Json)

    if ([string]::IsNullOrWhiteSpace($Json)) {
        throw 'Known npm advisories JSON is empty.'
    }

    try {
        $parsed = $Json | ConvertFrom-Json -NoEnumerate
    }
    catch {
        throw "Could not parse known npm advisories JSON: $($_.Exception.Message)"
    }

    if ($null -eq $parsed -or $parsed -isnot [System.Array]) {
        throw 'Known npm advisories JSON must be a top-level JSON array.'
    }

    $entries = [System.Collections.Generic.List[object]]::new()
    $seenKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

    for ($i = 0; $i -lt $parsed.Length; $i++) {
        $item = $parsed[$i]
        if (-not (Test-JsonObject $item)) {
            throw "Known npm advisory entry [$i] must be a JSON object."
        }

        $propNames = @(if ($item -is [System.Collections.IDictionary]) {
            $item.Keys | ForEach-Object { [string]$_ }
        }
        else {
            $item.PSObject.Properties | ForEach-Object { $_.Name }
        })

        foreach ($propName in $propNames) {
            if (-not $script:KnownAdvisoryAllowedFields.Contains($propName)) {
                throw "Known npm advisory entry [$i] contains unknown field '$propName'."
            }
        }

        foreach ($required in $script:KnownAdvisoryAllowedFields) {
            if ($propNames -cnotcontains $required) {
                throw "Known npm advisory entry [$i] is missing required field '$required'."
            }
        }

        $advisory = Get-Property $item 'advisory'
        $package = Get-Property $item 'package'
        $workspace = Get-Property $item 'workspace'
        $reason = Get-Property $item 'reason'
        $expires = Get-Property $item 'expires'

        foreach ($pair in @(
                @('advisory', $advisory),
                @('package', $package),
                @('workspace', $workspace),
                @('reason', $reason),
                @('expires', $expires)
            )) {
            $fieldName = $pair[0]
            $fieldValue = $pair[1]
            if ($fieldValue -isnot [string] -or [string]::IsNullOrWhiteSpace($fieldValue)) {
                throw "Known npm advisory entry [$i] field '$fieldName' must be a non-empty string."
            }
        }

        foreach ($pair in @(
                @('advisory', $advisory),
                @('package', $package),
                @('workspace', $workspace),
                @('expires', $expires)
            )) {
            if ($pair[1].Trim() -cne $pair[1]) {
                throw "Known npm advisory entry [$i] field '$($pair[0])' must not have leading or trailing whitespace."
            }
        }

        if ($advisory -cnotmatch '^GHSA-[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4}$') {
            throw "Known npm advisory entry [$i] has invalid GHSA identifier '$advisory'."
        }

        if ($package -match '[\*\?\[\]]') {
            throw "Known npm advisory entry [$i] package '$package' must be an exact package name without wildcards."
        }

        if ($workspace -match '[\*\?\[\]\\]' -or $workspace.StartsWith('/') -or $workspace.EndsWith('/')) {
            throw "Known npm advisory entry [$i] workspace '$workspace' must be an exact relative path without wildcards."
        }

        if ($expires -cnotmatch '^\d{4}-\d{2}-\d{2}$') {
            throw "Known npm advisory entry [$i] expires '$expires' must use YYYY-MM-DD format."
        }

        $parsedDate = [DateOnly]::MinValue
        $validDate = [DateOnly]::TryParseExact(
            $expires,
            'yyyy-MM-dd',
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::None,
            [ref]$parsedDate
        )
        if (-not $validDate) {
            throw "Known npm advisory entry [$i] expires '$expires' is not a valid calendar date."
        }

        $key = "$advisory|$package|$workspace"
        if (-not $seenKeys.Add($key)) {
            throw "Duplicate known npm advisory entry for '$advisory' on package '$package' in workspace '$workspace'."
        }

        $entries.Add([pscustomobject]@{
                Advisory    = $advisory
                Package     = $package
                Workspace   = $workspace
                Reason      = $reason
                Expires     = $expires
                ExpiresDate = $parsedDate
                Key         = $key
            })
    }

    return ,$entries.ToArray()
}

function Import-KnownNpmAdvisories {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Known npm advisories file was not found: '$Path'."
    }

    try {
        $raw = Get-Content -LiteralPath $Path -Raw -ErrorAction Stop
    }
    catch {
        throw "Could not read known npm advisories file '$Path': $($_.Exception.Message)"
    }

    return ,(ConvertFrom-KnownNpmAdvisoriesJson -Json $raw)
}

function Resolve-NpmSeverity {
    param($Severity)

    if ($Severity -isnot [string] -or [string]::IsNullOrWhiteSpace($Severity)) {
        return $null
    }

    $normalized = $Severity.Trim().ToLowerInvariant()
    if ($script:NpmSeverityRank.ContainsKey($normalized)) {
        return $normalized
    }
    return $null
}

function Get-NpmSeverityOrHigh {
    param($Severity)

    $resolved = Resolve-NpmSeverity $Severity
    if ($null -ne $resolved) { return $resolved }
    return 'high'
}

function Get-NpmMaxSeverity {
    param([AllowEmptyCollection()][object[]]$Findings = @())

    $worstRank = -1
    $worstName = 'none'
    foreach ($finding in $Findings) {
        if ($null -eq $finding) { continue }
        $sev = Get-NpmSeverityOrHigh (Get-Property $finding 'Severity')
        $rank = $script:NpmSeverityRank[$sev]
        if ($rank -gt $worstRank) {
            $worstRank = $rank
            $worstName = $sev
        }
    }
    return $worstName
}

function Format-NpmFixDescription {
    param($Fix)

    if ($Fix -is [bool]) {
        if ($Fix) { return 'yes' }
        return 'no fix published'
    }
    if ($null -ne $Fix) {
        $suffix = if ((Get-Property $Fix 'isSemVerMajor') -eq $true) { ' (breaking)' } else { '' }
        return "$(Get-Property $Fix 'name')@$(Get-Property $Fix 'version')$suffix"
    }
    return 'no fix published'
}

function ConvertTo-RawNpmFindings {
    param($Report, [Parameter(Mandatory)][string]$Root)

    $findings = [System.Collections.Generic.List[object]]::new()
    if (-not (Test-ValidNpmAuditReport $Report)) { return ,$findings.ToArray() }

    $vulnerabilities = Get-Property $Report 'vulnerabilities'
    foreach ($property in $vulnerabilities.PSObject.Properties) {
        $vulnerability = $property.Value
        $advisories = @(Get-Property $vulnerability 'via' | Where-Object { $_ -isnot [string] })
        $fix = Get-Property $vulnerability 'fixAvailable'

        $findings.Add([pscustomobject]@{
                Root       = $Root
                Name       = $property.Name
                Severity   = Get-NpmSeverityOrHigh (Get-Property $vulnerability 'severity')
                IsDirect   = [bool](Get-Property $vulnerability 'isDirect')
                Range      = [string](Get-Property $vulnerability 'range')
                Fix        = Format-NpmFixDescription $fix
                Breaking   = ($fix -isnot [bool] -and $null -ne $fix -and (Get-Property $fix 'isSemVerMajor') -eq $true)
                Advisories = @($advisories |
                        ForEach-Object {
                            [pscustomobject]@{
                                Title = [string](Get-Property $_ 'title')
                                Url   = [string](Get-Property $_ 'url')
                            }
                        } |
                        Sort-Object Url -Unique)
            })
    }

    return ,$findings.ToArray()
}

function Resolve-NpmAuditFindings {
    param(
        $Report,
        [Parameter(Mandatory)][string]$Workspace,
        [AllowEmptyCollection()][object[]]$KnownAdvisories = @(),
        [Parameter(Mandatory)][DateOnly]$TodayUtc
    )

    if (-not (Test-ValidNpmAuditReport $Report)) {
        return [pscustomobject]@{
            Workspace        = $Workspace
            IsValidReport    = $false
            Outstanding      = @()
            Known            = @()
            MatchedEntryKeys = @()
            ExpiredEntries   = @()
        }
    }

    $vulnerabilities = Get-Property $Report 'vulnerabilities'
    $vulnMap = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($property in $vulnerabilities.PSObject.Properties) {
        $vulnMap[$property.Name] = $property.Value
    }

    $knownMap = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($entry in $KnownAdvisories) {
        if ($null -ne $entry) {
            $knownMap[$entry.Key] = $entry
        }
    }

    $outstandingFindings = [System.Collections.Generic.List[object]]::new()
    $knownFindings = [System.Collections.Generic.List[object]]::new()
    $matchedKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $expiredMap = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)

    foreach ($property in $vulnerabilities.PSObject.Properties) {
        $pkgName = $property.Name
        $vulnerability = $property.Value

        # Fresh visited set per starting finding: memoizing inside a cycle would cache a
        # partial walk before every member's outgoing edges have been explored.
        $visited = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $queue = [System.Collections.Generic.Queue[string]]::new()
        [void]$visited.Add($pkgName)
        $queue.Enqueue($pkgName)

        $knownCauses = [System.Collections.Generic.List[object]]::new()
        $unlistedCauses = [System.Collections.Generic.List[object]]::new()

        while ($queue.Count -gt 0) {
            $currName = $queue.Dequeue()
            $currVuln = $vulnMap[$currName]
            $currNodeSev = Get-NpmSeverityOrHigh (Get-Property $currVuln 'severity')
            $viaProp = Get-Property $currVuln 'via'
            $viaItems = @(if ($null -ne $viaProp) { $viaProp })

            if ($viaItems.Count -eq 0) {
                $unlistedCauses.Add([pscustomobject]@{
                        Reason   = 'missing-via'
                        Package  = $currName
                        Severity = $currNodeSev
                    })
                continue
            }

            foreach ($item in $viaItems) {
                if ($item -is [string]) {
                    if ([string]::IsNullOrWhiteSpace($item) -or -not $vulnMap.ContainsKey($item)) {
                        $unlistedCauses.Add([pscustomobject]@{
                                Reason   = 'missing-via-target'
                                Package  = $currName
                                Target   = $item
                                Severity = $currNodeSev
                            })
                    }
                    elseif ($visited.Add($item)) {
                        $queue.Enqueue($item)
                    }
                    continue
                }

                if (-not (Test-JsonObject $item)) {
                    $unlistedCauses.Add([pscustomobject]@{
                            Reason   = 'invalid-via-item'
                            Package  = $currName
                            Severity = 'high'
                        })
                    continue
                }

                $advUrl = [string](Get-Property $item 'url')
                $advTitle = [string](Get-Property $item 'title')
                $advName = Get-Property $item 'name'
                $rawAdvSev = Get-Property $item 'severity'
                $readableAdvSev = Resolve-NpmSeverity $rawAdvSev
                $effectiveAdvSev = if ($null -ne $readableAdvSev) { $readableAdvSev } else { 'high' }

                $ghsaId = $null
                if ($advUrl -cmatch '^https://github\.com/advisories/(GHSA-[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4})$') {
                    $ghsaId = $Matches[1]
                }

                $hasValidName = ($advName -is [string]) -and (-not [string]::IsNullOrWhiteSpace($advName)) -and ($advName -ceq $currName)
                $hasValidSeverity = ($null -ne $readableAdvSev)

                if ($null -eq $ghsaId -or -not $hasValidName -or -not $hasValidSeverity) {
                    $unlistedCauses.Add([pscustomobject]@{
                            Reason     = 'invalid-advisory'
                            Package    = $currName
                            Severity   = $effectiveAdvSev
                            AdvisoryId = $ghsaId
                            Url        = $advUrl
                            Title      = $advTitle
                        })
                    continue
                }

                $key = "$ghsaId|$currName|$Workspace"
                if ($knownMap.ContainsKey($key)) {
                    $entry = $knownMap[$key]
                    [void]$matchedKeys.Add($key)

                    if ($TodayUtc -gt $entry.ExpiresDate) {
                        $expiredMap[$key] = $entry
                        $unlistedCauses.Add([pscustomobject]@{
                                Reason     = 'expired'
                                Package    = $currName
                                Severity   = $effectiveAdvSev
                                AdvisoryId = $ghsaId
                                Url        = $advUrl
                                Title      = $advTitle
                                Entry      = $entry
                            })
                    }
                    else {
                        $knownCauses.Add([pscustomobject]@{
                                Entry      = $entry
                                Package    = $currName
                                Severity   = $effectiveAdvSev
                                AdvisoryId = $ghsaId
                                Url        = $advUrl
                                Title      = $advTitle
                            })
                    }
                }
                else {
                    $unlistedCauses.Add([pscustomobject]@{
                            Reason     = 'unlisted'
                            Package    = $currName
                            Severity   = $effectiveAdvSev
                            AdvisoryId = $ghsaId
                            Url        = $advUrl
                            Title      = $advTitle
                        })
                }
            }
        }

        if ($knownCauses.Count -eq 0 -and $unlistedCauses.Count -eq 0) {
            # Pure cycle with no advisory objects reached: when in doubt it counts.
            $unlistedCauses.Add([pscustomobject]@{
                    Reason   = 'no-advisories-reached'
                    Package  = $pkgName
                    Severity = Get-NpmSeverityOrHigh (Get-Property $vulnerability 'severity')
                })
        }

        $directAdvisories = @(Get-Property $vulnerability 'via' |
                Where-Object { $_ -isnot [string] -and (Test-JsonObject $_) } |
                ForEach-Object {
                    [pscustomobject]@{
                        Title = [string](Get-Property $_ 'title')
                        Url   = [string](Get-Property $_ 'url')
                    }
                } |
                Sort-Object Url -Unique)

        $fix = Get-Property $vulnerability 'fixAvailable'
        $base = [ordered]@{
            Root       = $Workspace
            Name       = $pkgName
            Severity   = Get-NpmSeverityOrHigh (Get-Property $vulnerability 'severity')
            IsDirect   = [bool](Get-Property $vulnerability 'isDirect')
            Range      = [string](Get-Property $vulnerability 'range')
            Fix        = Format-NpmFixDescription $fix
            Breaking   = ($fix -isnot [bool] -and $null -ne $fix -and (Get-Property $fix 'isSemVerMajor') -eq $true)
            Advisories = $directAdvisories
        }

        if ($unlistedCauses.Count -eq 0 -and $knownCauses.Count -gt 0) {
            $distinctEntries = @($knownCauses |
                    ForEach-Object { $_.Entry } |
                    Sort-Object Advisory, Package, Workspace -Unique)
            $base['MatchedEntries'] = $distinctEntries
            $knownFindings.Add([pscustomobject]$base)
        }
        else {
            # Counted finding gets the highest severity among the UNLISTED causes reached.
            $base['Severity'] = Get-NpmMaxSeverity -Findings $unlistedCauses.ToArray()
            $outstandingFindings.Add([pscustomobject]$base)
        }
    }

    # Also report any entry for this workspace that has already expired even if unmatched.
    foreach ($entry in $KnownAdvisories) {
        if ($null -ne $entry -and $entry.Workspace -ceq $Workspace -and $TodayUtc -gt $entry.ExpiresDate) {
            $expiredMap[$entry.Key] = $entry
        }
    }

    return [pscustomobject]@{
        Workspace        = $Workspace
        IsValidReport    = $true
        Outstanding      = $outstandingFindings.ToArray()
        Known            = $knownFindings.ToArray()
        MatchedEntryKeys = @($matchedKeys | Sort-Object)
        ExpiredEntries   = @($expiredMap.Values | Sort-Object Advisory, Package, Workspace)
    }
}

function Get-UnusedKnownAdvisories {
    param(
        [AllowEmptyCollection()][object[]]$KnownAdvisories = @(),
        [AllowEmptyCollection()][object[]]$WorkspaceResults = @()
    )

    if ($KnownAdvisories.Count -eq 0 -or $WorkspaceResults.Count -eq 0) {
        return ,@()
    }

    $validByWorkspace = [System.Collections.Generic.Dictionary[string, bool]]::new([StringComparer]::Ordinal)
    $matchedKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $allValid = $true

    foreach ($result in $WorkspaceResults) {
        if ($null -eq $result) {
            $allValid = $false
            continue
        }
        $isValid = [bool](Get-Property $result 'IsValidReport')
        $ws = [string](Get-Property $result 'Workspace')
        $validByWorkspace[$ws] = $isValid
        if (-not $isValid) {
            $allValid = $false
            continue
        }
        foreach ($key in @(Get-Property $result 'MatchedEntryKeys')) {
            if ($key) { [void]$matchedKeys.Add([string]$key) }
        }
    }

    $unused = [System.Collections.Generic.List[object]]::new()
    foreach ($entry in $KnownAdvisories) {
        if ($null -eq $entry) { continue }
        if ($validByWorkspace.ContainsKey($entry.Workspace)) {
            if (-not $validByWorkspace[$entry.Workspace]) {
                continue
            }
            if (-not $matchedKeys.Contains($entry.Key)) {
                $unused.Add($entry)
            }
        }
        elseif ($allValid) {
            $unused.Add($entry)
        }
    }

    return ,@($unused | Sort-Object Workspace, Package, Advisory)
}

function Format-NpmAuditMarkdown {
    param(
        [AllowEmptyCollection()][object[]]$Before = @(),
        [AllowEmptyCollection()][object[]]$Resolved = @(),
        [AllowEmptyCollection()][object[]]$Outstanding = @(),
        [AllowEmptyCollection()][object[]]$Known = @(),
        [AllowEmptyCollection()][object[]]$ExpiredEntries = @(),
        [AllowEmptyCollection()][object[]]$UnusedEntries = @(),
        [AllowEmptyCollection()][string[]]$FixedRoots = @(),
        [switch]$Fix
    )

    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('## npm')
    [void]$markdown.AppendLine()

    if ($Before.Count -eq 0) {
        [void]$markdown.AppendLine('No known vulnerabilities in any npm workspace.')
    }
    else {
        if ($Fix -and $Resolved.Count -gt 0) {
            $lockList = ($FixedRoots | ForEach-Object { '`' + $_ + '/package-lock.json`' }) -join ', '
            [void]$markdown.AppendLine("Fixed $($Resolved.Count) advisory package(s) by updating: $lockList")
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine('| Package | Severity | Workspace |')
            [void]$markdown.AppendLine('| --- | --- | --- |')
            foreach ($finding in $Resolved | Sort-Object @{ Expression = { $script:NpmSeverityRank[$_.Severity] }; Descending = $true }, Name) {
                [void]$markdown.AppendLine("| $($finding.Name) | $($finding.Severity) | $($finding.Root) |")
            }
            [void]$markdown.AppendLine()
        }

        if ($Outstanding.Count -gt 0) {
            [void]$markdown.AppendLine('### Needs a human')
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine('| Package | Severity | Workspace | Direct | Vulnerable range | Fix | Advisories |')
            [void]$markdown.AppendLine('| --- | --- | --- | --- | --- | --- | --- |')
            foreach ($finding in $Outstanding | Sort-Object @{ Expression = { $script:NpmSeverityRank[$_.Severity] }; Descending = $true }, Name) {
                $links = ($finding.Advisories | ForEach-Object { "[$($_.Title)]($($_.Url))" }) -join '<br>'
                if (-not $links) { $links = '-' }
                $direct = if ($finding.IsDirect) { 'yes' } else { 'no' }
                [void]$markdown.AppendLine("| $($finding.Name) | $($finding.Severity) | $($finding.Root) | $direct | ``$($finding.Range)`` | $($finding.Fix) | $links |")
            }
            [void]$markdown.AppendLine()
        }
        elseif (-not $Fix -and $Known.Count -eq 0) {
            [void]$markdown.AppendLine('Run this script with -Fix to apply the available updates.')
            [void]$markdown.AppendLine()
        }
        elseif ($Known.Count -gt 0) {
            [void]$markdown.AppendLine('No unexempted vulnerabilities remain.')
            [void]$markdown.AppendLine()
        }

        if ($Known.Count -gt 0) {
            [void]$markdown.AppendLine('### Known advisories')
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine('| Advisory | Package | Workspace | End date (UTC) | Affected packages | Reason |')
            [void]$markdown.AppendLine('| --- | --- | --- | --- | --- | --- |')

            $byEntry = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
            foreach ($finding in $Known) {
                foreach ($entry in @(Get-Property $finding 'MatchedEntries')) {
                    if ($null -eq $entry) { continue }
                    if (-not $byEntry.ContainsKey($entry.Key)) {
                        $byEntry[$entry.Key] = [pscustomobject]@{
                            Entry = $entry
                            Count = 0
                        }
                    }
                    $byEntry[$entry.Key].Count++
                }
            }

            foreach ($group in $byEntry.Values | Sort-Object { $_.Entry.Workspace }, { $_.Entry.Package }, { $_.Entry.Advisory }) {
                $e = $group.Entry
                $url = "https://github.com/advisories/$($e.Advisory)"
                $safeReason = $e.Reason.Replace('|', '\|')
                [void]$markdown.AppendLine("| [$($e.Advisory)]($url) | $($e.Package) | $($e.Workspace) | $($e.Expires) | $($group.Count) | $safeReason |")
            }

            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine("<details><summary>Known affected packages ($($Known.Count))</summary>")
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine('| Package | Severity | Workspace | Matched advisories |')
            [void]$markdown.AppendLine('| --- | --- | --- | --- |')
            foreach ($finding in $Known | Sort-Object @{ Expression = { $script:NpmSeverityRank[$_.Severity] }; Descending = $true }, Name) {
                $ids = (@(Get-Property $finding 'MatchedEntries') | ForEach-Object { $_.Advisory }) -join ', '
                [void]$markdown.AppendLine("| $($finding.Name) | $($finding.Severity) | $($finding.Root) | $ids |")
            }
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine('</details>')
            [void]$markdown.AppendLine()
        }
    }

    if ($ExpiredEntries.Count -gt 0) {
        [void]$markdown.AppendLine('### Expired known-advisory entries')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('The following entries have expired and exempt nothing; matching findings are counted above:')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Advisory | Package | Workspace | Expired on (UTC) | Reason |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | --- |')
        foreach ($e in $ExpiredEntries | Sort-Object Workspace, Package, Advisory) {
            $url = "https://github.com/advisories/$($e.Advisory)"
            $safeReason = $e.Reason.Replace('|', '\|')
            [void]$markdown.AppendLine("| [$($e.Advisory)]($url) | $($e.Package) | $($e.Workspace) | $($e.Expires) | $safeReason |")
        }
        [void]$markdown.AppendLine()
    }

    if ($UnusedEntries.Count -gt 0) {
        [void]$markdown.AppendLine('### Unused known-advisory entries')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('The following entries matched nothing in the audit report — remove this entry:')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Advisory | Package | Workspace | End date (UTC) | Action |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | --- |')
        foreach ($e in $UnusedEntries | Sort-Object Workspace, Package, Advisory) {
            $url = "https://github.com/advisories/$($e.Advisory)"
            [void]$markdown.AppendLine("| [$($e.Advisory)]($url) | $($e.Package) | $($e.Workspace) | $($e.Expires) | remove this entry |")
        }
        [void]$markdown.AppendLine()
    }

    return $markdown.ToString().TrimEnd()
}
