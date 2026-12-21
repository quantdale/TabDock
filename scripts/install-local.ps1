<#
.SYNOPSIS
    Builds and installs a fast local Release single-file TabDock executable for daily use.

.DESCRIPTION
    Publishes TabDock (Release, win-x64, ReadyToRun single-file) into
    %LOCALAPPDATA%\TabDock\app (or -InstallDir), creates a Start Menu shortcut
    by default, and optionally creates a Desktop shortcut or launches TabDock.

    By default, uses a slim framework-dependent publish when a system-discoverable
    Microsoft.WindowsDesktop.App 10.* runtime is installed on this PC (cutting
    binary size from ~154 MB down to ~3-6 MB with fast cold start). If no
    system-discoverable Desktop Runtime is found, automatically falls back to
    -SelfContained so Start Menu and --tray launches succeed without shell
    environment overrides.

.EXAMPLE
    pwsh -File scripts/install-local.ps1
.EXAMPLE
    pwsh -File scripts/install-local.ps1 -CreateDesktopShortcut -Launch
.EXAMPLE
    pwsh -File scripts/install-local.ps1 -SelfContained
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "TabDock\app"),
    [switch]$SelfContained = $false,
    [switch]$CreateStartMenuShortcut = $true,
    [switch]$CreateDesktopShortcut = $false,
    [switch]$Launch = $false
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "TabDock.csproj"
$stagingDir = Join-Path $env:TEMP ("TabDock-publish-" + [Guid]::NewGuid().ToString("N"))

. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')

function New-Shortcut {
    param(
        [Parameter(Mandatory)][string]$ShortcutPath,
        [Parameter(Mandatory)][string]$TargetPath,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$Description = "TabDock - Window Workspaces"
    )
    $parent = Split-Path -Parent $ShortcutPath
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($ShortcutPath)
    $shortcut.TargetPath = $TargetPath
    $shortcut.WorkingDirectory = $WorkingDirectory
    $shortcut.IconLocation = "$TargetPath,0"
    $shortcut.Description = $Description
    $shortcut.Save()
}

