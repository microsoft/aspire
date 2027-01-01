// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Watch;

/// <summary>
/// Why .NET watching is unavailable for a project.
/// </summary>
internal enum DotnetWatchUnavailableReason
{
    /// <summary>
    /// No shipped watcher works with the project's SDK: its major has no watcher, it is a prerelease older than its
    /// major's watcher, or its version cannot be parsed.
    /// </summary>
    UnsupportedSdk,

    /// <summary>
    /// The Aspire.Hosting.Dotnet package was built without the .NET watch tools.
    /// </summary>
    PayloadsNotPacked,

    /// <summary>
    /// Files of the shipped watcher are missing or unreadable.
    /// </summary>
    PayloadIncomplete,

    /// <summary>
    /// The AppHost assembly does not record where the Aspire.Hosting.Dotnet package's .NET watch tools are.
    /// </summary>
    AppHostMetadataMissing,

    /// <summary>
    /// <see cref="DotnetWatchToolResolver.ToolPathConfigurationKey"/> does not name a usable watcher.
    /// </summary>
    InvalidOverride,

    /// <summary>
    /// <see cref="DotnetWatchToolResolver.ToolPathConfigurationKey"/> names a watcher for another SDK major.
    /// </summary>
    OverrideForAnotherMajor,

    /// <summary>
    /// The .NET installation has no runtime that the watcher or the watch host can run on.
    /// </summary>
    RuntimeMissing,

    /// <summary>
    /// Files of the watch host are missing or unreadable.
    /// </summary>
    WatchHostMissing,
}

/// <summary>
/// Why .NET watching is unavailable: the reason, details such as paths and versions, and a fix hint that names no watch
/// API. Callers write the notices, because the right advice depends on whether watching was requested or implied.
/// </summary>
internal sealed record DotnetWatchUnavailable(DotnetWatchUnavailableReason Reason, string Details, string FixHint);

/// <summary>
/// A resolved .NET watcher.
/// </summary>
/// <param name="Watcher">How to start the watcher.</param>
/// <param name="SdkMajor">The major version of the SDKs that the watcher works with.</param>
/// <param name="PinnedVersion">The version of the shipped watcher, or <see langword="null"/> for a watcher that
/// <see cref="DotnetWatchToolResolver.ToolPathConfigurationKey"/> names.</param>
internal sealed record DotnetWatchTool(DotnetExecTarget Watcher, int SdkMajor, string? PinnedVersion)
{
    /// <summary>
    /// Gets whether <see cref="DotnetWatchToolResolver.ToolPathConfigurationKey"/> named the watcher.
    /// </summary>
    public bool IsOverride => PinnedVersion is null;
}

/// <summary>
/// A resolved value, or why it is unavailable.
/// </summary>
internal sealed class DotnetWatchResolution<T> where T : class
{
    private DotnetWatchResolution(T? value, DotnetWatchUnavailable? unavailable)
    {
        Value = value;
        Unavailable = unavailable;
    }

    /// <summary>
    /// Gets the resolved value, when it is available.
    /// </summary>
    public T? Value { get; }

    /// <summary>
    /// Gets why the value is unavailable, when it is.
    /// </summary>
    public DotnetWatchUnavailable? Unavailable { get; }

    /// <summary>
    /// Gets whether <see cref="Value"/> is available.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Unavailable))]
    public bool IsAvailable => Value is not null;

    /// <summary>
    /// Creates a result with an available value.
    /// </summary>
    public static DotnetWatchResolution<T> Available(T value) => new(value, null);

    /// <summary>
    /// Creates a result for an unavailable value.
    /// </summary>
    public static implicit operator DotnetWatchResolution<T>(DotnetWatchUnavailable unavailable) => new(null, unavailable);
}
