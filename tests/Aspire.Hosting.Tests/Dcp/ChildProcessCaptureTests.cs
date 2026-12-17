// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Aspire.Hosting.Dcp.Process;
using Aspire.Hosting.Internal;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Hosting.Tests.Dcp;

[Trait("Partition", "4")]
public class ChildProcessCaptureTests(ITestOutputHelper outputHelper)
{
    private static readonly IChildProcessFactory s_factory = new HostingChildProcessFactory(NullLogger<HostingChildProcessFactory>.Instance, new TemporaryStorage());

    [Theory]
    [InlineData("")]
    [InlineData("NUL\0ü日本語\r\n\nno final newline")]
    public async Task Capture_PreservesExactInputAndUtf8TextThroughEof(string input)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var app = DotnetFileAppProcess.WriteApp(workspace.Path, "echo.cs", """
            #:sdk Microsoft.NET.Sdk
            using System.Text;
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var bytes = input.ToArray();
            await Console.OpenStandardOutput().WriteAsync(bytes);
            await Console.OpenStandardError().WriteAsync(bytes);
            """);

        var result = await s_factory.RunAndCaptureTextAsync(CreateStartInfo(DotnetFileAppProcess.ResolvedExecutablePath,
            DotnetFileAppProcess.CreateArguments(app), workspace.Path), Encoding.UTF8.GetBytes(input),
            TestContext.Current.CancellationToken).DefaultTimeout(TestConstants.LongTimeoutDuration);