try {
    $dotnetExe = Use-TabDockDotNet -RepoRoot $repoRoot

    Push-Location $repoRoot
    try {
        $global:LASTEXITCODE = 0
        $sdkVersion = & $dotnetExe --version
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace([string]$sdkVersion)) {
            throw "dotnet --version failed with exit code $LASTEXITCODE"
        }
        Write-Host "Using .NET SDK: $(([string]$sdkVersion).Trim()) ($dotnetExe)" -ForegroundColor Cyan
    }
    finally {
        Pop-Location
    }

    $effectiveSelfContained = [bool]$SelfContained
    if (-not $effectiveSelfContained) {
        $desktopRuntime = Find-TabDockWindowsDesktopRuntime10 -SystemDiscoverableOnly
        if ($null -ne $desktopRuntime) {
            Write-Host "Detected system-discoverable Desktop Runtime: $desktopRuntime" -ForegroundColor Cyan
        }
        else {
            Write-Host "No system-discoverable Microsoft.WindowsDesktop.App 10.* runtime was found (checked Program Files and persistent User/Machine DOTNET_ROOT)." -ForegroundColor Yellow
            Write-Host "Automatically falling back to -SelfContained so Start Menu and --tray launches succeed without shell environment overrides." -ForegroundColor Yellow
            $effectiveSelfContained = $true
        }
    }
    $deploymentMode = if ($effectiveSelfContained) { "self-contained" } else { "framework-dependent" }

    # Gracefully close any running host instance installed at InstallDir so
    # captured windows are cleanly released before overwriting TabDock.exe.
    # Deliberately exclude --watchdog processes so stopping the host never
    # kills its out-of-process crash watchdog.
    $installedExe = Join-Path $InstallDir "TabDock.exe"
    $cimByPid = @{}
    try {
        foreach ($cimProc in @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'TabDock.exe'" -ErrorAction SilentlyContinue)) {
            $cimByPid[[int]$cimProc.ProcessId] = $cimProc
        }
    }
    catch { }

    $runningHosts = [System.Collections.Generic.List[object]]::new()
    $runningWatchdogs = [System.Collections.Generic.List[object]]::new()
    foreach ($proc in @(Get-Process -Name "TabDock" -ErrorAction SilentlyContinue)) {
        $cimInfo = $cimByPid[[int]$proc.Id]
        $procPath = if ($null -ne $cimInfo -and -not [string]::IsNullOrWhiteSpace([string]$cimInfo.ExecutablePath)) {
            [string]$cimInfo.ExecutablePath
        }
        else {
            try { $proc.MainModule.FileName } catch { $null }
        }
        if ([string]::IsNullOrWhiteSpace($procPath) -or ($procPath -ine $installedExe)) {
            continue
        }

        $cmdLine = if ($null -ne $cimInfo) { [string]$cimInfo.CommandLine } else { '' }
        if ($cmdLine -match '(?i)(?:^|\s)--watchdog(?:\s|$)') {
            $runningWatchdogs.Add($proc)
            continue
        }

        $runningHosts.Add($proc)
    }

    if ($runningHosts.Count -gt 0) {
        Write-Host "Stopping running TabDock instance cleanly..." -ForegroundColor Yellow
        if ($runningWatchdogs.Count -gt 0) {
            Write-Host "Leaving $($runningWatchdogs.Count) --watchdog process(es) untouched so crash rescue remains active during host shutdown." -ForegroundColor DarkCyan
        }
        foreach ($proc in $runningHosts) {
            $null = $proc.CloseMainWindow()
        }
        $deadline = (Get-Date).AddSeconds(6)
        while ((Get-Date) -lt $deadline) {
            $stillAlive = @($runningHosts | Where-Object { -not $_.HasExited })
            if ($stillAlive.Count -eq 0) { break }
            Start-Sleep -Milliseconds 150
        }
        foreach ($proc in @($runningHosts | Where-Object { -not $_.HasExited })) {
            Write-Host "Waiting for PID $($proc.Id) timed out; stopping host process (watchdog/orphan rescue will protect any captured windows)." -ForegroundColor Yellow
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
    }

    if ($runningWatchdogs.Count -gt 0) {
        $watchdogDeadline = (Get-Date).AddSeconds(6)
        while ((Get-Date) -lt $watchdogDeadline) {
            $stillWatching = @($runningWatchdogs | Where-Object { -not $_.HasExited })
            if ($stillWatching.Count -eq 0) { break }
            Start-Sleep -Milliseconds 150
        }
        $remainingWatchdogs = @($runningWatchdogs | Where-Object { -not $_.HasExited })
        if ($remainingWatchdogs.Count -gt 0) {
            throw "TabDock --watchdog process(es) ($($remainingWatchdogs.Id -join ', ')) are still running from $installedExe; refusing to force-kill crash watchdogs or overwrite the executable."
        }
    }

    $selfContainedArg = if ($effectiveSelfContained) { "true" } else { "false" }
    $includeNativeArg = if ($effectiveSelfContained) { "true" } else { "false" }
    $publishDir = Join-Path $stagingDir "publish"
    $objDir = (Join-Path $stagingDir "obj") + "\"
    $binDir = (Join-Path $stagingDir "bin") + "\"

    Write-Host "Publishing Release win-x64 build ($deploymentMode, ReadyToRun single-file)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
    Push-Location $repoRoot
    try {
        $global:LASTEXITCODE = 0
        & $dotnetExe publish $projectPath `
            -c Release `
            -r win-x64 `
            --self-contained $selfContainedArg `
            "-p:BaseIntermediateOutputPath=$objDir" `
            "-p:BaseOutputPath=$binDir" `
            -p:PublishSingleFile=true `
            -p:EnableCompressionInSingleFile=false `
            -p:PublishReadyToRun=true `
            -p:IncludeNativeLibrariesForSelfExtract=$includeNativeArg `
            -p:DebugType=None `
            -p:DebugSymbols=false `
            -o $publishDir `
            --nologo

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }

    if (Test-Path -LiteralPath $InstallDir) {
        Get-ChildItem -LiteralPath $InstallDir -Force | Remove-Item -Recurse -Force
    } else {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    }
    Copy-Item -Path (Join-Path $publishDir "*") -Destination $InstallDir -Recurse -Force

    if (-not (Test-Path -LiteralPath $installedExe)) {
        throw "Publish succeeded but $installedExe was not found."
    }

    # Verify the installed executable starts cleanly via --version. For FDD
    # installs, temporarily strip ephemeral process DOTNET_ROOT overrides so
    # verification mirrors an Explorer / Start Menu launch.
    $verifyPsi = [Diagnostics.ProcessStartInfo]::new()
    $verifyPsi.FileName = $installedExe
    $verifyPsi.Arguments = '--version'
    $verifyPsi.UseShellExecute = $false
    $verifyPsi.RedirectStandardOutput = $true
    $verifyPsi.RedirectStandardError = $true
    $verifyPsi.WorkingDirectory = $InstallDir
    $null = $verifyPsi.Environment.Remove('TABDOCK_VALIDATION_STATE_ROOT')
    $null = $verifyPsi.Environment.Remove('TABDOCK_VALIDATION_RUN_ID')
    if (-not $effectiveSelfContained) {
        foreach ($rootVar in @('DOTNET_ROOT', 'DOTNET_ROOT_X64')) {
            $persisted = [Environment]::GetEnvironmentVariable($rootVar, 'User')
            if ([string]::IsNullOrWhiteSpace($persisted)) {
                $persisted = [Environment]::GetEnvironmentVariable($rootVar, 'Machine')
            }
            if ([string]::IsNullOrWhiteSpace($persisted)) {
                $null = $verifyPsi.Environment.Remove($rootVar)
            }
            else {
                $verifyPsi.Environment[$rootVar] = $persisted
            }
        }
    }
    $verifyProcess = [Diagnostics.Process]::new()
    $verifyProcess.StartInfo = $verifyPsi
    try {
        if (-not $verifyProcess.Start()) {
            throw "Could not start installed executable for verification: $installedExe"
        }
        $verifyStdoutTask = $verifyProcess.StandardOutput.ReadToEndAsync()
        $verifyStderrTask = $verifyProcess.StandardError.ReadToEndAsync()
        if (-not $verifyProcess.WaitForExit(15000)) {
            try { $verifyProcess.Kill() } catch { }
            throw "Installed executable verification (--version) timed out after 15s: $installedExe"
        }
        $null = [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($verifyStdoutTask, $verifyStderrTask), 5000)
        if ($verifyProcess.ExitCode -ne 0) {
            throw "Installed executable verification (--version) failed with exit code $($verifyProcess.ExitCode). stderr=$($verifyStderrTask.Result)"
        }
    }
    finally {
        $verifyProcess.Dispose()
    }

    if ($CreateStartMenuShortcut) {
        $startMenuPath = Join-Path ([Environment]::GetFolderPath("Programs")) "TabDock.lnk"
        New-Shortcut -ShortcutPath $startMenuPath -TargetPath $installedExe -WorkingDirectory $InstallDir
        Write-Host "Start Menu shortcut: $startMenuPath" -ForegroundColor Green
    }

    if ($CreateDesktopShortcut) {
        $desktopPath = Join-Path ([Environment]::GetFolderPath("Desktop")) "TabDock.lnk"
        New-Shortcut -ShortcutPath $desktopPath -TargetPath $installedExe -WorkingDirectory $InstallDir
        Write-Host "Desktop shortcut:    $desktopPath" -ForegroundColor Green
    }

    $sizeMb = [Math]::Round((Get-Item -LiteralPath $installedExe).Length / 1MB, 2)
    Write-Host ""
    Write-Host "TabDock installed successfully!" -ForegroundColor Green
    Write-Host "  Executable : $installedExe ($sizeMb MB, $deploymentMode)"
    Write-Host "  Data/Logs  : $(Join-Path $env:APPDATA 'TabDock')"
    Write-Host "  Tray Launch: `"$installedExe`" --tray"
    Write-Host "  Rescue CLI : `"$installedExe`" --rescue"

    if ($Launch) {
        Write-Host "Launching TabDock..." -ForegroundColor Cyan
        Start-Process -FilePath $installedExe -WorkingDirectory $InstallDir
    }
}
finally {
    if (Test-Path -LiteralPath $stagingDir) {
        Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
