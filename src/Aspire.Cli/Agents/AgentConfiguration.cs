// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Agents.AspireSkills;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils;
using Aspire.Shared;

namespace Aspire.Cli.Agents;

internal sealed class AgentConfiguration
{
    private readonly Dictionary<string, byte[]?> _files = new(StringComparers.FileSystemPath);
    private readonly Dictionary<string, (bool Exists, string[] Files)> _directories = new(StringComparers.FileSystemPath);

    public static async Task<IReadOnlyList<AgentTargetResult>> ApplyRemoteAsync(
        IEnumerable<IAgentClient> clients, DirectoryInfo workspaceRoot, AgentConfigurationScope scope,
        IReadOnlyList<SkillSource> sources, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targets = clients.Distinct()
            .GroupBy(client => Path.GetFullPath(client.GetIntegrationConfigPath(scope, workspaceRoot)), StringComparers.FileSystemPath)
            .ToArray();
        var results = new AgentTargetResult[targets.Length];
        var pending = new List<(int Index, AgentConfiguration Edit, JsonObject? Original, JsonObject Root)>();

        // Compute every target from the settings as they were before this command, so the result doesn't
        // depend on client order. For example, Copilot reads the Claude project settings that Claude writes.
        for (var i = 0; i < targets.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var edit = new AgentConfiguration();
                var original = await edit.ReadObjectForEditAsync(targets[i].Key, cancellationToken);
                var root = original?.DeepClone().AsObject() ?? new JsonObject();
                foreach (var client in targets[i])
                {
                    await client.UpdateIntegrationConfigAsync(root, workspaceRoot, scope, edit, sources, cancellationToken);
                }

                pending.Add((i, edit, original, root));
            }
            catch (Exception ex) when (IsConfigurationFailure(ex))
            {
                results[i] = new(targets[i].ToArray(), targets[i].Key, AgentConfigurationStatus.Failed, ex.Message);
            }
        }

        // Each write revalidates the inputs its edit read, so write a target only after the other pending
        // edits that read it. In a cycle, validation refuses an edit whose inputs an earlier write changed.
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = Math.Max(0, pending.FindIndex(candidate => !pending.Exists(
                other => other.Index != candidate.Index && other.Edit.HasRead(targets[candidate.Index].Key))));
            var (index, edit, original, root) = pending[next];
            pending.RemoveAt(next);
            var status = AgentConfigurationStatus.Configured;
            string? message = null;
            JsonObject? configuration = null;
            try
            {
                if (JsonNode.DeepEquals(original ?? new JsonObject(), root))
                {
                    // No publication means no beforeReplace callback, so validate the inputs
                    // here rather than report success for settings or policy that changed during setup.
                    await edit.ValidateInputsUnchangedAsync(targets[index].Key, cancellationToken);
                    status = AgentConfigurationStatus.Unchanged;
                }
                else
                {
                    await edit.PublishAsync(targets[index].Key, root, cancellationToken);
                }

                configuration = root;
            }
            catch (Exception ex) when (IsConfigurationFailure(ex))
            {
                status = AgentConfigurationStatus.Failed;
                message = ex.Message;
            }

