#Requires -Version 7.2
Set-StrictMode -Version Latest

$script:NuGetSeverityRank = @{ 'low' = 1; 'moderate' = 2; 'high' = 3; 'critical' = 4 }

function Get-NuGetProperty {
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

function Get-NuGetPropertyItem {
    param($InputObject, [Parameter(Mandatory)][string]$Name)
    $value = Get-NuGetProperty $InputObject $Name
    if ($null -eq $value) { return }
    $value
}

function Test-NuGetJsonObject {
    param($Value)
    return ($null -ne $Value) -and (($Value -is [pscustomobject]) -or ($Value -is [System.Collections.IDictionary]))
}

function Test-NuGetJsonInteger {
    param($Value)
    return ($Value -is [int]) -or ($Value -is [long])
}

function Resolve-NuGetSeverity {
    param($Severity)
    if ($Severity -isnot [string] -or [string]::IsNullOrWhiteSpace($Severity)) { return $null }
    $normalized = $Severity.Trim().ToLowerInvariant()
    if ($script:NuGetSeverityRank.ContainsKey($normalized)) { return $normalized }
    return $null
}

function Get-NuGetSeverityOrHigh {
    param($Severity)
    $resolved = Resolve-NuGetSeverity $Severity
    if ($null -ne $resolved) { return $resolved }
    return 'high'
}

# ---------------------------------------------------------------------------
# NuGet version comparison
#
# [semver] cannot be used: NuGet allows a fourth numeric field (SonarAnalyzer ships
# 10.19.0.132793), which System.Management.Automation.SemanticVersion rejects.
# ---------------------------------------------------------------------------

function ConvertTo-NuGetVersionInfo {
    param([Parameter(Mandatory)][string]$Version)

    $value = $Version.Trim()
    $plus = $value.IndexOf('+')            # build metadata is ignored for ordering
    if ($plus -ge 0) { $value = $value.Substring(0, $plus) }

    $prerelease = @()
    $dash = $value.IndexOf('-')
    if ($dash -ge 0) {
        $prerelease = $value.Substring($dash + 1).Split('.')
        $value = $value.Substring(0, $dash)
    }

    $numbers = @(0, 0, 0, 0)
    $parts = $value.Split('.')
    for ($i = 0; $i -lt [Math]::Min(4, $parts.Length); $i++) {
        $parsed = 0
        if ([int]::TryParse($parts[$i], [ref]$parsed)) { $numbers[$i] = $parsed }
    }

    [pscustomobject]@{
        Original   = $Version.Trim()
        Numbers    = $numbers
        Prerelease = $prerelease
    }
}

function Compare-NuGetVersion {
    param([Parameter(Mandatory)][string]$Left, [Parameter(Mandatory)][string]$Right)

    $a = ConvertTo-NuGetVersionInfo $Left
    $b = ConvertTo-NuGetVersionInfo $Right

    for ($i = 0; $i -lt 4; $i++) {
        if ($a.Numbers[$i] -ne $b.Numbers[$i]) { return [Math]::Sign($a.Numbers[$i] - $b.Numbers[$i]) }
    }

    # SemVer: a release outranks any prerelease of the same numbers.
    if ($a.Prerelease.Count -eq 0 -and $b.Prerelease.Count -eq 0) { return 0 }
    if ($a.Prerelease.Count -eq 0) { return 1 }
    if ($b.Prerelease.Count -eq 0) { return -1 }

    $max = [Math]::Max($a.Prerelease.Count, $b.Prerelease.Count)
    for ($i = 0; $i -lt $max; $i++) {
        if ($i -ge $a.Prerelease.Count) { return -1 }
        if ($i -ge $b.Prerelease.Count) { return 1 }

        $left = $a.Prerelease[$i]
        $right = $b.Prerelease[$i]
        $leftNum = 0; $rightNum = 0
        $leftIsNum = [int]::TryParse($left, [ref]$leftNum)
        $rightIsNum = [int]::TryParse($right, [ref]$rightNum)

        if ($leftIsNum -and $rightIsNum) {
            if ($leftNum -ne $rightNum) { return [Math]::Sign($leftNum - $rightNum) }
        }
        elseif ($leftIsNum) { return -1 }
        elseif ($rightIsNum) { return 1 }
        else {
            $cmp = [string]::CompareOrdinal($left, $right)
            if ($cmp -ne 0) { return [Math]::Sign($cmp) }
        }
    }
    return 0
}

# Advisory ranges look like ">= 4.0.0, < 4.5.1" or "= 5.0.0"; clauses are ANDed.
function Test-VersionInRange {
    param([Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$Range)

    foreach ($clause in $Range.Split(',')) {
        $trimmed = $clause.Trim()
        if (-not $trimmed) { continue }

        $match = [regex]::Match($trimmed, '^(?<op>>=|<=|>|<|=)\s*(?<version>.+)$')
        if (-not $match.Success) { return $false }

        $cmp = Compare-NuGetVersion $Version $match.Groups['version'].Value
        $satisfied = switch ($match.Groups['op'].Value) {
            '>=' { $cmp -ge 0 }
            '<=' { $cmp -le 0 }
            '>' { $cmp -gt 0 }
            '<' { $cmp -lt 0 }
            '=' { $cmp -eq 0 }
        }
        if (-not $satisfied) { return $false }
    }
    return $true
}

function ConvertFrom-NuGetScanOutput {
    param(
        [AllowEmptyString()][AllowNull()][string]$Stdout,
        [AllowEmptyString()][AllowNull()][string]$Stderr = '',
        [Parameter(Mandatory)][string]$Target,
        [int]$ExitCode = 0
    )

    $stderrSuffix = if (-not [string]::IsNullOrWhiteSpace($Stderr)) { " Stderr: $($Stderr.Trim())" } else { '' }
    if ($ExitCode -ne 0 -and $ExitCode -ne 1) {
        throw "dotnet list package exited with unexpected code '$ExitCode' for '$Target'.$stderrSuffix"
    }
    if ([string]::IsNullOrWhiteSpace($Stdout)) {
        throw "dotnet list package produced empty stdout for '$Target'.$stderrSuffix"
    }

    try { $report = $Stdout | ConvertFrom-Json -NoEnumerate }
    catch {
        throw "Could not parse NuGet audit stdout JSON for '$Target': $($_.Exception.Message).$stderrSuffix"
    }

    if (-not (Test-NuGetJsonObject $report)) {
        throw "NuGet audit did not return a JSON object for '$Target'.$stderrSuffix"
    }

    $version = Get-NuGetProperty $report 'version'
    if (-not (Test-NuGetJsonInteger $version) -or $version -ne 1) {
        throw "NuGet audit report for '$Target' must have version 1.$stderrSuffix"
    }

    foreach ($problem in @(Get-NuGetPropertyItem $report 'problems')) {
        $level = [string](Get-NuGetProperty $problem 'level')
        if ($level -ieq 'error') {
            $detail = [string](Get-NuGetProperty $problem 'text')
            throw "NuGet audit reported an error for '$Target': $detail$stderrSuffix"
        }
    }

    $projects = Get-NuGetProperty $report 'projects'
    if ($null -eq $projects -or $projects -isnot [System.Array] -or $projects.Length -eq 0) {
        throw "NuGet audit report for '$Target' is missing a non-empty 'projects' array.$stderrSuffix"
    }

    foreach ($project in $projects) {
        foreach ($problem in @(Get-NuGetPropertyItem $project 'problems')) {
            $level = [string](Get-NuGetProperty $problem 'level')
            if ($level -ieq 'error') {
                $detail = [string](Get-NuGetProperty $problem 'text')
                throw "NuGet audit reported a project error for '$Target': $detail$stderrSuffix"
            }
        }
    }

    return $report
}

function ConvertTo-NuGetFindings {
    param(
        [AllowEmptyCollection()][object[]]$Projects = @(),
        [Parameter(Mandatory)][string]$RepositoryRoot
    )

    $findings = [ordered]@{}
    foreach ($project in $Projects) {
        $projectPath = Get-NuGetProperty $project 'path'
        $relative = if ($projectPath) { [IO.Path]::GetRelativePath($RepositoryRoot, $projectPath).Replace('\', '/') } else { '(unknown)' }

        foreach ($framework in @(Get-NuGetPropertyItem $project 'frameworks')) {
            foreach ($scope in @('topLevelPackages', 'transitivePackages')) {
                foreach ($package in @(Get-NuGetPropertyItem $framework $scope)) {
                    $vulnerabilities = @(Get-NuGetPropertyItem $package 'vulnerabilities')
                    if ($vulnerabilities.Count -eq 0) { continue }

                    $id = Get-NuGetProperty $package 'id'
                    $resolved = Get-NuGetProperty $package 'resolvedVersion'
                    $key = "$id/$resolved"

                    if (-not $findings.Contains($key)) {
                        $findings[$key] = [pscustomobject]@{
                            Id              = $id
                            ResolvedVersion = $resolved
                            IsTransitive    = ($scope -eq 'transitivePackages')
                            Severity        = 'low'
                            Advisories      = [System.Collections.Generic.List[string]]::new()
                            Projects        = [System.Collections.Generic.List[string]]::new()
                            FixedVersion    = $null
                            Status          = 'reported'
                            Detail          = $null
                        }
                    }

                    $finding = $findings[$key]
                    # A package can be top-level in one project and transitive in another;
                    # top-level wins because that is the package a direct bump resolves.
                    if ($scope -eq 'topLevelPackages') { $finding.IsTransitive = $false }
                    if (-not $finding.Projects.Contains($relative)) { $finding.Projects.Add($relative) }

                    foreach ($vulnerability in $vulnerabilities) {
                        $url = Get-NuGetProperty $vulnerability 'advisoryurl'
                        if ($url -and -not $finding.Advisories.Contains($url)) { $finding.Advisories.Add($url) }

                        $severity = Get-NuGetSeverityOrHigh (Get-NuGetProperty $vulnerability 'severity')
                        if ($script:NuGetSeverityRank[$severity] -gt $script:NuGetSeverityRank[$finding.Severity]) {
                            $finding.Severity = $severity
                        }
                    }
                }
            }
        }
    }

    return ,@($findings.Values)
}

# Lowest version that no advisory for this package still marks as vulnerable.
function Resolve-NuGetPatchedVersion {
    param(
        [Parameter(Mandatory)][string]$PackageId,
        [Parameter(Mandatory)][string]$CurrentVersion,
        [Parameter(Mandatory)][string[]]$AdvisoryUrls,
        [Parameter(Mandatory)][scriptblock]$AdvisoryResolver
    )

    $entries = [System.Collections.Generic.List[object]]::new()
    foreach ($url in $AdvisoryUrls) {
        $advisory = & $AdvisoryResolver $url
        if (-not $advisory) { return [pscustomobject]@{ Version = $null; Reason = "advisory $url could not be read" } }

        foreach ($entry in @(Get-NuGetPropertyItem $advisory 'vulnerabilities')) {
            $package = Get-NuGetProperty $entry 'package'
            if ((Get-NuGetProperty $package 'ecosystem') -ne 'nuget') { continue }
            if ((Get-NuGetProperty $package 'name') -ne $PackageId) { continue }
            $entries.Add($entry)
        }
    }

    if ($entries.Count -eq 0) {
        return [pscustomobject]@{ Version = $null; Reason = 'no NuGet range found in the advisories' }
    }

    # Walk upward: a patched version can itself fall inside a later advisory's range.
    $candidate = $CurrentVersion
    for ($iteration = 0; $iteration -lt 10; $iteration++) {
        $moved = $false
        foreach ($entry in $entries) {
            $range = Get-NuGetProperty $entry 'vulnerable_version_range'
            if (-not $range -or -not (Test-VersionInRange $candidate $range)) { continue }

            $patched = Get-NuGetProperty $entry 'first_patched_version'
            if (-not $patched) {
                return [pscustomobject]@{ Version = $null; Reason = "no fixed version published for range '$range'" }
            }
            if ((Compare-NuGetVersion $patched $candidate) -gt 0) {
                $candidate = $patched
                $moved = $true
            }
        }
        if (-not $moved) { break }
    }

    if ((Compare-NuGetVersion $candidate $CurrentVersion) -le 0) {
        return [pscustomobject]@{ Version = $null; Reason = 'advisory ranges do not cover the resolved version' }
    }
    return [pscustomobject]@{ Version = $candidate; Reason = $null }
}

function Get-NuGetMaxSeverity {
    param([AllowEmptyCollection()][object[]]$Findings = @())
    $worstRank = -1
    $worstName = 'none'
    foreach ($finding in $Findings) {
        if ($null -eq $finding) { continue }
        $sev = Get-NuGetSeverityOrHigh (Get-NuGetProperty $finding 'Severity')
        $rank = $script:NuGetSeverityRank[$sev]
        if ($rank -gt $worstRank) { $worstRank = $rank; $worstName = $sev }
    }
    return $worstName
}

function Resolve-NuGetAuditFindings {
    param(
        [AllowEmptyCollection()][object[]]$Findings = @(),
        [Parameter(Mandatory)][scriptblock]$AdvisoryResolver,
        [Parameter(Mandatory)][scriptblock]$VersionPublishedChecker
    )

    foreach ($finding in $Findings) {
        if ($finding.IsTransitive) {
            $finding.Status = 'manual-transitive'
            $finding.Detail = 'Transitive dependency; bump the package that pulls it in, or add an explicit reference.'
            continue
        }

        $patched = Resolve-NuGetPatchedVersion -PackageId $finding.Id -CurrentVersion $finding.ResolvedVersion -AdvisoryUrls @($finding.Advisories) -AdvisoryResolver $AdvisoryResolver
        if (-not $patched.Version) {
            $finding.Status = 'manual-no-fix'
            $finding.Detail = $patched.Reason
            continue
        }

        if (-not (& $VersionPublishedChecker $finding.Id $patched.Version)) {
            $finding.Status = 'manual-no-fix'
            $finding.Detail = "The advisory names $($patched.Version) as the fix, but it is not published on nuget.org."
            continue
        }

        $finding.FixedVersion = $patched.Version
        $finding.Status = 'fixable'
    }

    $fixable = @($Findings | Where-Object { $_.Status -eq 'fixable' })
    $manual = @($Findings | Where-Object { $_.Status -like 'manual-*' })
    # Report-only mode never modifies files, so every finding on the scanned commit is
    # still outstanding until a fix is merged.
    $outstanding = @($Findings)
    $worstSeverity = Get-NuGetMaxSeverity -Findings $outstanding

    return [pscustomobject]@{
        Findings    = @($Findings)
        Fixable     = $fixable
        Manual      = $manual
        Outstanding = $outstanding
        MaxSeverity = $worstSeverity
    }
}

function Format-NuGetAuditMarkdown {
    param([Parameter(Mandatory)]$Resolution)

    $findings = @($Resolution.Findings)
    $fixable = @($Resolution.Fixable)
    $manual = @($Resolution.Manual)

    $markdown = [System.Text.StringBuilder]::new()
    [void]$markdown.AppendLine('## NuGet')
    [void]$markdown.AppendLine()

    if ($findings.Count -eq 0) {
        [void]$markdown.AppendLine('No known vulnerabilities in any restored NuGet package.')
        return $markdown.ToString().TrimEnd()
    }

    if ($fixable.Count -gt 0) {
        [void]$markdown.AppendLine('### Fix available')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Package | Severity | From | To | Advisories |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | --- |')
        foreach ($finding in $fixable | Sort-Object @{ Expression = { $script:NuGetSeverityRank[(Get-NuGetSeverityOrHigh $_.Severity)] }; Descending = $true }, Id) {
            $sev = Get-NuGetSeverityOrHigh $finding.Severity
            $links = ($finding.Advisories | ForEach-Object { "[$($_.TrimEnd('/').Split('/')[-1])]($_)" }) -join '<br>'
            if (-not $links) { $links = '-' }
            [void]$markdown.AppendLine("| $($finding.Id) | $sev | $($finding.ResolvedVersion) | $($finding.FixedVersion) | $links |")
        }
        [void]$markdown.AppendLine()
    }

    if ($manual.Count -gt 0) {
        [void]$markdown.AppendLine('### Needs a human')
        [void]$markdown.AppendLine()
        [void]$markdown.AppendLine('| Package | Severity | Installed | Reason | Advisories |')
        [void]$markdown.AppendLine('| --- | --- | --- | --- | --- |')
        foreach ($finding in $manual | Sort-Object @{ Expression = { $script:NuGetSeverityRank[(Get-NuGetSeverityOrHigh $_.Severity)] }; Descending = $true }, Id) {
            $sev = Get-NuGetSeverityOrHigh $finding.Severity
            $reason = switch ($finding.Status) {
                'manual-transitive' { 'transitive dependency' }
                'manual-no-fix' { 'no published fix' }
                default { 'manual review' }
            }
            $links = ($finding.Advisories | ForEach-Object { "[$($_.TrimEnd('/').Split('/')[-1])]($_)" }) -join '<br>'
            if (-not $links) { $links = '-' }
            [void]$markdown.AppendLine("| $($finding.Id) | $sev | $($finding.ResolvedVersion) | $reason | $links |")
        }

        foreach ($finding in $manual | Sort-Object @{ Expression = { $script:NuGetSeverityRank[(Get-NuGetSeverityOrHigh $_.Severity)] }; Descending = $true }, Id) {
            $sev = Get-NuGetSeverityOrHigh $finding.Severity
            [void]$markdown.AppendLine()
            [void]$markdown.AppendLine("**$($finding.Id) $($finding.ResolvedVersion)** ($sev) - referenced by: $(($finding.Projects | Select-Object -First 5) -join ', ')")
            if ($finding.Detail) {
                [void]$markdown.AppendLine()
                [void]$markdown.AppendLine($finding.Detail)
            }
        }
    }

    return $markdown.ToString().TrimEnd()
}
