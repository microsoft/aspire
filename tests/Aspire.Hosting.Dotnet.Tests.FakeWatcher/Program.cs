// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

// Stands in for the .NET watcher (Microsoft.DotNet.HotReload.Watch.Aspire) in the watch host's process tests:
//   exit <code>                   exits with <code>.
//   echo <code> <text>            reads standard input to its end, writes "stdin:<redirected>:<length>" and <text> to
//                                 standard output and "error:<text>" to standard error, as UTF-8, and exits with <code>.
//   tree <directory> [<code>]     starts a worker child, writes both identities, and runs until its tree is ended, or
//                                 with <code>, exits with <code> at once and leaves the worker running.
//   cooperative-exit <directory>  writes its identity, then writes <directory>/clean-exit and exits with 0 once
//                                 <directory>/exit-request exists.
//   dump-env <prefix>             writes "name=value" for every environment variable whose name starts with <prefix>,
//                                 ignoring case, in ordinal order.
//   worker <directory>            the child that tree starts: writes its identity and runs until it is ended.
// An identity is "<pid>:<start time in Unix milliseconds>", written to <directory>/<role>.id through a temporary file
// that is renamed, so a reader never sees a partial one. Every mode ignores stop signals (on Windows, the console's
// control events), as the watcher does for web projects while its standard input is redirected. With
// --default-stop-signals before the mode, the fake watcher keeps the runtime's default handling instead, as the watcher
// does without web projects: a stop signal ends it at once.
var defaultStopSignals = args is ["--default-stop-signals", ..];
PosixSignalRegistration[] ignoredStopSignals = defaultStopSignals ? [] : IgnoreStopSignals();
try
{
    return await RunAsync(defaultStopSignals ? args[1..] : args);
}
finally
{
    GC.KeepAlive(ignoredStopSignals);
}

static async Task<int> RunAsync(string[] args)
{
    var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    switch (args)
    {
        case ["exit", var code]:
            return int.Parse(code, CultureInfo.InvariantCulture);

        case ["echo", var code, var text]:
        {
            var input = await Console.In.ReadToEndAsync();
            using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
            using var error = new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true };
            await output.WriteLineAsync(FormattableString.Invariant($"stdin:{Console.IsInputRedirected}:{input.Length}"));
            await output.WriteLineAsync(text);
            await error.WriteLineAsync($"error:{text}");
            return int.Parse(code, CultureInfo.InvariantCulture);
        }

        case ["tree", var directory, .. var exitCode] when exitCode.Length <= 1:
        {
            var worker = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            worker.ArgumentList.Add(typeof(Program).Assembly.Location);
            worker.ArgumentList.Add("worker");
            worker.ArgumentList.Add(directory);
            using var workerProcess = Process.Start(worker)!;
            await WaitForFileAsync(Path.Combine(directory, "worker.id"));
            WriteIdentity(directory, "target");
            if (exitCode is [var code])
            {
                return int.Parse(code, CultureInfo.InvariantCulture);
            }

            await RunUntilEndedAsync();
            return 0;
        }

        case ["cooperative-exit", var directory]:
        {
            WriteIdentity(directory, "target");
            await WaitForFileAsync(Path.Combine(directory, "exit-request"));
            await File.WriteAllTextAsync(Path.Combine(directory, "clean-exit"), "clean");
            return 0;
        }

        case ["dump-env", var prefix]:
        {
            using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
            var variables = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .Select(entry => (Name: (string)entry.Key, Value: (string?)entry.Value))
                .Where(variable => variable.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(variable => variable.Name, StringComparer.Ordinal);
            foreach (var (name, value) in variables)
            {
                await output.WriteLineAsync($"{name}={value}");
            }

            return 0;
        }

        case ["worker", var directory]:
            WriteIdentity(directory, "worker");
            await RunUntilEndedAsync();
            return 0;

        default:
            await Console.Error.WriteLineAsync($"unexpected arguments: {string.Join(' ', args)}");
            return 2;
    }
}

static PosixSignalRegistration[] IgnoreStopSignals() =>
    [.. new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP }
        .Select(signal => PosixSignalRegistration.Create(signal, context => context.Cancel = true))];

static void WriteIdentity(string directory, string role)
{
    var temporaryPath = Path.Combine(directory, $"{role}.id.tmp");
    File.WriteAllText(temporaryPath, FormattableString.Invariant(
        $"{Environment.ProcessId}:{ProcessStartTimeHelper.GetCurrentProcessStartTimeUnixMilliseconds()}"));
    File.Move(temporaryPath, Path.Combine(directory, $"{role}.id"));
}

// The tests end these processes. The ceiling only matters when a test could not, for example because the test host
// itself was killed: the process then exits on its own instead of running forever.
static Task RunUntilEndedAsync() => Task.Delay(TimeSpan.FromMinutes(5));

static async Task WaitForFileAsync(string path)
{
    // Bounded, so a fake watcher whose test has gone away does not wait forever.
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    while (!File.Exists(path))
    {
        await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
    }
}
