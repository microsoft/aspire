param([string]$OutDir)
$live = "$OutDir/live"
New-Item -ItemType Directory -Force $live | Out-Null
$env:DIAG_TEST_TRACE = "$live/tests"
foreach ($script in 'monitor', 'run') {
  # Share this step's console, as the foreground test step does; Start-Process would give each its own.
  $psi = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
  $psi.UseShellExecute = $false
  foreach ($a in '-NoProfile', '-File', "$PSScriptRoot/$script.ps1", '-OutDir', $live) { $psi.ArgumentList.Add($a) }
  Write-Host "$script pid $([Diagnostics.Process]::Start($psi).Id)"
}
