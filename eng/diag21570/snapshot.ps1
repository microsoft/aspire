# Copies the live files for one upload, and tells later steps when the tests have finished.
param([string]$OutDir, [string]$Number)
Start-Sleep -Seconds 3
# Check before copying, so the last snapshot holds everything the finished run wrote.
$done = Test-Path "$OutDir/live/exit-code.txt"
$dest = "$OutDir/snap-$Number"
New-Item -ItemType Directory -Force $dest | Out-Null
foreach ($file in Get-ChildItem "$OutDir/live" -File) {
  $in = [IO.File]::Open($file.FullName, 'Open', 'Read', 'ReadWrite,Delete')
  $out = [IO.File]::Create("$dest/$($file.Name)")
  try { $in.CopyTo($out) } finally { $in.Dispose(); $out.Dispose() }
}
if ($done) { "DIAG_DONE=true`nDIAG_LAST=$Number" >> $env:GITHUB_ENV }
