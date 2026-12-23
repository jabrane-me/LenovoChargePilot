[CmdletBinding()]
param(
    [ValidateSet('unsigned', 'signed')]
    [string]$Channel = 'unsigned',
    [string]$SourceRoot = '',
    [string]$DestinationRoot = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))

function Read-Utf8Json {
    param([Parameter(Mandatory = $true)][string]$Path)
    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($Path)).TrimStart([char]0xFEFF)
    return $text | ConvertFrom-Json
}

$project = Read-Utf8Json -Path (Join-Path $repoRoot 'project.json')
$version = [string]$project.version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'project.json does not define a release version.'
}

if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    $SourceRoot = Join-Path $repoRoot "artifacts\releases\$version\$Channel"
}
if ([string]::IsNullOrWhiteSpace($DestinationRoot)) {
    $DestinationRoot = Join-Path "D:\Releases\ChargePilot\$version" $Channel
}
$SourceRoot = [IO.Path]::GetFullPath($SourceRoot)
$DestinationRoot = [IO.Path]::GetFullPath($DestinationRoot)

$allowedParent = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\releases'))
$sourcePrefix = $allowedParent.TrimEnd('\') + '\'
if (-not $SourceRoot.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "SourceRoot must remain under '$allowedParent'."
}
if (-not (Test-Path -LiteralPath $SourceRoot -PathType Container)) {
    throw "Release source does not exist: $SourceRoot"
}

$requiredFiles = @(
    "ChargePilot-Setup-$version.exe",
    "ChargePilot-$version-win-x64.zip",
    'SHA256SUMS.txt',
    'RELEASE_NOTES.md',
    'publish-manifest.json'
)
foreach ($required in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $SourceRoot $required) -PathType Leaf)) {
        throw "Release source is missing '$required'."
    }
}

New-Item -ItemType Directory -Path $DestinationRoot -Force | Out-Null
foreach ($file in @(Get-ChildItem -LiteralPath $SourceRoot -File)) {
    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $DestinationRoot $file.Name) -Force
}
Write-Host "Copied $Channel ChargePilot $version release artifacts to $DestinationRoot"
