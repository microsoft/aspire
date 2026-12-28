// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Pipelines.Internal;

/// <summary>
/// Base class for deployment state managers that provides common functionality for state management,
/// concurrency control, and section-based locking.
/// </summary>
/// <typeparam name="T">The type of the derived class for logger typing.</typeparam>
/// <remarks>
/// Initializes a new instance of the <see cref="DeploymentStateManagerBase{T}"/> class.
/// </remarks>
/// <param name="logger">The logger instance.</param>
internal abstract class DeploymentStateManagerBase<T>(ILogger<T> logger) : IDeploymentStateManager where T : class
{
    /// <summary>
    /// Holds section metadata including version information.
    /// </summary>
    private sealed class SectionMetadata(long version)
    {
        public long Version { get; } = version;
    }

    /// <summary>
    /// Logger instance for the derived class.
    /// </summary>
    protected readonly ILogger<T> logger = logger;
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly object _sectionsLock = new();
    private readonly Dictionary<string, SectionMetadata> _sections = new();
    private JsonObject? _state;
    private bool _isStateLoaded;

    /// <inheritdoc/>
    public abstract string? StateFilePath { get; }

    /// <summary>
    /// Gets the path where the state file should be stored. Returns null if the path cannot be determined.
    /// </summary>
    protected abstract string? GetStatePath();

    /// <summary>
    /// Gets a value indicating whether state loaded from storage is reused by later operations. When <see langword="false"/>,
    /// state is read from storage each time a section is acquired, saved or deleted, so changes made to storage by other
    /// code are kept.
    /// </summary>
    protected virtual bool CacheState => true;

