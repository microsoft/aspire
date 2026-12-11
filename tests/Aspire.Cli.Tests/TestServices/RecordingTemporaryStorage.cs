// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// Temporary storage that allocates under a test-controlled root and records every
/// directory so tests can verify that failed operations clean up their downloads.
/// </summary>
internal sealed class RecordingTemporaryStorage(string root) : Aspire.Shared.ITemporaryStorage
{
    public List<string> CreatedDirectories { get; } = [];

    public string GetTempPath() => root;

    public string GetTempFileName() => Path.Combine(root, Path.GetRandomFileName());

    public DirectoryInfo CreateTempSubdirectory(string? prefix = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, $"{prefix ?? "tmp-"}{Guid.NewGuid():N}"));
        CreatedDirectories.Add(directory.FullName);
        return directory;
    }
}
