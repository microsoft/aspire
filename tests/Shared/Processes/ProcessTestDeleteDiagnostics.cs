// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Aspire.Shared.Tests;

internal static class ProcessTestDeleteDiagnostics
{
    private const int MaxHolders = 16;
    private static readonly ConcurrentDictionary<ProcessTestIdentity, int> s_ready = new();
    private static int s_nextAlias;

    internal static void NoteReady(ProcessTestIdentity identity)
    {
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("ASPIRE_FIXTURE_DELETE_EVIDENCE") is not null)
        {
            s_ready.GetOrAdd(identity, static _ => Interlocked.Increment(ref s_nextAlias));
        }
    }

    internal static void Capture(DirectoryInfo root, int runtimeMajor, string evidencePath)
    {
        using var writer = new StreamWriter(evidencePath, append: true) { AutoFlush = true };
        writer.WriteLine($"fixture-delete-denied at={DateTimeOffset.UtcNow:O} hr=0x80070005");
        string[] locations = [$"bin/Debug/net{runtimeMajor}.0", $"obj/Debug/net{runtimeMajor}.0",
            $"obj/Debug/net{runtimeMajor}.0/ref", $"obj/Debug/net{runtimeMajor}.0/refint"];
        foreach (var location in locations)
        {
            var relativePath = $"{location}/ProcessTestHost.dll";
            var path = Path.GetFullPath(relativePath, root.FullName);
            var attributes = GetFileAttributesW(path);
            var attributeResult = attributes == uint.MaxValue ? $"error={Marshal.GetLastPInvokeError()}" : $"flags=0x{attributes:X}";
            writer.WriteLine($"candidate={relativePath} at={DateTimeOffset.UtcNow:O} attributes-{attributeResult}");
            if (attributes == uint.MaxValue)
            {
                continue;
            }

            // Request DELETE (0x10000) on the existing file, allowing all sharing. Do not
            // set a disposition: the probe must not unlink or change the file.
            // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-createfilew
            int deleteOpenError;
            using (var handle = CreateFileW(path, 0x10000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                deleteOpenError = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            }
            writer.WriteLine($"candidate={relativePath} at={DateTimeOffset.UtcNow:O} delete-open-win32={deleteOpenError}");
            WriteResourceUsers(writer, relativePath, path);
        }
    }

    private static void WriteResourceUsers(StreamWriter writer, string relativePath, string path)
    {
        // Restart Manager enumerates applications using the one registered file.
        // Its snapshot neither proves a blocking handle nor rules out
        // a mapping, a protected process, or a holder that exited before the observation.
        // https://learn.microsoft.com/windows/win32/api/restartmanager/nf-restartmanager-rmgetlist
        var result = RmStartSession(out var session, 0, new char[33]);
        if (result != 0)
        {
            writer.WriteLine($"candidate={relativePath} restart-manager-start-win32={result}");
            return;
        }

        try
        {
            result = RmRegisterResources(session, 1, [path], 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (result != 0)
            {
                writer.WriteLine($"candidate={relativePath} restart-manager-register-win32={result}");
                return;
            }
            uint count = MaxHolders;
            var holders = new ResourceUser[MaxHolders];
            result = RmGetList(session, out var required, ref count, holders, out _);
            writer.WriteLine($"candidate={relativePath} at={DateTimeOffset.UtcNow:O} restart-manager-list-win32={result} required={required}");
            if (result != 0)
            {
                return;
            }
            var unattributed = 0;
            for (var i = 0; i < count; i++)
            {
                var holder = holders[i];
                if (s_ready.TryGetValue(holder.Identity, out var alias))
                {
                    writer.WriteLine($"candidate={relativePath} fixture-readiness-match={alias}");
                }
                else
                {
                    unattributed++;
                }
            }
            writer.WriteLine($"candidate={relativePath} unattributed-resource-users={unattributed}");
        }
        finally
        {
            result = RmEndSession(session);
            if (result != 0)
            {
                writer.WriteLine($"candidate={relativePath} restart-manager-end-win32={result}");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private readonly struct ResourceUser
    {
        private readonly uint _pid;
        private readonly uint _startLow;
        private readonly uint _startHigh;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        private readonly string _appName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        private readonly string _serviceName;
        private readonly uint _applicationType;
        private readonly uint _appStatus;
        private readonly uint _sessionId;
        private readonly int _restartable;

        internal ProcessTestIdentity Identity =>
            new((int)_pid, DateTimeOffset.FromFileTime(((long)_startHigh << 32) | _startLow).ToUnixTimeMilliseconds());
    }

#pragma warning disable SYSLIB1054 // Keep the diagnostic-only interop usable in shared test projects without unsafe code.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share,
        IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RmStartSession(out uint session, uint flags,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeConst = 33)] char[] sessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RmRegisterResources(uint session, uint fileCount, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] files,
        uint applicationCount, IntPtr applications, uint serviceCount, IntPtr services);

    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern uint RmGetList(uint session, out uint required, ref uint count, [In, Out] ResourceUser[] holders, out uint rebootReasons);

    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern uint RmEndSession(uint session);
#pragma warning restore SYSLIB1054
}
