// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Interaction;

/// <summary>
/// Appends the detached <c>aspire start</c> child's status text to the file the foreground launcher
/// tails with <see cref="DetachedStartupStatusForwarder"/>.
/// </summary>
/// <remarks>
/// The file is UTF-8 text with one status per <c>\n</c>-terminated line, for example:
/// <code>
/// Restoring and building AppHost... src/AppHost/AppHost.csproj
/// Starting dashboard...
/// Connecting to AppHost...
/// </code>
/// </remarks>
internal sealed class DetachedStartupStatusWriter
{
    private readonly string _path;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private string? _lastStatus;
    private bool _disabled;

    public DetachedStartupStatusWriter(string path, ILogger logger)
    {
        _path = path;
        _logger = logger;
    }

    public void Write(string status)
    {
        // A line break would split one status into two lines in the file.
        var line = status.ReplaceLineEndings(" ").Trim();
        if (line.Length == 0)
        {
            return;
        }

        // Status callbacks can come from concurrent operations, and two appends racing on separate
        // handles could interleave their bytes.
        lock (_lock)
        {
            if (_disabled || line == _lastStatus)
            {
                return;
            }

            _lastStatus = line;

            try
            {
                // FileMode.Open rather than Append: the launcher creates the file before spawning this
                // process and deletes it once startup finishes. Recreating it after that point would
                // leave an orphaned file in the logs directory.
                using var stream = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(0, SeekOrigin.End);
                stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Progress reporting is best effort. Once the launcher has stopped listening there is
                // nothing to report to, so stop trying rather than failing on every status.
                _disabled = true;
                _logger.LogDebug(ex, "Stopped writing startup status to {StatusFile}.", _path);
            }
        }
    }
}
