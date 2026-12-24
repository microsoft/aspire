// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Cli.Resources;
using Aspire.Cli.Utils.EnvironmentChecker;
using Aspire.Shared;

namespace Aspire.Cli.Scaffolding;

/// <summary>
/// Checks for the Go tools that creating a Go AppHost needs, so a missing tool is reported before any project
/// files are written.
/// </summary>
internal static class GoToolingPrerequisites
{
    private const string DownloadLink = "https://go.dev/dl/";

    // The AppHost server formats every generated Go SDK file with `gofmt`, and `go` restores and runs the
    // AppHost. Both ship with Go, but a PATH that only contains a copied `go` binary exposes one without the other.
    private static readonly string[] s_requiredCommands = ["go", "gofmt"];

    internal static bool TryGetMissingToolMessage(Func<string, string?> commandResolver, [NotNullWhen(true)] out string? message)
    {
        foreach (var command in s_requiredCommands)
        {
            if (!CommandPathResolver.TryResolveCommand(command, commandResolver, out _, out _))
            {
                message = string.Format(
                    CultureInfo.CurrentCulture,
                    TemplatingStrings.GoToolNotFound,
                    command,
                    GoAppHostToolingCheck.MinimumGoVersion,
                    DownloadLink);
                return true;
            }
        }

        message = null;
        return false;
    }
}
