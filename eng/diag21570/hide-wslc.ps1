# Renames wslc.exe on this throwaway runner so nothing can start the WSL container VM through it.
$ErrorActionPreference = 'Stop'
$found = @(Get-Command wslc.exe -All -ErrorAction SilentlyContinue | ForEach-Object Source)
Write-Host "wslc on PATH: $($found -join ', ')"
if (-not $found) { throw 'wslc.exe is not on PATH, so this group would not test anything.' }
foreach ($path in $found) { Rename-Item -LiteralPath $path -NewName 'wslc.exe.hidden' }
if (Get-Command wslc.exe -ErrorAction SilentlyContinue) { throw 'wslc.exe is still on PATH.' }
