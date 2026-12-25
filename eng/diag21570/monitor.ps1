# Samples machine state about every 2 seconds. Names and counters only: command lines can hold secrets.
param([string]$OutDir)
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -Namespace D -Name P -MemberDefinition @'
[StructLayout(LayoutKind.Sequential)] public struct PI { public uint cb; public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize; public uint HandleCount, ProcessCount, ThreadCount; }
[DllImport("psapi.dll", SetLastError=true)] public static extern bool GetPerformanceInfo(out PI pi, uint cb);
'@
$known = @{}; $n = 0; $lastEvent = [DateTime]::Now
while ($true) {
  $n++
  $now = [DateTime]::UtcNow.ToString('HH:mm:ss.fff')
  $pi = [D.P+PI]::new()
  [void][D.P]::GetPerformanceInfo([ref]$pi, [Runtime.InteropServices.Marshal]::SizeOf([type][D.P+PI]))
  $page = $pi.PageSize.ToUInt64()
  $procs = [Diagnostics.Process]::GetProcesses()
  $tcp = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpConnections()
  $current = @{}
  foreach ($p in $procs) { $current["$($p.Id):$($p.ProcessName)"] = 1 }
  $started = @($current.Keys | Where-Object { -not $known.ContainsKey($_) })
  $exited = @($known.Keys | Where-Object { -not $current.ContainsKey($_) })
  if ($n -gt 1 -and ($started -or $exited)) { Add-Content "$OutDir/processes.log" "$now +[$($started -join ' ')] -[$($exited -join ' ')]" }
  $known = $current
  Add-Content "$OutDir/monitor.log" ("$now availMB={0} commitMB={1}/{2} nonpagedMB={3} pagedMB={4} handles={5} procs={6} threads={7} tcp={8} timewait={9} freeC={10} freeD={11} runner=[{12}]" -f `
    [int]($pi.PhysicalAvailable.ToUInt64() * $page / 1MB), [int]($pi.CommitTotal.ToUInt64() * $page / 1MB), [int]($pi.CommitLimit.ToUInt64() * $page / 1MB), `
    [int]($pi.KernelNonpaged.ToUInt64() * $page / 1MB), [int]($pi.KernelPaged.ToUInt64() * $page / 1MB), $pi.HandleCount, $pi.ProcessCount, $pi.ThreadCount, `
    $tcp.Count, @($tcp | Where-Object State -eq 'TimeWait').Count, [int]([IO.DriveInfo]::new('C').AvailableFreeSpace / 1GB), [int]([IO.DriveInfo]::new('D').AvailableFreeSpace / 1GB), `
    (($procs | Where-Object { $_.ProcessName -match '^Runner\.|hosted-compute|provisioner' } | ForEach-Object { "$($_.Id):$($_.ProcessName)" }) -join ' '))
  if ($n % 5 -eq 0) {
    Add-Content "$OutDir/top.log" ("$now " + (($procs | Sort-Object WorkingSet64 -Descending | Select-Object -First 12 | ForEach-Object { "$($_.ProcessName):$($_.Id)=$([int]($_.WorkingSet64/1MB))MB/$($_.HandleCount)h" }) -join ' '))
    $since = $lastEvent; $lastEvent = [DateTime]::Now
    Get-WinEvent -FilterHashtable @{ LogName = 'System', 'Application'; Level = 1, 2, 3; StartTime = $since } -MaxEvents 40 |
      ForEach-Object { Add-Content "$OutDir/events.log" "$($_.TimeCreated.ToUniversalTime().ToString('HH:mm:ss.fff')) $($_.LogName) $($_.ProviderName) $($_.Id) $(($_.Message -replace '\s+', ' ') | ForEach-Object { $_.Substring(0, [Math]::Min(300, $_.Length)) })" }
  }
  Start-Sleep -Milliseconds 1500
}
