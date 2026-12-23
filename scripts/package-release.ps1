[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$PublishRoot = '',
    [string]$OutputRoot = '',
    [switch]$SkipPublish,
    [switch]$SingleFile,
    [ValidateSet('unsigned-prepared', 'signed-verified')]
    [string]$ReleaseStatus = 'unsigned-prepared'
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
$identity = $project.publisherIdentity
if ($null -eq $identity -or [string]::IsNullOrWhiteSpace([string]$identity.publisher)) {
    throw 'project.json does not define publisherIdentity.'
}

if ([string]::IsNullOrWhiteSpace($PublishRoot)) {
    $PublishRoot = Join-Path $repoRoot 'artifacts\publish\win-x64'
}
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $channel = if ($ReleaseStatus -eq 'signed-verified') { 'signed' } else { 'unsigned' }
    $OutputRoot = Join-Path $repoRoot "artifacts\releases\$version\$channel"
}
$PublishRoot = [IO.Path]::GetFullPath($PublishRoot)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$releaseRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot "artifacts\releases\$version"))

function Assert-Contained {
    param([Parameter(Mandatory = $true)][string]$Path, [Parameter(Mandatory = $true)][string]$Parent, [string]$Label = 'Path')
    $resolved = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $parent = [IO.Path]::GetFullPath($Parent).TrimEnd('\') + '\'
    if (-not $resolved.StartsWith($parent, [StringComparison]::OrdinalIgnoreCase) -or $resolved -eq $parent.TrimEnd('\')) {
        throw "$Label must remain in '$parent': $resolved"
    }
}

Assert-Contained -Path $OutputRoot -Parent (Join-Path $repoRoot 'artifacts') -Label 'OutputRoot'

if (-not $SkipPublish) {
    $publishArgs = @{
        Configuration = $Configuration
        OutputRoot = $PublishRoot
    }
    if ($SingleFile) {
        $publishArgs.SingleFile = $true
    }
    & (Join-Path $repoRoot 'scripts\publish.ps1') @publishArgs
    if (-not $?) {
        throw 'The publish step failed.'
    }
}

foreach ($required in @('ChargePilot.App.exe', 'ChargePilot.Engine.exe', 'publish-manifest.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $PublishRoot $required) -PathType Leaf)) {
        throw "Publish root is missing '$required'."
    }
}
if (@(Get-ChildItem -LiteralPath $PublishRoot -Filter 'PowerBattery.dll' -Recurse -File -ErrorAction SilentlyContinue).Count -gt 0) {
    throw 'Publish root contains PowerBattery.dll; packaging refuses to redistribute Lenovo binaries.'
}

$signedRoot = Join-Path $releaseRoot 'signed'
if ($ReleaseStatus -ne 'signed-verified') {
    New-Item -ItemType Directory -Path $signedRoot -Force | Out-Null
    $signedReadme = Join-Path $signedRoot 'README.md'
    if (-not (Test-Path -LiteralPath $signedReadme -PathType Leaf)) {
        @"
# Signed release destination

This directory receives Authenticode-signed ChargePilot $version artifacts when
`scripts\sign-release.ps1` is run with a trusted code-signing certificate issued
to $($identity.publisher).
"@ | Set-Content -LiteralPath $signedReadme -Encoding UTF8
    }
}

if (Test-Path -LiteralPath $OutputRoot) {
    Remove-Item -LiteralPath $OutputRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null

$staging = Join-Path (Join-Path $repoRoot 'artifacts\releases') ('.staging-' + [Guid]::NewGuid().ToString('N'))
$payloadRoot = Join-Path $staging 'payload'
$zipPackageRoot = Join-Path $staging "ChargePilot-$version-win-x64"
New-Item -ItemType Directory -Path (Join-Path $payloadRoot 'publish') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $payloadRoot 'installer') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $zipPackageRoot 'publish') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $zipPackageRoot 'installer') -Force | Out-Null