    /// <summary>
    /// Saves the state to the appropriate storage location.
    /// </summary>
    /// <param name="state">The state to save.</param>
    /// <param name="sectionName">The section being saved, or <see langword="null"/> when saving the complete state.</param>
    /// <param name="originalSectionData">The section data captured when it was acquired.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    protected abstract Task SaveStateToStorageAsync(
        JsonObject state,
        string? sectionName,
        JsonObject? originalSectionData,
        CancellationToken cancellationToken);

    /// <summary>
    /// Gets the stored value for a deployment state section.
    /// </summary>
    protected virtual JsonNode? GetSectionState(JsonObject? state, string sectionName, bool includeLegacyState) =>
        TryGetNestedPropertyValue(state, sectionName);

    /// <summary>
    /// Loads the deployment state from storage, reusing previously loaded state when <see cref="CacheState"/> is <see langword="true"/>.
    /// Must be called while holding <c>_stateLock</c>.
    /// </summary>
    private async Task<JsonObject> LoadStateUnderLockAsync(CancellationToken cancellationToken)
    {
        if (CacheState && _isStateLoaded && _state is not null)
        {
            return _state;
        }

        _state = await LoadStateFromStorageAsync(cancellationToken).ConfigureAwait(false);
        _isStateLoaded = true;
        return _state;
    }

    /// <summary>
    /// Loads deployment state from the backing storage.
    /// </summary>
    protected virtual Task<JsonObject> LoadStateFromStorageAsync(CancellationToken cancellationToken = default) =>
        LoadStateFileAsync(GetStatePath(), cancellationToken);

    /// <summary>
    /// Loads and expands a flattened deployment state file.
    /// </summary>
    protected static async Task<JsonObject> LoadStateFileAsync(string? statePath, CancellationToken cancellationToken)
    {
        var fileContent = statePath is not null && File.Exists(statePath)
            ? await File.ReadAllTextAsync(statePath, cancellationToken).ConfigureAwait(false)
            : null;
        return ParseStateFile(fileContent);
    }

    /// <summary>
    /// Loads and expands a flattened deployment state file synchronously.
    /// </summary>
    protected static JsonObject LoadStateFile(string? statePath)
    {
        var fileContent = statePath is not null && File.Exists(statePath)
            ? File.ReadAllText(statePath)
            : null;
        return ParseStateFile(fileContent);
    }

    /// <summary>
    /// Parses and expands flattened deployment state file content. Returns an empty object when <paramref name="fileContent"/> is <see langword="null"/>.
    /// </summary>
    protected static JsonObject ParseStateFile(string? fileContent)
    {
        if (fileContent is null)
        {
            return [];
        }

        var jsonDocumentOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        try
        {
            if (JsonNode.Parse(fileContent, documentOptions: jsonDocumentOptions) is not JsonObject flattenedState)
            {
                throw new InvalidDataException("Deployment state must contain a JSON object.");
            }

            return JsonFlattener.UnflattenJsonObject(flattenedState);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Deployment state contains duplicate JSON properties.", ex);
        }
    }

    /// <inheritdoc/>
    public async Task SaveStateAsync(JsonObject state, CancellationToken cancellationToken = default)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveStateToStorageAsync(state, sectionName: null, originalSectionData: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private SectionMetadata GetSectionMetadata(string sectionName)
    {
        lock (_sectionsLock)
        {
            if (!_sections.TryGetValue(sectionName, out var metadata))
            {
                metadata = new SectionMetadata(0);
                _sections[sectionName] = metadata;
            }
            return metadata;
        }
    }

    /// <inheritdoc/>
    public Task<DeploymentStateSection> AcquireSectionAsync(string sectionName, CancellationToken cancellationToken = default) =>
        AcquireSectionAsync(sectionName, includeLegacyState: true, cancellationToken);

    /// <inheritdoc/>
    public Task<DeploymentStateSection> AcquireCurrentSectionAsync(string sectionName, CancellationToken cancellationToken = default) =>
        AcquireSectionAsync(sectionName, includeLegacyState: false, cancellationToken);

    private async Task<DeploymentStateSection> AcquireSectionAsync(string sectionName, bool includeLegacyState, CancellationToken cancellationToken)
    {
        var metadata = GetSectionMetadata(sectionName);

        // Protect access to _state with _stateLock to prevent concurrent modification during enumeration
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadStateUnderLockAsync(cancellationToken).ConfigureAwait(false);

            JsonObject? data = null;
            string? value = null;

            var sectionData = GetSectionState(state, sectionName, includeLegacyState);
            if (sectionData is JsonObject o)
            {
                data = o.DeepClone().AsObject();
            }
            else if (sectionData is JsonValue jsonValue && jsonValue.GetValueKind() == JsonValueKind.String)
            {
                // This handles the situation where the section is just a string value.
                value = jsonValue.GetValue<string>();
            }

            var section = new DeploymentStateSection(sectionName, data, metadata.Version);
            if (value != null)
            {
                section.SetValue(value);
                section.OriginalData = section.Data.DeepClone().AsObject();
            }

            return section;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <summary>
    /// Recursively navigates a JSON object using a colon-separated path.
    /// </summary>
    /// <param name="node">The starting JSON object.</param>
    /// <param name="path">The colon-separated path to navigate.</param>
    /// <returns>The JSON node at the specified path, or null if not found.</returns>
    protected static JsonNode? TryGetNestedPropertyValue(JsonObject? node, string path)
    {
        if (node is null)
        {
            return null;
        }

        var segments = path.Split(':');
        JsonNode? current = node;

        foreach (var segment in segments)
        {
            if (current is not JsonObject currentObj || !currentObj.TryGetPropertyValue(segment, out var nextNode))
            {
                return null;
            }
            current = nextNode;
        }

        return current;
    }

    /// <inheritdoc/>
    public async Task SaveSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
    {
        // Serialize state modification and file write to prevent concurrent enumeration
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadStateUnderLockAsync(cancellationToken).ConfigureAwait(false);
            UpdateSectionVersion(section);

            // Store a deep clone to ensure immutability
            SetNestedPropertyValue(state, section.SectionName, section.Data.DeepClone().AsObject());
            await SaveStateToStorageAsync(state, section.SectionName, section.OriginalData, cancellationToken).ConfigureAwait(false);
            section.OriginalData = section.Data.DeepClone().AsObject();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task DeleteSectionAsync(DeploymentStateSection section, CancellationToken cancellationToken = default)
    {
        // Serialize state modification and file write to prevent concurrent enumeration
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await LoadStateUnderLockAsync(cancellationToken).ConfigureAwait(false);
            UpdateSectionVersion(section);

            // Remove the section from the state by passing null
            SetNestedPropertyValue(state, section.SectionName, null);
            await SaveStateToStorageAsync(state, section.SectionName, section.OriginalData, cancellationToken).ConfigureAwait(false);
            section.OriginalData = [];
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private void UpdateSectionVersion(DeploymentStateSection section)
    {
        // Atomically check version and update using lock + Dictionary
        lock (_sectionsLock)
        {
            if (_sections.TryGetValue(section.SectionName, out var metadata))
            {
                if (metadata.Version != section.Version)
                {
                    throw new InvalidOperationException(
                        $"Concurrency conflict detected in section '{section.SectionName}'. " +
                        $"Expected version {section.Version}, but current version is {metadata.Version}. " +
                        $"This typically indicates the section was modified after it was acquired. " +
                        $"Ensure the section is saved before being modified by another operation.");
                }
            }

            // Create new metadata with incremented version
            _sections[section.SectionName] = new SectionMetadata(section.Version + 1);
        }

        // Increment the section's version to allow multiple saves with the same instance
        section.Version++;
    }

    /// <summary>
    /// Sets or removes a value in a JSON object using a colon-separated path, creating intermediate objects as needed.
    /// </summary>
    /// <param name="root">The root JSON object.</param>
    /// <param name="path">The colon-separated path to set.</param>
    /// <param name="value">The value to set at the specified path, or null to remove the property.</param>
    protected static void SetNestedPropertyValue(JsonObject root, string path, JsonObject? value)
    {
        var segments = path.Split(':');

        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            if (!current.TryGetPropertyValue(segment, out var nextNode) || nextNode is not JsonObject nextObj)
            {
                // If removing and the path doesn't exist, nothing to do
                if (value is null)
                {
                    return;
                }
                nextObj = new JsonObject();
                current[segment] = nextObj;
            }
            current = nextObj;
        }

        if (value is null)
        {
            current.Remove(segments[^1]);
        }
        else
        {
            current[segments[^1]] = value;
        }
    }

    /// <inheritdoc/>
    public virtual async Task ClearAllStateAsync(CancellationToken cancellationToken = default)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ClearStateStorageAsync(cancellationToken).ConfigureAwait(false);

            lock (_sectionsLock)
            {
                _sections.Clear();
            }
            _state = null;
            _isStateLoaded = false;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    /// <summary>
    /// Clears deployment state from the backing storage.
    /// </summary>
    protected virtual Task ClearStateStorageAsync(CancellationToken cancellationToken)
    {
        if (StateFilePath is string stateFilePath && File.Exists(stateFilePath))
        {
            File.Delete(stateFilePath);
            logger.LogInformation("Deployment state cleared: {Path}", stateFilePath);
        }

        return Task.CompletedTask;
    }
}
