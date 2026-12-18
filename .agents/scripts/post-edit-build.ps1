param()

$ErrorActionPreference = 'SilentlyContinue'
$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) { exit 0 }

try {
    $payload = $raw | ConvertFrom-Json
} catch {
    exit 0
}

$editedPath = $null
if ($payload.toolCall -and $payload.toolCall.args) {
    $argsObj = $payload.toolCall.args
    foreach ($prop in @('Path', 'TargetFile', 'AbsolutePath', 'path')) {
        if ($argsObj.PSObject.Properties[$prop] -and -not [string]::IsNullOrWhiteSpace($argsObj.$prop)) {
            $editedPath = [string]$argsObj.$prop
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($editedPath)) { exit 0 }
if ($editedPath -notmatch '\.(cs|xaml)$') { exit 0 }

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$projectFile = Join-Path $repoRoot 'TabDock.csproj'
if (-not (Test-Path -LiteralPath $projectFile)) { exit 0 }

# Resolve .NET 10 SDK deterministically (PATH or user-local %LOCALAPPDATA%\Microsoft\dotnet).
$dotnetExe = $null
$localDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (Test-Path -LiteralPath $localDotnet) {
    $dotnetExe = $localDotnet
} else {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnetExe = $cmd.Source }
}
if (-not $dotnetExe) { exit 0 }

$dotnetRoot = Split-Path -Parent $dotnetExe
$env:DOTNET_ROOT = $dotnetRoot
$env:PATH = "$dotnetRoot;$env:PATH"

$output = & $dotnetExe build $projectFile --no-restore -v q --nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    [Console]::Error.WriteLine("Incremental build failed after editing $($editedPath):")
    foreach ($line in ($output | Select-Object -First 25)) {
        [Console]::Error.WriteLine($line)
    }
    exit 0
}
exit 0
