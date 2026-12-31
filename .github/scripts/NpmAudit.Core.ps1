#Requires -Version 7.2
Set-StrictMode -Version Latest

$script:NpmSeverityRank = @{ 'info' = 0; 'low' = 1; 'moderate' = 2; 'high' = 3; 'critical' = 4 }
$script:KnownAdvisoryAllowedFields = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@('advisory', 'package', 'workspace', 'reason', 'expires'), [StringComparer]::Ordinal)

function Get-Property {
    param($InputObject, [Parameter(Mandatory)][string]$Name)
    if ($null -eq $InputObject) { return $null }
    if ($InputObject -is [System.Collections.IDictionary]) {
        if (-not $InputObject.Contains($Name)) { return $null }
        $value = $InputObject[$Name]
    }
    else {
        $property = $InputObject.PSObject.Properties[$Name]
        if ($null -eq $property) { return $null }
        $value = $property.Value
    }
    if ($value -is [System.Array] -or $value -is [System.Collections.IList]) { return ,$value }
    return $value
}

function Test-JsonObject {
    param($Value)
    return ($null -ne $Value) -and (($Value -is [pscustomobject]) -or ($Value -is [System.Collections.IDictionary]))
}

function Test-JsonInteger {
    param($Value)
    return ($Value -is [int]) -or ($Value -is [long])
}

