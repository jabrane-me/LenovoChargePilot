[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$NoBuild,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$AdditionalArgs = @()
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
Set-Location $root

$arguments = @('test', '.\LenovoChargePilot.sln', '-c', $Configuration)
if ($NoBuild) {
    $arguments += '--no-build'
}
if ($AdditionalArgs.Count -gt 0) {
    $arguments += $AdditionalArgs
}

& dotnet @arguments
exit $LASTEXITCODE
