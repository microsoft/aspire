# EXPERIMENT ONLY: compare the same-run original, control and batch class results.
[CmdletBinding()]
param(
  [Parameter(Mandatory=$true)][string]$ArtifactsDirectory,
  [Parameter(Mandatory=$true)][string]$ReportPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$classes = @(
  'Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests',
  'Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests',
  'Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests'
)
$shortnames = @($classes | ForEach-Object { "Cli.EndToEnd-$($_.Split('.')[-1])" })
$batchName = $shortnames -join '-'

function Read-ClassCases([string]$ArtifactName, [string]$TrxName, [string]$ClassName) {
  $path = Join-Path $ArtifactsDirectory "logs-$ArtifactName-ubuntu-latest/testresults/$TrxName.trx"
  if (-not (Test-Path -LiteralPath $path)) { throw "Missing class result: $path" }
  [xml]$trx = Get-Content -LiteralPath $path -Raw
  # MTP TRX uses <UnitTestResult testName="Namespace.Class.Method(arg: ...)"
  # outcome="Passed">. XML decoding preserves quoted/data-driven case names.
  $results = @($trx.TestRun.Results.UnitTestResult)
  if ($results.Count -eq 0) { throw "Empty class result: $path" }
  foreach ($result in $results) {
    if (-not $result.testName.StartsWith("$ClassName.", [StringComparison]::Ordinal) -or $result.outcome -cne 'Passed') {
      throw "Unexpected case/outcome in ${path}: $($result.testName) [$($result.outcome)]"
    }
  }
  # Keep duplicates: set equality alone would hide an extra execution.
  return @($results | ForEach-Object { $_.testName } | Sort-Object -CaseSensitive)
}

@(
  '# CLI E2E A/B case comparison'
  ''
  '| Class | Observation | Original cases | Control cases | Batch cases | Result |'
  '|---|---|---|---|---|---|'
) | Set-Content -LiteralPath $ReportPath

foreach ($index in 0..2) {
  $short = $shortnames[$index]
  $baseline = @(Read-ClassCases $short $short $classes[$index])
  foreach ($observation in 1..3) {
    $controlName = "$short-AB-control-$observation"
    $batchSuffix = "-AB-batch-$observation"
    $control = @(Read-ClassCases $controlName $controlName $classes[$index])
    $batch = @(Read-ClassCases "$batchName$batchSuffix" "$short$batchSuffix" $classes[$index])
    if (($baseline -join "`n") -cne ($control -join "`n") -or
        ($baseline -join "`n") -cne ($batch -join "`n")) {
      throw "Case multiset mismatch for $short observation $observation (original=$($baseline.Count), control=$($control.Count), batch=$($batch.Count))."
    }
    "| $short | $observation | $($baseline.Count) | $($control.Count) | $($batch.Count) | Matched |" |
      Add-Content -LiteralPath $ReportPath
  }
}
Write-Host 'PASS: all nine per-class control/batch comparisons match their same-run original case multisets.'
