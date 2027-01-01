// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// The log folder of one scenario run: a transcript of every command with its output, binary logs of the builds, and on
/// failure a copy of the workspace.
/// </summary>
/// <remarks>
/// The folder is under <c>TEST_LOG_PATH</c> when it is set, which CI points at <c>artifacts/log/test-logs</c> and uploads
/// with the test results (<c>.github/workflows/run-tests.yml</c>), otherwise under <c>logs/</c> in the test output folder.
/// </remarks>
internal sealed class TestLog
{
    public const string TestLogPathVariable = "TEST_LOG_PATH";

    private readonly Lock _lock = new();
    private readonly string _transcriptPath;

    private TestLog(string directory)
    {
        Directory = directory;
        _transcriptPath = Path.Combine(directory, "commands.log");
    }

    /// <summary>
    /// Gets the log folder.
    /// </summary>
    public string Directory { get; }

    /// <summary>
    /// Creates the log folder of the scenario run <paramref name="name"/>, replacing the logs of an earlier run.
    /// </summary>
    public static TestLog Create(string name)
    {
        var root = Environment.GetEnvironmentVariable(TestLogPathVariable) is { Length: > 0 } testLogPath
            ? testLogPath
            : Path.Combine(AppContext.BaseDirectory, "logs");
        var directory = Path.Combine(Path.GetFullPath(root), typeof(TestLog).Assembly.GetName().Name!, name);
        if (System.IO.Directory.Exists(directory))
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }

        System.IO.Directory.CreateDirectory(directory);
        return new TestLog(directory);
    }

    public string GetPath(string fileName) => Path.Combine(Directory, fileName);

    public void Append(string text)
    {
        lock (_lock)
        {
            File.AppendAllText(_transcriptPath, text + Environment.NewLine);
        }
    }

    /// <summary>
    /// Copies <paramref name="workspace"/> into <c>workspace/</c> of the log folder, without the folders in
    /// <paramref name="excludedDirectories"/> (such as package caches) and without <c>bin</c> folders.
    /// </summary>
    /// <returns>The folder of the copy.</returns>
    public string CaptureWorkspace(string workspace, IReadOnlyCollection<string> excludedDirectories)
    {
        var destination = Path.Combine(Directory, "workspace");
        Copy(new DirectoryInfo(workspace), destination);
        return destination;

        void Copy(DirectoryInfo source, string target)
        {
            System.IO.Directory.CreateDirectory(target);
            foreach (var file in source.EnumerateFiles())
            {
                file.CopyTo(Path.Combine(target, GetUploadableName(file.Name)), overwrite: true);
            }

            foreach (var directory in source.EnumerateDirectories())
            {
                if (directory.Name != "bin" &&
                    directory.LinkTarget is null &&
                    !excludedDirectories.Contains(directory.FullName, StringComparer.Ordinal))
                {
                    Copy(directory, Path.Combine(target, GetUploadableName(directory.Name)));
                }
            }
        }

        // The artifact upload leaves out hidden files and folders (names starting with '.'), so their copies are renamed.
        static string GetUploadableName(string name) => name.StartsWith('.') ? "_" + name[1..] : name;
    }
}
