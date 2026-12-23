[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$OutputRoot = '',
    [switch]$SingleFile,
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))

function Read-Utf8Json {
    param([Parameter(Mandatory = $true)][string]$Path)
    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($Path)).TrimStart([char]0xFEFF)
    return $text | ConvertFrom-Json
}

function Get-BuildPropsVersion {
    param([Parameter(Mandatory = $true)][string]$Path)
    [xml]$props = Get-Content -LiteralPath $Path -Raw
    $versionNode = $props.SelectSingleNode('/Project/PropertyGroup/Version')
    if ($null -eq $versionNode -or [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
        throw "Directory.Build.props does not define <Version>."
    }
    return $versionNode.InnerText.Trim()
}

if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot 'artifacts\publish\win-x64'
}
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)

function Assert-ContainedPath {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Parent,
        [string]$Label = 'Path'
    )

    $resolvedPath = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $resolvedParent = [IO.Path]::GetFullPath($Parent).TrimEnd('\') + '\'
    if (-not $resolvedPath.StartsWith($resolvedParent, [StringComparison]::OrdinalIgnoreCase)) {
        throw "$Label '$resolvedPath' must remain under '$resolvedParent'."
    }
    if ($resolvedPath -eq $resolvedParent.TrimEnd('\')) {
        throw "$Label cannot be the parent directory itself."
    }
}

function Invoke-Dotnet {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Test-X64PortableExecutable {
    param([Parameter(Mandatory = $true)][string]$Path)

    $bytes = [IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 0x40 -or [BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) {
        throw "'$Path' is not a Windows executable."
    }
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset -lt 0 -or $peOffset + 6 -gt $bytes.Length -or [BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) {
        throw "'$Path' does not contain a valid PE header."
    }
    $machine = [BitConverter]::ToUInt16($bytes, $peOffset + 4)
    if ($machine -ne 0x8664) {
        throw "'$Path' is not x64 (PE machine 0x$('{0:X4}' -f $machine))."
    }
}

function Test-WindowsGuiExecutable {
    param([Parameter(Mandatory = $true)][string]$Path)

    $bytes = [IO.File]::ReadAllBytes($Path)
    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    $subsystem = [BitConverter]::ToUInt16($bytes, $peOffset + 24 + 68)
    if ($subsystem -ne 2) {
        throw "'$Path' must use the Windows GUI subsystem so startup cannot open a console window (subsystem $subsystem)."
    }
}

$projectManifestPath = Join-Path $repoRoot 'project.json'
$projectManifest = Read-Utf8Json -Path $projectManifestPath
$version = [string]$projectManifest.version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'project.json does not define a version.'
}
$propsVersion = Get-BuildPropsVersion -Path (Join-Path $repoRoot 'Directory.Build.props')
if ($propsVersion -ne $version) {
    throw "Version mismatch: Directory.Build.props has '$propsVersion' while project.json has '$version'."
}
$publisherIdentity = $projectManifest.publisherIdentity
if ($null -eq $publisherIdentity -or [string]::IsNullOrWhiteSpace([string]$publisherIdentity.publisher)) {
    throw 'project.json must define publisherIdentity before publishing.'
}

Assert-ContainedPath -Path $OutputRoot -Parent (Join-Path $repoRoot 'artifacts') -Label 'OutputRoot'
if (Test-Path -LiteralPath $OutputRoot) {
    Remove-Item -LiteralPath $OutputRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null

$stagingRoot = Join-Path $OutputRoot '.staging'
$engineOutput = Join-Path $stagingRoot 'engine'
$appOutput = Join-Path $stagingRoot 'app'
New-Item -ItemType Directory -Path $engineOutput -Force | Out-Null
New-Item -ItemType Directory -Path $appOutput -Force | Out-Null

$commonArguments = @(
    '--configuration', $Configuration,
    '--runtime', 'win-x64',
    '--self-contained', 'true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false'
)
if ($SingleFile) {
    $commonArguments += @(
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true'
    )
}
else {
    $commonArguments += @('-p:PublishSingleFile=false')
}
if ($SkipRestore) {
    $commonArguments += '--no-restore'
}

$layoutLabel = if ($SingleFile) { 'single-file self-contained win-x64' } else { 'shared self-contained win-x64' }
Write-Host "Publishing ChargePilot Agent ($Configuration, $layoutLabel)..."
$engineArguments = @('publish', (Join-Path $repoRoot 'src\ChargePilot.Engine\ChargePilot.Engine.csproj'), '--output', $engineOutput) + $commonArguments
Invoke-Dotnet -Arguments $engineArguments
Write-Host "Publishing ChargePilot tray client ($Configuration, $layoutLabel)..."
$appArguments = @('publish', (Join-Path $repoRoot 'src\ChargePilot.App\ChargePilot.App.csproj'), '--output', $appOutput) + $commonArguments
Invoke-Dotnet -Arguments $appArguments

# Copy Engine first, then App (whose WindowsDesktop runtime is a superset).
# Both ChargePilot.Engine.deps.json and ChargePilot.App.deps.json coexist cleanly.
Copy-Item -Path (Join-Path $engineOutput '*') -Destination $OutputRoot -Recurse -Force
Copy-Item -Path (Join-Path $appOutput '*') -Destination $OutputRoot -Recurse -Force
Remove-Item -LiteralPath $stagingRoot -Recurse -Force

$enginePath = Join-Path $OutputRoot 'ChargePilot.Engine.exe'
$appPath = Join-Path $OutputRoot 'ChargePilot.App.exe'
foreach ($requiredPath in @($enginePath, $appPath)) {
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "Required published executable is missing: $requiredPath"
    }
    Test-X64PortableExecutable -Path $requiredPath
    Test-WindowsGuiExecutable -Path $requiredPath
}

if (-not $SingleFile) {
    foreach ($sidecar in @('ChargePilot.Engine.deps.json', 'ChargePilot.Engine.runtimeconfig.json', 'ChargePilot.App.deps.json', 'ChargePilot.App.runtimeconfig.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $OutputRoot $sidecar) -PathType Leaf)) {
            throw "Shared-runtime publish is missing required host metadata '$sidecar'."
        }
    }
}

$redistributedBackend = Get-ChildItem -LiteralPath $OutputRoot -Filter 'PowerBattery.dll' -Recurse -File -ErrorAction SilentlyContinue
if ($null -ne $redistributedBackend) {
    throw 'The publish output must not contain Lenovo PowerBattery.dll.'
}

$commit = 'working-tree'
try {
    $commitCandidate = (& git -C $repoRoot rev-parse --short HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($commitCandidate)) {
        $commit = $commitCandidate.Trim()
        $dirtyLines = @(& git -C $repoRoot status --porcelain 2>$null)
        if ($LASTEXITCODE -eq 0 -and $dirtyLines.Count -gt 0) {
            $commit = "$commit-dirty"
        }
    }
}
catch {
    # Source archives without Git metadata remain publishable.
}

$fileEntries = @(
    Get-ChildItem -LiteralPath $OutputRoot -File -Recurse |
        Where-Object { $_.Name -ne 'publish-manifest.json' } |
        Sort-Object FullName |
        ForEach-Object {
            [ordered]@{
                path = $_.FullName.Substring($OutputRoot.Length).TrimStart('\').Replace('\', '/')
                size = $_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            }
        }
)
$signableFiles = @(
    $fileEntries |
        Where-Object { $_.path -like 'ChargePilot*.exe' -or $_.path -like 'ChargePilot*.dll' } |
        ForEach-Object { $_.path }
)

$publishManifest = [ordered]@{
    schemaVersion = 1
    product = [string]$publisherIdentity.product
    publisherIdentity = $publisherIdentity
    version = $version
    runtime = 'win-x64'
    selfContained = $true
    singleFile = [bool]$SingleFile
    layout = if ($SingleFile) { 'single-file' } else { 'shared-runtime' }
    generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    sourceCommit = $commit
    nativeBackendRedistributed = $false
    signing = [ordered]@{
        status = 'unsigned-prepared'
        requiredBeforeRelease = $true
        files = $signableFiles
    }
    files = $fileEntries
}
$publishManifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputRoot 'publish-manifest.json') -Encoding UTF8

$totalBytes = [int64](($fileEntries | ForEach-Object { [int64]$_['size'] } | Measure-Object -Sum).Sum)
$totalMiB = [Math]::Round($totalBytes / 1MB, 2)
Write-Host "Published ChargePilot $version ($layoutLabel, $totalMiB MiB across $($fileEntries.Count) files) to $OutputRoot"
Write-Host "Source commit: $commit"
Write-Host 'Authenticode signing remains an explicit release step; no certificate or signature was created.'
