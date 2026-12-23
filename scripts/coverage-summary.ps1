#requires -Version 7
<#
.SYNOPSIS
  Prints line coverage per assembly from coverlet's reports, and fails if an expected one is missing.
.DESCRIPTION
  Each test project writes its own report and an assembly can be in more than one, so the highest
  figure is shown. In GitHub Actions the table also goes to the run's summary page.
#>
param(
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string[]]$Require = @()
)

$ErrorActionPreference = 'Stop'

$best = @{}
foreach ($file in Get-ChildItem $ResultsDirectory -Recurse -Filter coverage.cobertura.xml) {
    foreach ($package in ([xml](Get-Content $file.FullName -Raw)).SelectNodes('/coverage/packages/package')) {
        $rate = [double]::Parse($package.GetAttribute('line-rate'), [cultureinfo]::InvariantCulture)
        $name = $package.GetAttribute('name')
        if (-not $best.ContainsKey($name) -or $rate -gt $best[$name]) { $best[$name] = $rate }
    }
}

$lines = @('| Assembly | Lines covered |', '|---|---|')
$lines += $best.Keys | Sort-Object | ForEach-Object { '| {0} | {1:N1}% |' -f $_, (100 * $best[$_]) }
$lines
if ($env:GITHUB_STEP_SUMMARY) { $lines | Add-Content $env:GITHUB_STEP_SUMMARY }

$missing = @($Require | Where-Object { -not $best.ContainsKey($_) -or $best[$_] -eq 0 })
if ($missing) { throw "No coverage was measured for: $($missing -join ', ')." }
