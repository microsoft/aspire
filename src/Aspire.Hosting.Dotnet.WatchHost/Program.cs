// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Hosting.Dotnet.WatchHost;
using Aspire.Shared;
using Aspire.Shared.DotnetWatch;
using Microsoft.Extensions.Logging.Abstractions;

// Aspire starts this program; it is not meant to be run by hand:
//   dotnet exec Aspire.Hosting.Dotnet.WatchHost.dll proxy --server <pipe> --entrypoint <path> [...] -- [application arguments]
//   dotnet exec Aspire.Hosting.Dotnet.WatchHost.dll server -- <dotnet> exec <watcher.dll> server [...]
// The server command re-executes this assembly with the same arguments as the process supervisor of the watcher's
// process tree, so the supervisor check comes first.
if (ProcessSupervisor.IsSupervisor)
{
    await ProcessSupervisor.RunAsync().ConfigureAwait(false);
    return Environment.ExitCode;
}

ShutdownSignal.ReenableCtrlC();

// Registered before anything else, so that an early stop request is handled instead of ending the process.
using var shutdown = new ShutdownSignal();

return args switch
{
    [DotnetWatchHostProtocol.ProxyCommand, .. var rest] => await ResourceProxy.RunAsync(
        rest,
        Environment.GetEnvironmentVariable,
        Console.OpenStandardOutput(),
        Console.OpenStandardError(),
        shutdown.Token).ConfigureAwait(false),
    [DotnetWatchHostProtocol.ServerCommand, .. var rest] => await RunServerAsync(rest, shutdown.Token).ConfigureAwait(false),
    _ => Usage(),
};

static async Task<int> RunServerAsync(string[] args, CancellationToken stopToken)
{
    // On Windows the server counts the processes of the watcher's tree with a job object of its own, kept until it
    // exits. On Unix, disposing the tree already waits until the supervisor's process group has no members left.
    using var processTreeJob = OperatingSystem.IsWindows() ? new ProcessTreeJob() : null;
    var temporaryStorage = new TemporaryStorage();
    return await ServerHost.RunAsync(
        args,
        Environment.GetEnvironmentVariable,
        // The server passes its own diagnostics logger with the watcher's options.
        new ChildProcessFactory(NullLogger<ChildProcessFactory>.Instance, temporaryStorage),
        processTreeJob,
        temporaryStorage,
        CreateUtf8Writer(Console.OpenStandardOutput()),
        CreateUtf8Writer(Console.OpenStandardError()),
        stopToken).ConfigureAwait(false);
}

static int Usage()
{
    Console.Error.WriteLine(
        $"usage: {DotnetWatchHostProtocol.AssemblyFileName} {DotnetWatchHostProtocol.ProxyCommand}|{DotnetWatchHostProtocol.ServerCommand} ...");
    return DotnetWatchHostProtocol.UsageExitCode;
}

// The watcher writes UTF-8. Writing UTF-8 bytes regardless of the console's code page keeps non-ASCII output intact.
static TextWriter CreateUtf8Writer(Stream stream) =>
    new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
