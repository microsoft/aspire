// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.ObjectModel;
using System.Diagnostics;
using Aspire.Shared;

namespace Aspire.Hosting.RemoteHost.Tests;

internal sealed class TestIntegrationHostProcessFactory : IChildProcessFactory
{
    public ProcessStartInfo? StartInfo { get; private set; }
    public ChildProcessOptions? Options { get; private set; }
    public int CreateCount { get; private set; }
    public int StartCount { get; private set; }
    public int DisposeCount { get; private set; }
    public bool StartResult { get; set; }
    public Exception? StartError { get; set; }
    public Exception? DisposeError { get; set; }
    // When positive, a child that starts reports this process ID and runs until it's disposed, as a supervisor process
    // does. Otherwise a started child reports process ID 0, which a supervisor can't own.
    public int RunningProcessId { get; set; }
    // When set, disposing a child waits for it, as terminating a process tree takes time.
    public TaskCompletionSource? ReleaseDisposal { get; set; }
    public TaskCompletionSource ChildStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        CreateCount++;
        StartInfo = startInfo;
        Options = options;

        return new TestChildProcess(this, startInfo);
    }

    private sealed class TestChildProcess(TestIntegrationHostProcessFactory factory, ProcessStartInfo startInfo) : IChildProcess
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string FileName => startInfo.FileName;
        public IReadOnlyList<string> Arguments => startInfo.ArgumentList;
        public IReadOnlyDictionary<string, string?> EnvironmentVariables => new ReadOnlyDictionary<string, string?>(startInfo.Environment);
        public int ProcessId => factory.RunningProcessId;
        public DateTimeOffset? StartTime => null;
        public bool HasExited => throw new InvalidOperationException("The test child did not start.");
        public int ExitCode => throw new InvalidOperationException("The test child did not start.");

        public Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            factory.StartCount++;
            if (factory.StartError is { } error)
            {
                return Task.FromException<bool>(error);
            }

            factory.ChildStarted.TrySetResult();
            return Task.FromResult(factory.StartResult);
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken)
            => factory.RunningProcessId > 0
                ? _exited.Task.WaitAsync(cancellationToken)
                : throw new InvalidOperationException("The test child did not start.");

        public void Kill(bool entireProcessTree) => throw new InvalidOperationException("The test child did not start.");

        public async ValueTask DisposeAsync()
        {
            factory.DisposeCount++;
            if (factory.ReleaseDisposal is { } releaseDisposal)
            {
                await releaseDisposal.Task;
            }
            _exited.TrySetResult(0);
            if (factory.DisposeError is { } error)
            {
                throw error;
            }
        }
    }
}