function Get-NpmAuditReportValidationError {
    param($Report, [string]$Workspace = '')
    $ctx = if ($Workspace) { " for workspace '$Workspace'" } else { '' }
    if (-not (Test-JsonObject $Report)) { return "npm audit did not return a JSON object${ctx}." }

    $errorObj = Get-Property $Report 'error'
    if ($null -ne $errorObj) {
        $parts = @(([string](Get-Property $errorObj 'code')), ([string](Get-Property $errorObj 'summary')) |
                Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        $detail = if ($parts.Count -gt 0) { $parts -join ': ' } else { [string]$errorObj }
        return "npm audit returned an error${ctx}: $detail"
    }

    $version = Get-Property $Report 'auditReportVersion'
    if (-not (Test-JsonInteger $version) -or $version -ne 2) {
        return "npm audit report${ctx} must have auditReportVersion 2."
    }

    $vulnerabilities = Get-Property $Report 'vulnerabilities'
    if (-not (Test-JsonObject $vulnerabilities)) {
        return "npm audit report${ctx} is missing a valid 'vulnerabilities' object."
    }

    $metadata = Get-Property $Report 'metadata'
    $metaVulns = if (Test-JsonObject $metadata) { Get-Property $metadata 'vulnerabilities' } else { $null }
    $metaTotal = if (Test-JsonObject $metaVulns) { Get-Property $metaVulns 'total' } else { $null }
    if (-not (Test-JsonInteger $metaTotal) -or $metaTotal -lt 0) {
        return "npm audit report${ctx} is missing a non-negative integer metadata.vulnerabilities.total."
    }

    $entryCount = @($vulnerabilities.PSObject.Properties).Count
    if ($metaTotal -ne $entryCount) {
        return "npm audit report${ctx} metadata.vulnerabilities.total ($metaTotal) does not match vulnerabilities count ($entryCount)."
    }

    $actualBySeverity = @{ 'info' = 0; 'low' = 0; 'moderate' = 0; 'high' = 0; 'critical' = 0 }
    foreach ($prop in $vulnerabilities.PSObject.Properties) {
        $entrySev = Resolve-NpmSeverity (Get-Property $prop.Value 'severity')
        if ($null -ne $entrySev) { $actualBySeverity[$entrySev]++ }
    }

    $presentBuckets = 0
    $bucketSum = 0
    foreach ($sevKey in @('info', 'low', 'moderate', 'high', 'critical')) {
        $hasBucket = if ($metaVulns -is [System.Collections.IDictionary]) {
            $metaVulns.Contains($sevKey)
        }
        else {
            $null -ne $metaVulns.PSObject.Properties[$sevKey]
        }
        if (-not $hasBucket) { continue }

        $bucketVal = Get-Property $metaVulns $sevKey
        if (-not (Test-JsonInteger $bucketVal) -or $bucketVal -lt 0) {
            return "npm audit report${ctx} metadata.vulnerabilities.$sevKey must be a non-negative integer."
        }
        if ($bucketVal -ne $actualBySeverity[$sevKey]) {
            return "npm audit report${ctx} metadata.vulnerabilities.$sevKey ($bucketVal) does not match vulnerabilities with severity '$sevKey' ($($actualBySeverity[$sevKey]))."
        }
        $presentBuckets++
        $bucketSum += $bucketVal
    }
    if ($bucketSum -gt $metaTotal -or ($presentBuckets -eq 5 -and $bucketSum -ne $metaTotal)) {
        return "npm audit report${ctx} metadata.vulnerabilities severity buckets sum to $bucketSum, contradicting total ($metaTotal)."
    }
    return $null
}

function Test-ValidNpmAuditReport {
    param($Report)
    return ($null -eq (Get-NpmAuditReportValidationError -Report $Report))
}

function ConvertFrom-NpmAuditOutput {
    param(
        [AllowEmptyString()][AllowNull()][string]$Stdout,
        [AllowEmptyString()][AllowNull()][string]$Stderr = '',
        [Parameter(Mandatory)][string]$Workspace
    )
    $stderrSuffix = if (-not [string]::IsNullOrWhiteSpace($Stderr)) { " Stderr: $($Stderr.Trim())" } else { '' }
    if ([string]::IsNullOrWhiteSpace($Stdout)) {
        throw "npm audit produced empty stdout for workspace '$Workspace'.$stderrSuffix"
    }
    try { $report = $Stdout | ConvertFrom-Json -NoEnumerate }
    catch { throw "Could not parse npm audit stdout JSON for workspace '$Workspace': $($_.Exception.Message).$stderrSuffix" }

    $validationError = Get-NpmAuditReportValidationError -Report $report -Workspace $Workspace
    if ($null -ne $validationError) { throw "${validationError}${stderrSuffix}" }
    return $report
}

function Invoke-NpmAuditWithRetry {
    param(
        [Parameter(Mandatory)][string]$Workspace,
        [Parameter(Mandatory)][scriptblock]$Runner,
        [int]$MaxAttempts = 2,
        [int]$RetryDelaySeconds = 2
    )
    if ($MaxAttempts -lt 1) { throw 'MaxAttempts must be at least 1.' }
    $lastError = $null
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            $result = & $Runner
            $stdout = [string](Get-Property $result 'Stdout')
            $stderr = [string](Get-Property $result 'Stderr')
            $exitCode = Get-Property $result 'ExitCode'
            if (-not (Test-JsonInteger $exitCode) -or ($exitCode -ne 0 -and $exitCode -ne 1)) {
                $stderrSuffix = if (-not [string]::IsNullOrWhiteSpace($stderr)) { " Stderr: $($stderr.Trim())" } else { '' }
                throw "npm audit exited with unexpected code '$exitCode' for workspace '$Workspace'.$stderrSuffix"
            }
            return ConvertFrom-NpmAuditOutput -Stdout $stdout -Stderr $stderr -Workspace $Workspace
        }
        catch {
            $lastError = $_.Exception.Message
            if ($attempt -lt $MaxAttempts) {
                Write-Warning "npm audit attempt $attempt of $MaxAttempts failed for workspace '$Workspace': $lastError Retrying..."
                if ($RetryDelaySeconds -gt 0) { Start-Sleep -Seconds $RetryDelaySeconds }
            }
        }
    }
    throw "npm audit failed for workspace '$Workspace' after $MaxAttempts attempt(s): $lastError"
}

