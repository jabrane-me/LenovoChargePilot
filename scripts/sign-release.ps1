[CmdletBinding()]
param(
    [string]$PublishRoot = '',
    [string]$OutputRoot = '',
    [string]$CertificateThumbprint = '',
    [string]$SigningProviderConfig = '',
    [string]$TimestampUrl = 'https://timestamp.digicert.com'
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
$publisher = [string]$project.publisherIdentity.publisher
if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($publisher)) {
    throw 'project.json must define version and publisherIdentity.publisher.'
}

if ([string]::IsNullOrWhiteSpace($PublishRoot)) {
    $PublishRoot = Join-Path $repoRoot 'artifacts\publish\win-x64'
}
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot "artifacts\releases\$version\signed"
}
$PublishRoot = [IO.Path]::GetFullPath($PublishRoot)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)

$unsignedDir = [IO.Path]::GetFullPath((Join-Path $repoRoot "artifacts\releases\$version\unsigned")).TrimEnd('\')
if ([StringComparer]::OrdinalIgnoreCase.Equals($OutputRoot.TrimEnd('\'), $unsignedDir)) {
    throw "OutputRoot cannot overwrite the unsigned candidate directory '$unsignedDir'. Target artifacts\releases\$version\signed instead."
}

if (-not (Test-Path -LiteralPath $PublishRoot -PathType Container)) {
    throw "Publish root does not exist: $PublishRoot. Run scripts\publish.ps1 first."
}
foreach ($required in @('ChargePilot.App.exe', 'ChargePilot.Engine.exe', 'publish-manifest.json')) {
    if (-not (Test-Path -LiteralPath (Join-Path $PublishRoot $required) -PathType Leaf)) {
        throw "Publish root is missing '$required'."
    }
}

if (-not [string]::IsNullOrWhiteSpace($CertificateThumbprint) -and -not [string]::IsNullOrWhiteSpace($SigningProviderConfig)) {
    throw 'Specify either CertificateThumbprint or SigningProviderConfig, not both.'
}

$config = $null
if (-not [string]::IsNullOrWhiteSpace($SigningProviderConfig)) {
    $configPath = [IO.Path]::GetFullPath($SigningProviderConfig)
    if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) {
        throw "Signing-provider configuration does not exist: $configPath"
    }
    $config = Read-Utf8Json -Path $configPath
    foreach ($secretName in @('password', 'privateKey', 'pfx', 'pfxPassword', 'tokenSecret', 'secret')) {
        if ($config.PSObject.Properties.Name -contains $secretName) {
            throw "Signing-provider configuration must not contain '$secretName'. Use the OS certificate store or provider-managed secrets instead."
        }
    }
    if ($config.certificateThumbprint) {
        $CertificateThumbprint = [string]$config.certificateThumbprint
    }
    elseif ($config.thumbprint) {
        $CertificateThumbprint = [string]$config.thumbprint
    }
    if ($config.timestampUrl) {
        $TimestampUrl = [string]$config.timestampUrl
    }
}

if ([string]::IsNullOrWhiteSpace($CertificateThumbprint)) {
    throw 'No signing certificate was selected. Provide -CertificateThumbprint or a secure -SigningProviderConfig. No PFX, private key, token, or password is accepted from the repository.'
}
if (-not $TimestampUrl.StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) {
    throw "TimestampUrl must use HTTPS: '$TimestampUrl'."
}

$CertificateThumbprint = $CertificateThumbprint.Replace(' ', '').ToUpperInvariant()
$certificate = Get-ChildItem -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint" -ErrorAction SilentlyContinue
if ($null -eq $certificate -or -not $certificate.HasPrivateKey -or @($certificate.EnhancedKeyUsageList | Where-Object ObjectId -eq '1.3.6.1.5.5.7.3.3').Count -eq 0) {
    throw "No usable private-key code-signing certificate with thumbprint '$CertificateThumbprint' is available in Cert:\CurrentUser\My."
}

$signtool = $null
if ($config -and $config.signtoolPath) {
    $signtool = [IO.Path]::GetFullPath([string]$config.signtoolPath)
}
if ([string]::IsNullOrWhiteSpace($signtool)) {
    $command = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($command) {
        $signtool = $command.Source
    }
}
if ([string]::IsNullOrWhiteSpace($signtool) -or -not (Test-Path -LiteralPath $signtool -PathType Leaf)) {
    throw 'signtool.exe was not found. Install the Windows SDK or provide signtoolPath in the secure signing-provider configuration.'
}

function Invoke-SignAndVerify {
    param([Parameter(Mandatory = $true)][string]$FilePath)

    & $signtool sign /sha1 $CertificateThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 /nologo $FilePath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed for '$FilePath' with exit code $LASTEXITCODE."
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $FilePath
    if ($signature.Status -ne 'Valid' -or
        $null -eq $signature.SignerCertificate -or
        $signature.SignerCertificate.Subject -notmatch [Regex]::Escape($publisher)) {
        throw "Signature verification failed for '$FilePath': status '$($signature.Status)', signer '$($signature.SignerCertificate.Subject)'."
    }
}

# Stage a clean copy of the publish directory, sign every ChargePilot binary FIRST,
# then package ChargePilot-Setup-<version>.exe embedding the ALREADY-SIGNED payload,
# and finally sign ChargePilot-Setup-<version>.exe itself into artifacts\releases\<ver>\signed.
$temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) "ChargePilot.Sign.$PID.$([Guid]::NewGuid().ToString('N'))"
$signedPublishRoot = Join-Path $temporaryRoot 'publish-signed'
try {
    New-Item -ItemType Directory -Path $signedPublishRoot -Force | Out-Null
    Copy-Item -Path (Join-Path $PublishRoot '*') -Destination $signedPublishRoot -Recurse -Force

    $payloadTargets = @(
        Get-ChildItem -LiteralPath $signedPublishRoot -File -Recurse |
            Where-Object { $_.Name -like 'ChargePilot*.exe' -or $_.Name -like 'ChargePilot*.dll' } |
            Sort-Object FullName
    )
    if ($payloadTargets.Count -lt 2) {
        throw 'Expected at least ChargePilot.App.exe and ChargePilot.Engine.exe in PublishRoot.'
    }

    foreach ($target in $payloadTargets) {
        Write-Host "Signing payload binary: $($target.Name)..."
        Invoke-SignAndVerify -FilePath $target.FullName
    }

    # Refresh publish-manifest.json hashes and signing metadata BEFORE packaging.
    $manifestPath = Join-Path $signedPublishRoot 'publish-manifest.json'
    $manifest = Read-Utf8Json -Path $manifestPath
    $manifest.signing.status = 'signed-verified'
    $manifest.signing.files = @($payloadTargets | ForEach-Object { $_.FullName.Substring($signedPublishRoot.Length).TrimStart('\').Replace('\', '/') })
    $manifest.files = @(
        Get-ChildItem -LiteralPath $signedPublishRoot -File -Recurse |
            Where-Object { $_.Name -ne 'publish-manifest.json' } |
            Sort-Object FullName |
            ForEach-Object {
                [ordered]@{
                    path = $_.FullName.Substring($signedPublishRoot.Length).TrimStart('\').Replace('\', '/')
                    size = $_.Length
                    sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
                }
            }
    )
    $manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

    # Repackage Setup exe and ZIP using the signed payload binaries.
    & (Join-Path $repoRoot 'scripts\package-release.ps1') `
        -Configuration Release `
        -SkipPublish `
        -PublishRoot $signedPublishRoot `
        -OutputRoot $OutputRoot `
        -ReleaseStatus 'signed-verified'
    if (-not $?) {
        throw 'Repackaging the signed payload failed.'
    }

    # Sign and verify the outer setup bootstrapper itself.
    $setupArtifact = Join-Path $OutputRoot "ChargePilot-Setup-$version.exe"
    Write-Host "Signing setup executable: ChargePilot-Setup-$version.exe..."
    Invoke-SignAndVerify -FilePath $setupArtifact

    # Regenerate SHA256SUMS.txt after signing the setup executable.
    $hashLines = foreach ($file in (Get-ChildItem -LiteralPath $OutputRoot -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name)) {
        "$((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)  $($file.Name)"
    }
    $hashLines | Set-Content -LiteralPath (Join-Path $OutputRoot 'SHA256SUMS.txt') -Encoding ASCII

    Write-Host "Signed and verified ChargePilot $version release artifacts written to $OutputRoot"
    Write-Host 'Both embedded binaries and the setup bootstrapper are Authenticode-signed.'
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot) {
        Remove-Item -LiteralPath $temporaryRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
