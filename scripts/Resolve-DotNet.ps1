# Shared global.json-aware .NET SDK resolver for TabDock scripts and hooks.
# Dot-source this file and call Resolve-TabDockDotNet or Use-TabDockDotNet.

function Get-TabDockGlobalJsonPolicy {
    param(
        [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot)
    )

    $globalJsonPath = Join-Path $RepoRoot 'global.json'
    if (-not (Test-Path -LiteralPath $globalJsonPath -PathType Leaf)) {
        throw "global.json is missing from the repository root: $globalJsonPath"
    }

    $raw = Get-Content -LiteralPath $globalJsonPath -Raw
    try {
        $parsed = $raw | ConvertFrom-Json
    }
    catch {
        throw "global.json is not valid JSON ($globalJsonPath): $($_.Exception.Message)"
    }

    if ($null -eq $parsed -or $null -eq $parsed.sdk -or [string]::IsNullOrWhiteSpace([string]$parsed.sdk.version)) {
        throw "global.json does not declare sdk.version ($globalJsonPath)."
    }

    $rollForward = if (-not [string]::IsNullOrWhiteSpace([string]$parsed.sdk.rollForward)) {
        [string]$parsed.sdk.rollForward
    }
    else {
        'latestPatch'
    }

    $allowPrerelease = $true
    if ($null -ne $parsed.sdk.PSObject.Properties['allowPrerelease']) {
        $allowPrerelease = [bool]$parsed.sdk.allowPrerelease
    }

    return [pscustomobject]@{
        Path            = $globalJsonPath
        Version         = ([string]$parsed.sdk.version).Trim()
        RollForward     = $rollForward.Trim()
        AllowPrerelease = $allowPrerelease
    }
}

function ConvertTo-TabDockSdkVersion {
    param(
        [Parameter(Mandatory)]
        [string]$VersionString
    )

    if ($VersionString.Trim() -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?$') {
        return $null
    }

    $major = [int]$Matches[1]
    $minor = [int]$Matches[2]
    $patch = [int]$Matches[3]
    $prerelease = if ($Matches.Count -ge 5 -and -not [string]::IsNullOrEmpty($Matches[4])) { $Matches[4] } else { '' }

    return [pscustomobject]@{
        Raw          = $VersionString.Trim()
        Major        = $major
        Minor        = $minor
        Patch        = $patch
        FeatureBand  = [int][Math]::Floor($patch / 100)
        Prerelease   = $prerelease
        IsPrerelease = (-not [string]::IsNullOrEmpty($prerelease))
    }
}

function Compare-TabDockSdkVersion {
    param(
        [Parameter(Mandatory)][object]$Left,
        [Parameter(Mandatory)][object]$Right
    )

    if ($Left.Major -ne $Right.Major) { return $Left.Major.CompareTo($Right.Major) }
    if ($Left.Minor -ne $Right.Minor) { return $Left.Minor.CompareTo($Right.Minor) }
    if ($Left.Patch -ne $Right.Patch) { return $Left.Patch.CompareTo($Right.Patch) }

    if (-not $Left.IsPrerelease -and -not $Right.IsPrerelease) { return 0 }
    if (-not $Left.IsPrerelease -and $Right.IsPrerelease) { return 1 }
    if ($Left.IsPrerelease -and -not $Right.IsPrerelease) { return -1 }

    $leftParts = $Left.Prerelease.Split('.')
    $rightParts = $Right.Prerelease.Split('.')
    $count = [Math]::Min($leftParts.Length, $rightParts.Length)
    for ($i = 0; $i -lt $count; $i++) {
        $l = $leftParts[$i]
        $r = $rightParts[$i]
        $lNum = 0
        $rNum = 0
        $lIsNum = [int]::TryParse($l, [ref]$lNum)
        $rIsNum = [int]::TryParse($r, [ref]$rNum)
        if ($lIsNum -and $rIsNum) {
            if ($lNum -ne $rNum) { return $lNum.CompareTo($rNum) }
        }
        elseif ($lIsNum -and -not $rIsNum) {
            return -1
        }
        elseif (-not $lIsNum -and $rIsNum) {
            return 1
        }
        else {
            $cmp = [string]::Compare($l, $r, [StringComparison]::Ordinal)
            if ($cmp -ne 0) { return $cmp }
        }
    }
    return $leftParts.Length.CompareTo($rightParts.Length)
}