            results[index] = new(targets[index].ToArray(), targets[index].Key, status, message)
            {
                Configuration = configuration
            };
        }

        return results;
    }

    public static JsonObject ParseObject(string json)
    {
        var root = JsonNode.Parse(json, documentOptions: GetParseOptions());
        ArgumentNullException.ThrowIfNull(root);

        return root.AsObject();
    }

    public static JsonObject? ReadObject(string path)
    {
        FileStream stream;
        try
        {
            stream = File.OpenRead(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        using (stream)
        {
            try
            {
                var root = JsonNode.Parse(stream, documentOptions: GetParseOptions());
                ArgumentNullException.ThrowIfNull(root);

                return root.AsObject();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                throw new InvalidOperationException($"{path}: {ex.Message}", ex);
            }
        }
    }

    private static JsonDocumentOptions GetParseOptions()
    {
        var options = ConfigurationHelper.ParseOptions;
        options.AllowDuplicateProperties = false;

        return options;
    }

    public static IEnumerable<string> EnumerateJsonFiles(string directory)
        => ReadDirectory(Path.GetFullPath(directory)).Files;

    public async Task<byte[]?> ReadBytesForEditAsync(string path, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        if (!_files.TryGetValue(path, out var content))
        {
            content = await ReadFileAsync(path, cancellationToken);
            _files.Add(path, content);
        }

        return content;
    }

    public async Task<JsonObject?> ReadObjectForEditAsync(string path, CancellationToken cancellationToken)
        => ParseFile(path, await ReadBytesForEditAsync(path, cancellationToken));

    public IEnumerable<string> GetJsonFilesForEdit(string directory)
    {
        directory = Path.GetFullPath(directory);
        if (!_directories.TryGetValue(directory, out var contents))
        {
            contents = ReadDirectory(directory);
            _directories.Add(directory, contents);
        }

        return contents.Files;
    }

    private bool HasRead(string path)
    {
        path = Path.GetFullPath(path);

        return _files.ContainsKey(path) || (Path.GetDirectoryName(path) is { } directory && _directories.ContainsKey(directory));
    }

    public async Task PublishAsync(string path, JsonObject settings, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_files.ContainsKey(path))
        {
            throw Refused(path);
        }
        ConfigurationHelper.ValidateSymbolicLinkPolicy(path, rejectSymbolicLinks: true);
        // All agent settings writers use the same sidecar, including MCP and user hooks.
        // Acquire only after read-only configuration validation, so refused setup creates no files.
        var lockPath = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.aspire.lock");
        // FileLock opens the sidecar with DeleteOnClose, which on Windows deletes the
        // resolved target of a symbolic link. Apply the same link policy to the sidecar.
        ConfigurationHelper.ValidateSymbolicLinkPolicy(lockPath, rejectSymbolicLinks: true);
        FileLock fileLock;
        try
        {
            fileLock = await FileLock.AcquireAsync(lockPath, cancellationToken, TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException ex)
        {
            throw new IOException(ex.Message, ex);
        }
        using var lease = fileLock;
        await ConfigurationHelper.WriteSettingsFileAtomicallyAsync(
            path, settings, cancellationToken, rejectSymbolicLinks: true, preserveOwnershipAndAcl: true,
            beforeReplace: token => ValidateInputsUnchangedAsync(path, token));
    }

    private async Task ValidateInputsUnchangedAsync(string targetPath, CancellationToken cancellationToken)
    {
        foreach (var (path, content) in _files)
        {
            if (!string.Equals(path, targetPath, StringComparisons.FileSystemPath) &&
                !Equal(content, await ReadFileAsync(path, cancellationToken)))
            {
                throw Refused(path);
            }
        }

        // Check the destination last, not before awaiting inherited settings reads.
        if (_files.TryGetValue(targetPath, out var original) &&
            !Equal(original, await ReadFileAsync(targetPath, cancellationToken)))
        {
            throw Refused(targetPath);
        }

        foreach (var (path, previous) in _directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = ReadDirectory(path);
            if (previous.Exists != current.Exists || !previous.Files.SequenceEqual(current.Files, StringComparers.FileSystemPath))
            {
                throw Refused(path);
            }
        }
    }

    private static JsonObject? ParseFile(string path, byte[]? bytes)
    {
        if (bytes is null)
        {
            return null;
        }

        try
        {
            // Parse the captured bytes, not a second file read, so validation tracks
            // the exact input used by the edit. Stream parsing also handles a UTF-8 BOM.
            using var stream = new MemoryStream(bytes, writable: false);
            var root = JsonNode.Parse(stream, documentOptions: GetParseOptions());
            ArgumentNullException.ThrowIfNull(root);

            return root.AsObject();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException($"{path}: {ex.Message}", ex);
        }
    }

    private static async Task<byte[]?> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static (bool Exists, string[] Files) ReadDirectory(string path)
    {
        try
        {
            return (true, Directory.EnumerateFiles(path, "*.json")
                .Where(file => !Path.GetFileName(file).StartsWith('.'))
                .Order(StringComparer.Ordinal).ToArray());
        }
        catch (DirectoryNotFoundException)
        {
            return (false, []);
        }
    }

    private static bool Equal(byte[]? left, byte[]? right)
        => left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);

    private static bool IsConfigurationFailure(Exception ex)
        => ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static IOException Refused(string path)
        => new(string.Format(CultureInfo.CurrentCulture, AgentCommandStrings.ConfigurationWriteRefused, path));
}

internal enum AgentConfigurationStatus
{
    Configured,
    Unchanged,
    Failed
}

internal sealed record AgentTargetResult(
    IReadOnlyList<IAgentClient> Clients,
    string TargetPath,
    AgentConfigurationStatus Status,
    string? Message)
{
    public JsonObject? Configuration { get; init; }
}
