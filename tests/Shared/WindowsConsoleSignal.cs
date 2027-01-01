// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.AspNetCore.InternalTesting;

// Global namespace (no wrapper) so test projects can link this shared helper without a project-specific using,
// matching the sibling TestProcesses.cs.
internal static class WindowsConsoleSignal
{
    /// <summary>
    /// Performs the same console-signal sequence as DCP's <c>stop-process-tree</c> on Windows,
    /// from a separate process so the test host's console attachment is never changed:
    /// attach to the target's console, ignore CTRL+C in the signaler, and send CTRL_C_EVENT to
    /// every process attached to that console. AttachConsole fails if the target has no console.
    /// </summary>
    /// <returns>The signaler's exit code (0 when the event was sent) and its standard error.</returns>
    [SupportedOSPlatform("windows")]
    public static async Task<(int ExitCode, string StandardError)> SendCtrlCThroughAttachedConsoleAsync(int processId)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Add-Type -Namespace AspireTests -Name ConsoleSignal -MemberDefinition @'
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool FreeConsole();
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(uint processId);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
            '@
            [void][AspireTests.ConsoleSignal]::FreeConsole()
            if (-not [AspireTests.ConsoleSignal]::AttachConsole({{processId}})) { [Console]::Error.WriteLine("AttachConsole failed: " + [Runtime.InteropServices.Marshal]::GetLastWin32Error()); exit 2 }
            if (-not [AspireTests.ConsoleSignal]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)) { [Console]::Error.WriteLine("SetConsoleCtrlHandler failed: " + [Runtime.InteropServices.Marshal]::GetLastWin32Error()); exit 3 }
            if (-not [AspireTests.ConsoleSignal]::GenerateConsoleCtrlEvent(0, 0)) { [Console]::Error.WriteLine("GenerateConsoleCtrlEvent failed: " + [Runtime.InteropServices.Marshal]::GetLastWin32Error()); exit 4 }
            exit 0
            """;

        // -EncodedCommand avoids Windows PowerShell's command-line quote handling for the script.
        var startInfo = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))])
        {
            // DCP is launched the same way: its own hidden console, so it can FreeConsole/AttachConsole
            // without touching the console the test host is attached to.
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var signaler = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the console signaler.");
        // Read both streams concurrently so neither pipe can fill up and block the signaler.
        var standardOutput = signaler.StandardOutput.ReadToEndAsync();
        var standardError = signaler.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TestConstants.LongTimeoutTimeSpan);
        try
        {
            await signaler.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            signaler.Kill(entireProcessTree: true);
            throw;
        }

        await standardOutput;
        return (signaler.ExitCode, await standardError);
    }
}
