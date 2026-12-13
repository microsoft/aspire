// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Pipelines;

internal sealed record SliceDeploymentInvocation(string? Step, IReadOnlyList<string> Slices, bool AllowDependencyChanges)
{
    internal const string StepName = "deploy-slice";

    internal static SliceDeploymentInvocation Parse(string[] args)
    {
        // Keep slice policy out of merged configuration. Deployment state, environment variables,
        // and application settings must never select a slice or grant permission.
        using var commandLine = new ConfigurationManager();
        commandLine.AddCommandLine(args, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["--step"] = "Pipeline:Step",
            ["--slice"] = "--slice",
            ["--allow-dependency-changes"] = "--allow-dependency-changes"
        });

        // The CLI forwards every selected slice as one comma-separated value, for example
        // `--slice catalog,orders`, because the command-line provider keeps only the last
        // value of a repeated switch.
        return new(commandLine["Pipeline:Step"], SliceMembership.ParseSliceNames(commandLine["--slice"]),
            string.Equals(commandLine["--allow-dependency-changes"], "true", StringComparison.OrdinalIgnoreCase));
    }
}