function Test-TabDockSdkVersionMatch {
    param(
        [Parameter(Mandatory)][object]$Candidate,
        [Parameter(Mandatory)][object]$Required,
        [Parameter(Mandatory)][string]$RollForward,
        [Parameter(Mandatory)][bool]$AllowPrerelease
    )

    if ($Candidate.IsPrerelease -and (-not $AllowPrerelease)) {
        return $false
    }

    $cmp = Compare-TabDockSdkVersion -Left $Candidate -Right $Required
    if ($cmp -lt 0) {
        return $false
    }

    switch ($RollForward.ToLowerInvariant()) {
        'disable' {
            return ($cmp -eq 0)
        }
        { $_ -in @('patch', 'latestpatch') } {
            return ($Candidate.Major -eq $Required.Major) -and
                ($Candidate.Minor -eq $Required.Minor) -and
                ($Candidate.FeatureBand -eq $Required.FeatureBand)
        }
        { $_ -in @('feature', 'latestfeature') } {
            return ($Candidate.Major -eq $Required.Major) -and
                ($Candidate.Minor -eq $Required.Minor)
        }
        { $_ -in @('minor', 'latestminor') } {
            return ($Candidate.Major -eq $Required.Major)
        }
        { $_ -in @('major', 'latestmajor') } {
            return $true
        }
        default {
            throw "Unsupported global.json sdk.rollForward value: '$RollForward'"
        }
    }
}

function Select-TabDockBestSdk {
    param(
        [object[]]$Candidates,
        [object]$Required,
        [string]$RollForward
    )

    if ($null -eq $Candidates -or $Candidates.Count -eq 0) {
        return $null
    }

    $policy = $RollForward.ToLowerInvariant()
    if ($policy -in @('disable', 'latestpatch', 'latestfeature', 'latestminor', 'latestmajor')) {
        $best = $Candidates[0]
        for ($i = 1; $i -lt $Candidates.Count; $i++) {
            if ((Compare-TabDockSdkVersion -Left $Candidates[$i] -Right $best) -gt 0) {
                $best = $Candidates[$i]
            }
        }
        return $best
    }

    # Non-latest roll-forward policies prefer exact match, otherwise the lowest
    # compatible band (Major, Minor, FeatureBand) with the highest patch inside it.
    foreach ($m in $Candidates) {
        if ((Compare-TabDockSdkVersion -Left $m -Right $Required) -eq 0) {
            return $m
        }
    }

    $best = $Candidates[0]
    for ($i = 1; $i -lt $Candidates.Count; $i++) {
        $cand = $Candidates[$i]
        $sameBand = ($cand.Major -eq $best.Major) -and ($cand.Minor -eq $best.Minor) -and ($cand.FeatureBand -eq $best.FeatureBand)
        if ($sameBand) {
            if ((Compare-TabDockSdkVersion -Left $cand -Right $best) -gt 0) {
                $best = $cand
            }
        }
        else {
            $isLowerBand = ($cand.Major -lt $best.Major) -or
                (($cand.Major -eq $best.Major) -and ($cand.Minor -lt $best.Minor)) -or
                (($cand.Major -eq $best.Major) -and ($cand.Minor -eq $best.Minor) -and ($cand.FeatureBand -lt $best.FeatureBand))
            if ($isLowerBand) {
                $best = $cand
            }
        }
    }
    return $best
}