function ConvertFrom-KnownNpmAdvisoriesJson {
    param([AllowEmptyString()][AllowNull()][string]$Json)
    if ([string]::IsNullOrWhiteSpace($Json)) { throw 'Known npm advisories JSON is empty.' }
    try { $parsed = $Json | ConvertFrom-Json -NoEnumerate }
    catch { throw "Could not parse known npm advisories JSON: $($_.Exception.Message)" }
    if ($null -eq $parsed -or $parsed -isnot [System.Array]) {
        throw 'Known npm advisories JSON must be a top-level JSON array.'
    }

    $entries = [System.Collections.Generic.List[object]]::new()
    $seenKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

    for ($i = 0; $i -lt $parsed.Length; $i++) {
        $item = $parsed[$i]
        if (-not (Test-JsonObject $item)) { throw "Known npm advisory entry [$i] must be a JSON object." }

        $propNames = @($item.PSObject.Properties | ForEach-Object { $_.Name })
        foreach ($p in $propNames) {
            if (-not $script:KnownAdvisoryAllowedFields.Contains($p)) {
                throw "Known npm advisory entry [$i] contains unknown field '$p'."
            }
        }
        foreach ($req in $script:KnownAdvisoryAllowedFields) {
            if ($propNames -cnotcontains $req) { throw "Known npm advisory entry [$i] is missing required field '$req'." }
        }

        $advisory = Get-Property $item 'advisory'
        $package = Get-Property $item 'package'
        $workspace = Get-Property $item 'workspace'
        $reason = Get-Property $item 'reason'
        $expires = Get-Property $item 'expires'

        foreach ($pair in @(@('advisory', $advisory), @('package', $package), @('workspace', $workspace), @('reason', $reason), @('expires', $expires))) {
            if ($pair[1] -isnot [string] -or [string]::IsNullOrWhiteSpace($pair[1])) {
                throw "Known npm advisory entry [$i] field '$($pair[0])' must be a non-empty string."
            }
        }
        foreach ($pair in @(@('advisory', $advisory), @('package', $package), @('workspace', $workspace), @('expires', $expires))) {
            if ($pair[1].Trim() -cne $pair[1]) {
                throw "Known npm advisory entry [$i] field '$($pair[0])' must not have leading or trailing whitespace."
            }
        }
        if ($advisory -cnotmatch '\AGHSA-[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4}\z') {
            throw "Known npm advisory entry [$i] has invalid GHSA identifier '$advisory'."
        }
        if ($package -match '[\*\?\[\]]') {
            throw "Known npm advisory entry [$i] package '$package' must be an exact package name without wildcards."
        }
        if ($workspace -match '[\*\?\[\]\\]' -or $workspace.StartsWith('/') -or $workspace.EndsWith('/')) {
            throw "Known npm advisory entry [$i] workspace '$workspace' must be an exact relative path without wildcards."
        }
        if ($expires -cnotmatch '\A\d{4}-\d{2}-\d{2}\z') {
            throw "Known npm advisory entry [$i] expires '$expires' must use YYYY-MM-DD format."
        }
        $parsedDate = [DateOnly]::MinValue
        if (-not [DateOnly]::TryParseExact($expires, 'yyyy-MM-dd', [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None, [ref]$parsedDate)) {
            throw "Known npm advisory entry [$i] expires '$expires' is not a valid calendar date."
        }

        $key = "$advisory|$package|$workspace"
        if (-not $seenKeys.Add($key)) {
            throw "Duplicate known npm advisory entry for '$advisory' on package '$package' in workspace '$workspace'."
        }
        $entries.Add([pscustomobject]@{
                Advisory = $advisory; Package = $package; Workspace = $workspace
                Reason = $reason; Expires = $expires; ExpiresDate = $parsedDate; Key = $key
            })
    }
    return ,$entries.ToArray()
}

function Import-KnownNpmAdvisories {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Known npm advisories file was not found: '$Path'." }
    try { $raw = Get-Content -LiteralPath $Path -Raw -ErrorAction Stop }
    catch { throw "Could not read known npm advisories file '$Path': $($_.Exception.Message)" }
    return ,(ConvertFrom-KnownNpmAdvisoriesJson -Json $raw)
}

function Resolve-NpmSeverity {
    param($Severity)
    if ($Severity -isnot [string] -or [string]::IsNullOrWhiteSpace($Severity)) { return $null }
    $normalized = $Severity.Trim().ToLowerInvariant()
    if ($script:NpmSeverityRank.ContainsKey($normalized)) { return $normalized }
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
        if ($rank -gt $worstRank) { $worstRank = $rank; $worstName = $sev }
    }
    return $worstName
}

function ConvertFrom-NpmLockfileVersionsJson {
    param([AllowEmptyString()][AllowNull()][string]$Json)
    $versions = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    if ([string]::IsNullOrWhiteSpace($Json)) { return ,$versions }
    try { $parsed = $Json | ConvertFrom-Json -AsHashtable }
    catch { return ,$versions }
    $packages = Get-Property $parsed 'packages'
    if ($packages -isnot [System.Collections.IDictionary]) { return ,$versions }
    foreach ($entry in $packages.GetEnumerator()) {
        $key = [string]$entry.Key
        if ([string]::IsNullOrEmpty($key)) { continue }
        $ver = Get-Property $entry.Value 'version'
        if ($ver -is [string] -and -not [string]::IsNullOrWhiteSpace($ver)) {
            $versions[$key] = $ver.Trim()
        }
    }
    return ,$versions
}

