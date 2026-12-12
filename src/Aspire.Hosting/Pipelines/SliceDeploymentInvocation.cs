// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Pipelines;

internal sealed record SliceDeploymentInvocation(string? Step, string? Slice, string? SliceTag, bool AllowDependencyChanges)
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
            ["--slice-tag"] = "--slice-tag",
            ["--allow-dependency-changes"] = "--allow-dependency-changes"
        });

        return new(commandLine["Pipeline:Step"], commandLine["--slice"], commandLine["--slice-tag"],
            string.Equals(commandLine["--allow-dependency-changes"], "true", StringComparison.OrdinalIgnoreCase));
    }
}
