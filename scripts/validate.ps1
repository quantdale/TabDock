<#
.SYNOPSIS
    One-command validation entry point for TabDock.
.DESCRIPTION
    Builds the solution once (the main app and UnitTests) plus the
    ValidationDriver, GuineaPig, and compile-only Performance projects, then
    runs the headless xUnit suite (the hermetic behavioral authority) plus the
    executable native-ABI probe and real process/command smokes. Real-input
    ValidationDriver execution is opt-in and remains supervised.
.PARAMETER Configuration
    Build configuration. Debug is the local default; CI uses Release.
.PARAMETER Fast
    Focused local developer loop: builds TabDock.sln (using --no-restore when
    already restored), runs fast unit tests (Category!=Slow), and executes the
    native-ABI self-test. Cannot be combined with -Ci, -Full, -Publish, or
    -Scenario.
.PARAMETER Full
    Complete local CI-parity offline gate: runs everything in default mode plus
    the headless resource-lifecycle gate, scripts/tests/ValidationStorageSafety.Tests.ps1,
    and ValidationDriver --selftest all bound to the built TabDock executable.
.PARAMETER Ci
    Enable the CI qualification policy, including NuGet and OpenSpec tooling
    vulnerability audits, OpenSpec validation, support-bundle privacy inspection, and no-restore
    builds after the audited restore.
.PARAMETER Publish
    Also run single-file publish smoke tests (Release, win-x64): the
    self-contained single-file publish plus, when Microsoft.WindowsDesktop.App
    10.* is installed, the default framework-dependent single-file publish used
    by scripts/install-local.ps1, executing --version on each published binary.
.PARAMETER Scenario
    After building, run the ValidationDriver with --yes and the named scenario
    or shard. The harness drives the desktop with real SendInput input; do not
    touch the mouse or keyboard during a run.

    -Ci and -Full also run the bounded, headless resource-lifecycle gate. It
    uses only deterministic policy seams and synthetic measurements; it never
    sends desktop input. Set TABDOCK_RESOURCE_ARTIFACT_OUTPUT to retain its
    machine-readable evidence outside the script's temporary root.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$Fast,
    [switch]$Full,
    [switch]$Ci,
    [switch]$Publish,
    [string]$Scenario
)

$ErrorActionPreference = 'Stop'

if ($Fast -and ($Ci -or $Full -or $Publish -or -not [string]::IsNullOrWhiteSpace($Scenario))) {
    throw '-Fast is a focused local loop and cannot be combined with -Ci, -Full, -Publish, or -Scenario.'
}

$RepoRoot          = Split-Path -Parent $PSScriptRoot
$MainProject       = Join-Path $RepoRoot 'TabDock.csproj'
$Solution          = Join-Path $RepoRoot 'TabDock.sln'
$AppExe            = Join-Path $RepoRoot "bin\$Configuration\net10.0-windows\win-x64\TabDock.exe"
$DriverProject     = Join-Path $RepoRoot 'tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj'
$DriverExe         = Join-Path $RepoRoot "tests\ValidationDriver\TabDock.ValidationDriver\bin\$Configuration\net10.0-windows\TabDock.ValidationDriver.exe"
$PigProject        = Join-Path $RepoRoot 'tests\ValidationDriver\TabDock.GuineaPig\TabDock.GuineaPig.csproj'
$PerfProject       = Join-Path $RepoRoot 'tests\Performance\TabDock.Performance.csproj'
$UnitTestProject   = Join-Path $RepoRoot 'tests\UnitTests\TabDock.UnitTests.csproj'
$StorageSafetyTest = Join-Path $RepoRoot 'scripts\tests\ValidationStorageSafety.Tests.ps1'
$OpenSpecRoot      = Join-Path $RepoRoot 'tools\openspec'
$OpenSpecLocal     = Join-Path $OpenSpecRoot 'node_modules\.bin\openspec.cmd'
$TempRoot          = Join-Path ([IO.Path]::GetTempPath()) "TabDock-validation-$PID-$([Guid]::NewGuid().ToString('N'))"

. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')
$ResolvedDotNet = Resolve-TabDockDotNet -RepoRoot $RepoRoot
$DotNetExe = Use-TabDockDotNet -RepoRoot $RepoRoot
Write-Host "Using .NET SDK $($ResolvedDotNet.SdkVersion) ($DotNetExe; source=$($ResolvedDotNet.Source))" -ForegroundColor DarkCyan

function Invoke-Step {
    param([string]$Name, [scriptblock]$Body)

    Write-Host ''
    Write-Host "==> $Name" -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & $Body
    if ($LASTEXITCODE -ne 0) {
        throw "FAILED: $Name (exit code $LASTEXITCODE)"
    }
}

function ConvertTo-ProcessArgumentLine {
    param([string[]]$Arguments)

    # Start-Process receives one command-line string on Windows. Quote every
    # value so repo paths containing spaces remain one argument.
    return (($Arguments | ForEach-Object {
        '"' + $_.Replace('"', '\"') + '"'
    }) -join ' ')
}

function Invoke-Executable {
    param([string]$Name, [string]$Path, [string[]]$Arguments)

    Write-Host ''
    Write-Host "==> $Name" -ForegroundColor Cyan
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Executable not found: $Path"
    }
    $argumentLine = ConvertTo-ProcessArgumentLine $Arguments
    $process = Start-Process -FilePath $Path -ArgumentList $argumentLine -NoNewWindow -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "FAILED: $Name (exit code $($process.ExitCode))"
    }
}

