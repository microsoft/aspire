// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Aspire.Cli.Utils;

internal static partial class WindowsDirectoryIdentity
{
    private const int FileIdInfo = 18;
    private const int MaxPath = 260;

    [SupportedOSPlatform("windows")]
    internal static bool TryCompare(string leftPath, string rightPath, out bool sameDirectory)
    {
        // Let Windows resolve device/extended aliases (for example \\.\C:\dir and \\?\C:\dir).
        // Textually removing the prefix can change what a path with a trailing dot or space names.
        using var left = OpenDirectory(leftPath);
        using var right = OpenDirectory(rightPath);
        var size = (uint)Marshal.SizeOf<FileIdentity>();
        if (left.IsInvalid || right.IsInvalid ||
            !GetFileInformationByHandleEx(left, FileIdInfo, out var leftId, size) ||
            !GetFileInformationByHandleEx(right, FileIdInfo, out var rightId, size))
        {
            sameDirectory = false;
            return false;
        }

        sameDirectory = leftId.VolumeSerialNumber == rightId.VolumeSerialNumber &&
            leftId.FileIdLow == rightId.FileIdLow &&
            leftId.FileIdHigh == rightId.FileIdHigh;
        return true;
    }

    internal static string GetWin32Path(string fullPath)
    {
        // The caller supplies a normalized, absolute path. MAX_PATH includes the terminating
        // null, and raw CreateFileW otherwise depends on the process opting into long paths.
        // https://learn.microsoft.com/windows/win32/fileio/maximum-file-path-limitation
        if (fullPath.Length < MaxPath ||
            fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            fullPath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private static SafeFileHandle OpenDirectory(string path) =>
        CreateFile(GetWin32Path(path), Win32Constants.FILE_READ_ATTRIBUTES,
            Win32Constants.FILE_SHARE_READ | Win32Constants.FILE_SHARE_WRITE | Win32Constants.FILE_SHARE_DELETE,
            0, Win32Constants.OPEN_EXISTING, Win32Constants.FILE_FLAG_BACKUP_SEMANTICS, 0);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdentity identity, uint size);

    // https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_id_info
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }
}
