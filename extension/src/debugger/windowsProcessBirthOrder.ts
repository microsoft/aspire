import type { LaunchedChildProcess } from './launchedChildProcessDiscovery';

export function createWindowsProcessBirthOrderQuery(lineage: readonly LaunchedChildProcess[]): string | undefined {
    if (lineage.length < 2 || lineage.some(process =>
        !Number.isInteger(process.pid) || process.pid <= 0 || process.pid > 0xffffffff ||
        !process.creationTimeUtc || !isWindowsCreationTime(process.creationTimeUtc))) {
        return undefined;
    }

    const processes = JSON.stringify(lineage.map(({ pid, creationTimeUtc }) => ({ pid, creationTimeUtc })));
    return `
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class AspireProcessBirth
{
    const uint ProcessQueryLimitedInformation = 0x1000;
    const int ProcessTelemetryIdInformation = 64;

    [DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int infoClass,
        [Out] byte[] buffer, uint size, out uint returned);

    // PROCESS_TELEMETRY_ID_INFORMATION uses an interrupt-time counter that is
    // unaffected by wall-clock corrections. Match the creation identity to CIM
    // at its six-digit fractional precision before using that counter.
    // https://learn.microsoft.com/windows/win32/devnotes/process_telemetry_id_information_type
    public static ulong? Read(uint pid, string expectedCreationTime)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            byte[] data = new byte[65536];
            uint size;
            int status = NtQueryInformationProcess(handle, ProcessTelemetryIdInformation,
                data, (uint)data.Length, out size);
            if (status != 0 || size < 48 || BitConverter.ToUInt32(data, 4) != pid)
                return null;

            string creationTime = DateTime.FromFileTimeUtc(BitConverter.ToInt64(data, 16)).ToString("o");
            return String.CompareOrdinal(creationTime, 0, expectedCreationTime, 0, 26) == 0
                ? (ulong?)BitConverter.ToUInt64(data, 24) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
'@
$childBirth = $null
foreach ($process in (ConvertFrom-Json '${processes}')) {
    $birth = [AspireProcessBirth]::Read($process.pid, $process.creationTimeUtc)
    if ($null -eq $birth -or ($null -ne $childBirth -and $birth -ge $childBirth)) {
        Write-Output 'false'
        exit
    }
    $childBirth = $birth
}
Write-Output 'true'
`;
}

export function isWindowsCreationTime(value: string): boolean {
    // Windows PowerShell UTC round-trip form, e.g. 2026-12-14T14:00:00.0000020Z.
    return /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$/.test(value);
}