function Import-NpmLockfileVersions {
    param([Parameter(Mandatory)][string]$Path)
    $empty = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return ,$empty }
    try { $raw = Get-Content -LiteralPath $Path -Raw -ErrorAction Stop }
    catch { return ,$empty }
    return ,(ConvertFrom-NpmLockfileVersionsJson -Json $raw)
}

function New-NpmFinding {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)]$Vulnerability,
        [string]$SeverityOverride = '',
        [System.Collections.IDictionary]$LockfileVersions = $null
    )
    $viaRaw = Get-Property $Vulnerability 'via'
    $directAdvisories = @()
    if ($viaRaw -is [System.Array]) {
        $directAdvisories = @($viaRaw | Where-Object { Test-JsonObject $_ } | ForEach-Object {
                [pscustomobject]@{ Title = [string](Get-Property $_ 'title'); Url = [string](Get-Property $_ 'url') }
            } | Where-Object { -not [string]::IsNullOrWhiteSpace($_.Url) } | Sort-Object Url -Unique)
    }

    $installedList = [System.Collections.Generic.List[string]]::new()
    $nodesRaw = Get-Property $Vulnerability 'nodes'
    if ($null -ne $LockfileVersions -and $nodesRaw -is [System.Array]) {
        foreach ($nodePath in $nodesRaw) {
            if ($nodePath -isnot [string]) { continue }
            $hasNode = if ($LockfileVersions -is [System.Collections.Generic.IDictionary[string, string]]) {
                $LockfileVersions.ContainsKey($nodePath)
            }
            else {
                $LockfileVersions.Contains($nodePath)
            }
            if ($hasNode) {
                $ver = [string]$LockfileVersions[$nodePath]
                if ($ver -and -not $installedList.Contains($ver)) { $installedList.Add($ver) }
            }
        }
    }
    $installedVersion = if ($installedList.Count -gt 0) { ($installedList | Sort-Object) -join ', ' } else { '' }

    $fix = Get-Property $Vulnerability 'fixAvailable'
    $hasFix = $false
    $breaking = $false
    $fixDesc = 'no fix published'
    if ($fix -is [bool]) {
        if ($fix) {
            $hasFix = $true
            $fixDesc = 'fix available'
        }
    }
    elseif (Test-JsonObject $fix) {
        $breaking = (Get-Property $fix 'isSemVerMajor') -eq $true
        $hasFix = -not $breaking
        $fixName = [string](Get-Property $fix 'name')
        $fixVer = [string](Get-Property $fix 'version')
        $target = if ([StringComparer]::Ordinal.Equals($fixName, $Name)) { $fixVer } else { "$fixName@$fixVer" }
        $suffix = if ($breaking) { ' (breaking)' } else { '' }
        $fixDesc = "$target$suffix"
    }

    $sev = if ($SeverityOverride) { $SeverityOverride } else { Get-NpmSeverityOrHigh (Get-Property $Vulnerability 'severity') }
    return [pscustomobject]@{
        Root = $Root; Name = $Name; Severity = $sev; IsDirect = [bool](Get-Property $Vulnerability 'isDirect')
        InstalledVersion = $installedVersion; Range = [string](Get-Property $Vulnerability 'range')
        HasFix = $hasFix; Fix = $fixDesc; Breaking = $breaking; Advisories = $directAdvisories
    }
}

