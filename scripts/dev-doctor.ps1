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

function Invoke-ExternalCaptured {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @()
    )

    # Under Windows PowerShell 5.1, redirecting native stderr with 2>&1 while
    # $ErrorActionPreference = 'Stop' turns native stderr lines into terminating
    # ErrorRecords. Temporarily switch to Continue and return output + exit code.
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $global:LASTEXITCODE = 0
        $output = & $FilePath @Arguments 2>&1 | ForEach-Object { [string]$_ }
        $exitCode = $LASTEXITCODE
        return [pscustomobject]@{
            Output   = @($output)
            ExitCode = $exitCode
        }
    }
    finally {
        $ErrorActionPreference = $previousEap
    }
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
        $pathSdksResult = Invoke-ExternalCaptured -FilePath $pathDotnet.Source -Arguments @('--list-sdks')
        foreach ($line in $pathSdksResult.Output) { Write-Host "  $line" }
    }
    Add-Problem "No .NET SDK satisfying global.json ($requiredVersion, rollForward=$rollForward) was found on PATH or standard install locations."
}
else {
    $dotnetExe = Use-TabDockDotNet -RepoRoot $RepoRoot -Resolved $resolvedDotNet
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
    $listResult = Invoke-ExternalCaptured -FilePath $dotnetExe -Arguments @('--list-sdks')
    foreach ($line in $listResult.Output) { Write-Host "  $line" }

    # --- actual resolution inside the repo ----------------------------------
    Write-Header 'Resolved SDK inside repository'
    Push-Location $RepoRoot
    try {
        $versionResult = Invoke-ExternalCaptured -FilePath $dotnetExe -Arguments @('--version')
        $resolved = ($versionResult.Output -join [Environment]::NewLine).Trim()
        $resolveExit = $versionResult.ExitCode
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
if ($null -ne $node) {
    $nodeVer = ((Invoke-ExternalCaptured -FilePath $node.Source -Arguments @('--version')).Output -join ' ').Trim()
    Write-Host "  node : $($node.Source) ($nodeVer)" -ForegroundColor Green
}
else { Write-Host '  node : not found (needed only for `validate.ps1 -Ci` OpenSpec validation)' -ForegroundColor Yellow }
if ($null -ne $npm) {
    $npmVer = ((Invoke-ExternalCaptured -FilePath $npm.Source -Arguments @('--version')).Output -join ' ').Trim()
    Write-Host "  npm  : $($npm.Source) ($npmVer)" -ForegroundColor Green
}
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