try {
    Copy-Item -Path (Join-Path $PublishRoot '*') -Destination (Join-Path $payloadRoot 'publish') -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'installer\Install-ChargePilot.ps1') -Destination (Join-Path $payloadRoot 'installer\Install-ChargePilot.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'installer\Uninstall-ChargePilot.ps1') -Destination (Join-Path $payloadRoot 'installer\Uninstall-ChargePilot.ps1') -Force

    Copy-Item -Path (Join-Path $payloadRoot 'publish\*') -Destination (Join-Path $zipPackageRoot 'publish') -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $payloadRoot 'installer\Install-ChargePilot.ps1') -Destination (Join-Path $zipPackageRoot 'installer\Install-ChargePilot.ps1') -Force
    Copy-Item -LiteralPath (Join-Path $payloadRoot 'installer\Uninstall-ChargePilot.ps1') -Destination (Join-Path $zipPackageRoot 'installer\Uninstall-ChargePilot.ps1') -Force

    $payloadZip = Join-Path $staging 'ChargePilotPayload.zip'
    Compress-Archive -Path (Join-Path $payloadRoot '*') -DestinationPath $payloadZip -CompressionLevel Optimal

    $setupOutput = Join-Path $staging 'setup'
    New-Item -ItemType Directory -Path $setupOutput -Force | Out-Null
    & dotnet publish (Join-Path $repoRoot 'src\ChargePilot.Setup\ChargePilot.Setup.csproj') `
        --configuration $Configuration `
        --runtime win-x64 `
        --self-contained true `
        --output $setupOutput `
        -p:PublishSingleFile=true `
        -p:PublishTrimmed=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -p:ChargePilotPayloadPath=$payloadZip
    if ($LASTEXITCODE -ne 0) {
        throw 'ChargePilot Setup publish failed.'
    }

    $setupPath = Join-Path $setupOutput 'ChargePilot.Setup.exe'
    if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) {
        throw 'ChargePilot.Setup.exe was not produced.'
    }
    Copy-Item -LiteralPath $setupPath -Destination (Join-Path $OutputRoot "ChargePilot-Setup-$version.exe") -Force

    $zipPath = Join-Path $OutputRoot "ChargePilot-$version-win-x64.zip"
    Compress-Archive -Path $zipPackageRoot -DestinationPath $zipPath -CompressionLevel Optimal

    $sourceManifest = Read-Utf8Json -Path (Join-Path $PublishRoot 'publish-manifest.json')
    $releaseManifest = [ordered]@{}
    foreach ($property in $sourceManifest.PSObject.Properties) {
        $releaseManifest[$property.Name] = $property.Value
    }
    $releaseManifest.publisherIdentity = $identity
    $releaseManifest.release = [ordered]@{
        status = $ReleaseStatus
        setupArtifact = "ChargePilot-Setup-$version.exe"
        archiveArtifact = "ChargePilot-$version-win-x64.zip"
        releaseNotes = 'RELEASE_NOTES.md'
        hashes = 'SHA256SUMS.txt'
    }
    $releaseManifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $OutputRoot 'publish-manifest.json') -Encoding UTF8

    $signingBlock = if ($ReleaseStatus -eq 'signed-verified') {
        @"
Status: Signed and verified. The Agent, tray client, ChargePilot assemblies,
and setup executable are Authenticode-signed with a trusted certificate issued
to $($identity.publisher) and verified with an RFC 3161 SHA-256 timestamp.
"@
    }
    else {
        @"
Status: Unsigned release candidate. No trusted Authenticode certificate was
available when this package was built. Do not distribute as a signed final
release until the Agent, tray client, ChargePilot assemblies, and setup
executable are signed via scripts\sign-release.ps1 with a trusted certificate
issued to $($identity.publisher) and all signatures are verified.
"@
    }

    $layoutText = if ($sourceManifest.singleFile -eq $true) { 'single-file self-contained x64' } else { 'shared-runtime self-contained x64' }
    $releaseNotes = @"
# ChargePilot $version

Publisher: $($identity.publisher)  
Author: $($identity.author)  
Company: $($identity.company)  
Product: $($identity.product)  
Description: $($identity.description)  
Copyright: $($identity.copyright)

## Package

This is the $layoutText release package. `ChargePilot-Setup-$version.exe` is the
primary distribution artifact. `ChargePilot-$version-win-x64.zip` contains the
published Agent, tray client, and per-user installer scripts.

## Signing

$signingBlock

The package does not redistribute Lenovo `PowerBattery.dll`.
"@
    $releaseNotes | Set-Content -LiteralPath (Join-Path $OutputRoot 'RELEASE_NOTES.md') -Encoding UTF8

    $hashLines = foreach ($file in (Get-ChildItem -LiteralPath $OutputRoot -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name)) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        "$hash  $($file.Name)"
    }
    $hashLines | Set-Content -LiteralPath (Join-Path $OutputRoot 'SHA256SUMS.txt') -Encoding ASCII
}
finally {
    if (Test-Path -LiteralPath $staging) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "Release artifacts ($ReleaseStatus) written to $OutputRoot"
