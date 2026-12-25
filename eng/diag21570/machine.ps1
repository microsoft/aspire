# Records the hardware a hosted runner landed on, before any test runs.
param([string]$OutDir)
$ErrorActionPreference = 'Continue'
New-Item -ItemType Directory -Force $OutDir | Out-Null
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$os = Get-CimInstance Win32_OperatingSystem
$cs = Get-CimInstance Win32_ComputerSystem
[ordered]@{
  index = $env:REPRODUCE_RUNNER_INDEX; group = $env:DIAG_GROUP
  cpu = $cpu.Name; cpuDescription = $cpu.Description; mhz = $cpu.MaxClockSpeed
  cores = $cs.NumberOfProcessors * $cpu.NumberOfCores; logical = $cs.NumberOfLogicalProcessors
  virtualizationFirmware = $cpu.VirtualizationFirmwareEnabled; hypervisorPresent = $cs.HypervisorPresent
  memoryMB = [int]($cs.TotalPhysicalMemory / 1MB); commitLimitMB = [int]($os.TotalVirtualMemorySize / 1KB)
  freeMemoryMB = [int]($os.FreePhysicalMemory / 1KB)
  osVersion = $os.Version; ubr = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').UBR
  bios = (Get-CimInstance Win32_BIOS).SMBIOSBIOSVersion
  lastBoot = $os.LastBootUpTime.ToUniversalTime().ToString('o'); now = [DateTime]::UtcNow.ToString('o')
  disks = @(Get-CimInstance Win32_DiskDrive | ForEach-Object { "$($_.Model)|$($_.InterfaceType)|$([int]($_.Size / 1GB))GB" })
  volumes = @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object { "$($_.DeviceID) free $([int]($_.FreeSpace / 1GB)) of $([int]($_.Size / 1GB))GB" })
  pageFiles = @(Get-CimInstance Win32_PageFileUsage | ForEach-Object { "$($_.Name) $($_.AllocatedBaseSize)MB" })
  nics = @(Get-CimInstance Win32_NetworkAdapter -Filter 'PhysicalAdapter=True' | ForEach-Object Name)
} | ConvertTo-Json -Depth 4 | Tee-Object "$OutDir/machine.json"