function Resolve-NpmAuditFindings {
    param(
        $Report,
        [Parameter(Mandatory)][string]$Workspace,
        [AllowEmptyCollection()][object[]]$KnownAdvisories = @(),
        [Parameter(Mandatory)][DateOnly]$TodayUtc,
        [System.Collections.IDictionary]$LockfileVersions = $null
    )
    if (-not (Test-ValidNpmAuditReport $Report)) {
        return [pscustomobject]@{
            Workspace = $Workspace; IsValidReport = $false; Outstanding = @(); Known = @()
            MatchedEntries = @(); MatchedEntryKeys = @(); ExpiredEntries = @()
        }
    }

    $vulnerabilities = Get-Property $Report 'vulnerabilities'
    $vulnMap = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($property in $vulnerabilities.PSObject.Properties) { $vulnMap[$property.Name] = $property.Value }

    $knownMap = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($entry in $KnownAdvisories) { if ($null -ne $entry) { $knownMap[$entry.Key] = $entry } }

    # Pass 1: find which nodes can reach at least one advisory object; dead-ends and
    # advisory-free cycles cannot reach an advisory and must count along with their parents.
    $nodeReachesAdvisory = [System.Collections.Generic.Dictionary[string, bool]]::new([StringComparer]::Ordinal)
    foreach ($startName in $vulnMap.Keys) {
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $q = [System.Collections.Generic.Queue[string]]::new()
        [void]$seen.Add($startName); $q.Enqueue($startName)
        $found = $false
        while ($q.Count -gt 0 -and -not $found) {
            $uVia = Get-Property $vulnMap[$q.Dequeue()] 'via'
            if ($uVia -isnot [System.Array]) { continue }
            foreach ($item in $uVia) {
                if (Test-JsonObject $item) { $found = $true; break }
                if ($item -is [string] -and $vulnMap.ContainsKey($item) -and $seen.Add($item)) { $q.Enqueue($item) }
            }
        }
        $nodeReachesAdvisory[$startName] = $found
    }

    $outstandingFindings = [System.Collections.Generic.List[object]]::new()
    $knownFindings = [System.Collections.Generic.List[object]]::new()
    $matchedKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $matchedCounts = [System.Collections.Generic.Dictionary[string, int]]::new([StringComparer]::Ordinal)
    $expiredMap = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)

    # Pass 2: walk per finding with a fresh visited set so cycles evaluate identically in any order.
    foreach ($property in $vulnerabilities.PSObject.Properties) {
        $pkgName = $property.Name
        $vulnerability = $property.Value
        $visited = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $queue = [System.Collections.Generic.Queue[string]]::new()
        [void]$visited.Add($pkgName); $queue.Enqueue($pkgName)

        $allKnown = $true; $reachedAdvisory = $false
        $pkgMatchedEntries = [System.Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)

        while ($queue.Count -gt 0) {
            $currName = $queue.Dequeue()
            $currVuln = $vulnMap[$currName]
            $nodeName = Get-Property $currVuln 'name'
            if ($nodeName -isnot [string] -or -not [StringComparer]::Ordinal.Equals($nodeName, $currName)) { $allKnown = $false }
            if (-not $nodeReachesAdvisory[$currName]) { $allKnown = $false }

            $viaArr = Get-Property $currVuln 'via'
            if ($viaArr -isnot [System.Array] -or $viaArr.Length -eq 0) { $allKnown = $false; continue }

            foreach ($item in $viaArr) {
                if ($item -is [string]) {
                    if ([string]::IsNullOrWhiteSpace($item) -or -not $vulnMap.ContainsKey($item)) { $allKnown = $false }
                    elseif ($visited.Add($item)) { $queue.Enqueue($item) }
                    continue
                }
                if (-not (Test-JsonObject $item)) { $allKnown = $false; continue }

                $reachedAdvisory = $true
                $advName = Get-Property $item 'name'
                $advDep = Get-Property $item 'dependency'
                $advUrl = Get-Property $item 'url'
                $advSev = Resolve-NpmSeverity (Get-Property $item 'severity')

                $ghsaId = $null
                if ($advUrl -is [string] -and $advUrl -cmatch '\Ahttps://github\.com/advisories/(GHSA-[a-z0-9]{4}-[a-z0-9]{4}-[a-z0-9]{4})\z') {
                    $ghsaId = $Matches[1]
                }
                $identityValid = ($advName -is [string] -and [StringComparer]::Ordinal.Equals($advName, $currName)) -and
                    ($advDep -is [string] -and [StringComparer]::Ordinal.Equals($advDep, $currName)) -and
                    ($null -ne $ghsaId) -and ($null -ne $advSev)
                if (-not $identityValid) { $allKnown = $false; continue }

                $key = "$ghsaId|$currName|$Workspace"
                if (-not $knownMap.ContainsKey($key)) { $allKnown = $false; continue }

                $entry = $knownMap[$key]
                [void]$matchedKeys.Add($key)
                if ($TodayUtc -gt $entry.ExpiresDate) { $expiredMap[$key] = $entry; $allKnown = $false }
                else { $pkgMatchedEntries[$key] = $entry }
            }
        }

        foreach ($entryKey in $pkgMatchedEntries.Keys) {
            if (-not $matchedCounts.ContainsKey($entryKey)) { $matchedCounts[$entryKey] = 0 }
            $matchedCounts[$entryKey]++
        }

        $finding = New-NpmFinding -Root $Workspace -Name $pkgName -Vulnerability $vulnerability -LockfileVersions $LockfileVersions
        if ($allKnown -and $reachedAdvisory) {
            $finding | Add-Member -NotePropertyName 'MatchedEntries' -NotePropertyValue @($pkgMatchedEntries.Values | Sort-Object Advisory, Package, Workspace)
            $knownFindings.Add($finding)
        }
        else { $outstandingFindings.Add($finding) }
    }

    foreach ($entry in $KnownAdvisories) {
        if ($null -ne $entry -and $entry.Workspace -ceq $Workspace -and $TodayUtc -gt $entry.ExpiresDate) {
            $expiredMap[$entry.Key] = $entry
        }
    }

    $matchedEntriesSummary = @($matchedCounts.Keys | ForEach-Object {
            [pscustomobject]@{ Entry = $knownMap[$_]; AffectedPackages = $matchedCounts[$_] }
        } | Sort-Object { $_.Entry.Workspace }, { $_.Entry.Package }, { $_.Entry.Advisory })

    return [pscustomobject]@{
        Workspace = $Workspace; IsValidReport = $true
        Outstanding = $outstandingFindings.ToArray(); Known = $knownFindings.ToArray()
        MatchedEntries = $matchedEntriesSummary; MatchedEntryKeys = @($matchedKeys | Sort-Object)
        ExpiredEntries = @($expiredMap.Values | Sort-Object Advisory, Package, Workspace)
    }
}

