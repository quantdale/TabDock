<#
.SYNOPSIS
    Developer environment preflight for TabDock.

.DESCRIPTION
    Verifies that the machine can build and publish TabDock from a fresh
    clone, using the SDK policy declared in global.json.

    Checks performed:
      * dotnet is resolvable on PATH.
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
$problems = [System.Collections.Generic.List[string]]::new()

function Add-Problem { param([string]$Message) $script:problems.Add($Message) }

function Write-Header($Text) {
    Write-Host ''
    Write-Host $Text -ForegroundColor Cyan
}

# --- dotnet on PATH ---------------------------------------------------------
Write-Header 'Checking dotnet on PATH'
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    Add-Problem 'dotnet is not on PATH. Install the .NET SDK from https://dotnet.microsoft.com/download'
    foreach ($p in $problems) { Write-Host "  PROBLEM: $p" -ForegroundColor Red }
    exit 1
}
Write-Host "  dotnet: $($dotnet.Source)" -ForegroundColor Green

# --- global.json ------------------------------------------------------------
Write-Header 'Reading global.json'
$globalJsonPath = Join-Path $RepoRoot 'global.json'
if (-not (Test-Path -LiteralPath $globalJsonPath -PathType Leaf)) {
    Add-Problem 'global.json is missing from the repository root.'
    foreach ($p in $problems) { Write-Host "  PROBLEM: $p" -ForegroundColor Red }
    exit 2
}
$raw = Get-Content -LiteralPath $globalJsonPath -Raw
try {
    $globalJson = $raw | ConvertFrom-Json
}
catch {
    Add-Problem "global.json is not valid JSON: $($_.Exception.Message)"
    foreach ($p in $problems) { Write-Host "  PROBLEM: $p" -ForegroundColor Red }
    exit 2
}
$requiredVersion = $globalJson.sdk.version
$rollForward = if ($globalJson.sdk.rollForward) { $globalJson.sdk.rollForward } else { 'latestPatch' }
Write-Host "  required SDK version : $requiredVersion"
Write-Host "  rollForward          : $rollForward"

# --- installed SDKs ---------------------------------------------------------
Write-Header 'Installed SDKs'
$list = & dotnet --list-sdks 2>&1
foreach ($line in $list) { Write-Host "  $line" }

# --- actual resolution inside the repo -------------------------------------
Write-Header 'Resolved SDK inside repository'
Push-Location $RepoRoot
try {
    $resolved = & dotnet --version 2>&1
    $resolveExit = $LASTEXITCODE
}
finally {
    Pop-Location
}
if ($resolveExit -ne 0) {
    Add-Problem "dotnet --version failed inside the repo (exit $resolveExit): $resolved"
}
else {
    Write-Host "  dotnet --version => $resolved"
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
    Write-Host '  Build    : dotnet build TabDock.sln -c Release --nologo' -ForegroundColor Gray
    Write-Host '  Validate : .\scripts\validate.ps1 -Configuration Release -Ci -Publish' -ForegroundColor Gray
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
