// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

extern alias WatchHost;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Dotnet.Tests.WatchHost;

/// <summary>
/// The watch host started out of process the way DCP starts it: with <c>dotnet exec --roll-forward Major</c>, with
/// redirected standard input, output, and error, and on Windows with a hidden console of its own, through which tests
/// send it CTRL+C.
/// </summary>
internal sealed class WatchHostProcess : IDisposable
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Process _process;
    private readonly Lock _lock = new();
    private readonly List<string> _outputLines = [];
    private readonly List<string> _errorLines = [];
    private readonly Task _outputRead;
    private readonly Task _errorRead;

    private WatchHostProcess(Process process)
    {
        _process = process;
        _outputRead = ReadLinesAsync(process.StandardOutput, _outputLines);
        _errorRead = ReadLinesAsync(process.StandardError, _errorLines);
    }

    /// <summary>
    /// Gets the <c>dotnet</c> executable that runs the tests: <c>dotnet test</c> sets <c>DOTNET_HOST_PATH</c>.
    /// </summary>
    public static string DotnetExecutablePath =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } dotnetExecutablePath ? dotnetExecutablePath : "dotnet";

    public string[] OutputLines
    {
        get
        {
            lock (_lock)
            {
                return [.. _outputLines];
            }
        }
    }

    public string[] ErrorLines
    {
        get
        {
            lock (_lock)
            {
                return [.. _errorLines];
            }
        }
    }

    /// <summary>
    /// Gets the watch host in the test output: a complete copy of its own build output (see the test project file).
    /// </summary>
    public static string HostPath =>
        Path.Combine(AppContext.BaseDirectory, "dotnet-watch-host", WatchHost::Aspire.Shared.DotnetWatch.DotnetWatchHostProtocol.AssemblyFileName);

    /// <summary>
    /// Gets the fake watcher in the test output.
    /// </summary>
    public static string FakeWatcherPath => Path.Combine(AppContext.BaseDirectory, "Aspire.Hosting.Dotnet.Tests.FakeWatcher.dll");

    /// <summary>
    /// Gets the command line that runs the fake watcher from the test output, as the watch host runs the real watcher.
    /// </summary>
    public static string[] FakeWatcher(params string[] arguments) => [DotnetExecutablePath, "exec", FakeWatcherPath, .. arguments];

    public static WatchHostProcess Start(IEnumerable<string> arguments, Dictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(DotnetExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = s_utf8,
            StandardErrorEncoding = s_utf8,
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add("--roll-forward");
        startInfo.ArgumentList.Add("Major");
        startInfo.ArgumentList.Add(HostPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // CI and developer shells can set Aspire variables. Remove them, so the watch host sees exactly the ones the
        // test sets.
        foreach (var name in startInfo.Environment.Keys.Where(name => name.StartsWith("ASPIRE_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            startInfo.Environment.Remove(name);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the watch host.");

        // DCP gives executables an empty standard input.
        process.StandardInput.Close();
        return new WatchHostProcess(process);
    }

    /// <summary>
    /// Waits until the watch host has written <paramref name="line"/> to standard error.
    /// </summary>
    public async Task WaitForErrorLineAsync(string line)
    {
        var waiting = Stopwatch.StartNew();
        while (!ErrorLines.Contains(line))
        {
            var exited = _process.HasExited && _errorRead.IsCompleted;
            Assert.False(exited || waiting.Elapsed > TestConstants.LongTimeoutTimeSpan,
                $"The watch host did not write '{line}'. Standard error:{Environment.NewLine}{string.Join(Environment.NewLine, ErrorLines)}");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    /// <summary>
    /// Waits until the watch host has written <paramref name="path"/>, and fails if it exits without writing it.
    /// </summary>
    public async Task WaitForFileAsync(string path)
    {
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            // Checked before the file, so that a file written just before the host exited is still found.
            var exited = _process.HasExited;
            if (File.Exists(path))
            {
                return;
            }

            Assert.False(exited || waiting.Elapsed > TestConstants.LongTimeoutTimeSpan,
                $"The watch host did not write '{path}'. Standard error:{Environment.NewLine}{string.Join(Environment.NewLine, ErrorLines)}");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }

    /// <summary>
    /// Waits for the watch host to exit and for its output to end, and returns its exit code.
    /// </summary>
    public async Task<int> WaitForExitAsync()
    {
        await _process.WaitForExitAsync().WaitAsync(TestConstants.LongTimeoutTimeSpan);

        // The output ends once every process that inherited the host's output handles has exited too.
        await Task.WhenAll(_outputRead, _errorRead).WaitAsync(TestConstants.LongTimeoutTimeSpan);
        return _process.ExitCode;
    }

    /// <summary>
    /// Asks the watch host to stop as DCP does: SIGTERM on Unix, CTRL+C through its console on Windows.
    /// </summary>
    public async Task StopAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            var (exitCode, standardError) = await WindowsConsoleSignal.SendCtrlCThroughAttachedConsoleAsync(_process.Id);
            Assert.True(exitCode == 0, $"The console signaler exited with {exitCode}: {standardError}");
        }
        else
        {
            WatchHost::ProcessSignaler.RequestGracefulShutdown(_process.Id, expectedStartTime: null, NullLogger.Instance);
        }
    }

    /// <summary>
    /// Kills the watch host only, so it cannot clean up after itself.
    /// </summary>
    public void Kill() => _process.Kill(entireProcessTree: false);

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The host exited while it was being killed.
        }

        _process.Dispose();
    }

    private async Task ReadLinesAsync(StreamReader reader, List<string> lines)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (_lock)
                {
                    lines.Add(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The process was disposed while its output was still being read.
        }
    }
}

/// <summary>
/// A process identified by its ID and start time, so a reused process ID is never mistaken for it.
/// </summary>
internal readonly record struct ProcessIdentity(int ProcessId, long StartTime)
{
    /// <summary>
    /// Reads an identity that the fake watcher wrote, waiting until the file exists.
    /// </summary>
    public static async Task<ProcessIdentity> ReadAsync(string path)
    {
        var waiting = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            Assert.False(waiting.Elapsed > TestConstants.LongTimeoutTimeSpan, $"'{path}' was not written.");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }

        // "<process ID>:<start time in Unix milliseconds>", for example "12345:1765480000123".
        var identity = await File.ReadAllTextAsync(path);
        var separator = identity.IndexOf(':');
        return new(
            int.Parse(identity.AsSpan(0, separator), CultureInfo.InvariantCulture),
            long.Parse(identity.AsSpan(separator + 1), CultureInfo.InvariantCulture));
    }

    // A process whose identity cannot be inspected counts as running, so cleanup is never assumed.
    public bool IsRunning => WatchHost::ProcessStartTimeHelper.IsProcessRunning(ProcessId, StartTime, assumeRunningWhenUnableToInspect: true);

    /// <summary>
    /// Waits until the process has exited. Only for tests in which nothing reports when the watcher's tree is gone, such
    /// as a killed host, which writes no cleanup marker: the supervisor ends the tree only once it notices that its owner
    /// is gone, and ending a tree is asynchronous, for example because a Windows job object ends its processes after the
    /// call that closes it has returned. Once a cleanup marker exists, no process of the tree may be running at all.
    /// </summary>
    public async Task WaitForExitAsync()
    {
        var waiting = Stopwatch.StartNew();
        while (IsRunning)
        {
            Assert.False(waiting.Elapsed > TestConstants.LongTimeoutTimeSpan, $"Process {ProcessId} is still running.");
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    /// <summary>
    /// Kills the process if it is still running, so a failed test does not leave it behind.
    /// </summary>
    public void KillIfRunning()
    {
        try
        {
            if (IsRunning)
            {
                using var process = Process.GetProcessById(ProcessId);
                process.Kill();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // The process exited in the meantime.
        }
    }
}