function Get-UnusedKnownAdvisories {
    param([AllowEmptyCollection()][object[]]$KnownAdvisories = @(), [AllowEmptyCollection()][object[]]$WorkspaceResults = @())
    if ($KnownAdvisories.Count -eq 0 -or $WorkspaceResults.Count -eq 0) { return ,@() }

    $validByWorkspace = [System.Collections.Generic.Dictionary[string, bool]]::new([StringComparer]::Ordinal)
    $matchedKeys = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $allValid = $true

    foreach ($result in $WorkspaceResults) {
        if ($null -eq $result) { $allValid = $false; continue }
        $isValid = [bool](Get-Property $result 'IsValidReport')
        $validByWorkspace[[string](Get-Property $result 'Workspace')] = $isValid
        if (-not $isValid) { $allValid = $false; continue }
        $keys = Get-Property $result 'MatchedEntryKeys'
        if ($null -ne $keys) { foreach ($k in $keys) { if ($k) { [void]$matchedKeys.Add([string]$k) } } }
    }

    $unused = [System.Collections.Generic.List[object]]::new()
    foreach ($entry in $KnownAdvisories) {
        if ($null -eq $entry) { continue }
        if ($validByWorkspace.ContainsKey($entry.Workspace)) {
            if ($validByWorkspace[$entry.Workspace] -and -not $matchedKeys.Contains($entry.Key)) { $unused.Add($entry) }
        }
        elseif ($allValid) { $unused.Add($entry) }
    }
    return ,@($unused | Sort-Object Workspace, Package, Advisory)
}

