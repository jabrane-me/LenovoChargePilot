[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ProbeArgs = @()
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
Set-Location $root

$arguments = @(
    'run',
    '--project', '.\src\ChargePilot.Probe\ChargePilot.Probe.csproj',
    '--configuration', $Configuration,
    '--'
)
if ($ProbeArgs.Count -gt 0) {
    $arguments += $ProbeArgs
}

& dotnet @arguments
exit $LASTEXITCODE
