// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text;
using Aspire.Hosting.Dcp.Process;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// The shared frameworks of .NET installations, listed with <c>&lt;dotnet&gt; --list-runtimes</c> once per
/// <c>dotnet</c> executable and cached for the lifetime of the inventory.
/// </summary>
/// <remarks>
/// <c>--list-runtimes</c> lists the installation that the <c>dotnet</c> executable belongs to, ignores
/// <c>global.json</c>, and takes a few
/// milliseconds. A failed listing is not cached, so a later check can succeed once the installation is repaired.
/// </remarks>
internal sealed class DotnetWatchRuntimeInventory
{
    private static readonly TimeSpan s_listTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<string, CancellationToken, Task<string>> _listRuntimesAsync;
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<DotnetInstalledFramework>>>> _inventories =
        new(StringComparers.FileSystemPath);

    public DotnetWatchRuntimeInventory()
        : this(RunListRuntimesAsync)
    {
    }

    /// <param name="listRuntimesAsync">Returns the standard output of <c>&lt;dotnet&gt; --list-runtimes</c> for the
    /// <c>dotnet</c> executable that it gets.</param>
    internal DotnetWatchRuntimeInventory(Func<string, CancellationToken, Task<string>> listRuntimesAsync)
    {
        _listRuntimesAsync = listRuntimesAsync;
    }

    /// <summary>
    /// Returns the shared frameworks of the .NET installation of the <c>dotnet</c> executable
    /// <paramref name="dotnetExecutablePath"/>.
    /// </summary>
    public async Task<IReadOnlyList<DotnetInstalledFramework>> GetInstalledFrameworksAsync(string dotnetExecutablePath, CancellationToken cancellationToken)
    {
        var key = Path.IsPathRooted(dotnetExecutablePath) ? Path.GetFullPath(dotnetExecutablePath) : dotnetExecutablePath;
        var inventory = _inventories.GetOrAdd(
            key,
            static (dotnetExecutable, self) => new(() => self.ListAsync(dotnetExecutable), LazyThreadSafetyMode.ExecutionAndPublication),
            this);

        try
        {
            // Callers share one listing: a caller's cancellation stops its own wait, not the listing.
            return await inventory.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (inventory.Value.IsFaulted || inventory.Value.IsCanceled)
        {
            _inventories.TryRemove(KeyValuePair.Create(key, inventory));
            throw;
        }
    }

    private async Task<IReadOnlyList<DotnetInstalledFramework>> ListAsync(string dotnetExecutablePath)
    {
        using var timeout = new CancellationTokenSource(s_listTimeout);
        string output;
        try
        {
            output = await _listRuntimesAsync(dotnetExecutablePath, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"'{dotnetExecutablePath} --list-runtimes' did not finish within {s_listTimeout.TotalSeconds} seconds.");
        }

        return DotnetWatchPayload.ParseListRuntimes(output);
    }

    private static async Task<string> RunListRuntimesAsync(string dotnetExecutablePath, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var (result, process) = ProcessUtil.Run(new ProcessSpec(dotnetExecutablePath)
        {
            ArgumentList = ["--list-runtimes"],
            ResolveExecutablePath = !Path.IsPathRooted(dotnetExecutablePath),
            OnOutputData = line =>
            {
                lock (output)
                {
                    output.AppendLine(line);
                }
            },
            ThrowOnNonZeroReturnCode = false,
            RetainedOutputLineCount = 32,
        });

        await using (process.ConfigureAwait(false))
        {
            var processResult = await result.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (processResult.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"'{dotnetExecutablePath} --list-runtimes' exited with code {processResult.ExitCode}.{Environment.NewLine}{processResult.GetFormattedOutput()}");
            }
        }

        lock (output)
        {
            return output.ToString();
        }
    }
}
