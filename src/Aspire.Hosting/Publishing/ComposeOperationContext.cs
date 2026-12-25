// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.Publishing;

/// <summary>
/// Provides the parameters needed to execute a Docker Compose operation against a container runtime.
/// </summary>
[Experimental("ASPIRECONTAINERRUNTIME001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class ComposeOperationContext
{
    /// <summary>
    /// Gets the path to the Docker Compose YAML file.
    /// When null, compose operations will use the project name only without referencing a file.
    /// </summary>
    public string? ComposeFilePath { get; init; }

    /// <summary>
    /// Gets the compose project name used for resource isolation.
    /// </summary>
    public required string ProjectName { get; init; }

    /// <summary>
    /// Gets the optional path to an environment file to pass to the compose operation.
    /// </summary>
    public string? EnvFilePath { get; init; }

    /// <summary>
    /// Gets the environment variables to set on the Compose process in addition to its inherited environment.
    /// </summary>
    /// <remarks>
    /// Values override inherited variables for this operation without changing the parent process environment.
    /// For example, a publisher can supply a URI-encoded password for Compose interpolation.
    /// <code>
    /// context.EnvironmentVariables["CACHE_PASSWORD_URI_ENCODED"] = Uri.EscapeDataString(password);
    /// </code>
    /// </remarks>
    public IDictionary<string, string> EnvironmentVariables { get; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets the working directory for the compose process.
    /// </summary>
    public required string WorkingDirectory { get; init; }
}