function Resolve-TabDockDotNet {
    param(
        [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot)
    )

    $policy = Get-TabDockGlobalJsonPolicy -RepoRoot $RepoRoot
    $required = ConvertTo-TabDockSdkVersion -VersionString $policy.Version
    if ($null -eq $required) {
        throw "Could not parse sdk.version '$($policy.Version)' from $($policy.Path)."
    }

    $rawCandidates = [System.Collections.Generic.List[object]]::new()

    $pathCmd = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $pathCmd -and -not [string]::IsNullOrWhiteSpace($pathCmd.Source)) {
        $rawCandidates.Add([pscustomobject]@{ Path = $pathCmd.Source; Source = 'PATH' })
    }

    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $rawCandidates.Add([pscustomobject]@{
            Path   = (Join-Path $env:DOTNET_ROOT 'dotnet.exe')
            Source = 'DOTNET_ROOT'
        })
    }

    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $rawCandidates.Add([pscustomobject]@{
            Path   = (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')
            Source = 'LocalAppData'
        })
    }

    if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
        $rawCandidates.Add([pscustomobject]@{
            Path   = (Join-Path $env:USERPROFILE '.dotnet\dotnet.exe')
            Source = 'UserProfile'
        })
    }

    $programFilesDotnet = if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    }
    else {
        'C:\Program Files\dotnet\dotnet.exe'
    }
    $rawCandidates.Add([pscustomobject]@{
        Path   = $programFilesDotnet
        Source = 'ProgramFiles'
    })
    if (-not [string]::Equals($programFilesDotnet, 'C:\Program Files\dotnet\dotnet.exe', [StringComparison]::OrdinalIgnoreCase)) {
        $rawCandidates.Add([pscustomobject]@{
            Path   = 'C:\Program Files\dotnet\dotnet.exe'
            Source = 'ProgramFiles'
        })
    }

    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $previousExitCode = $global:LASTEXITCODE

    try {
        foreach ($candidate in $rawCandidates) {
            if ([string]::IsNullOrWhiteSpace($candidate.Path)) { continue }
            if (-not (Test-Path -LiteralPath $candidate.Path -PathType Leaf)) { continue }

            $fullPath = [IO.Path]::GetFullPath($candidate.Path)
            if (-not $seen.Add($fullPath)) { continue }

            $sdkLines = $null
            $exitCode = 1
            try {
                $global:LASTEXITCODE = 0
                $sdkLines = & $fullPath --list-sdks 2>$null
                $exitCode = $LASTEXITCODE
            }
            catch {
                continue
            }
            if ($exitCode -ne 0 -or $null -eq $sdkLines) { continue }

            $matching = [System.Collections.Generic.List[object]]::new()
            foreach ($line in @($sdkLines)) {
                $text = [string]$line
                if ($text -match '^\s*(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\s+\[') {
                    $parsedSdk = ConvertTo-TabDockSdkVersion -VersionString $Matches[1]
                    if ($null -ne $parsedSdk -and (Test-TabDockSdkVersionMatch -Candidate $parsedSdk -Required $required -RollForward $policy.RollForward -AllowPrerelease $policy.AllowPrerelease)) {
                        $matching.Add($parsedSdk)
                    }
                }
            }

            if ($matching.Count -gt 0) {
                $selected = Select-TabDockBestSdk -Candidates $matching.ToArray() -Required $required -RollForward $policy.RollForward
                return [pscustomobject]@{
                    DotNetExe  = $fullPath
                    DotNetRoot = Split-Path -Parent $fullPath
                    SdkVersion = $selected.Raw
                    Source     = $candidate.Source
                }
            }
        }
    }
    finally {
        $global:LASTEXITCODE = $previousExitCode
    }

    return $null
}

