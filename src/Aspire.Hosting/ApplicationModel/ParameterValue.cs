// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// A value and its origin, returned by a parameter value callback.
/// </summary>
public readonly struct ParameterValue
{
    /// <summary>
    /// Initializes a parameter value with its source.
    /// </summary>
    /// <param name="value">The resolved value, or <see langword="null"/> if no value was found.</param>
    /// <param name="source">
    /// A source identifier from <see cref="KnownParameterValueSources"/>, a custom identifier,
    /// or <see langword="null"/> to omit attribution.
    /// </param>
    /// <param name="sourcePath">The path to the source file, if applicable.</param>
    /// <remarks>
    /// The source identifier and file path can be displayed in the dashboard, including for secret parameters.
    /// Do not include secret values in either field.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="source"/> or <paramref name="sourcePath"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is <see langword="null"/> but <paramref name="sourcePath"/> is not.</exception>
    public ParameterValue(string? value, string? source, string? sourcePath = null)
    {
        if (source is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
        }

        if (sourcePath is not null)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        }

        Value = value;
        Source = source;
        SourcePath = sourcePath;
    }

    /// <summary>
    /// Gets the resolved value, or <see langword="null"/> if no value was found.
    /// </summary>
    public string? Value { get; }

    /// <summary>
    /// Gets the source identifier, or <see langword="null"/> if no source was specified.
    /// </summary>
    public string? Source { get; }

    /// <summary>
    /// Gets the path to the source file, or <see langword="null"/> if no path was specified.
    /// </summary>
    public string? SourcePath { get; }

    internal ParameterValueSourceInfo? SourceInfo => Source is { } source ? new(source, SourcePath) : null;
}
