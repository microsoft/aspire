// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using System.Text;
using Aspire.Hosting.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.DotNet.RemoteExecutor;

namespace Aspire.Hosting.Tests.Utils;

[Trait("Partition", "4")]
public class ProcessExecutionTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("NUL\0ü日本語\r\n\nno final newline", false)]
    [InlineData("NUL\0ü日本語\r\n\nno final newline", true)]
    public async Task InputIsOwnedAndCapturePreservesExactText(string text, bool fromText)
    {
        using var child = CreateChild(static async () =>
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var bytes = input.ToArray();
            await Console.OpenStandardOutput().WriteAsync(bytes);
            await Console.OpenStandardError().WriteAsync(bytes);
            return 0;
        });
        var bytes = Encoding.UTF8.GetBytes(text);
        var input = fromText ? ProcessInput.FromText(text, Encoding.UTF8) : ProcessInput.FromBytes(bytes);
        Assert.Equal(bytes, input.Bytes.ToArray());
        Array.Fill(bytes, (byte)'X');
        Assert.Equal(Encoding.UTF8.GetBytes(text), input.Bytes.ToArray());

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var exitCode = await CreateExecution(child, input).DecodeChars(Encoding.UTF8)
            .AppendStandardOutput(standardOutput)
            .AppendStandardError(standardError)
            .ExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(text, standardOutput.ToString());
        Assert.Equal(text, standardError.ToString());
        Assert.Equal(Encoding.UTF8.GetBytes(text), ProcessInput.FromText(text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)).Bytes.ToArray());
    }

    [Theory]
    [InlineData(false, "parent input")]
    [InlineData(true, "parent input")]
    [InlineData(false, "NUL\0ü日本語\r\nno final newline")]
    [InlineData(true, "NUL\0ü日本語\r\nno final newline")]
    public async Task InheritedInputReadsParentPipeWhileDefaultInputSignalsEof(bool inherit, string text)
    {
        Assert.NotEmpty(Encoding.UTF8.GetBytes(text));
        using var child = CreateChild(static async () =>
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            await Console.OpenStandardOutput().WriteAsync(input.ToArray());
            await Console.OpenStandardError().WriteAsync(input.ToArray());
            return 0;
        });
        using var parent = CreateChild(static async (string executable, string preparedArguments, string inherited, string encodedParentText) =>
        {
            Assert.Equal(10, Environment.Version.Major);
            Assert.True(Console.IsInputRedirected);
            var inputMode = inherited == "True" ? ProcessInputMode.Inherit : ProcessInputMode.Closed;
            var standardOutput = new StringBuilder();
            var standardError = new StringBuilder();
            var exitCode = await new DefaultProcessRunner().CreateExecution(new ProcessCommand(executable)
            {
                Arguments = CommandLineArgsParser.Parse(preparedArguments)
            }, inputMode).DecodeChars(Encoding.UTF8)
                .AppendStandardOutput(standardOutput)
                .AppendStandardError(standardError)
                .ExecuteAsync();

            Assert.Equal(0, exitCode);
            var expected = inputMode == ProcessInputMode.Closed ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(encodedParentText));
            Assert.Equal(expected, standardOutput.ToString());
            Assert.Equal(expected, standardError.ToString());
            // Default EOF must leave the actual parent pipe's bytes available to its owner.
            await Console.OpenStandardInput().CopyToAsync(Console.OpenStandardOutput());
            return 0;
        });

        var remainingParentInput = await RunWithParentInputAsync(parent, text, waitForCleanup: false,
            child.StartInfo.FileName, child.StartInfo.Arguments, inherit.ToString(), Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));

        Assert.Equal(inherit ? "" : text, remainingParentInput);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("dispose")]
    [InlineData("cancel")]
    public async Task InheritedInputRemainsOpenAfterExecutionCleanup(string termination)
    {
        using var child = CreateChild(static async (string pipeName) =>
        {
            await ReportPidAndWaitAsync(pipeName);
            return 0;
        });
        using var parent = CreateChild(static async (string executable, string preparedArguments, string stop, string pipeName) =>
        {
            Assert.True(Console.IsInputRedirected);
            using var cancellation = new CancellationTokenSource();
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var invocation = new DefaultProcessRunner().CreateExecution(new ProcessCommand(executable)
            {
                Arguments = [.. CommandLineArgsParser.Parse(preparedArguments), pipeName]
            }, ProcessInputMode.Inherit);
            Assert.False(invocation.StandardInputCompletion.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => invocation.StandardInput);
            var events = invocation.GetAsyncEnumerator(cancellation.Token);
            try
            {
                Assert.True(await events.MoveNextAsync());
                var started = Assert.IsType<ProcessEvent<ReadOnlyMemory<byte>>.Started>(events.Current);
                // Inherit confirms there is no owned input pump; success does not claim EOF.
                await invocation.StandardInputCompletion.DefaultTimeout();
                using var process = Process.GetProcessById(started.ProcessId);
                await pipe.WaitForConnectionAsync().DefaultTimeout();
                using var reader = new StreamReader(pipe, leaveOpen: true);
                Assert.Equal(started.ProcessId.ToString(), await reader.ReadLineAsync().DefaultTimeout());
                Assert.False(process.HasExited);

                if (stop == "exit")
                {
                    await pipe.WriteAsync(new byte[] { 1 });
                    var lifecycle = new List<Type>();
                    while (await events.MoveNextAsync())
                    {
                        lifecycle.Add(events.Current.GetType());
                        if (events.Current is ProcessEvent<ReadOnlyMemory<byte>>.Exited exited)
                        {
                            Assert.Equal(0, exited.ExitCode);
                        }
                    }
                    Assert.Equal(3, lifecycle.Count);
                    Assert.Single(lifecycle, type => type == typeof(ProcessEvent<ReadOnlyMemory<byte>>.StandardOutputCompleted));
                    Assert.Single(lifecycle, type => type == typeof(ProcessEvent<ReadOnlyMemory<byte>>.StandardErrorCompleted));
                    Assert.Equal(typeof(ProcessEvent<ReadOnlyMemory<byte>>.Exited), lifecycle[^1]);
                }
                else if (stop == "cancel")
                {
                    cancellation.Cancel();
                    await process.WaitForExitAsync().DefaultTimeout();
                    var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.DisposeAsync().AsTask());
                    Assert.Equal(cancellation.Token, failure.CancellationToken);
                }
                else
                {
                    await events.DisposeAsync();
                }
                Assert.True(process.HasExited);
            }
            finally
            {
                cancellation.Cancel();
                await events.DisposeAsync();
            }

            // The test keeps the parent's writer open through cleanup, then sends more bytes.
            // Reading here proves execution did not close or consume the inherited input.
            Console.WriteLine("ready");
            await Console.OpenStandardInput().CopyToAsync(Console.OpenStandardOutput());
            return 0;
        });
        var text = "parent stdin remains open: ü日本語\0\r\n";
        var name = "process-inherit-" + Guid.NewGuid().ToString("N");

        Assert.Equal(text, await RunWithParentInputAsync(parent, text, waitForCleanup: true,
            child.StartInfo.FileName, child.StartInfo.Arguments, termination, name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransfersBothOutputsWhileLargeInputIsBlocked(bool errorFirst)
    {
        using var child = CreateChild(static async (string firstIsError) =>
        {
            var output = Console.OpenStandardOutput();
            var error = Console.OpenStandardError();
            var prefix = Encoding.UTF8.GetBytes(new string('ü', 200000));
            var first = firstIsError == "True" ? error : output;
            var second = firstIsError == "True" ? output : error;
            await Task.WhenAll(first.WriteAsync(prefix).AsTask(), second.WriteAsync(prefix).AsTask());
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            await Task.WhenAll(output.WriteAsync(input.ToArray()).AsTask(), error.WriteAsync(input.ToArray()).AsTask());
            return 0;
        });
        var input = new string('日', 200000);
        Assert.True(Encoding.UTF8.GetByteCount(input) > 400000);
        using var cancellation = CreateCancellation();

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var exitCode = await CreateExecution(child, ProcessInput.FromText(input, Encoding.UTF8), errorFirst.ToString()).DecodeChars(Encoding.UTF8)
            .AppendStandardOutput(standardOutput)
            .AppendStandardError(standardError)
            .ExecuteAsync(cancellation.Token);

        Assert.Equal(0, exitCode);
        Assert.Equal(new string('ü', 200000) + input, standardOutput.ToString());
        Assert.Equal(new string('ü', 200000) + input, standardError.ToString());
    }

    [Theory]
    [InlineData(128)]
    [InlineData(0)]
    public async Task UndeliveredInputPreservesNonzeroDiagnosticsButIsNotSuccessfulDelivery(int exitCode)
    {
        using var child = CreateChild(static async (string requestedExitCode) =>
        {
            // Leave stdin unread so the process exits with the large input still pending.
            await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes("output\0no newline"));
            await Console.OpenStandardError().WriteAsync(Encoding.UTF8.GetBytes(new string('E', 220000) + "late ü\0\r\n"));
            return int.Parse(requestedExitCode);
        });
        using var cancellation = CreateCancellation();
        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var invocation = CreateExecution(child, ProcessInput.FromBytes(new byte[2000000]), exitCode.ToString());
        var execution = invocation.DecodeChars(Encoding.UTF8)
            .AppendStandardOutput(standardOutput)
            .AppendStandardError(standardError)
            .ExecuteAsync(cancellation.Token);
        if (exitCode == 0)
        {
            await Assert.ThrowsAsync<IOException>(() => execution);
        }
        else
        {
            Assert.Equal(exitCode, await execution);
            Assert.Equal("output\0no newline", standardOutput.ToString());
            Assert.Equal(new string('E', 220000) + "late ü\0\r\n", standardError.ToString());
        }
        await Assert.ThrowsAnyAsync<IOException>(() => invocation.StandardInputCompletion);
        Assert.True(invocation.StandardInputCompletion.IsFaulted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOrDisposalStopsChildWithoutReadingAnotherEvent(bool cancel)
    {
        using var child = CreateChild(static async (string pipeName) =>
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync();
            await pipe.WriteAsync(new byte[] { 1 });
            await Console.OpenStandardOutput().WriteAsync(new byte[2000000]);
            await pipe.ReadExactlyAsync(new byte[1]);
            return 0;
        });
        var name = "process-stop-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var cancellation = CreateCancellation();
        var execution = CreateExecution(child, ProcessInput.FromBytes(new byte[2000000]), name);
        var events = execution.DecodeChars(Encoding.UTF8)
            .OnStandardOutput(_ => { })
            .GetAsyncEnumerator(cancellation.Token);
        try
        {
            Assert.True(await events.MoveNextAsync());
            var started = Assert.IsType<ProcessEvent<ReadOnlyMemory<char>>.Started>(events.Current);
            using var process = Process.GetProcessById(started.ProcessId);
            await pipe.WaitForConnectionAsync(cancellation.Token);
            await pipe.ReadExactlyAsync(new byte[1], cancellation.Token);
            Assert.False(process.HasExited);

            if (cancel)
            {
                cancellation.Cancel();
                // No MoveNextAsync or DisposeAsync drives this exit.
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(TestConstants.LongTimeoutDuration));
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.DisposeAsync().AsTask());
                Assert.Equal(cancellation.Token, failure.CancellationToken);
            }
            else
            {
                await events.DisposeAsync();
            }
            Assert.True(process.HasExited);
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], TestContext.Current.CancellationToken));
            Assert.Throws<InvalidOperationException>(() => execution.GetAsyncEnumerator());
        }
        finally
        {
            cancellation.Cancel();
            await events.DisposeAsync();
        }
    }

    [Fact]
    public async Task EnvironmentOverlayPreservesArgumentsAndWorkingDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var inheritedPath = Environment.GetEnvironmentVariable("PATH");
        Assert.NotNull(inheritedPath);
        using var child = CreateChild(static async (string first, string second, string third, string fourth) =>
        {
            var text = Environment.GetEnvironmentVariable("TF_BUILD") + "|" + Environment.GetEnvironmentVariable("PATH") + "|" + Environment.GetEnvironmentVariable("CAPTURE_OVERLAY") + "|" + Environment.CurrentDirectory + "|" + string.Join("|", [first, second, third, fourth]);
            await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes(text));
            return 0;
        });
        string[] arguments = ["space value", "quote\"value", "", "日本語"];

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var exitCode = await new DefaultProcessRunner().CreateExecution(new ProcessCommand(child.StartInfo.FileName)
        {
            Arguments = [.. child.Arguments, .. arguments],
            WorkingDirectory = workspace.Path,
            EnvironmentVariables = new Dictionary<string, string> { ["CAPTURE_OVERLAY"] = "ü", ["TF_BUILD"] = "overridden" }
        }).DecodeChars(Encoding.UTF8)
            .AppendStandardOutput(standardOutput)
            .AppendStandardError(standardError)
            .ExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal("overridden|" + inheritedPath + "|ü|" + workspace.Path + "|" + string.Join("|", arguments), standardOutput.ToString());
        Assert.Equal("", standardError.ToString());
        Assert.Equal(inheritedPath, Environment.GetEnvironmentVariable("PATH"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationHonorsRootOrTreeScopeAndSettlesBlockedInput(bool killEntireProcessTree)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var name = "process-tree-" + Guid.NewGuid().ToString("N");
        await using var parentPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var childPipe = new NamedPipeServerStream(name + "-child", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        // Keep both invocations' diagnostic files owned by the test process, even
        // when the runner kills the root before it can perform managed cleanup.
        using var descendant = CreateChild(static async (string childPipeName) =>
        {
            await ReportPidAndWaitAsync(childPipeName);
            return 0;
        });
        using var app = CreateChild(static async (string executablePath, string preparedArguments, string parentPipeName) =>
        {
            var startInfo = new ProcessStartInfo(executablePath) { UseShellExecute = false };
            foreach (var argument in CommandLineArgsParser.Parse(preparedArguments))
            {
                startInfo.ArgumentList.Add(argument);
            }
            startInfo.ArgumentList.Add(parentPipeName + "-child");
            Process.Start(startInfo)!.Dispose();
            await ReportPidAndWaitAsync(parentPipeName);
            return 0;
        });
        using var cancellation = CreateCancellation();
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand(app.StartInfo.FileName)
        {
            Arguments = [.. app.Arguments, descendant.StartInfo.FileName, descendant.StartInfo.Arguments, name],
            WorkingDirectory = workspace.Path,
            KillEntireProcessTree = killEntireProcessTree
        }).WithInput(ProcessInput.FromBytes(new byte[2000000])).DecodeChars(Encoding.UTF8).ExecuteAsync(cancellation.Token);
        Process? child = null;
        try
        {
            await Task.WhenAll(parentPipe.WaitForConnectionAsync(cancellation.Token), childPipe.WaitForConnectionAsync(cancellation.Token));
            using var parentReader = new StreamReader(parentPipe, leaveOpen: true);
            using var childReader = new StreamReader(childPipe, leaveOpen: true);
            using var parent = Process.GetProcessById(int.Parse((await parentReader.ReadLineAsync(cancellation.Token))!));
            child = Process.GetProcessById(int.Parse((await childReader.ReadLineAsync(cancellation.Token))!));
            Assert.False(parent.HasExited);
            Assert.False(child.HasExited);
            Assert.False(execution.IsCompleted);

            cancellation.Cancel();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution).DefaultTimeout(TestConstants.LongTimeoutDuration);
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.True(parent.HasExited);
            if (!killEntireProcessTree)
            {
                Assert.False(child.HasExited);
                await childPipe.WriteAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
            }
            // A killed Unix descendant can remain a zombie; pipe closure proves it stopped.
            using var eofCancellation = CreateCancellation();
            Assert.Equal("", await childReader.ReadToEndAsync(eofCancellation.Token));
        }
        finally
        {
            await cancellation.CancelAsync();
            if (child is { HasExited: false })
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(TestConstants.LongTimeoutDuration));
            }
            child?.Dispose();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution).DefaultTimeout(TestConstants.LongTimeoutDuration);
        }
    }

    [Fact]
    public async Task OutputPayloadsRemainValidAfterLaterReadsAndDisposal()
    {
        using var child = CreateChild(static async () =>
        {
            var bytes = Enumerable.Range(0, 200000).Select(i => (byte)(i % 251)).ToArray();
            await Console.OpenStandardOutput().WriteAsync(bytes);
            return 0;
        });
        using var cancellation = CreateCancellation();
        var retained = new List<ReadOnlyMemory<byte>>();
        var lifecycle = new List<Type>();
        await foreach (var item in CreateExecution(child).WithCancellation(cancellation.Token))
        {
            if (item is ProcessEvent<ReadOnlyMemory<byte>>.StandardOutput data)
            {
                retained.Add(data.Content);
            }
            else
            {
                lifecycle.Add(item.GetType());
            }
        }

        // Inspect the raw memory views only after enumeration and disposal so reused
        // backing buffers would corrupt the retained data and fail this assertion.
        Assert.True(retained.Count > 1);
        Assert.Equal(Enumerable.Range(0, 200000).Select(i => (byte)(i % 251)), retained.SelectMany(memory => memory.ToArray()));

        Assert.Equal(typeof(ProcessEvent<ReadOnlyMemory<byte>>.Started), lifecycle[0]);
        Assert.Equal(typeof(ProcessEvent<ReadOnlyMemory<byte>>.Exited), lifecycle[^1]);
        Assert.Equal(1, lifecycle.Count(type => type == typeof(ProcessEvent<ReadOnlyMemory<byte>>.StandardOutputCompleted)));
        Assert.Equal(1, lifecycle.Count(type => type == typeof(ProcessEvent<ReadOnlyMemory<byte>>.StandardErrorCompleted)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionCannotBeConsumedAgain(bool complete)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var child = CreateChild(static async (string ledgerPath) =>
        {
            await File.AppendAllTextAsync(ledgerPath, "launched\n");
            return 0;
        });
        var ledger = Path.Combine(workspace.Path, "launches.txt");
        var execution = CreateExecution(child, arguments: [ledger]);
        Assert.False(File.Exists(ledger));

        await using (var enumerator = execution.GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            Assert.False(File.Exists(ledger));
            if (complete)
            {
                while (await enumerator.MoveNextAsync())
                {
                }
                Assert.Equal("launched\n", await File.ReadAllTextAsync(ledger, TestContext.Current.CancellationToken));
            }
        }

        Assert.Throws<InvalidOperationException>(() => execution.GetAsyncEnumerator());
        Assert.Equal(complete, File.Exists(ledger));
    }

    [Fact]
    public async Task ConcurrentAcquisitionsAcceptExactlyOneConsumer()
    {
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand("must-not-launch"));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            try
            {
                return (Enumerator: execution.GetAsyncEnumerator(), Failure: (Exception?)null);
            }
            catch (InvalidOperationException exception)
            {
                return (Enumerator: (IAsyncEnumerator<ProcessEvent<ReadOnlyMemory<byte>>>?)null, Failure: (Exception?)exception);
            }
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts);
        foreach (var result in results)
        {
            if (result.Enumerator is { } enumerator)
            {
                await enumerator.DisposeAsync();
            }
        }

        Assert.Single(results, result => result.Enumerator is not null);
        Assert.Equal(15, results.Count(result => result.Failure is InvalidOperationException));
        Assert.Throws<InvalidOperationException>(() => execution.GetAsyncEnumerator());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedAndCanceledInvocationsCannotBeConsumedAgain(bool cancel)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var path = Path.Combine(workspace.Path, "not-an-executable");
        Assert.False(File.Exists(path));
        var events = new DefaultProcessRunner().CreateExecution(new ProcessCommand(path));
        Assert.False(events.StandardInputCompletion.IsCompleted);
        using var cancellation = new CancellationTokenSource();
        if (cancel)
        {
            cancellation.Cancel();
        }
        await using (var enumeration = events.GetAsyncEnumerator(cancellation.Token))
        {
            if (cancel)
            {
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumeration.MoveNextAsync().AsTask());
                Assert.Equal(cancellation.Token, failure.CancellationToken);
                var inputFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.StandardInputCompletion.DefaultTimeout());
                Assert.Equal(cancellation.Token, inputFailure.CancellationToken);
                Assert.True(events.StandardInputCompletion.IsCanceled);
            }
            else
            {
                await Assert.ThrowsAsync<Win32Exception>(() => enumeration.MoveNextAsync().AsTask());
                await Assert.ThrowsAsync<Win32Exception>(() => events.StandardInputCompletion.DefaultTimeout());
                Assert.True(events.StandardInputCompletion.IsFaulted);
            }
        }
        Assert.Throws<InvalidOperationException>(() => events.GetAsyncEnumerator());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostingRunnerIntegratesWithWindowsBatchShim(bool inheritEnvironment)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows batch commands require cmd.exe.");
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var directory = Path.Combine(workspace.Path, "literal %TEMP%! with spaces");
        Directory.CreateDirectory(directory);
        using var child = CreateChild(static async (string literal, string empty) =>
        {
            await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes(string.Join('\0', [literal, empty])));
            return 0;
        });
        var shim = Path.Combine(directory, "compiler.cmd");
        // RemoteExecutor's compiler-generated names include '<' and '>'. Quote the
        // known invocation prefix so cmd treats those names as arguments, not redirection.
        var prefix = string.Join(" ", child.Arguments.Select(argument => $"\"{argument}\""));
        await File.WriteAllTextAsync(shim, $"@echo off\r\n\"{child.StartInfo.FileName}\" {prefix} %*\r\n", TestContext.Current.CancellationToken);
        string[] arguments = ["literal %PATH%! & value", ""];
        using var cancellation = CreateCancellation();

        // This checks Hosting integration, not the helper's full quoting matrix.
        // CreateStartInfo must not erase the helper's child-only shim environment
        // variables when parent environment inheritance is disabled.
        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var exitCode = await new DefaultProcessRunner().CreateExecution(new ProcessCommand(shim)
        {
            Arguments = arguments,
            InheritEnvironmentVariables = inheritEnvironment,
            // Loading the test assembly initializes Verify, which needs writable temp storage.
            EnvironmentVariables = new Dictionary<string, string> { ["TEMP"] = workspace.Path, ["TMP"] = workspace.Path }
        }).DecodeChars(Encoding.UTF8)
            .AppendStandardOutput(standardOutput)
            .AppendStandardError(standardError)
            .ExecuteAsync(cancellation.Token);

        Assert.True(exitCode == 0, $"Exit code {exitCode}: {standardOutput}{standardError}");
        Assert.Equal(string.Join('\0', arguments), standardOutput.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("space value")]
    [InlineData("quote\"value")]
    [InlineData("backslash\\\"quote")]
    [InlineData("space and trailing\\")]
    [InlineData("日本語")]
    [InlineData("literal %PATH%! & value")]
    [InlineData("tab\tvalue")]
    public async Task RemoteExecutorArgumentsRoundTripThroughRunner(string argument)
    {
        using var child = new RemoteChild(RemoteExecutor.Invoke(static async (string value) =>
        {
            Assert.Equal(10, Environment.Version.Major);
            await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes(value));
            return 0;
        }, argument, new RemoteInvokeOptions { Start = false }));

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();
        var exitCode = await CreateExecution(child).DecodeChars(Encoding.UTF8)
            .AppendStandardOutput(standardOutput)
            .AppendStandardError(standardError)
            .ExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(argument, standardOutput.ToString());
        Assert.Equal("", standardError.ToString());
    }

    [Theory]
    [InlineData("Child exception:\nSystem.IO.IOException: test child failed.")]
    [InlineData("Child exception:\r\nSystem.InvalidOperationException: 日本語\r\n")]
    public async Task RemoteChildDisposalReportsFailureAndDeletesExceptionFile(string diagnostic)
    {
        var invocation = RemoteExecutor.InvokeRaw((Action)(static () => { }), string.Empty,
            new RemoteInvokeOptions { Start = false });
        var exceptionFile = invocation.Options.ExceptionFile;
        using var child = new RemoteChild(invocation);
        Assert.False(File.Exists(exceptionFile));
        await File.WriteAllTextAsync(exceptionFile, diagnostic, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(exceptionFile));

        var failure = Assert.Throws<RemoteExecutionException>(child.Dispose);

        Assert.Equal("Remote child failed.", failure.Message);
        Assert.Equal(diagnostic, failure.StackTrace);
        Assert.False(File.Exists(exceptionFile));
    }

    [Theory]
    [InlineData("first", "second")]
    [InlineData("ü日本語", "NUL\0end")]
    public async Task OpenInputSupportsTwoRoundProtocolAndExplicitEofInOneRailway(string first, string second)
    {
        using var child = CreateChild(static async () =>
        {
            for (var round = 0; round < 2; round++)
            {
                var request = await Console.In.ReadLineAsync();
                Assert.NotNull(request);
                Console.WriteLine("reply:" + request);
            }
            Assert.Equal("", await Console.In.ReadToEndAsync());
            Console.WriteLine("eof");
            return 0;
        });
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand(child.StartInfo.FileName)
        {
            Arguments = child.Arguments
        }, ProcessInputMode.Open);
        var replies = new List<string>();
        Assert.False(execution.StandardInputCompletion.IsCompleted);
        Assert.True(execution.StandardInput.TryWrite(ProcessInput.FromText(first + "\n", Encoding.UTF8)));
        var exitCode = await execution.DecodeChars(Encoding.UTF8).FrameLines()
            .OnStandardOutput(line =>
            {
                replies.Add(line);
                if (line == "reply:" + first)
                {
                    Assert.True(execution.StandardInput.TryWrite(ProcessInput.FromText(second + "\n", Encoding.UTF8)));
                }
                else if (line == "reply:" + second)
                {
                    Assert.True(execution.StandardInput.TryComplete());
                }
            })
            .ExecuteAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(["reply:" + first, "reply:" + second, "eof"], replies);
        await execution.StandardInputCompletion;
        Assert.False(execution.StandardInput.TryWrite(ProcessInput.FromBytes([1])));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task IdleOpenInputSettlesOnRootExitWithoutManufacturingDeliveryFailure(int code)
    {
        using var child = CreateChild(static (string requestedExit) => int.Parse(requestedExit));
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand(child.StartInfo.FileName)
        {
            Arguments = [.. child.Arguments, code.ToString()]
        }, ProcessInputMode.Open);

        Assert.Equal(code, await execution.ExecuteAsync(TestContext.Current.CancellationToken));
        await execution.StandardInputCompletion;
        Assert.False(execution.StandardInput.TryWrite(ProcessInput.FromBytes([1])));
    }

    [Theory]
    [InlineData("fault")]
    [InlineData("source-io")]
    [InlineData("source-cancel")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public async Task OpenInputProgressAndBlockedProducerSettleWithoutFurtherOutputConsumption(string termination)
    {
        using var child = CreateChild(static async (string pipeName) =>
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync();
            Console.WriteLine("output while input blocked");
            Console.Error.WriteLine("error while input blocked");
            await pipe.WriteAsync(new byte[] { 1 });
            // The test owns this control pipe. Keep stdin unread until execution aborts.
            await pipe.ReadExactlyAsync(new byte[1]);
            return 0;
        });
        var name = "process-open-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var cancellation = CreateCancellation();
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand(child.StartInfo.FileName)
        {
            Arguments = [.. child.Arguments, name]
        }, ProcessInputMode.Open);
        Assert.True(execution.StandardInput.TryWrite(ProcessInput.FromBytes(new byte[2000000])));
        var events = execution.DecodeChars(Encoding.UTF8).FrameLines().GetAsyncEnumerator(cancellation.Token);
        Task? pendingWrite = null;
        try
        {
            Assert.True(await events.MoveNextAsync());
            var started = Assert.IsType<ProcessEvent<string>.Started>(events.Current);
            using var process = Process.GetProcessById(started.ProcessId);
            var startTime = process.StartTime;
            await pipe.WaitForConnectionAsync(cancellation.Token);
            await pipe.ReadExactlyAsync(new byte[1], cancellation.Token);
            var output = new List<string>();
            var error = new List<string>();
            while (output.Count == 0 || error.Count == 0)
            {
                Assert.True(await events.MoveNextAsync());
                if (events.Current is ProcessEvent<string>.StandardOutput stdout)
                {
                    output.Add(stdout.Content.ToString());
                }
                if (events.Current is ProcessEvent<string>.StandardError stderr)
                {
                    error.Add(stderr.Content.ToString());
                }
            }
            Assert.Equal(["output while input blocked"], output);
            Assert.Equal(["error while input blocked"], error);
            Assert.False(process.HasExited);
            Assert.False(execution.StandardInputCompletion.IsCompleted);

            var chunk = ProcessInput.FromBytes([1]);
            var admitted = 0;
            while (execution.StandardInput.TryWrite(chunk))
            {
                admitted++;
            }
            Assert.InRange(admitted, 1, 32);
            pendingWrite = execution.StandardInput.WriteAsync(chunk, cancellation.Token).AsTask();
            Assert.False(pendingWrite.IsCompleted);

            if (termination is "fault" or "source-io" or "source-cancel")
            {
                Exception cause = termination switch
                {
                    "source-io" => new IOException("input producer failed independently of the pipe"),
                    "source-cancel" => new OperationCanceledException("input producer canceled independently"),
                    _ => new InvalidOperationException("input producer failed while the pipe was blocked")
                };
                Assert.True(execution.StandardInput.TryComplete(cause));
                var inputFailure = await Assert.ThrowsAnyAsync<Exception>(
                    () => execution.StandardInputCompletion).DefaultTimeout();
                Assert.Same(cause, inputFailure);
                Assert.True(execution.StandardInputCompletion.IsFaulted);
                if (cause is OperationCanceledException)
                {
                    // Channels surface exceptional completion with an OCE as canceled admission.
                    // The whole-pump task above must still remain faulted with the source cause.
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingWrite).DefaultTimeout();
                    Assert.True(pendingWrite.IsCanceled);
                }
                else
                {
                    var producerFailure = await Assert.ThrowsAsync<ChannelClosedException>(() => pendingWrite).DefaultTimeout();
                    Assert.Same(cause, producerFailure.InnerException);
                }
                // The input completion and child exit must not depend on another event read.
                await process.WaitForExitAsync().DefaultTimeout();
                var failure = await Assert.ThrowsAnyAsync<Exception>(async () =>
                {
                    while (await events.MoveNextAsync())
                    {
                    }
                });
                Assert.True(ContainsCause(failure, cause), failure.ToString());
            }
            else
            {
                if (termination == "cancel")
                {
                    cancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => events.DisposeAsync().AsTask());
                }
                else
                {
                    await events.DisposeAsync();
                }
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.StandardInputCompletion);
                await Assert.ThrowsAnyAsync<Exception>(() => pendingWrite);
            }
            Assert.True(process.HasExited);
            Assert.Equal(startTime, process.StartTime);
            Assert.False(execution.StandardInput.TryWrite(chunk));
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], TestContext.Current.CancellationToken));
        }
        finally
        {
            cancellation.Cancel();
            await events.DisposeAsync();
            if (pendingWrite is not null)
            {
                // All expected terminal paths above observe this task. Also observe a failed
                // setup's pending admission without replacing the original test failure.
                await pendingWrite.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task ProducerIoFailureIsFatalEvenWhenChildExitsNormally(int exitCode)
    {
        using var child = CreateChild(static (string requestedExit) => int.Parse(requestedExit));
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand(child.StartInfo.FileName)
        {
            Arguments = [.. child.Arguments, exitCode.ToString()]
        }, ProcessInputMode.Open);
        var cause = new IOException("input source failed before launch");
        Assert.True(execution.StandardInput.TryComplete(cause));
        Assert.False(execution.StandardInputCompletion.IsCompleted);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => execution.ExecuteAsync(TestContext.Current.CancellationToken));

        Assert.True(ContainsCause(failure, cause), failure.ToString());
        Assert.Same(cause, await Assert.ThrowsAsync<IOException>(() => execution.StandardInputCompletion));
    }

    [Fact]
    public async Task InputCompletionCanPrecedeFurtherOutputReadsAndRootExit()
    {
        using var child = CreateChild(static async (string pipeName) =>
        {
            Assert.Equal("payload", await Console.In.ReadToEndAsync());
            await ReportPidAndWaitAsync(pipeName);
            return 0;
        });
        var name = "process-input-eof-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var cancellation = CreateCancellation();
        var execution = CreateExecution(child, ProcessInput.FromText("payload", Encoding.UTF8), name);
        await using var events = execution.GetAsyncEnumerator(cancellation.Token);
        Assert.True(await events.MoveNextAsync());
        var started = Assert.IsType<ProcessEvent<ReadOnlyMemory<byte>>.Started>(events.Current);
        using var process = Process.GetProcessById(started.ProcessId);
        await execution.StandardInputCompletion.DefaultTimeout();
        await pipe.WaitForConnectionAsync(cancellation.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        Assert.Equal(started.ProcessId.ToString(), await reader.ReadLineAsync(cancellation.Token));
        Assert.False(process.HasExited);
        await pipe.WriteAsync(new byte[] { 1 }, cancellation.Token);
        var exits = new List<int>();
        while (await events.MoveNextAsync())
        {
            if (events.Current is ProcessEvent<ReadOnlyMemory<byte>>.Exited exited)
            {
                exits.Add(exited.ExitCode);
            }
        }
        Assert.Equal([0], exits);
        Assert.True(process.HasExited);
    }

    private static bool ContainsCause(Exception failure, Exception cause)
        => ReferenceEquals(failure, cause) || (failure is AggregateException aggregate
            ? aggregate.InnerExceptions.Any(inner => ContainsCause(inner, cause))
            : failure.InnerException is { } inner && ContainsCause(inner, cause));

    private static RemoteChild CreateChild(Delegate entryPoint)
    {
        var options = new RemoteInvokeOptions { Start = false };
        // Nested invocations inherit the isolated CLI home used by local qualification.
        options.StartInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0";
        return new(RemoteExecutor.InvokeRaw(entryPoint, string.Empty, options));
    }

    private static async Task<string> RunWithParentInputAsync(RemoteChild parent, string text, bool waitForCleanup,
        params string[] arguments)
    {
        using var cancellation = CreateCancellation();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(parent.StartInfo.FileName)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in parent.Arguments.Concat(arguments))
        {
            process.StartInfo.ArgumentList.Add(argument);
        }
        process.StartInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0";
        process.Start();
        var startTime = process.StartTime;
        var exit = process.WaitForExitAsync();
        var error = process.StandardError.ReadToEndAsync(cancellation.Token);
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var split = bytes.Length / 2;
            Assert.InRange(split, 1, bytes.Length - 1);
            Assert.False(process.HasExited);
            await process.StandardInput.BaseStream.WriteAsync(bytes.AsMemory(0, split), cancellation.Token);
            if (waitForCleanup)
            {
                Assert.Equal("ready", await process.StandardOutput.ReadLineAsync(cancellation.Token));
                Assert.False(process.HasExited);
            }
            await process.StandardInput.BaseStream.WriteAsync(bytes.AsMemory(split), cancellation.Token);
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(cancellation.Token);
            await exit.WaitAsync(cancellation.Token);
            Assert.Equal("", await error);
            Assert.Equal(0, process.ExitCode);
            return output;
        }
        finally
        {
            // Retain and verify the started process identity before terminating its owned tree.
            if (!process.HasExited && process.StartTime == startTime)
            {
                process.Kill(entireProcessTree: true);
            }
            await exit.DefaultTimeout();
            await error;
        }
    }

    private static ProcessExecution CreateExecution(RemoteChild child, ProcessInput? input = null,
        params string[] arguments)
    {
        var execution = new DefaultProcessRunner().CreateExecution(new ProcessCommand(child.StartInfo.FileName)
        {
            Arguments = [.. child.Arguments, .. arguments]
        });

        return input is null ? execution : execution.WithInput(input);
    }

    private static async Task ReportPidAndWaitAsync(string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync();
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(Environment.ProcessId.ToString());
        await pipe.ReadExactlyAsync(new byte[1]);
    }

    private static CancellationTokenSource CreateCancellation()
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.LongTimeoutDuration);
        return cancellation;
    }

    private sealed class RemoteChild : IDisposable
    {
        private readonly RemoteInvokeHandle _invocation;

        public RemoteChild(RemoteInvokeHandle invocation)
        {
            _invocation = invocation;
            StartInfo = invocation.Process.StartInfo;
            // RemoteExecutor supplies launch metadata only. Its unused Process must never
            // start or terminate the actual child, whose lifetime belongs to our runner.
            invocation.Process.Dispose();
            invocation.Process = null;
        }

        public ProcessStartInfo StartInfo { get; }

        // For example, --runtimeconfig "C:\test files\tests.runtimeconfig.json".
        public IReadOnlyList<string> Arguments => CommandLineArgsParser.Parse(StartInfo.Arguments);

        public void Dispose()
        {
            using (_invocation)
            {
                try
                {
                    if (File.Exists(_invocation.Options.ExceptionFile))
                    {
                        throw new RemoteExecutionException("Remote child failed.", File.ReadAllText(_invocation.Options.ExceptionFile));
                    }
                }
                finally
                {
                    File.Delete(_invocation.Options.ExceptionFile);
                }
            }
        }
    }
}