function Test-DependencyAuditGate {
    param(
        [Parameter(Mandatory)][string]$Threshold,
        [AllowEmptyString()][string]$NuGetMaxSeverity = 'none',
        [AllowEmptyString()][string]$NpmMaxSeverity = 'none',
        [string]$NuGetOutcome = 'success',
        [string]$NpmOutcome = 'success'
    )
    if ($NuGetOutcome -ne 'success') {
        return [pscustomobject]@{ Passed = $false; Message = 'NuGet audit failed; see the job summary and step logs.' }
    }
    if ($NpmOutcome -ne 'success') {
        return [pscustomobject]@{ Passed = $false; Message = 'npm audit failed or gave no valid report; see the job summary and step logs.' }
    }

    $parsedSeverities = [System.Collections.Generic.List[string]]::new()
    foreach ($pair in @(@('NuGet', $NuGetMaxSeverity), @('npm', $NpmMaxSeverity))) {
        $label = $pair[0]
        $raw = $pair[1]
        if ([string]::IsNullOrWhiteSpace($raw)) {
            return [pscustomobject]@{ Passed = $false; Message = "$label audit reported success without a severity output; see the job summary and step logs." }
        }
        $norm = $raw.Trim().ToLowerInvariant()
        if ($norm -ne 'none' -and $null -eq (Resolve-NpmSeverity $norm)) {
            return [pscustomobject]@{ Passed = $false; Message = "$label audit reported success with an unrecognized severity output '$raw'; see the job summary and step logs." }
        }
        $parsedSeverities.Add($norm)
    }

    $normalizedThreshold = $Threshold.Trim().ToLowerInvariant()
    if ($normalizedThreshold -eq 'none') {
        return [pscustomobject]@{ Passed = $true; Message = 'Severity gate disabled (threshold is none).' }
    }
    $thresholdRank = if ($script:NpmSeverityRank.ContainsKey($normalizedThreshold)) { $script:NpmSeverityRank[$normalizedThreshold] } else { 3 }
    $worst = 0
    foreach ($sev in $parsedSeverities) {
        $resolved = Resolve-NpmSeverity $sev
        if ($null -ne $resolved -and $script:NpmSeverityRank[$resolved] -gt $worst) { $worst = $script:NpmSeverityRank[$resolved] }
    }
    if ($worst -ge $thresholdRank) {
        return [pscustomobject]@{ Passed = $false; Message = "Vulnerabilities at or above '$normalizedThreshold' are still unfixed after this run; see the job summary." }
    }
    return [pscustomobject]@{ Passed = $true; Message = "No unfixed vulnerabilities at or above '$normalizedThreshold'." }
}

