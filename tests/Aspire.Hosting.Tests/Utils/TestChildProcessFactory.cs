// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Internal;

namespace Aspire.Hosting.Tests.Utils;

/// <summary>
/// Replays scripted process results through the raw output callbacks used by captured process execution.
/// </summary>
/// <param name="capture">Produces the result for a started process's arguments. Throwing here mirrors a launch failure from <see cref="IChildProcess.StartAsync"/>.</param>
internal sealed class TestChildProcessFactory(Func<IReadOnlyList<string>, ProcessCaptureResult> capture) : IChildProcessFactory
{
    private readonly Func<IReadOnlyList<string>, ProcessCaptureResult> _capture = capture;

    internal List<IReadOnlyList<string>> Calls { get; } = [];
    internal List<byte[]> Inputs { get; } = [];
    internal int CreateCount { get; private set; }
    internal int DisposeCount { get; private set; }

    /// <summary>
    /// Validates each start info passed to <see cref="Create"/>.
    /// </summary>
    internal Action<ProcessStartInfo>? ValidateStartInfo { get; init; }

    /// <summary>
    /// Runs after output is delivered and before the exit code is returned, for example to throw the
    /// I/O error a strict standard input write reports or to cancel the caller during the output drain.
    /// </summary>
    internal Action<IReadOnlyList<string>>? OnWaitForExit { get; init; }

    /// <summary>
    /// Gets the value every process reports for <see cref="IChildProcess.HasDrainedOutput"/>.
    /// </summary>
    internal bool HasDrainedOutput { get; init; } = true;

    public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        CreateCount++;
        ValidateStartInfo?.Invoke(startInfo);
        return new ScriptedProcess(this, startInfo, options);
    }

    private sealed class ScriptedProcess(TestChildProcessFactory factory, ProcessStartInfo startInfo, ChildProcessOptions options) : IChildProcess
    {
        private ProcessCaptureResult? _result;

        public string FileName => startInfo.FileName;
        public IReadOnlyList<string> Arguments => startInfo.ArgumentList.ToArray();
        public IReadOnlyDictionary<string, string?> EnvironmentVariables => startInfo.Environment.ToDictionary();
        public int ProcessId => 0;
        public DateTimeOffset? StartTime => null;
        public bool HasExited => _result is not null;
        public int ExitCode => _result?.ExitCode ?? throw new InvalidOperationException("The process has not exited.");
        public bool HasDrainedOutput => factory.HasDrainedOutput;

        public Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            factory.Calls.Add(Arguments);
            factory.Inputs.Add(options.StandardInput?.ToArray() ?? []);
            _result = factory._capture(Arguments);
            return Task.FromResult(true);
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = _result ?? throw new InvalidOperationException("The process has not started.");
            options.StandardOutputDataCallback!(Encoding.UTF8.GetBytes(result.StandardOutput));
            options.StandardErrorDataCallback!(Encoding.UTF8.GetBytes(result.StandardError));
            factory.OnWaitForExit?.Invoke(Arguments);
            return Task.FromResult(result.ExitCode);
        }

        public void Kill(bool entireProcessTree)
        {
        }

        public ValueTask DisposeAsync()
        {
            factory.DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
