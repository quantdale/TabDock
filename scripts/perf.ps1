<#
.SYNOPSIS
    Runs TabDock's non-gating performance measurements and build timing probes.
.DESCRIPTION
    Builds the isolated tests/Performance runner when needed, exercises real
    DiagnosticTrace, LoggingService, CapturePickerViewModel.Refresh, and
    PersistenceService paths, and writes a machine-readable JSON report. The
    report is evidence for engineering decisions only; this script never fails
    on a performance threshold.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateSet('all', 'trace', 'logging', 'picker', 'persistence')]
    [string]$Scenario = 'all',
    [string]$OutputPath = '' ,
    [switch]$SkipBuild,
    [switch]$IncludeBuildMatrix
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$null = Use-TabDockDotNet -RepoRoot $repoRoot

$project = Join-Path $repoRoot 'tests\Performance\TabDock.Performance.csproj'
$runner = Join-Path $repoRoot "tests\Performance\bin\$Configuration\net10.0-windows\win-x64\TabDock.Performance.exe"
$shaOutput = & git -C $repoRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($shaOutput)) {
    throw "git rev-parse HEAD failed with exit code $LASTEXITCODE"
}
$sha = ([string]$shaOutput).Trim()
$env:TABDOCK_PERF_CONFIGURATION = $Configuration
$env:TABDOCK_PERF_GIT_SHA = $sha
$matrixRoot = Join-Path ([IO.Path]::GetTempPath()) "TabDock-perf-build-$PID-$([Guid]::NewGuid().ToString('N'))"

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot ("artifacts\perf\perf-{0:yyyyMMdd-HHmmss-fff}-{1}.json" -f (Get-Date), $PID)
}

function Measure-CommandDuration {
    param([string]$Name, [scriptblock]$Body)

    $global:LASTEXITCODE = 0
    $timer = [Diagnostics.Stopwatch]::StartNew()
    & $Body
    $exitCode = $LASTEXITCODE
    $timer.Stop()
    if ($exitCode -ne 0) {
        throw "$Name failed with exit code $exitCode"
    }
    [pscustomobject]@{
        name = $Name
        elapsedMs = [Math]::Round($timer.Elapsed.TotalMilliseconds, 3)
    }
}

$buildMeasurements = @()
Push-Location $repoRoot
try {
    if (-not $SkipBuild) {
        $buildMeasurements += Measure-CommandDuration "performance-runner-build-$Configuration" {
            dotnet build $project -c $Configuration --nologo | Out-Host
        }
    }

    if ($IncludeBuildMatrix) {
        New-Item -ItemType Directory -Path $matrixRoot -Force | Out-Null
        $restoreProjects = @(
            @{ name = 'restore-solution-audited'; path = $repoRoot + '\TabDock.sln' },
            @{ name = 'restore-validation-driver-audited'; path = $repoRoot + '\tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj' },
            @{ name = 'restore-guinea-pig-audited'; path = $repoRoot + '\tests\ValidationDriver\TabDock.GuineaPig\TabDock.GuineaPig.csproj' }
        )
        foreach ($restoreProject in $restoreProjects) {
            $buildMeasurements += Measure-CommandDuration $restoreProject.name {
                dotnet restore $restoreProject.path --nologo | Out-Host
            }
        }
        $buildMeasurements += Measure-CommandDuration "build-solution-$Configuration" {
            dotnet build (Join-Path $repoRoot 'TabDock.sln') -c $Configuration --no-restore --nologo | Out-Host
        }
        $buildMeasurements += Measure-CommandDuration "build-app-$Configuration" {
            dotnet build (Join-Path $repoRoot 'TabDock.csproj') -c $Configuration --no-restore --nologo | Out-Host
        }
        $buildMeasurements += Measure-CommandDuration "build-validation-driver-$Configuration" {
            dotnet build (Join-Path $repoRoot 'tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj') -c $Configuration --no-restore --nologo | Out-Host
        }
        $buildMeasurements += Measure-CommandDuration "build-guinea-pig-$Configuration" {
            dotnet build (Join-Path $repoRoot 'tests\ValidationDriver\TabDock.GuineaPig\TabDock.GuineaPig.csproj') -c $Configuration --no-restore --nologo | Out-Host
        }
        $buildMeasurements += Measure-CommandDuration 'openspec-install-locked' {
            $mutex = [System.Threading.Mutex]::new($false, 'Local\TabDock-OpenSpec-NpmCi')
            $acquired = $false
            try {
                try {
                    $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds(120))
                }
                catch [System.Threading.AbandonedMutexException] {
                    $acquired = $true
                }
                if (-not $acquired) {
                    throw 'Timed out waiting for cross-process lock Local\TabDock-OpenSpec-NpmCi.'
                }
                Push-Location (Join-Path $repoRoot 'tools\openspec')
                try {
                    $global:LASTEXITCODE = 0
                    npm ci --ignore-scripts | Out-Host
                }
                finally {
                    Pop-Location
                }
            }
            finally {
                if ($acquired) {
                    $mutex.ReleaseMutex()
                }
                $mutex.Dispose()
            }
        }
        $openSpecLocal = Join-Path $repoRoot 'tools\openspec\node_modules\.bin\openspec.cmd'
        $env:OPENSPEC_NO_UPDATE_CHECK = '1'
        $env:OPENSPEC_TELEMETRY = '0'
        $buildMeasurements += Measure-CommandDuration 'openspec-validation' {
            $mutex = [System.Threading.Mutex]::new($false, 'Local\TabDock-OpenSpec-NpmCi')
            $acquired = $false
            try {
                try {
                    $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds(120))
                }
                catch [System.Threading.AbandonedMutexException] {
                    $acquired = $true
                }
                if (-not $acquired) {
                    throw 'Timed out waiting for cross-process lock Local\TabDock-OpenSpec-NpmCi.'
                }
                $global:LASTEXITCODE = 0
                & $openSpecLocal validate --all --no-interactive | Out-Host
            }
            finally {
                if ($acquired) {
                    $mutex.ReleaseMutex()
                }
                $mutex.Dispose()
            }
        }
        $publishRoot = Join-Path $matrixRoot 'publish'
        $buildMeasurements += Measure-CommandDuration 'publish-release-win-x64' {
            dotnet publish (Join-Path $repoRoot 'TabDock.csproj') -c Release -r win-x64 --self-contained true --no-restore -o $publishRoot -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:IncludeNativeLibrariesForSelfExtract=true | Out-Host
        }
    }

    if (-not (Test-Path -LiteralPath $runner -PathType Leaf)) {
        throw "Performance runner not found: $runner (build it or omit -SkipBuild)."
    }

    $timer = [Diagnostics.Stopwatch]::StartNew()
    & $runner --scenario $Scenario --output $OutputPath
    $exitCode = $LASTEXITCODE
    $timer.Stop()
    if ($exitCode -ne 0) {
        throw "Performance runner failed with exit code $exitCode"
    }

    $report = Get-Content -Raw -LiteralPath $OutputPath | ConvertFrom-Json
    $report | Add-Member -NotePropertyName buildTimings -NotePropertyValue $buildMeasurements -Force
    $report | Add-Member -NotePropertyName harnessElapsedMs -NotePropertyValue ([Math]::Round($timer.Elapsed.TotalMilliseconds, 3)) -Force
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM

    Write-Host "Performance report: $([IO.Path]::GetFullPath($OutputPath))" -ForegroundColor Green
    Write-Host 'No performance threshold was enforced; inspect medians and tails before retaining medium-risk changes.' -ForegroundColor Yellow
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $matrixRoot) {
        Remove-Item -LiteralPath $matrixRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
