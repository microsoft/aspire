// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Aspire.Cli.Utils.EnvironmentChecker;
using Aspire.Hosting;
using Aspire.Hosting.Utils;
using Aspire.Shared.Tests;
using Aspire.Shared;
using Microsoft.AspNetCore.Certificates.Generation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class DcpConnectionTestProcess(ILogger<DcpConnectionChecker> logger)
{
    internal const string SessionDirectoryFileName = "dcp-session-directory";
    internal const string StandardOutputFileName = "dcp-stdout.log";
    internal const string StandardErrorFileName = "dcp-stderr.log";
    internal const string SessionLogFileName = "dcp-session.log";
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_controllerReadinessTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_apiReadinessTimeout = TimeSpan.FromSeconds(30);

    internal static TimeSpan ControllerStartupAndReadinessTimeout => s_startupTimeout + s_controllerReadinessTimeout;

    internal static Task RunRemoteAsync(
        string dcpDirectory,
        string workingDirectory,
        string readinessName,
        string includeControllers,
        string preventGracefulStop)
    {
        // The xUnit output helper lives in the parent process. Close each write so the
        // parent can read the diagnostic even if this process is killed.
        var logPath = Path.Combine(workingDirectory, SessionLogFileName);
        var sink = new TestSink();
        sink.MessageLogged += entry => File.AppendAllText(logPath, entry.Message + Environment.NewLine);
        var logger = new TestLogger<DcpConnectionChecker>(new TestLoggerFactory(sink, enabled: true));
        return new DcpConnectionTestProcess(logger).RunAsync(dcpDirectory, workingDirectory, readinessName, includeControllers, preventGracefulStop);
    }

    private async Task RunAsync(
        string dcpDirectory,
        string workingDirectory,
        string readinessName,
        string includeControllers,
        string preventGracefulStop)
    {
        var startControllers = bool.Parse(includeControllers);
        using var control = new NamedPipeServerStream(
            $"{readinessName}-control", PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        // The control pipe exchanges "continue" and "completed"; the test closes it after checking cleanup.
        using var reader = new StreamReader(control, leaveOpen: true);
        var standardOutputPath = Path.Combine(workingDirectory, StandardOutputFileName);
        var standardErrorPath = Path.Combine(workingDirectory, StandardErrorFileName);
        using var standardOutput = File.OpenHandle(standardOutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var standardError = File.OpenHandle(standardErrorPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var recordingFactory = new TestChildProcessFactory
        {
            CreateExecutionWithFileNameCallback = (fileName, arguments, environment, directory, options) =>
            {
                Assert.NotNull(environment);
                var sessionDirectory = environment["DCP_SESSION_FOLDER"];
                File.WriteAllText(Path.Combine(workingDirectory, SessionDirectoryFileName), sessionDirectory);
                var testArguments = startControllers
                    ? arguments.Where(argument => argument != "--server-only").ToArray()
                    : arguments;
                testArguments = [.. testArguments, "-v=debug"];
                var containerRuntime = Environment.GetEnvironmentVariable(KnownConfigNames.ContainerRuntime);
                if (startControllers && !string.IsNullOrEmpty(containerRuntime))
                {
                    testArguments = [.. testArguments, "--container-runtime", containerRuntime];
                }

                var startInfo = ChildProcessFactory.CreateLaunchStartInfo(
                    new ProcessStartInfo(fileName, testArguments) { WorkingDirectory = directory.FullName, CreateNoWindow = true },
                    options);

                // Regular files keep stdio usable after the helper dies. A broken stdout/stderr
                // pipe can itself terminate a Go process and falsely pass the monitor regression:
                // https://github.com/microsoft/dcp/issues/378.
                // The normal factory redirects to helper-owned pipes, so retain its launch policy
                // and execution primitive but replace only the test's standard handles.
                startInfo.RedirectStandardOutput = false;
                startInfo.RedirectStandardError = false;
                startInfo.StandardOutputEncoding = null;
                startInfo.StandardErrorEncoding = null;
                startInfo.StandardOutputHandle = standardOutput;
                startInfo.StandardErrorHandle = standardError;
                var execution = new ChildProcess(startInfo, NullLogger.Instance, options, OperatingSystem.IsWindows());
                return new StartNotifyingProcess(execution, (process, cancellationToken) =>
                    NotifyAsync(readinessName, "supervisor", ProcessTestIdentity.Capture(process.ProcessId), cancellationToken));
            }
        };
        DcpConnectionChecker.DcpConnectionTestSession session;
        using (var startup = new CancellationTokenSource(s_startupTimeout))
        {
            session = await DcpConnectionChecker.DcpConnectionTestSession.StartAsync(
                dcpDirectory,
                useDeveloperCertificate: false,
                CertificateManager.Create(NullLogger.Instance, new HostEnvironment(), new Aspire.Shared.TemporaryStorage(), nssDbOverride: null),
                recordingFactory,
                CreateExecutionContext(workingDirectory),
                new HostEnvironment(),
                new Aspire.Shared.TemporaryStorage(),
                logger,
                startup.Token);
        }

        // Exercise the production session lifetime without letting the checker's probe deadline
        // expire while the outer test pauses this parent before its abrupt exit.
        await using (session)
        {
            var process = Assert.Single(recordingFactory.CreatedExecutions);
            var sessionDirectory = Assert.IsType<string>(process.EnvironmentVariables["DCP_SESSION_FOLDER"]);
            var readinessTimeout = startControllers ? s_controllerReadinessTimeout : s_apiReadinessTimeout;
            using (var readiness = new CancellationTokenSource(readinessTimeout))
            {
                await WaitForApiAsync(Path.Combine(sessionDirectory, "kubeconfig"), readiness.Token);
                var targetIdentity = ProcessTestIdentity.Capture(process.ProcessId);
                if (startControllers)
                {
                    var controllerIdentity = await ReadControllerAsync(
                        standardOutputPath, standardErrorPath, process.FileName, readiness.Token);
                    await WaitForControllerManagerAsync(standardOutputPath, standardErrorPath, readiness.Token);
                    Assert.True(ProcessStartTimeHelper.IsProcessRunning(controllerIdentity.ProcessId, controllerIdentity.StartTime));
                    await Task.WhenAll(
                        NotifyAsync(readinessName, "target", targetIdentity, readiness.Token),
                        NotifyAsync(readinessName, "worker", controllerIdentity, readiness.Token));
                }
                else
                {
                    await NotifyAsync(readinessName, "target", targetIdentity, readiness.Token);
                }
            }

            using var handoff = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await control.WaitForConnectionAsync(handoff.Token);
            Assert.Equal("continue", await reader.ReadLineAsync(handoff.Token));

            if (bool.Parse(preventGracefulStop))
            {
                // The session has not cached the kubeconfig, so an unreadable file makes the graceful
                // stop request undeliverable, as when the probe finds the API server unhealthy.
                await File.WriteAllTextAsync(Path.Combine(sessionDirectory, "kubeconfig"), "clusters:", handoff.Token);
            }
        }

        using (var writer = new StreamWriter(control, leaveOpen: true))
        {
            await writer.WriteLineAsync("completed");
        }

        // Keep the parent alive until the test finishes its bounded checks. On failure it also
        // closes the pipe, so a separate helper deadline cannot obscure the original assertion.
        Assert.Null(await reader.ReadLineAsync());
    }

    internal static CliExecutionContext CreateExecutionContext(string workingDirectory)
    {
        var root = new DirectoryInfo(workingDirectory);

        return new CliExecutionContext(
            workingDirectory: root,
            hivesDirectory: root.CreateSubdirectory(".aspire-hives"),
            cacheDirectory: root.CreateSubdirectory(".aspire-cache"),
            sdksDirectory: root.CreateSubdirectory(".aspire-sdks"),
            logsDirectory: root.CreateSubdirectory(".aspire-logs"),
            logFilePath: "test.log",
            identityChannel: "local");
    }

    internal static async Task<string> ReadLogAsync(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);

        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static async Task<ProcessTestIdentity> ReadControllerAsync(
        string standardOutputPath,
        string standardErrorPath,
        string executable,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            foreach (var path in new[] { standardOutputPath, standardErrorPath })
            {
                var content = await ReadLogAsync(path, cancellationToken);
                // Only parse complete lines; a live writer may not have flushed the final JSON yet.
                foreach (var line in content.Split('\n').SkipLast(1))
                {
                    if (ReadController(line, executable) is { } controller)
                    {
                        return controller;
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    private static ProcessTestIdentity? ReadController(string line, string executable)
    {
        // DCP emits tab-delimited logs with trailing JSON metadata, for example:
        //   <time>\tdebug\t<category>\tProcess started successfully\t{"PID":123,"Command":"<dcp>","Args":["run-controllers",...]}
        // JSON string values escape embedded tabs, so the final tab delimits the metadata.
        if (!line.Contains("\tProcess started successfully\t", StringComparison.Ordinal))
        {
            return null;
        }

        using var metadata = JsonDocument.Parse(line[(line.LastIndexOf('\t') + 1)..]);
        var root = metadata.RootElement;
        var command = root.GetProperty("Command").GetString();
        var arguments = root.GetProperty("Args");
        // DCP resolves executable symlinks before launching its controllers. Canonicalize both paths,
        // including the mixed Windows separators in $(DcpDir), to identify the same executable.
        if (command is not null &&
            string.Equals(
                PathNormalizer.ResolveSymlinks(command),
                PathNormalizer.ResolveSymlinks(executable),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            arguments.GetArrayLength() > 0 &&
            arguments[0].GetString() == "run-controllers")
        {
            return ProcessTestIdentity.Capture(root.GetProperty("PID").GetInt32());
        }

        return null;
    }

    private static async Task WaitForControllerManagerAsync(
        string standardOutputPath,
        string standardErrorPath,
        CancellationToken cancellationToken)
    {
        // DCP emits this tab-delimited line only after its runtime probe and controller setup:
        //   <time>\tinfo\tdcp\tStarting controller manager
        const string readyMessage = "\tStarting controller manager";
        while (true)
        {
            foreach (var path in new[] { standardOutputPath, standardErrorPath })
            {
                var content = await ReadLogAsync(path, cancellationToken);
                if (content.Contains(readyMessage, StringComparison.Ordinal))
                {
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    private static async Task WaitForApiAsync(string kubeconfigPath, CancellationToken cancellationToken)
    {
        DcpKubeconfig kubeconfig;
        while (true)
        {
            try
            {
                kubeconfig = await DcpKubeconfig.ReadFileWithRetryAsync(kubeconfigPath, cancellationToken: cancellationToken);
                break;
            }
            catch (IOException ex)
            {
                // The live DCP process can still be creating or writing the kubeconfig on Windows.
                Console.Error.WriteLine($"Waiting for readable DCP kubeconfig: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }

        using (kubeconfig)
        using (var handler = new SocketsHttpHandler())
        {
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            handler.SslOptions.CertificateChainPolicy.CustomTrustStore.AddRange(kubeconfig.CertificateAuthorityCertificates.ToArray());
            if (kubeconfig.ClientCertificate is { } certificate)
            {
                handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
            }

            using var client = new HttpClient(handler);
            if (!string.IsNullOrEmpty(kubeconfig.Token))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", kubeconfig.Token);
            }

            while (true)
            {
                try
                {
                    using var response = await client.GetAsync(new Uri(kubeconfig.Server, "/version"), cancellationToken);
                    response.EnsureSuccessStatusCode();
                    return;
                }
                catch (HttpRequestException ex)
                {
                    // The generated kubeconfig can appear before the API listener is ready.
                    Console.Error.WriteLine($"Waiting for DCP API readiness: {ex.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                }
            }
        }
    }

    private static async Task NotifyAsync(string name, string role, ProcessTestIdentity identity, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", $"{name}-{role}", PipeDirection.Out, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cancellationToken);
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        await writer.WriteLineAsync(FormattableString.Invariant($"{identity.ProcessId}:{identity.StartTime}"));
    }

    internal sealed class StartNotifyingProcess(
        IChildProcess inner,
        Func<IChildProcess, CancellationToken, Task> afterStart) : IChildProcess
    {
        public string FileName => inner.FileName;
        public IReadOnlyList<string> Arguments => inner.Arguments;
        public IReadOnlyDictionary<string, string?> EnvironmentVariables => inner.EnvironmentVariables;
        public int ProcessId => inner.ProcessId;
        public DateTimeOffset? StartTime => inner.StartTime;
        public bool HasExited => inner.HasExited;
        public int ExitCode => inner.ExitCode;

        public async Task<bool> StartAsync(CancellationToken cancellationToken)
        {
            if (!await inner.StartAsync(cancellationToken))
            {
                return false;
            }

            await afterStart(inner, cancellationToken);

            return true;
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => inner.WaitForExitAsync(cancellationToken);
        public Task<int> WaitForRootExitAsync(CancellationToken cancellationToken) => inner.WaitForRootExitAsync(cancellationToken);
        public void Kill(bool entireProcessTree) => inner.Kill(entireProcessTree);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
