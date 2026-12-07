// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Npm;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class FakeNpmScript : IAsyncDisposable
{
    private readonly TemporaryWorkspace _workspace;
    private readonly string _output;
    private readonly string _parentStartedFile;
    private readonly string _holderReadyFile;
    private readonly string _releaseFile;
    private readonly string _holderExitedFile;
    private readonly string _parentDoneFile;
    private bool _invoked;

    private FakeNpmScript(TemporaryWorkspace workspace, string output)
    {
        _workspace = workspace;
        _output = output;
        _parentStartedFile = Path.Combine(workspace.WorkspaceRoot.FullName, "parent-started");
        _holderReadyFile = Path.Combine(workspace.WorkspaceRoot.FullName, "holder-ready");
        _releaseFile = Path.Combine(workspace.WorkspaceRoot.FullName, "release");
        _holderExitedFile = Path.Combine(workspace.WorkspaceRoot.FullName, "holder-exited");
        _parentDoneFile = Path.Combine(workspace.WorkspaceRoot.FullName, "parent-done");
        Logger = new CapturingLogger<NpmRunner>();
    }

    public CapturingLogger<NpmRunner> Logger { get; }

    public static FakeNpmScript BuildExitThenHoldOutputOpen(ITestOutputHelper outputHelper, string output)
    {
        var script = new FakeNpmScript(TemporaryWorkspace.CreateForCli(outputHelper), output);
        script.WriteScripts();
        return script;
    }

    public IDisposable UseEnvironment()
    {
        var root = _workspace.WorkspaceRoot.FullName;
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var overrides = new List<IDisposable>
        {
            new EnvVarOverride("PATH", $"{root}{Path.PathSeparator}{path}"),
            new EnvVarOverride("NPM_OUTPUT", _output),
            new EnvVarOverride("NPM_PARENT_STARTED_FILE", _parentStartedFile),
            new EnvVarOverride("NPM_HOLDER_READY_FILE", _holderReadyFile),
            new EnvVarOverride("NPM_RELEASE_FILE", _releaseFile),
            new EnvVarOverride("NPM_HOLDER_EXITED_FILE", _holderExitedFile),
            new EnvVarOverride("NPM_PARENT_DONE_FILE", _parentDoneFile)
        };

        if (OperatingSystem.IsWindows())
        {
            var extensions = Environment.GetEnvironmentVariable("PATHEXT");
            overrides.Add(new EnvVarOverride("PATHEXT", string.IsNullOrEmpty(extensions) ? ".CMD" : $".CMD;{extensions}"));
        }

        return new EnvironmentOverrideScope(overrides);
    }

    public async Task WaitForParentExitAsync(CancellationToken cancellationToken)
    {
        _invoked = true;
        // The fake npm writes this marker as its last action, after printing its output, while the
        // holder it started keeps the output pipe open.
        await WaitForFileAsync(_parentDoneFile, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            File.WriteAllText(_releaseFile, string.Empty);
            if (_invoked && File.Exists(_parentStartedFile))
            {
                await WaitForFileAsync(_holderExitedFile, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _workspace.Dispose();
        }
    }

    private void WriteScripts()
    {
        var root = _workspace.WorkspaceRoot.FullName;
        var npmPath = Path.Combine(root, OperatingSystem.IsWindows() ? "npm.cmd" : "npm");
        var holderPath = Path.Combine(root, OperatingSystem.IsWindows() ? "holder.ps1" : "holder.sh");

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(npmPath, $$"""
                @echo off
                type nul > "%NPM_PARENT_STARTED_FILE%"
                start "" /b powershell -NoProfile -ExecutionPolicy Bypass -File "{{holderPath}}"
                powershell -NoProfile -ExecutionPolicy Bypass -Command "for ($i = 0; $i -lt 200; $i++) { if (Test-Path $env:NPM_HOLDER_READY_FILE) { exit 0 }; Start-Sleep -Milliseconds 50 }; exit 1"
                if errorlevel 1 exit /b 1
                powershell -NoProfile -ExecutionPolicy Bypass -Command "[Console]::Write($env:NPM_OUTPUT)"
                type nul > "%NPM_PARENT_DONE_FILE%"
                exit /b 0
                """);
            File.WriteAllText(holderPath, """
                try {
                    [System.IO.File]::WriteAllText($env:NPM_HOLDER_READY_FILE, '')
                    for ($i = 0; $i -lt 150; $i++) {
                        if (Test-Path $env:NPM_RELEASE_FILE) { return }
                        Start-Sleep -Milliseconds 100
                    }
                }
                finally {
                    [System.IO.File]::WriteAllText($env:NPM_HOLDER_EXITED_FILE, '')
                }
                """);
            return;
        }

        var npmScript = $$"""
            #!/bin/sh
            : > "$NPM_PARENT_STARTED_FILE"
            "{{holderPath}}" &
            count=0
            while [ ! -f "$NPM_HOLDER_READY_FILE" ]; do
              count=$((count + 1))
              [ "$count" -ge 200 ] && exit 1
              sleep 0.05
            done
            printf '%s' "$NPM_OUTPUT"
            : > "$NPM_PARENT_DONE_FILE"
            """;
        var holderScript = """
            #!/bin/sh
            trap ': > "$NPM_HOLDER_EXITED_FILE"' EXIT
            : > "$NPM_HOLDER_READY_FILE"
            count=0
            while [ ! -f "$NPM_RELEASE_FILE" ] && [ "$count" -lt 150 ]; do
              count=$((count + 1))
              sleep 0.1
            done
            """;
        File.WriteAllText(npmPath, npmScript.ReplaceLineEndings("\n"));
        File.WriteAllText(holderPath, holderScript.ReplaceLineEndings("\n"));

        var executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(npmPath, executable);
        File.SetUnixFileMode(holderPath, executable);
    }

    private static async Task WaitForFileAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            while (!File.Exists(path))
            {
                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {Path.GetFileName(path)}.");
        }
    }

    private sealed class EnvironmentOverrideScope(List<IDisposable> overrides) : IDisposable
    {
        public void Dispose()
        {
            for (var i = overrides.Count - 1; i >= 0; i--)
            {
                overrides[i].Dispose();
            }
        }
    }
}