function Use-TabDockDotNet {
    param(
        [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
        [object]$Resolved = $null,
        [switch]$PassThru
    )

    if ($null -eq $Resolved) {
        $Resolved = Resolve-TabDockDotNet -RepoRoot $RepoRoot
    }
    if ($null -eq $Resolved) {
        $policy = Get-TabDockGlobalJsonPolicy -RepoRoot $RepoRoot
        $searchedList = [System.Collections.Generic.List[string]]::new()
        $searchedList.Add('PATH (dotnet)')
        if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
            $searchedList.Add((Join-Path $env:DOTNET_ROOT 'dotnet.exe'))
        }
        $searchedList.Add($(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe' } else { '%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe' }))
        $searchedList.Add($(if ($env:USERPROFILE) { Join-Path $env:USERPROFILE '.dotnet\dotnet.exe' } else { '%USERPROFILE%\.dotnet\dotnet.exe' }))
        $searchedList.Add($(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' } else { 'C:\Program Files\dotnet\dotnet.exe' }))
        $searched = $searchedList -join ', '
        throw (
            "No .NET SDK satisfying global.json (version=$($policy.Version), rollForward=$($policy.RollForward)) was found. " +
            "Searched: $searched. " +
            "Install a compatible .NET 10 SDK via 'winget install Microsoft.DotNet.SDK.10' or dotnet-install.ps1 -Channel 10.0."
        )
    }

    $env:DOTNET_ROOT = $Resolved.DotNetRoot
    $normalizedRoot = [IO.Path]::TrimEndingDirectorySeparator($Resolved.DotNetRoot)
    $currentPathEntries = if ([string]::IsNullOrEmpty($env:PATH)) { @() } else { $env:PATH.Split(';') }
    $firstEntry = if ($currentPathEntries.Count -gt 0) { [IO.Path]::TrimEndingDirectorySeparator($currentPathEntries[0]) } else { '' }
    if (-not [string]::Equals($firstEntry, $normalizedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        $env:PATH = "$($Resolved.DotNetRoot);$env:PATH"
    }

    $global:LASTEXITCODE = 0
    if ($PassThru) {
        return $Resolved
    }
    return $Resolved.DotNetExe
}

function Find-TabDockWindowsDesktopRuntime10 {
    param(
        [string]$PrimaryDotNetExe = $null,
        [switch]$SystemDiscoverableOnly
    )

    $candidates = [System.Collections.Generic.List[string]]::new()

    if (-not $SystemDiscoverableOnly -and -not [string]::IsNullOrWhiteSpace($PrimaryDotNetExe)) {
        $candidates.Add($PrimaryDotNetExe)
    }

    # Persistent User/Machine DOTNET_ROOT_X64 and DOTNET_ROOT (from registry),
    # which Explorer / Start Menu apphosts inherit — deliberately ignoring
    # ephemeral process-level $env:DOTNET_ROOT.
    foreach ($varName in @('DOTNET_ROOT_X64', 'DOTNET_ROOT')) {
        foreach ($scope in @('User', 'Machine')) {
            try {
                $persistedRoot = [Environment]::GetEnvironmentVariable($varName, $scope)
                if (-not [string]::IsNullOrWhiteSpace($persistedRoot)) {
                    $candidates.Add((Join-Path $persistedRoot.Trim() 'dotnet.exe'))
                }
            }
            catch { }
        }
    }

    $programFilesDotnet = if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    }
    else {
        'C:\Program Files\dotnet\dotnet.exe'
    }
    $candidates.Add($programFilesDotnet)
    if (-not [string]::Equals($programFilesDotnet, 'C:\Program Files\dotnet\dotnet.exe', [StringComparison]::OrdinalIgnoreCase)) {
        $candidates.Add('C:\Program Files\dotnet\dotnet.exe')
    }

    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $previousExitCode = $global:LASTEXITCODE

    try {
        foreach ($candidate in $candidates) {
            if ([string]::IsNullOrWhiteSpace($candidate)) { continue }
            if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }

            $fullPath = [IO.Path]::GetFullPath($candidate)
            if (-not $seen.Add($fullPath)) { continue }

            try {
                $global:LASTEXITCODE = 0
                $runtimes = & $fullPath --list-runtimes 2>$null
                if ($LASTEXITCODE -ne 0 -or $null -eq $runtimes) { continue }
                $match = @($runtimes) | Where-Object { ([string]$_) -match '^Microsoft\.WindowsDesktop\.App\s+10\.' } | Select-Object -Last 1
                if ($match) {
                    return ([string]$match).Trim()
                }
            }
            catch { }
        }
    }
    finally {
        $global:LASTEXITCODE = $previousExitCode
    }

    return $null
}
