// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Internal;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Pipelines;

/// <summary>
/// Replays scripted Git results through the raw output callbacks used by pipeline output capture.
/// </summary>
internal sealed class PipelineOutputTestProcessFactory(Func<IReadOnlyList<string>, ProcessCaptureResult> capture) : IChildProcessFactory
{
    private readonly Func<IReadOnlyList<string>, ProcessCaptureResult> _capture = capture;

    internal List<IReadOnlyList<string>> Calls { get; } = [];
    internal List<byte[]> Inputs { get; } = [];

    /// <summary>
    /// Creates the production factory for tests that run real Git.
    /// </summary>
    internal static IChildProcessFactory CreateSystem() => new HostingChildProcessFactory(NullLogger<HostingChildProcessFactory>.Instance, new TemporaryStorage());

    public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
    {
        Assert.Equal("git", startInfo.FileName);
        Assert.Equal("0", startInfo.Environment["GIT_OPTIONAL_LOCKS"]);
        return new ScriptedProcess(this, startInfo, options);
    }

    private sealed class ScriptedProcess(PipelineOutputTestProcessFactory factory, ProcessStartInfo startInfo, ChildProcessOptions options) : IChildProcess
    {
        private ProcessCaptureResult? _result;

        public string FileName => startInfo.FileName;
        public IReadOnlyList<string> Arguments => startInfo.ArgumentList.ToArray();
        public IReadOnlyDictionary<string, string?> EnvironmentVariables => startInfo.Environment.ToDictionary();
        public int ProcessId => 0;
        public DateTimeOffset? StartTime => null;
        public bool HasExited => _result is not null;
        public int ExitCode => _result?.ExitCode ?? throw new InvalidOperationException("The process has not exited.");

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
            return Task.FromResult(result.ExitCode);
        }

        public void Kill(bool entireProcessTree)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
