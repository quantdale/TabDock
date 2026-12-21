<#
.SYNOPSIS
    Developer environment preflight for TabDock.

.DESCRIPTION
    Verifies that the machine can build and publish TabDock from a fresh
    clone, using the SDK policy declared in global.json.

    Checks performed:
      * global.json parses cleanly and declares sdk.version.
      * A compatible .NET SDK is resolvable via scripts/Resolve-DotNet.ps1
        (PATH, %LOCALAPPDATA%\Microsoft\dotnet, %USERPROFILE%\.dotnet, or
        C:\Program Files\dotnet).
      * Inside the repository, `dotnet --version` resolves a compatible SDK.
      * Node/npm are available when CI-style OpenSpec validation is wanted
        (reported, non-fatal).

    Exit codes:
      0 = environment looks good.
      1 = one or more problems were found (details printed).
      2 = could not parse global.json or run dotnet.

.PARAMETER RepoRoot
    Repository root (defaults to the parent of this script's directory).
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot)
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Resolve-DotNet.ps1')

$problems = [System.Collections.Generic.List[string]]::new()

function Add-Problem { param([string]$Message) $script:problems.Add($Message) }

function Write-Header($Text) {
    Write-Host ''
    Write-Host $Text -ForegroundColor Cyan
}

# --- global.json ------------------------------------------------------------
Write-Header 'Reading global.json'
try {
    $policy = Get-TabDockGlobalJsonPolicy -RepoRoot $RepoRoot
}
catch {
    Add-Problem $_.Exception.Message
    foreach ($p in $problems) { Write-Host "  PROBLEM: $p" -ForegroundColor Red }
    exit 2
}
$requiredVersion = $policy.Version
$rollForward = $policy.RollForward
Write-Host "  required SDK version : $requiredVersion"
Write-Host "  rollForward          : $rollForward"

# --- dotnet resolution ------------------------------------------------------
Write-Header 'Resolving compatible .NET SDK'
$pathDotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($null -ne $pathDotnet) {
    Write-Host "  PATH dotnet          : $($pathDotnet.Source)" -ForegroundColor Gray
}
else {
    Write-Host '  PATH dotnet          : not found on PATH' -ForegroundColor Yellow
}

$resolvedDotNet = Resolve-TabDockDotNet -RepoRoot $RepoRoot
if ($null -eq $resolvedDotNet) {
    if ($null -ne $pathDotnet) {
        Write-Header 'Installed SDKs on PATH'
        $pathSdks = & $pathDotnet.Source --list-sdks 2>&1
        foreach ($line in $pathSdks) { Write-Host "  $line" }
    }
    Add-Problem "No .NET SDK satisfying global.json ($requiredVersion, rollForward=$rollForward) was found on PATH or standard install locations."
}
else {
    $dotnetExe = Use-TabDockDotNet -RepoRoot $RepoRoot
    Write-Host "  resolved dotnet      : $($resolvedDotNet.DotNetExe) (source: $($resolvedDotNet.Source))" -ForegroundColor Green
    Write-Host "  resolved SDK         : $($resolvedDotNet.SdkVersion)" -ForegroundColor Green

    if ($resolvedDotNet.Source -ne 'PATH') {
        Write-Host ''
        Write-Host "  NOTE: Active PATH did not provide a global.json-compatible SDK." -ForegroundColor Yellow
        Write-Host "        TabDock scripts automatically resolve SDK $($resolvedDotNet.SdkVersion) from:" -ForegroundColor Yellow
        Write-Host "          DOTNET_ROOT = $($resolvedDotNet.DotNetRoot)" -ForegroundColor Yellow
        Write-Host '        To use `dotnet` directly in an interactive PowerShell session, run:' -ForegroundColor Yellow
        Write-Host "          `$env:DOTNET_ROOT = '$($resolvedDotNet.DotNetRoot)'; `$env:PATH = `"`$env:DOTNET_ROOT;`$env:PATH`"" -ForegroundColor Gray
    }

    # --- installed SDKs -----------------------------------------------------
    Write-Header 'Installed SDKs (resolved host)'
    $list = & $dotnetExe --list-sdks 2>&1
    foreach ($line in $list) { Write-Host "  $line" }

    # --- actual resolution inside the repo ----------------------------------
    Write-Header 'Resolved SDK inside repository'
    Push-Location $RepoRoot
    try {
        $resolved = & $dotnetExe --version 2>&1
        $resolveExit = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
    if ($resolveExit -ne 0) {
        Add-Problem "dotnet --version failed inside the repo (exit $resolveExit): $resolved"
    }
    else {
        Write-Host "  dotnet --version => $resolved" -ForegroundColor Green
    }
}

# --- optional CI tooling ----------------------------------------------------
Write-Header 'Optional CI tooling'
$node = Get-Command node -ErrorAction SilentlyContinue
$npm = Get-Command npm -ErrorAction SilentlyContinue
if ($null -ne $node) { Write-Host "  node : $($node.Source) ($((node --version) 2>&1))" -ForegroundColor Green }
else { Write-Host '  node : not found (needed only for `validate.ps1 -Ci` OpenSpec validation)' -ForegroundColor Yellow }
if ($null -ne $npm) { Write-Host "  npm  : $($npm.Source) ($((npm --version) 2>&1))" -ForegroundColor Green }
else { Write-Host '  npm  : not found (needed only for `validate.ps1 -Ci` OpenSpec validation)' -ForegroundColor Yellow }

# --- verdict -----------------------------------------------------------------
Write-Host ''
if ($problems.Count -eq 0) {
    Write-Host 'Environment preflight PASSED.' -ForegroundColor Green
    Write-Host ''
    Write-Host 'Canonical commands:' -ForegroundColor White
    Write-Host '  Fast     : .\scripts\validate.ps1 -Fast' -ForegroundColor Gray
    Write-Host '  Build    : dotnet build TabDock.sln -c Release --nologo' -ForegroundColor Gray
    Write-Host '  Validate : .\scripts\validate.ps1 -Configuration Release -Ci -Publish' -ForegroundColor Gray
    Write-Host '  Full     : .\scripts\validate.ps1 -Configuration Release -Full' -ForegroundColor Gray
    Write-Host '  Publish  : dotnet publish TabDock.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:IncludeNativeLibrariesForSelfExtract=true' -ForegroundColor Gray
    Write-Host '  Output   : bin\Release\net10.0-windows\win-x64\publish\TabDock.exe' -ForegroundColor Gray
    exit 0
}

Write-Host 'Environment preflight FAILED:' -ForegroundColor Red
foreach ($p in $problems) { Write-Host "  - $p" -ForegroundColor Red }

Write-Host ''
Write-Host 'Remediation:' -ForegroundColor White
Write-Host "  Install an SDK compatible with global.json ($requiredVersion), alongside any other SDKs:" -ForegroundColor Gray
Write-Host '    winget install Microsoft.DotNet.SDK.10' -ForegroundColor Gray
Write-Host '  Then re-open the shell and re-run this script.' -ForegroundColor Gray
exit 1