function Find-WindowsDesktopRuntime10 {
    param([string]$PrimaryDotNetExe)

    $candidates = @()
    if (-not [string]::IsNullOrWhiteSpace($PrimaryDotNetExe) -and (Test-Path -LiteralPath $PrimaryDotNetExe -PathType Leaf)) {
        $candidates += $PrimaryDotNetExe
    }
    $systemDotnet = if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    }
    else {
        'C:\Program Files\dotnet\dotnet.exe'
    }
    if (Test-Path -LiteralPath $systemDotnet -PathType Leaf) {
        $candidates += $systemDotnet
    }

    $previousExitCode = $global:LASTEXITCODE
    try {
        foreach ($exe in ($candidates | Select-Object -Unique)) {
            try {
                $global:LASTEXITCODE = 0
                $runtimes = & $exe --list-runtimes 2>$null
                if ($LASTEXITCODE -ne 0) { continue }
                $match = $runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App\s+10\.' } | Select-Object -Last 1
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

function Invoke-OpenSpecNpmCiLocked {
    param(
        [string]$Root,
        [string]$ExpectedBinary
    )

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

        if (Test-Path -LiteralPath $ExpectedBinary -PathType Leaf) {
            return
        }

        Push-Location $Root
        try {
            $global:LASTEXITCODE = 0
            npm ci --ignore-scripts
            if ($LASTEXITCODE -ne 0) {
                throw "npm ci --ignore-scripts failed with exit code $LASTEXITCODE"
            }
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

# A02 validation-storage proof and cleanup semantics live in
# scripts/ValidationStorage.ps1 (shared with the maintained script-level
# safety tests); this script must not carry a second copy of the protocol.
. (Join-Path $PSScriptRoot 'ValidationStorage.ps1')

function Assert-SupportBundlePrivacy {
    param([string]$BundlePath)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $violationEntry = $null
    $violationPattern = $null
    $violationMessage = $null

    $archive = [IO.Compression.ZipFile]::OpenRead($BundlePath)
    try {
        $requiredEntries = @(
            'version.txt', 'doctor.txt', 'environment.json', 'environment.txt',
            'state-summary.json', 'hwnd-snapshot.json', 'logical-snapshot.json',
            'logical-status.json', 'trace.jsonl', 'recent-log.txt'
        )
        $entryNames = @($archive.Entries | ForEach-Object { $_.FullName })
        foreach ($entryName in $requiredEntries) {
            if ($entryNames -notcontains $entryName) {
                $violationEntry = $entryName
                $violationPattern = 'missing-required-entry'
                $violationMessage = "Support bundle is missing required entry '$entryName'."
                break
            }
        }
        if ($null -eq $violationMessage -and $archive.Entries.Count -lt $requiredEntries.Count) {
            $violationEntry = '<archive>'
            $violationPattern = 'insufficient-entry-count'
            $violationMessage = "Support bundle has too few entries ($($archive.Entries.Count) < $($requiredEntries.Count))."
        }

        if ($null -eq $violationMessage) {
            $forbiddenPaths = @(
                @{ Name = 'forbidden-path:USERPROFILE'; Value = $env:USERPROFILE },
                @{ Name = 'forbidden-path:APPDATA'; Value = $env:APPDATA },
                @{ Name = 'forbidden-path:LOCALAPPDATA'; Value = $env:LOCALAPPDATA },
                @{ Name = 'forbidden-path:USERPROFILE\AppData'; Value = $(if ($env:USERPROFILE) { Join-Path $env:USERPROFILE 'AppData' } else { $null }) },
                @{ Name = 'forbidden-path:USERPROFILE\AppData\Roaming'; Value = $(if ($env:USERPROFILE) { Join-Path $env:USERPROFILE 'AppData\Roaming' } else { $null }) },
                @{ Name = 'forbidden-path:USERPROFILE\AppData\Local'; Value = $(if ($env:USERPROFILE) { Join-Path $env:USERPROFILE 'AppData\Local' } else { $null }) }
            ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_.Value) }

            foreach ($entry in $archive.Entries) {
                $reader = [IO.StreamReader]::new($entry.Open())
                try {
                    $content = $reader.ReadToEnd()
                }
                finally {
                    $reader.Dispose()
                }
                foreach ($rule in $forbiddenPaths) {
                    if ($content.IndexOf($rule.Value, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        $violationEntry = $entry.FullName
                        $violationPattern = $rule.Name
                        $violationMessage = "Support bundle entry '$($entry.FullName)' matched redacted pattern '$($rule.Name)' (personal path)."
                        break
                    }
                }
                if ($null -ne $violationMessage) { break }

                $hasUsername = -not [string]::IsNullOrWhiteSpace($env:USERNAME) -and
                    $content.IndexOf($env:USERNAME, [StringComparison]::OrdinalIgnoreCase) -ge 0
                if ($hasUsername) {
                    $violationEntry = $entry.FullName
                    $violationPattern = 'current-username'
                    $violationMessage = "Support bundle entry '$($entry.FullName)' matched redacted pattern 'current-username'."
                    break
                }
                $hasMachineName = -not [string]::IsNullOrWhiteSpace($env:COMPUTERNAME) -and
                    $env:COMPUTERNAME.Length -ge 3 -and
                    $content -match ("(?i)(?<![A-Za-z0-9_])" + [regex]::Escape($env:COMPUTERNAME) + "(?![A-Za-z0-9_])")
                if ($hasMachineName) {
                    $violationEntry = $entry.FullName
                    $violationPattern = 'current-machine-name'
                    $violationMessage = "Support bundle entry '$($entry.FullName)' matched redacted pattern 'current-machine-name'."
                    break
                }
                if ($content -match '(?im)\bbearer\s+(?!<redacted>)[A-Za-z0-9._~+/=-]{12,}') {
                    $violationEntry = $entry.FullName
                    $violationPattern = 'bearer-secret'
                    $violationMessage = "Support bundle entry '$($entry.FullName)' matched redacted pattern 'bearer-secret'."
                    break
                }
                if ($content -match '(?im)\b(password|token|secret|authorization)\s*[:=]\s*(?!<redacted>)[A-Za-z0-9._~+/=-]{12,}') {
                    $violationEntry = $entry.FullName
                    $violationPattern = 'credential-key-value'
                    $violationMessage = "Support bundle entry '$($entry.FullName)' matched redacted pattern 'credential-key-value'."
                    break
                }
            }
        }
    }
    finally {
        $archive.Dispose()
    }

    if ($null -ne $violationMessage) {
        $triageDir = Join-Path ([IO.Path]::GetTempPath()) "TabDock-support-bundle-failure-$PID-$([Guid]::NewGuid().ToString('N'))"
        $preservedPath = $null
        try {
            New-Item -ItemType Directory -Path $triageDir -Force | Out-Null
            $preservedPath = Join-Path $triageDir 'support-bundle.zip'
            Copy-Item -LiteralPath $BundlePath -Destination $preservedPath -Force
        }
        catch {
            $preservedPath = $null
        }

        Write-Host "Support-bundle privacy violation: entry='$violationEntry' pattern='$violationPattern'" -ForegroundColor Red
        if ($null -ne $preservedPath) {
            Write-Host "Preserved failing support bundle for triage: $preservedPath" -ForegroundColor Yellow
            throw "$violationMessage Preserved failing bundle: $preservedPath"
        }
        throw $violationMessage
    }
}

$script:ValidationProductRoot = $null
$script:ValidationRunId = $null
$script:ValidationCandidate = $null
New-Item -ItemType Directory -Path $TempRoot -Force | Out-Null
Push-Location $RepoRoot
try {
    if ($Fast) {
        $appAssets = Join-Path $RepoRoot 'obj\project.assets.json'
        $testAssets = Join-Path $RepoRoot 'tests\UnitTests\obj\project.assets.json'
        $fastBuildArgs = @('build', $Solution, '-c', $Configuration, '--nologo')
        $appAssetsHasSelfContainedRuntimePack = (Test-Path -LiteralPath $appAssets -PathType Leaf) -and
            (Select-String -LiteralPath $appAssets -SimpleMatch 'Microsoft.WindowsDesktop.App.Runtime.win-x64' -Quiet)
        if ($appAssetsHasSelfContainedRuntimePack -and (Test-Path -LiteralPath $testAssets -PathType Leaf)) {
            $fastBuildArgs += '--no-restore'
        }
        Invoke-Step "Build TabDock.sln ($Configuration, fast)" {
            dotnet @fastBuildArgs
        }
        Invoke-Step "Run fast headless unit tests ($Configuration, Category!=Slow)" {
            dotnet test $UnitTestProject -c $Configuration --no-build --nologo `
                --filter 'Category!=Slow' `
                --blame-hang-timeout 30s `
                -- RunConfiguration.TreatNoTestsAsError=true
        }
        Invoke-Executable "Native ABI contract self-test ($Configuration)" $AppExe @('--selftest-native-abi')
        Write-Host ''
        Write-Host 'Fast validation loop completed successfully.' -ForegroundColor Green
        return
    }

    $restoreProjects = @($Solution, $DriverProject, $PigProject, $PerfProject)
    if ($Ci) {
        foreach ($project in $restoreProjects) {
            Invoke-Step "Restore with NuGet audit: $(Split-Path -Leaf $project)" {
                dotnet restore $project -p:NuGetAudit=true -p:NuGetAuditMode=all '-warnaserror:NU1900;NU1901;NU1902;NU1903;NU1904' --nologo
            }
        }
        $noRestore = @('--no-restore')
    }
    else {
        $noRestore = @()
    }

    if ($Ci) {
        Invoke-Step 'NuGet vulnerability report' {
            dotnet list $Solution package --vulnerable --include-transitive
        }
    }

    Invoke-Step "Build TabDock.sln ($Configuration)" {
        dotnet build $Solution -c $Configuration --nologo @noRestore
    }
    Invoke-Step "Build ValidationDriver ($Configuration)" {
        dotnet build $DriverProject -c $Configuration --nologo @noRestore
    }
    Invoke-Step "Build GuineaPig ($Configuration, no RID)" {
        dotnet build $PigProject -c $Configuration --nologo @noRestore
    }
    Invoke-Step "Build Performance runner ($Configuration, compile-only)" {
        dotnet build $PerfProject -c $Configuration --nologo @noRestore
    }
    Invoke-Step "Run headless unit tests ($Configuration)" {
        dotnet test $UnitTestProject -c $Configuration --no-build --nologo `
            --blame-hang-timeout 30s `
            -- RunConfiguration.TreatNoTestsAsError=true
    }

    if ($Ci -or $Full) {
        $resourceArtifactRoot = $env:TABDOCK_RESOURCE_ARTIFACT_OUTPUT
        if ([string]::IsNullOrWhiteSpace($resourceArtifactRoot)) {
            $resourceArtifactRoot = Join-Path $TempRoot 'resource-stability'
        }
        Invoke-Step "Headless resource lifecycle gate ($Configuration)" {
            # This branch is deliberately synthetic/headless. It does not use
            # --yes, SendInput, a desktop lease, or arbitrary user windows.
            dotnet run --project $DriverProject -c $Configuration @noRestore --no-build -- `
                --resource-headless `
                --configuration $Configuration `
                --rid none `
                --cycles 32 `
                --profile all `
                --seed 20260824 `
                --artifact-output $resourceArtifactRoot
        }
    }

    # Hermetic behavior is qualified by the xUnit suite above. The remaining
    # executable commands qualify real process behavior only: the user32
    # WINDOWPLACEMENT ABI probe and actual command lifecycle smokes.
    Invoke-Executable "Native ABI contract self-test ($Configuration)" $AppExe @('--selftest-native-abi')
    Invoke-Executable "Version smoke ($Configuration)" $AppExe @('--version')

    $doctorPath = Join-Path $TempRoot 'doctor.txt'
    Invoke-Executable "Doctor smoke ($Configuration)" $AppExe @('--doctor', '--output', $doctorPath)
    if (-not (Test-Path -LiteralPath $doctorPath -PathType Leaf)) {
        throw 'Doctor did not create its requested output file.'
    }

    $pendingRecoveryPath = Join-Path $TempRoot 'pending-recovery.txt'
    Invoke-Executable "Pending-recovery discovery smoke ($Configuration)" $AppExe @('--pending-recovery', '--output', $pendingRecoveryPath)
    if (-not (Test-Path -LiteralPath $pendingRecoveryPath -PathType Leaf)) {
        throw 'Pending-recovery discovery did not create its requested output file.'
    }

    Invoke-RecoveryProcessSmoke $AppExe $TempRoot

    $bundlePath = Join-Path $TempRoot 'support-bundle.zip'
    Invoke-Executable "Support-bundle privacy smoke ($Configuration)" $AppExe @('--support-bundle', '--output', $bundlePath)
    if (-not (Test-Path -LiteralPath $bundlePath -PathType Leaf)) {
        throw 'Support-bundle command did not create its requested ZIP.'
    }
    Assert-SupportBundlePrivacy $bundlePath
    Write-Host 'Support-bundle ZIP entries and privacy contract: PASS' -ForegroundColor Green

    if ($Full) {
        $shellExe = (Get-Process -Id $PID).Path
        Invoke-Step 'Validation-storage safety suite' {
            & $shellExe -NoProfile -ExecutionPolicy Bypass -File $StorageSafetyTest
        }

        $deterministicRoot = $env:TABDOCK_VALIDATION_ARTIFACT_ROOT
        if ([string]::IsNullOrWhiteSpace($deterministicRoot)) {
            $deterministicRoot = Join-Path $TempRoot 'deterministic-qualification'
        }
        New-Item -ItemType Directory -Path $deterministicRoot -Force | Out-Null

        $prevDriverPath = [Environment]::GetEnvironmentVariable('TABDOCK_VALIDATION_DRIVER_PATH', 'Process')
        $prevArtifactRoot = [Environment]::GetEnvironmentVariable('TABDOCK_VALIDATION_ARTIFACT_ROOT', 'Process')
        $prevRunKind = [Environment]::GetEnvironmentVariable('TABDOCK_VALIDATION_RUN_KIND', 'Process')
        try {
            $env:TABDOCK_VALIDATION_DRIVER_PATH = $DriverExe
            $env:TABDOCK_VALIDATION_ARTIFACT_ROOT = $deterministicRoot
            $env:TABDOCK_VALIDATION_RUN_KIND = 'deterministic'
            Invoke-Step "Deterministic ValidationDriver self-tests ($Configuration)" {
                dotnet run --project $DriverProject -c $Configuration @noRestore --no-build -- `
                    --selftest all `
                    --configuration $Configuration `
                    --rid none `
                    --tabdock $AppExe
            }
        }
        finally {
            if ($null -eq $prevDriverPath) { Remove-Item Env:TABDOCK_VALIDATION_DRIVER_PATH -ErrorAction SilentlyContinue } else { $env:TABDOCK_VALIDATION_DRIVER_PATH = $prevDriverPath }
            if ($null -eq $prevArtifactRoot) { Remove-Item Env:TABDOCK_VALIDATION_ARTIFACT_ROOT -ErrorAction SilentlyContinue } else { $env:TABDOCK_VALIDATION_ARTIFACT_ROOT = $prevArtifactRoot }
            if ($null -eq $prevRunKind) { Remove-Item Env:TABDOCK_VALIDATION_RUN_KIND -ErrorAction SilentlyContinue } else { $env:TABDOCK_VALIDATION_RUN_KIND = $prevRunKind }
        }
    }

    if ($Ci) {
        $env:OPENSPEC_NO_UPDATE_CHECK = '1'
        $env:OPENSPEC_TELEMETRY = '0'
        if ($null -eq (Get-Command npm -ErrorAction SilentlyContinue)) {
            throw 'Node/npm is required by -Ci to install and audit repository-owned OpenSpec tooling.'
        }
        if (-not (Test-Path -LiteralPath $OpenSpecLocal -PathType Leaf)) {
            Invoke-Step 'Install repository-owned OpenSpec tooling' {
                Invoke-OpenSpecNpmCiLocked -Root $OpenSpecRoot -ExpectedBinary $OpenSpecLocal
            }
        }
        if (-not (Test-Path -LiteralPath $OpenSpecLocal -PathType Leaf)) {
            throw "Repository-owned OpenSpec CLI was not installed: $OpenSpecLocal"
        }
        # OpenSpec is a devDependency, so production-only npm auditing would
        # skip its entire dependency tree. Check even on a warm local install;
        # the lockfile remains the authority and network/audit failures are fatal.
        Invoke-Step 'OpenSpec dependency vulnerability audit' {
            Push-Location $OpenSpecRoot
            try {
                npm audit --include=dev --audit-level=low
            }
            finally {
                Pop-Location
            }
        }
        Invoke-Step 'OpenSpec validation' {
            & $OpenSpecLocal validate --all --no-interactive
        }
    }
    else {
        $openSpec = if (Test-Path -LiteralPath $OpenSpecLocal -PathType Leaf) {
            $OpenSpecLocal
        }
        else {
            $globalOpenSpec = Get-Command openspec -ErrorAction SilentlyContinue
            if ($null -ne $globalOpenSpec) { $globalOpenSpec.Source } else { $null }
        }
        if ($null -ne $openSpec) {
            Invoke-Step 'OpenSpec validation' {
                & $openSpec validate --all --no-interactive
            }
        }
        else {
            Write-Host 'OpenSpec CLI not found; skipping local spec validation.' -ForegroundColor Yellow
        }
    }

    if ($Publish) {
        $publishRoot = Join-Path $TempRoot 'publish'
        $publishArgs = @(
            'publish', $MainProject,
            '-c', 'Release',
            '-r', 'win-x64',
            '--self-contained', 'true',
            '-o', $publishRoot,
            '-p:PublishSingleFile=true',
            '-p:PublishReadyToRun=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true',
            '--nologo'
        )
        # Only pass --no-restore when audited Release restore already ran for
        # this self-contained win-x64 configuration.
        if ($Ci -and $Configuration -eq 'Release') {
            $publishArgs += '--no-restore'
        }
        Invoke-Step 'Publish single-file executable (Release, win-x64, self-contained)' {
            dotnet @publishArgs
        }
        $publishedExe = Join-Path $publishRoot 'TabDock.exe'
        Invoke-Executable 'Published executable --version smoke (self-contained)' $publishedExe @('--version')

        $desktopRuntime = Find-WindowsDesktopRuntime10 -PrimaryDotNetExe $DotNetExe
        if ($null -ne $desktopRuntime) {
            $fddPublishRoot = Join-Path $TempRoot 'publish-fdd'
            $fddObjRoot = (Join-Path $TempRoot 'obj-fdd') + '\'
            $fddBinRoot = (Join-Path $TempRoot 'bin-fdd') + '\'
            $fddPublishArgs = @(
                'publish', $MainProject,
                '-c', 'Release',
                '-r', 'win-x64',
                '--self-contained', 'false',
                '-o', $fddPublishRoot,
                "-p:BaseIntermediateOutputPath=$fddObjRoot",
                "-p:BaseOutputPath=$fddBinRoot",
                '-p:PublishSingleFile=true',
                '-p:EnableCompressionInSingleFile=false',
                '-p:PublishReadyToRun=true',
                '-p:IncludeNativeLibrariesForSelfExtract=false',
                '-p:DebugType=None',
                '-p:DebugSymbols=false',
                '--nologo'
            )
            Invoke-Step "Publish single-file executable (Release, win-x64, framework-dependent; runtime=$desktopRuntime)" {
                dotnet @fddPublishArgs
            }
            $publishedFddExe = Join-Path $fddPublishRoot 'TabDock.exe'
            Invoke-Executable 'Published executable --version smoke (framework-dependent)' $publishedFddExe @('--version')
        }
        else {
            Write-Host 'Microsoft.WindowsDesktop.App 10.* runtime not detected; skipping framework-dependent single-file publish smoke.' -ForegroundColor Yellow
        }
    }

    if ($Scenario) {
        Write-Host ''
        Write-Host "==> Running supervised ValidationDriver: $Scenario" -ForegroundColor Cyan
        Write-Host 'WARNING: this harness sends REAL mouse/keyboard input (SendInput).' -ForegroundColor Yellow
        Write-Host 'Do not touch the mouse or keyboard during the run.' -ForegroundColor Yellow
        & dotnet run --project $DriverProject -c $Configuration -- --yes --configuration $Configuration --rid auto $Scenario
        if ($LASTEXITCODE -ne 0) {
            throw "FAILED: ValidationDriver '$Scenario' (exit code $LASTEXITCODE)"
        }
    }

    Write-Host ''
    Write-Host 'All requested validation steps completed successfully.' -ForegroundColor Green
}
finally {
    Pop-Location
    # S2: cleanup runs through the single ownership-checked authority on every
    # exit path (probe failure, child error, timeout, sentinel failure, normal
    # completion). A local product-root refusal retains the whole tree; this
    # outer finally can never bypass it with a broader recursive delete.
    Remove-RunOwnedTempTree `
        -TempRoot $TempRoot `
        -ProductRoot $script:ValidationProductRoot `
        -RunId $script:ValidationRunId `
        -CandidatePath $script:ValidationCandidate | Out-Null
}
