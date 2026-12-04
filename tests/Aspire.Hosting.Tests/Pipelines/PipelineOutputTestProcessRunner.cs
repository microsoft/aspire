// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests.Pipelines;

internal sealed class PipelineOutputTestProcessRunner(Func<IReadOnlyList<string>, PipelineOutputTestProcessResult> capture) : IProcessRunner
{
    internal List<IReadOnlyList<string>> Calls { get; } = [];
    internal List<byte[]> Inputs { get; } = [];

    public (Task<ProcessResult>, IAsyncDisposable) Run(ProcessSpec processSpec) => throw new NotSupportedException();

    public async Task<ProcessCaptureResult> RunAndCaptureTextAsync(string executablePath, IReadOnlyList<string> arguments,
        string workingDirectory, IReadOnlyDictionary<string, string>? environmentVariables = null,
        ReadOnlyMemory<byte> standardInput = default, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(arguments.ToArray());
        Inputs.Add(standardInput.ToArray());
        Assert.Equal("0", environmentVariables!["GIT_OPTIONAL_LOCKS"]);
        var result = await Task.FromResult(capture(arguments));
        return new ProcessCaptureResult(result.ExitCode, result.StandardOutput, result.StandardError);
    }

    public ProcessExecution CreateExecution(ProcessCommand command, ProcessInputMode inputMode = ProcessInputMode.Closed)
        => ProcessExecution.Create(inputMode, execution => ReadEventsAsync(command, execution));

    private async IAsyncEnumerable<ProcessEvent<ReadOnlyMemory<byte>>> ReadEventsAsync(
        ProcessCommand command, ProcessExecution execution, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(command.Arguments.ToArray());
        using var captured = new MemoryStream();
        if (execution.InputMode == ProcessInputMode.Inherit)
        {
            execution.CompleteStandardInput(cancellationToken: CancellationToken.None);
        }
        else
        {
            Assert.Null(await execution.WriteStandardInputAsync(captured, cancellationToken, cancellationToken));
        }
        Inputs.Add(captured.ToArray());
        Assert.True(command.InheritEnvironmentVariables);
        Assert.Equal("0", command.EnvironmentVariables["GIT_OPTIONAL_LOCKS"]);
        var result = await Task.FromResult(capture(command.Arguments));
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.Started(1);
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.StandardOutput(Encoding.UTF8.GetBytes(result.StandardOutput));
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.StandardError(Encoding.UTF8.GetBytes(result.StandardError));
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.StandardOutputCompleted();
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.StandardErrorCompleted();
        yield return new ProcessEvent<ReadOnlyMemory<byte>>.Exited(result.ExitCode);
    }
}

internal sealed record PipelineOutputTestProcessResult(int ExitCode, string StandardOutput, string StandardError);