function Format-NpmAuditMarkdown {
    param(
        [AllowEmptyCollection()][object[]]$Outstanding = @(),
        [AllowEmptyCollection()][object[]]$Known = @(),
        [AllowEmptyCollection()][object[]]$MatchedEntries = @(),
        [AllowEmptyCollection()][object[]]$ExpiredEntries = @(),
        [AllowEmptyCollection()][object[]]$UnusedEntries = @(),
        [AllowEmptyCollection()][object[]]$FailedWorkspaces = @()
    )
    $md = [System.Collections.Generic.List[string]]::new()
    $md.Add('## npm'); $md.Add('')

    if ($FailedWorkspaces.Count -gt 0) {
        $md.Add('> [!WARNING]')
        $md.Add("> This npm report is incomplete: $($FailedWorkspaces.Count) workspace(s) failed. Findings from workspaces that succeeded are listed below.")
        $md.Add('')
        $md.Add('| Failed workspace | Error |')
        $md.Add('| --- | --- |')
        foreach ($failure in $FailedWorkspaces) {
            $msg = ([string]$failure.Error -replace '[\r\n]+', ' ').Replace('|', '\|')
            $md.Add("| ``$($failure.Workspace)`` | $msg |")
        }
        $md.Add('')
    }

    if ($Outstanding.Count -eq 0 -and $Known.Count -eq 0) {
        if ($FailedWorkspaces.Count -gt 0) {
            $md.Add('No known vulnerabilities were found in the workspaces that scanned successfully, but the report is incomplete.')
        }
        else {
            $md.Add('No known vulnerabilities in any npm workspace.')
        }
    }
    else {
        $fixable = @($Outstanding | Where-Object { [bool](Get-Property $_ 'HasFix') })
        $manual = @($Outstanding | Where-Object { -not [bool](Get-Property $_ 'HasFix') })

        if ($fixable.Count -gt 0) {
            $md.Add('### Fix available'); $md.Add('')
            $md.Add('| Package | Workspace | Severity | Installed | Vulnerable range | Fix | Advisories |')
            $md.Add('| --- | --- | --- | --- | --- | --- | --- |')
            foreach ($f in $fixable | Sort-Object @{ Expression = { $script:NpmSeverityRank[$_.Severity] }; Descending = $true }, Name) {
                $links = (@($f.Advisories | Where-Object { $null -ne $_ -and -not [string]::IsNullOrWhiteSpace($_.Url) }) |
                        ForEach-Object { "[$($_.Title)]($($_.Url))" }) -join '<br>'
                if (-not $links) { $links = '-' }
                $installed = [string](Get-Property $f 'InstalledVersion')
                if ([string]::IsNullOrWhiteSpace($installed)) { $installed = '-' }
                $md.Add("| $($f.Name) | $($f.Root) | $($f.Severity) | $installed | ``$($f.Range)`` | $($f.Fix) | $links |")
            }
            $md.Add('')
        }
        if ($manual.Count -gt 0) {
            $md.Add('### Needs a human'); $md.Add('')
            $md.Add('| Package | Workspace | Severity | Installed | Direct | Vulnerable range | Fix | Advisories |')
            $md.Add('| --- | --- | --- | --- | --- | --- | --- | --- |')
            foreach ($f in $manual | Sort-Object @{ Expression = { $script:NpmSeverityRank[$_.Severity] }; Descending = $true }, Name) {
                $links = (@($f.Advisories | Where-Object { $null -ne $_ -and -not [string]::IsNullOrWhiteSpace($_.Url) }) |
                        ForEach-Object { "[$($_.Title)]($($_.Url))" }) -join '<br>'
                if (-not $links) { $links = '-' }
                $installed = [string](Get-Property $f 'InstalledVersion')
                if ([string]::IsNullOrWhiteSpace($installed)) { $installed = '-' }
                $direct = if ($f.IsDirect) { 'yes' } else { 'no' }
                $md.Add("| $($f.Name) | $($f.Root) | $($f.Severity) | $installed | $direct | ``$($f.Range)`` | $($f.Fix) | $links |")
            }
            $md.Add('')
        }
        elseif ($Outstanding.Count -eq 0 -and $Known.Count -gt 0) {
            $md.Add('No unexempted vulnerabilities remain.'); $md.Add('')
        }
        if ($MatchedEntries.Count -gt 0) {
            $md.Add('### Known advisories'); $md.Add('')
            $md.Add('| Advisory | Package | Workspace | Last valid day (UTC) | Affected packages | Reason |')
            $md.Add('| --- | --- | --- | --- | --- | --- |')
            foreach ($g in $MatchedEntries | Sort-Object { $_.Entry.Workspace }, { $_.Entry.Package }, { $_.Entry.Advisory }) {
                $e = $g.Entry
                $md.Add("| [$($e.Advisory)](https://github.com/advisories/$($e.Advisory)) | $($e.Package) | $($e.Workspace) | $($e.Expires) | $($g.AffectedPackages) | $($e.Reason.Replace('|', '\|')) |")
            }
            $md.Add('')
            if ($Known.Count -gt 0) {
                $md.Add("<details><summary>Known affected packages ($($Known.Count))</summary>"); $md.Add('')
                $md.Add('| Package | Severity | Workspace | Matched advisories |'); $md.Add('| --- | --- | --- | --- |')
                foreach ($f in $Known | Sort-Object @{ Expression = { $script:NpmSeverityRank[$_.Severity] }; Descending = $true }, Name) {
                    $entries = Get-Property $f 'MatchedEntries'
                    $ids = if ($null -ne $entries) { ($entries | ForEach-Object { $_.Advisory }) -join ', ' } else { '' }
                    $md.Add("| $($f.Name) | $($f.Severity) | $($f.Root) | $ids |")
                }
                $md.Add(''); $md.Add('</details>'); $md.Add('')
            }
        }
    }

    if ($ExpiredEntries.Count -gt 0) {
        $md.Add('### Expired known-advisory entries'); $md.Add('')
        $md.Add('The following entries have expired and exempt nothing; matching findings are counted above:'); $md.Add('')
        $md.Add('| Advisory | Package | Workspace | Last valid day (UTC) | Reason |'); $md.Add('| --- | --- | --- | --- | --- |')
        foreach ($e in $ExpiredEntries | Sort-Object Workspace, Package, Advisory) {
            $md.Add("| [$($e.Advisory)](https://github.com/advisories/$($e.Advisory)) | $($e.Package) | $($e.Workspace) | $($e.Expires) | $($e.Reason.Replace('|', '\|')) |")
        }
        $md.Add('')
    }

    if ($UnusedEntries.Count -gt 0) {
        $md.Add('### Unused known-advisory entries'); $md.Add('')
        $md.Add('The following entries matched nothing in the audit report — remove this entry:'); $md.Add('')
        $md.Add('| Advisory | Package | Workspace | Last valid day (UTC) | Action |'); $md.Add('| --- | --- | --- | --- | --- |')
        foreach ($e in $UnusedEntries | Sort-Object Workspace, Package, Advisory) {
            $md.Add("| [$($e.Advisory)](https://github.com/advisories/$($e.Advisory)) | $($e.Package) | $($e.Workspace) | $($e.Expires) | remove this entry |")
        }
        $md.Add('')
    }

    return ($md -join "`n").TrimEnd()
}
