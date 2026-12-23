[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
Set-Location $root

Write-Host 'ChargePilot workspace bootstrap'
Write-Host 'Checking .NET SDK...'
& dotnet --info
if ($LASTEXITCODE -ne 0) {
    throw "dotnet --info failed with exit code $LASTEXITCODE."
}

Write-Host 'Restoring LenovoChargePilot.sln...'
& dotnet restore .\LenovoChargePilot.sln
if ($LASTEXITCODE -ne 0) {
    throw "dotnet restore failed with exit code $LASTEXITCODE."
}

Write-Host "Building ChargePilot solution ($Configuration, x64 Windows)..."
& dotnet build .\LenovoChargePilot.sln -c $Configuration --no-restore
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE."
}

if (-not $SkipTests) {
    Write-Host "Running tests ($Configuration)..."
    & dotnet test .\LenovoChargePilot.sln -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet test failed with exit code $LASTEXITCODE."
    }
}

Write-Host 'ChargePilot repository is ready.'