        Assert.Equal(new ProcessCaptureResult(0, input, input), result);
    }

    [Fact]
    public async Task Capture_OverlaysInheritedEnvironmentAndPreservesArgumentsAndWorkingDirectory()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var inheritedPath = Environment.GetEnvironmentVariable("PATH");
        Assert.NotNull(inheritedPath);
        var app = DotnetFileAppProcess.WriteApp(workspace.Path, "environment.cs", """
            #:sdk Microsoft.NET.Sdk
            Console.Write(Environment.GetEnvironmentVariable("TF_BUILD") + "|" + Environment.GetEnvironmentVariable("PATH") + "|" + Environment.GetEnvironmentVariable("CAPTURE_OVERLAY") + "|" + Environment.CurrentDirectory + "|" + string.Join("|", args));
            """);
        var arguments = new[] { "space value", "quote\"value", "", "日本語" };

        var startInfo = CreateStartInfo(DotnetFileAppProcess.ResolvedExecutablePath, DotnetFileAppProcess.CreateArguments(app, arguments), workspace.Path);
        startInfo.Environment["CAPTURE_OVERLAY"] = "ü";
        startInfo.Environment["TF_BUILD"] = "overridden";

        var result = await s_factory.RunAndCaptureTextAsync(startInfo, standardInput: null,
            TestContext.Current.CancellationToken).DefaultTimeout(TestConstants.LongTimeoutDuration);

        // macOS uses firmlinks/symlinks for /var -> /private/var and /tmp -> /private/tmp, which getcwd resolves in the child.
        var expectedWorkingDirectory = OperatingSystem.IsMacOS() ? PathNormalizer.ResolveToFilesystemPath(workspace.Path) : workspace.Path;
        Assert.Equal(new ProcessCaptureResult(0, "overridden|" + inheritedPath + "|ü|" + expectedWorkingDirectory + "|" + string.Join("|", arguments), ""), result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capture_DrainsBothOutputPipesBeforeChildReadsLargeInput(bool errorFirst)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var app = DotnetFileAppProcess.WriteApp(workspace.Path, "pressure.cs", """
            #:sdk Microsoft.NET.Sdk
            using System.Text;
            var output = Console.OpenStandardOutput();
            var error = Console.OpenStandardError();
            var prefix = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("ü\0\r\n", 50000)));
            var first = args[0] == "True" ? error : output;
            var second = args[0] == "True" ? output : error;
            await Task.WhenAll(first.WriteAsync(prefix).AsTask(), second.WriteAsync(prefix).AsTask());
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            await Task.WhenAll(output.WriteAsync(input.ToArray()).AsTask(), error.WriteAsync(input.ToArray()).AsTask());
            """);
        var prefix = string.Concat(Enumerable.Repeat("ü\0\r\n", 50000));
        var input = string.Concat(Enumerable.Repeat("input 日本語\0\n", 50000));
        Assert.True(Encoding.UTF8.GetByteCount(prefix) > 200000);
        Assert.True(Encoding.UTF8.GetByteCount(input) > 200000);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.LongTimeoutDuration);

        var result = await s_factory.RunAndCaptureTextAsync(CreateStartInfo(DotnetFileAppProcess.ResolvedExecutablePath,
            DotnetFileAppProcess.CreateArguments(app, [errorFirst.ToString()]), workspace.Path),
            Encoding.UTF8.GetBytes(input), cancellation.Token);

        Assert.Equal(new ProcessCaptureResult(0, prefix + input, prefix + input), result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2000000)]
    public async Task Capture_ReturnsNonzeroExitAndLateDiagnosticsWhenChildRejectsInput(int inputSize)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var app = DotnetFileAppProcess.WriteApp(workspace.Path, "reject.cs", """
            #:sdk Microsoft.NET.Sdk
            using System.Text;
            Console.OpenStandardInput().Dispose();
            await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes("output\0no newline"));
            await Console.OpenStandardError().WriteAsync(Encoding.UTF8.GetBytes(new string('E', 220000) + "late ü\0\r\n"));
            Environment.Exit(128);
            """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.LongTimeoutDuration);

        var result = await s_factory.RunAndCaptureTextAsync(CreateStartInfo(DotnetFileAppProcess.ResolvedExecutablePath,
            DotnetFileAppProcess.CreateArguments(app), workspace.Path), new byte[inputSize], cancellation.Token);

        Assert.Equal(new ProcessCaptureResult(128, "output\0no newline", new string('E', 220000) + "late ü\0\r\n"), result);
    }

    [Fact]
    public async Task Capture_MissingExecutableThrowsAndPreCancellationDoesNotStartIt()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var missing = Path.Combine(workspace.Path, "missing-executable");
        Assert.False(File.Exists(missing));
        var startInfo = CreateStartInfo(missing, [], workspace.Path);
        Assert.False(startInfo.CreateNoWindow);
        await Assert.ThrowsAsync<Win32Exception>(() => s_factory.RunAndCaptureTextAsync(startInfo, standardInput: null, CancellationToken.None));
        Assert.True(startInfo.CreateNoWindow);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var recordingFactory = new RecordingFactory();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recordingFactory.RunAndCaptureTextAsync(CreateStartInfo(missing, [], workspace.Path), standardInput: null, cancellation.Token));
        Assert.Equal(0, recordingFactory.CreateCount);
    }

    [Fact]
    public async Task Capture_PostExitDrainCancellationThrowsOperationCanceledAfterDisposingProcess()
    {
        using var cancellation = new CancellationTokenSource();
        var factory = new ExitedProcessFactory(exitCode: 0, hasDrainedOutput: false, cancellation);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            factory.RunAndCaptureTextAsync(CreateStartInfo("git", ["status"], Environment.CurrentDirectory), standardInput: null, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(1, factory.DisposeCount);
    }

    [Fact]
    public async Task Capture_ZeroExitWithUndrainedOutputThrowsAfterDisposingProcess()
    {
        var factory = new ExitedProcessFactory(exitCode: 0, hasDrainedOutput: false);

        await Assert.ThrowsAsync<IOException>(() =>
            factory.RunAndCaptureTextAsync(CreateStartInfo("git", ["ls-files", "-z"], Environment.CurrentDirectory), standardInput: null, CancellationToken.None));

        Assert.Equal(1, factory.DisposeCount);
    }

    [Fact]
    public async Task Capture_NonzeroExitWithUndrainedOutputReturnsPartialDiagnostics()
    {
        var factory = new ExitedProcessFactory(exitCode: 128, hasDrainedOutput: false);

        var result = await factory.RunAndCaptureTextAsync(CreateStartInfo("git", ["ls-files", "-z"], Environment.CurrentDirectory), standardInput: null, CancellationToken.None);

        Assert.Equal(new ProcessCaptureResult(128, "partial", ""), result);
        Assert.Equal(1, factory.DisposeCount);
    }

    [Fact]
    public async Task Capture_ZeroExitThrowsWhenChildRejectsInput()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var app = DotnetFileAppProcess.WriteApp(workspace.Path, "reject-success.cs", """
            #:sdk Microsoft.NET.Sdk
            using System.Text;
            Console.OpenStandardInput().Dispose();
            await Console.OpenStandardOutput().WriteAsync(Encoding.UTF8.GetBytes("output\0"));
            """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.LongTimeoutDuration);

        // The payload exceeds any pipe buffer, so the write cannot complete once the child stops reading.
        await Assert.ThrowsAsync<IOException>(() => s_factory.RunAndCaptureTextAsync(CreateStartInfo(DotnetFileAppProcess.ResolvedExecutablePath,
            DotnetFileAppProcess.CreateArguments(app), workspace.Path), new byte[2000000], cancellation.Token));
    }

    [Theory]
    [InlineData(nameof(ChildProcessLifetime.OwnedTree), false)]
    [InlineData(nameof(ChildProcessLifetime.AppHost), false)]
    [InlineData(nameof(ChildProcessLifetime.CallerManaged), true)]
    public void HostingFactory_RejectsSupervisedLifetimesAndKillOnParentExit(string lifetimeName, bool killOnParentExit)
    {
        var lifetime = Enum.Parse<ChildProcessLifetime>(lifetimeName);
        Assert.Throws<NotSupportedException>(() => s_factory.Create(
            new ProcessStartInfo("dotnet"),
            new ChildProcessOptions
            {
                Lifetime = lifetime,
                KillOnParentExit = killOnParentExit
            }));
    }

    [Fact]
    public async Task Capture_CancellationStopsChildTreeAndSettlesBlockedInputBeforeThrowing()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        // Keep the Unix domain socket path ($TMPDIR + CoreFxPipe_<name>) within macOS's 104-byte sun_path limit.
        var name = "cap-" + Guid.NewGuid().ToString("N")[..16];
        await using var parentPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var childPipe = new NamedPipeServerStream(name + "-c", PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var app = DotnetFileAppProcess.WriteApp(workspace.Path, "cancel.cs", """
            #:sdk Microsoft.NET.Sdk
            using System.Diagnostics;
            using System.IO.Pipes;
            using System.Reflection;
            var child = args.Length > 1;
            if (!child)
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                // File apps may run as an apphost or through dotnet. Only dotnet needs the DLL argument.
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                }
                start.ArgumentList.Add(args[0] + "-c");
                start.ArgumentList.Add("child");
                Process.Start(start)!.Dispose();
            }
            using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync();
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(Environment.ProcessId.ToString());
            await pipe.ReadAsync(new byte[1]);
            """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.LongTimeoutDuration);
        var capture = s_factory.RunAndCaptureTextAsync(CreateStartInfo(DotnetFileAppProcess.ResolvedExecutablePath,
            DotnetFileAppProcess.CreateArguments(app, [name]), workspace.Path), new byte[2000000], cancellation.Token);
        try
        {
            await Task.WhenAll(parentPipe.WaitForConnectionAsync(cancellation.Token), childPipe.WaitForConnectionAsync(cancellation.Token));
            using var parentReader = new StreamReader(parentPipe, leaveOpen: true);
            using var childReader = new StreamReader(childPipe, leaveOpen: true);
            using var parent = Process.GetProcessById(int.Parse((await parentReader.ReadLineAsync(cancellation.Token))!));
            using var child = Process.GetProcessById(int.Parse((await childReader.ReadLineAsync(cancellation.Token))!));
            Assert.False(parent.HasExited);
            Assert.False(child.HasExited);
            Assert.False(capture.IsCompleted);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture).DefaultTimeout(TestConstants.LongTimeoutDuration);

            Assert.True(parent.HasExited);
            // A killed Unix descendant can remain a zombie; use pipe closure as a proxy for termination.
            using var eofCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            eofCancellation.CancelAfter(TestConstants.LongTimeoutDuration);
            Assert.Equal("", await childReader.ReadToEndAsync(eofCancellation.Token));
        }
        finally
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture).DefaultTimeout(TestConstants.LongTimeoutDuration);
        }
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, IEnumerable<string> arguments, string workingDirectory) =>
        new(fileName, arguments) { WorkingDirectory = workingDirectory };

    private sealed class RecordingFactory : IChildProcessFactory
    {
        public int CreateCount { get; private set; }

        public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options)
        {
            CreateCount++;
            throw new InvalidOperationException("Pre-canceled calls must not create a child process.");
        }
    }

    private sealed class ExitedProcessFactory(int exitCode, bool hasDrainedOutput, CancellationTokenSource? cancelDuringDrain = null) : IChildProcessFactory
    {
        public int DisposeCount { get; private set; }
        public int ExitCode => exitCode;
        public bool HasDrainedOutput => hasDrainedOutput;
        public CancellationTokenSource? CancelDuringDrain => cancelDuringDrain;

        public IChildProcess Create(ProcessStartInfo startInfo, ChildProcessOptions options) =>
            new ExitedProcess(this, startInfo, options);

        private sealed class ExitedProcess(
            ExitedProcessFactory owner,
            ProcessStartInfo startInfo,
            ChildProcessOptions options) : IChildProcess
        {
            public string FileName => startInfo.FileName;
            public IReadOnlyList<string> Arguments => startInfo.ArgumentList;
            public IReadOnlyDictionary<string, string?> EnvironmentVariables => startInfo.Environment.ToDictionary();
            public int ProcessId => 1;
            public DateTimeOffset? StartTime => null;
            public bool HasExited => true;
            public int ExitCode => owner.ExitCode;
            public bool HasDrainedOutput => owner.HasDrainedOutput;

            public Task<bool> StartAsync(CancellationToken cancellationToken) => Task.FromResult(true);

            public Task<int> WaitForExitAsync(CancellationToken cancellationToken)
            {
                // Mirror ChildProcess.WaitForExitAsync when post-exit DrainOutputAsync stops early: partial
                // output was delivered, and WaitForExitAsync returns the child's exit code without throwing,
                // even when the stop was caused by caller cancellation.
                options.StandardOutputDataCallback!("partial"u8);
                owner.CancelDuringDrain?.Cancel();
                return Task.FromResult(owner.ExitCode);
            }

            public void Kill(bool entireProcessTree)
            {
            }

            public ValueTask DisposeAsync()
            {
                owner.DisposeCount++;
                return ValueTask.CompletedTask;
            }
        }
    }
}
