// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.Pipelines;

internal sealed record SliceDeploymentInvocation(string? Step, IReadOnlyList<string> Slices)
{
    internal const string StepName = "deploy-slice";

    internal static SliceDeploymentInvocation Parse(string[] args)
    {
        // Keep slice policy out of merged configuration. Deployment state, environment variables,
        // and application settings must never select a deployment slice.
        using var commandLine = new ConfigurationManager();
        commandLine.AddCommandLine(args, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["--step"] = "Pipeline:Step",
            ["--slice"] = "--slice"
        });

        // Only `aspire deploy --slice` invokes the deploy-slice step. Any other run may forward its own
        // `--slice` argument to the AppHost, and that must not be read as a deployment selection.
        var step = commandLine["Pipeline:Step"];
        if (step != StepName)
        {
            return new(step, []);
        }

        // The CLI forwards every selected slice as one comma-separated value, for example
        // `--slice catalog,orders`, because the command-line provider keeps only the last
        // value of a repeated switch.
        return new(step, SliceMembership.ParseSliceNames(commandLine["--slice"]));
    }
}
