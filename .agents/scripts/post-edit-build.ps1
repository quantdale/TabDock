param()

$ErrorActionPreference = 'Stop'

try {
    $raw = [Console]::In.ReadToEnd()
}
catch {
    exit 0
}
if ([string]::IsNullOrWhiteSpace($raw)) { exit 0 }

try {
    $payload = $raw | ConvertFrom-Json
}
catch {
    exit 0
}

$editedPath = $null
if ($null -ne $payload -and $null -ne $payload.toolCall -and $null -ne $payload.toolCall.args) {
    $argsObj = $payload.toolCall.args
    foreach ($prop in @('Path', 'TargetFile', 'AbsolutePath', 'path')) {
        if ($argsObj.PSObject.Properties[$prop] -and -not [string]::IsNullOrWhiteSpace([string]$argsObj.$prop)) {
            $editedPath = [string]$argsObj.$prop
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($editedPath)) { exit 0 }
if ($editedPath -notmatch '\.(cs|xaml)$') { exit 0 }

$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent (Split-Path -Parent $PSScriptRoot)))
$repoRootPrefix = [IO.Path]::TrimEndingDirectorySeparator($repoRoot) + [IO.Path]::DirectorySeparatorChar

try {
    $fullEditedPath = if ([IO.Path]::IsPathRooted($editedPath)) {
        [IO.Path]::GetFullPath($editedPath)
    }
    else {
        [IO.Path]::GetFullPath((Join-Path $repoRoot $editedPath))
    }
}
catch {
    exit 0
}

if (-not $fullEditedPath.StartsWith($repoRootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    exit 0
}

$relativePath = $fullEditedPath.Substring($repoRootPrefix.Length).Replace('\', '/')

$relativeProject = if ($relativePath -match '^tests/UnitTests/') {
    'tests\UnitTests\TabDock.UnitTests.csproj'
}
elseif ($relativePath -match '^tests/ValidationDriver/TabDock\.ValidationDriver/') {
    'tests\ValidationDriver\TabDock.ValidationDriver\TabDock.ValidationDriver.csproj'
}
elseif ($relativePath -match '^tests/ValidationDriver/TabDock\.GuineaPig/') {
    'tests\ValidationDriver\TabDock.GuineaPig\TabDock.GuineaPig.csproj'
}
elseif ($relativePath -match '^tests/Performance/') {
    'tests\Performance\TabDock.Performance.csproj'
}
elseif ($relativePath -match '^tests/') {
    $null
}
else {
    'TabDock.csproj'
}

if ([string]::IsNullOrWhiteSpace($relativeProject)) { exit 0 }

$projectFile = Join-Path $repoRoot $relativeProject
if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf)) { exit 0 }

$resolverScript = Join-Path $repoRoot 'scripts\Resolve-DotNet.ps1'
if (-not (Test-Path -LiteralPath $resolverScript -PathType Leaf)) {
    [Console]::Error.WriteLine("Post-edit build skipped: SDK resolver not found at $resolverScript")
    exit 0
}

. $resolverScript
try {
    $dotnetExe = Use-TabDockDotNet -RepoRoot $repoRoot
}
catch {
    [Console]::Error.WriteLine("Post-edit build skipped: $($_.Exception.Message)")
    exit 0
}

$mutex = [System.Threading.Mutex]::new($false, 'Local\TabDock-PostEditBuild')
$acquired = $false
try {
    try {
        $acquired = $mutex.WaitOne(500)
    }
    catch [System.Threading.AbandonedMutexException] {
        $acquired = $true
    }

    if (-not $acquired) {
        [Console]::Error.WriteLine("Post-edit build skipped for ${relativePath}: another post-edit build is already running.")
        exit 0
    }

    $projectDir = Split-Path -Parent $projectFile
    $assetsFile = Join-Path $projectDir 'obj\project.assets.json'
    $rootAssetsFile = Join-Path $repoRoot 'obj\project.assets.json'
    $dependsOnMainApp = $relativeProject -in @(
        'TabDock.csproj',
        'tests\UnitTests\TabDock.UnitTests.csproj',
        'tests\Performance\TabDock.Performance.csproj'
    )
    $canUseNoRestore = Test-Path -LiteralPath $assetsFile -PathType Leaf
    if ($canUseNoRestore -and $dependsOnMainApp) {
        $canUseNoRestore = (Test-Path -LiteralPath $rootAssetsFile -PathType Leaf) -and
            (Select-String -LiteralPath $rootAssetsFile -SimpleMatch 'Microsoft.WindowsDesktop.App.Runtime.win-x64' -Quiet)
    }

    $buildArgs = @('build', $projectFile, '-v', 'q', '--nologo')
    if ($canUseNoRestore) {
        $buildArgs += '--no-restore'
    }

    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    Push-Location $repoRoot
    try {
        $global:LASTEXITCODE = 0
        $output = & $dotnetExe @buildArgs 2>&1
        $buildExit = $LASTEXITCODE
    }
    finally {
        Pop-Location
        $ErrorActionPreference = $previousEap
    }

    if ($buildExit -ne 0) {
        [Console]::Error.WriteLine("Incremental build failed for $relativeProject after editing ${relativePath} (exit code $buildExit):")
        foreach ($entry in @($output)) {
            $line = [string]$entry
            if (-not [string]::IsNullOrWhiteSpace($line)) {
                [Console]::Error.WriteLine($line)
            }
        }
    }
}
catch {
    [Console]::Error.WriteLine("Post-edit build error for ${relativeProject}: $($_.Exception.Message)")
}
finally {
    if ($acquired) {
        $mutex.ReleaseMutex()
    }
    $mutex.Dispose()
}

exit 0
