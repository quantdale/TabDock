<#
.SYNOPSIS
    Builds and installs a local Release single-file TabDock executable for daily use.

.DESCRIPTION
    Publishes TabDock (Release, win-x64, self-contained, uncompressed single-file for
    optimal idle memory) into %LOCALAPPDATA%\TabDock\app (or -InstallDir), creates a
    Start Menu shortcut by default, and optionally creates a Desktop shortcut or
    launches TabDock immediately.

.EXAMPLE
    pwsh -File scripts/install-local.ps1
.EXAMPLE
    pwsh -File scripts/install-local.ps1 -CreateDesktopShortcut -Launch
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "TabDock\app"),
    [switch]$CreateStartMenuShortcut = $true,
    [switch]$CreateDesktopShortcut = $false,
    [switch]$Launch = $false
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "TabDock.csproj"
$stagingDir = Join-Path $env:TEMP ("TabDock-publish-" + [Guid]::NewGuid().ToString("N"))

function Resolve-DotNet10 {
    $candidates = @()
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $userDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
    if (Test-Path -LiteralPath $userDotnet) { $candidates += $userDotnet }
    $profileDotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
    if (Test-Path -LiteralPath $profileDotnet) { $candidates += $profileDotnet }

    foreach ($exe in ($candidates | Select-Object -Unique)) {
        try {
            $sdks = & $exe --list-sdks 2>$null
            if ($sdks -match '^10\.') {
                return $exe
            }
        } catch { }
    }
    throw "No .NET 10 SDK found. Install via 'winget install Microsoft.DotNet.SDK.10' or dotnet-install.ps1 -Channel 10.0."
}

function New-Shortcut {
    param(
        [Parameter(Mandatory)][string]$ShortcutPath,
        [Parameter(Mandatory)][string]$TargetPath,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$Description = "TabDock — Window Workspaces"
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
    $dotnetExe = Resolve-DotNet10
    $dotnetRoot = Split-Path -Parent $dotnetExe
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"

    Write-Host "Using .NET SDK: $(& $dotnetExe --version) ($dotnetExe)" -ForegroundColor Cyan

    # Gracefully close any running instance installed at InstallDir so captured
    # windows are cleanly released before overwriting TabDock.exe.
    $installedExe = Join-Path $InstallDir "TabDock.exe"
    $running = Get-Process -Name "TabDock" -ErrorAction SilentlyContinue | Where-Object {
        try { $_.MainModule.FileName -ieq $installedExe } catch { $false }
    }
    if ($running) {
        Write-Host "Stopping running TabDock instance cleanly..." -ForegroundColor Yellow
        foreach ($proc in $running) {
            $null = $proc.CloseMainWindow()
        }
        $deadline = (Get-Date).AddSeconds(6)
        while ((Get-Date) -lt $deadline) {
            $stillAlive = $running | Where-Object { -not $_.HasExited }
            if (-not $stillAlive) { break }
            Start-Sleep -Milliseconds 150
        }
        foreach ($proc in ($running | Where-Object { -not $_.HasExited })) {
            Write-Host "Waiting for PID $($proc.Id) timed out; stopping process (orphan rescue will run on next launch)." -ForegroundColor Yellow
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Host "Publishing Release win-x64 build (uncompressed single-file for low idle RAM)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
    & $dotnetExe publish $projectPath `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=false `
        -p:PublishReadyToRun=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $stagingDir `
        --nologo

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    Copy-Item -Path (Join-Path $stagingDir "*") -Destination $InstallDir -Recurse -Force

    if (-not (Test-Path -LiteralPath $installedExe)) {
        throw "Publish succeeded but $installedExe was not found."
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

    $sizeMb = [Math]::Round((Get-Item -LiteralPath $installedExe).Length / 1MB, 1)
    Write-Host ""
    Write-Host "TabDock installed successfully!" -ForegroundColor Green
    Write-Host "  Executable : $installedExe ($sizeMb MB)"
    Write-Host "  Data/Logs  : $(Join-Path $env:APPDATA 'TabDock')"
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
