// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Aspire.Hosting.Dotnet.WatchHost;

/// <summary>
/// Counts the processes that the <c>server</c> command starts, together with all of their descendants, so it can wait
/// until every one of them has exited.
/// </summary>
internal interface IProcessTreeCounter
{
    /// <summary>
    /// Starts counting: every process that this process starts from now on is counted, and so are their descendants.
    /// </summary>
    void StartCounting();

    /// <summary>
    /// Waits until none of the counted processes is running, or until <paramref name="timeout"/> has passed.
    /// </summary>
    /// <returns>The number of counted processes that are still running: zero once all of them have exited.</returns>
    Task<int> WaitForExitAsync(TimeSpan timeout);
}

/// <summary>
/// Counts the processes of the watcher's tree on Windows with a job object that the server joins before it starts the
/// process supervisor.
/// </summary>
/// <remarks>
/// <para>
/// On Windows the supervisor ends the watcher's tree with its kill-on-close job object, and <c>ChildProcess</c> waits
/// only for the supervisor itself to exit. Ending a job, like <c>TerminateProcess</c>, only starts the termination of its
/// processes
/// (<see href="https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-terminateprocess"/>),
/// so services can still be exiting, and holding files open, after the supervisor has exited.
/// </para>
/// <para>
/// A process that a process in a job creates joins every job in its parent's job chain, and the supervisor's job nests
/// under this one when the supervisor joins it, so every process of the tree is also a process of this job
/// (<see href="https://learn.microsoft.com/windows/win32/procthread/nested-jobs"/>), and the job's process list
/// includes the processes of its child jobs
/// (<see href="https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-jobobject_basic_process_id_list"/>). This
/// job has no limits: it neither ends nor restricts any process, and the supervisor's job still ends the tree. The
/// server starts no process other than the supervisor, so once every process of this job other than the server has
/// exited, no process of the watcher's tree is left.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed partial class ProcessTreeJob : IProcessTreeCounter, IDisposable
{
    private const int JobObjectBasicProcessIdList = 3;
    private const uint Synchronize = 0x00100000;
    private const uint WaitObject0 = 0;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorMoreData = 234;

    // The same interval as ChildProcess's wait for a Unix process group to disappear.
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(25);

    private SafeWaitHandle? _job;

    // How many process IDs the next query has room for. It grows when the job has more processes.
    private int _processIdCapacity = 64;

    /// <inheritdoc/>
    public void StartCounting()
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            throw CreateException("CreateJobObject", Marshal.GetLastPInvokeError());
        }

        var job = new SafeWaitHandle(handle, ownsHandle: true);

        // This host is counted too, for the rest of its life: a process cannot leave a job.
        if (!AssignProcessToJobObject(job, GetCurrentProcess()))
        {
            var exception = CreateException("AssignProcessToJobObject", Marshal.GetLastPInvokeError());
            job.Dispose();
            throw exception;
        }

        _job = job;
    }

    /// <inheritdoc/>
    public async Task<int> WaitForExitAsync(TimeSpan timeout)
    {
        var waiting = Stopwatch.GetTimestamp();
        var running = CountRunningProcesses();
        while (running > 0 && Stopwatch.GetElapsedTime(waiting) < timeout)
        {
            await Task.Delay(s_pollInterval).ConfigureAwait(false);
            running = CountRunningProcesses();
        }

        return running;
    }

    public void Dispose() => _job?.Dispose();

    // Counts the processes of the job, other than this host, that are still running. The job's own count of active
    // processes would also wait until every reference to an exited process has been released
    // (https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-jobobject_basic_accounting_information), so a handle
    // that another program holds, such as an antivirus or monitoring tool, would hold up the wait. Instead each listed
    // process is checked: Windows closes all of a process's kernel objects, its open files among them, before it signals
    // the process object (https://learn.microsoft.com/windows/win32/procthread/terminating-a-process), so once every
    // listed process is signaled, none of them still holds the watcher's files.
    private int CountRunningProcesses()
    {
        var running = 0;
        foreach (var processId in GetProcessIds())
        {
            if (processId != (nuint)Environment.ProcessId && IsRunning((uint)processId))
            {
                running++;
            }
        }

        return running;
    }

    // Lists the IDs of the job's processes. JOBOBJECT_BASIC_PROCESS_ID_LIST is two counts followed by the IDs.
    private unsafe nuint[] GetProcessIds()
    {
        var job = _job ?? throw new InvalidOperationException("Counting has not started.");
        while (true)
        {
            // The structure already has room for the first ID.
            var length = sizeof(ProcessIdList) + ((_processIdCapacity - 1) * sizeof(nuint));
            var buffer = new byte[length];
            fixed (byte* pointer = buffer)
            {
                var list = (ProcessIdList*)pointer;
                if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, list, (uint)length, null))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != ErrorMoreData)
                    {
                        throw CreateException("QueryInformationJobObject", error);
                    }
                }
                else if (list->NumberOfProcessIdsInList >= list->NumberOfAssignedProcesses)
                {
                    return new ReadOnlySpan<nuint>(&list->FirstProcessId, (int)list->NumberOfProcessIdsInList).ToArray();
                }

                // The job has more processes than the buffer holds: make room for all of them and query again.
                _processIdCapacity = Math.Max(_processIdCapacity * 2, (int)list->NumberOfAssignedProcesses);
            }
        }
    }

    // Whether a listed process is still running. A listed ID stays assigned while its process object exists, so until
    // then it names the listed process, which may have exited. An ID that another process reuses between the query and
    // this check is not in the next list unless that process is in the job too, so the reuse only delays the wait by one
    // poll. A process that cannot be checked counts as running, so a cleanup that cannot be verified is never confirmed.
    private static bool IsRunning(uint processId)
    {
        using var process = OpenProcess(Synchronize, inheritHandle: false, processId);
        if (process.IsInvalid)
        {
            // No process has this ID anymore: the process has exited and its process object is gone.
            return Marshal.GetLastPInvokeError() != ErrorInvalidParameter;
        }

        // WAIT_OBJECT_0 once the process has exited; WAIT_TIMEOUT while it runs, or WAIT_FAILED.
        return WaitForSingleObject(process, 0) != WaitObject0;
    }

    private static Win32Exception CreateException(string function, int error) =>
        new(error, $"{function} failed with Win32 error {error}: {Marshal.GetPInvokeErrorMessage(error)}");

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeWaitHandle job, IntPtr process);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(SafeWaitHandle job, int informationClass, void* information, uint length, uint* returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    // JOBOBJECT_BASIC_PROCESS_ID_LIST, whose ProcessIdList array starts at FirstProcessId.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIdList
    {
        public uint NumberOfAssignedProcesses;
        public uint NumberOfProcessIdsInList;
        public nuint FirstProcessId;
    }
}
