param([string]$OutDir)
$live = "$OutDir/live"
New-Item -ItemType Directory -Force $live | Out-Null
$env:DIAG_TEST_TRACE = "$live/tests"
foreach ($script in 'monitor', 'run') {
  # A process sharing this step's console and output pipes is terminated a few seconds after the step
  # ends. Start-Process without redirection gives each one its own hidden console and no inherited pipes.
  $p = Start-Process pwsh -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-File', "`"$PSScriptRoot/$script.ps1`"", '-OutDir', "`"$live`""
  Write-Host "$script pid $($p.Id)"
}
