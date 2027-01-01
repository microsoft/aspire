// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// Classifies the exit codes of programs started with <c>dotnet exec</c>.
/// </summary>
internal static class DotnetHostExitCodes
{
    /// <summary>
    /// Returns whether <paramref name="exitCode"/> means that the .NET host could not start the program (for example, a
    /// missing framework or a dependency manifest that names a missing file) or that the program crashed, rather than the
    /// program ending with an exit code of its own.
    /// </summary>
    /// <remarks>
    /// Host failures exit with <c>0x80008081</c>-<c>0x800080ff</c>
    /// (<see href="https://github.com/dotnet/runtime/blob/6edef1f331068bf5342d2dad85058af9c65339ef/docs/design/features/host-error-codes.md"/>),
    /// which Unix truncates to their low byte. On Unix that range overlaps the exit codes of processes ended by a signal
    /// (128 plus the signal number), which include the abort of an unhandled exception (134), so both count. On Windows an
    /// unhandled managed exception ends the process with <c>0xE0434352</c>, and access violations, stack overflows and
    /// fail-fast with their <c>NTSTATUS</c> codes.
    /// </remarks>
    public static bool IsHostFailureOrCrash(int exitCode) =>
        OperatingSystem.IsWindows()
            ? (uint)exitCode is (>= 0x80008081 and <= 0x800080ff) or 0xE0434352 or 0xC0000005 or 0xC00000FD or 0xC0000409
            : exitCode is >= 0x81 and <= 0xb0;
}
