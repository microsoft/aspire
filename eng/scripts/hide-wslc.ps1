<#
.SYNOPSIS
  Renames wslc.exe on a throwaway Windows CI runner so that nothing can start it.

.DESCRIPTION
  Running wslc.exe boots a WSL VM inside the runner's own VM. On hosted runners with an
  AMD EPYC 9V45 CPU that often freezes the whole machine, and GitHub reports the job as
  "The hosted runner lost communication with the server" with no logs.

  ASPIRE_CONTAINER_RUNTIME=docker keeps DCP away from wslc.exe, but any test or child
  process that doesn't see the variable still runs it. A missing file has no such gap.

  Remove this script and its callers once hosted runners no longer freeze:
    https://github.com/microsoft/aspire/issues/21570
    https://github.com/actions/runner-images/issues/14938

  Problems are reported as warnings: most runners have an unaffected CPU, so failing every
  Windows job would cost more than the freezes this prevents.
#>
$ErrorActionPreference = 'Stop'

$paths = @(Get-Command wslc.exe -All -CommandType Application -ErrorAction SilentlyContinue | ForEach-Object Source)
if ($paths.Count -eq 0) {
    Write-Host 'wslc.exe is not on PATH; nothing to hide.'
    exit 0
}

foreach ($path in $paths) {
    try {
        Move-Item -LiteralPath $path -Destination "$path.hidden" -Force
        Write-Host "Hid $path."
    }
    catch {
        Write-Host "Could not hide ${path}: $($_.Exception.Message)"
    }
}

# Look again instead of trusting the renames: only an empty result proves nothing can start it.
$remaining = @(Get-Command wslc.exe -All -CommandType Application -ErrorAction SilentlyContinue | ForEach-Object Source)
if ($remaining.Count -gt 0) {
    Write-Host "::warning::wslc.exe is still on PATH ($($remaining -join ', ')), so this runner may freeze if a test starts it. See https://github.com/microsoft/aspire/issues/21570"
}

exit 0
