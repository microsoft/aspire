// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Pipelines.Internal;

/// <summary>
/// User secrets implementation of <see cref="IDeploymentStateManager"/>.
/// </summary>
internal sealed class UserSecretsDeploymentStateManager : DeploymentStateManagerBase<UserSecretsDeploymentStateManager>
{
    private readonly IUserSecretsManager _userSecretsManager;

    public UserSecretsDeploymentStateManager(ILogger<UserSecretsDeploymentStateManager> logger, IUserSecretsManager userSecretsManager)
        : base(logger)
    {
        _userSecretsManager = userSecretsManager;
    }

    /// <inheritdoc/>
    public override string? StateFilePath => GetStatePath();

    /// <inheritdoc/>
    protected override string? GetStatePath()
    {
        return _userSecretsManager.FilePath;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Other code writes to the user secrets file directly through <see cref="IUserSecretsManager"/>, for example generated
    /// parameter defaults, version check data and browser log settings. Saving a section writes the whole state back, so
    /// the state must be read from the file each time to avoid discarding those secrets.
    /// </para>
    /// <para>
    /// The reload happens outside the user secrets manager's lock, so a direct write that lands between reading the file
    /// and saving the state can still be overwritten. The window is tiny and direct writes are infrequent, so the
    /// real-world impact is unlikely.
    /// </para>
    /// <para>
    /// When user secrets aren't available there is no file to read from and saving does nothing, so the cached state is
    /// the only copy of saved sections for the lifetime of the app and must be kept.
    /// </para>
    /// </remarks>
    protected override bool CacheState => !_userSecretsManager.IsAvailable;

    /// <inheritdoc/>
    protected override async Task<JsonObject> LoadStateFromStorageAsync(CancellationToken cancellationToken = default)
    {
        var statePath = GetStatePath();
        if (string.IsNullOrEmpty(statePath))
        {
            return [];
        }

        try
        {
            // State is read on every section operation, so share delete and write access. Direct writes replace the file
            // with File.Replace, which fails on Windows while another handle has the file open without FileShare.Delete.
            using var stream = new FileStream(statePath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.Asynchronous
            });
            using var reader = new StreamReader(stream);
            return ParseStateFile(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <inheritdoc/>
    protected override async Task SaveStateToStorageAsync(
        JsonObject state,
        string? sectionName,
        JsonObject? originalSectionData,
        CancellationToken cancellationToken)
    {
        try
        {
            // Use the shared manager which handles locking
            await _userSecretsManager.SaveStateAsync(state, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Azure resource connection strings saved to user secrets.");
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Failed to provision Azure resources because user secrets file is not well-formed JSON.");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to save user secrets.");
            throw;
        }
    }
}
