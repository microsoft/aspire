// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;

internal static class WslExecutableResourceBuilderExtensions
{
    // Distribution boot dominates the check: a stopped distribution takes several seconds to start.
    private static readonly TimeSpan s_requirementCheckTimeout = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Adds an executable that runs <paramref name="command"/> inside a WSL distribution through <c>wsl.exe</c>.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The resource name.</param>
    /// <param name="command">The Linux command to run, resolved on the distribution's <c>PATH</c>.</param>
    /// <param name="distribution">
    /// A parameter containing the WSL distribution to run the command in. When <see langword="null"/>, or when the
    /// parameter value is empty, the default WSL distribution is used. Mark the parameter with <c>AsOptional</c>
    /// so an unset value doesn't prompt.
    /// </param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <remarks>
    /// <para>
    /// Arguments added with <c>WithArgs</c> are passed to <paramref name="command"/>. The command runs through
    /// <c>wsl.exe --exec</c>, so arguments are not interpreted by a Linux shell. Stopping the resource terminates
    /// <c>wsl.exe</c>, which delivers <c>SIGHUP</c> to the Linux process.
    /// </para>
    /// <para>
    /// Before the resource starts, Aspire checks that the distribution exists and that <paramref name="command"/> is
    /// on its <c>PATH</c>, along with any requirements added by
    /// <see cref="WithWslRequirement(IResourceBuilder{ExecutableResource}, string, string)"/>. The first failed check
    /// is reported as a dashboard notification and an AppHost log warning, and the resource still attempts to start.
    /// Check results are cached until the AppHost restarts.
    /// </para>
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException">The AppHost is not running on Windows.</exception>
    [AspireExportIgnore(Reason = "WSLg playground helper; not intended for ATS export.")]
    public static IResourceBuilder<ExecutableResource> AddWslExecutable(this IDistributedApplicationBuilder builder, [ResourceName] string name, string command, IResourceBuilder<ParameterResource>? distribution = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException($"WSL executable resource '{name}' requires Windows because it runs '{command}' through wsl.exe.");
        }

        var executable = builder.AddExecutable(name, "wsl.exe", ".")
            .WithArgs(async context =>
            {
                // wsl.exe options must precede --exec; everything after the command is passed to the command itself.
                // See https://learn.microsoft.com/windows/wsl/basic-commands.
                if (await GetDistributionAsync(distribution, context.CancellationToken).ConfigureAwait(false) is { } distributionName)
                {
                    context.Args.Add("--distribution");
                    context.Args.Add(distributionName);
                }

                context.Args.Add("--exec");
                context.Args.Add(command);
            })
            // wsl.exe writes its own messages (for example, an unknown distribution) as UTF-16 unless WSL_UTF8 is set,
            // which renders as NUL-separated characters in resource logs. WSL only forwards variables listed in
            // WSLENV to Linux, so this doesn't leak into the command's environment.
            .WithEnvironment("WSL_UTF8", "1");

        if (distribution is not null)
        {
            // The parameter value is resolved inside the args callback rather than passed as a reference, so record
            // the relationship explicitly for the dashboard.
            executable.WithReferenceRelationship(distribution);
        }

        // "command -v" exits non-zero without output when the command isn't on PATH. Passing the command as a
        // positional parameter avoids quoting it into the script.
        executable.WithAnnotation(new WslRequirementAnnotation(
            "command -v \"$1\" >/dev/null 2>&1",
            [command],
            $"'{command}' was not found on the PATH. Install the package that provides it in the distribution."));

        // A single required-command check runs every requirement so a missing distribution, which fails all of them,
        // produces one notification. The help link is left unset because it would apply to every requirement; each
        // requirement message carries its own guidance instead.
        var resource = executable.Resource;
        executable.WithRequiredCommand("wsl.exe", context => ValidateRequirementsAsync(resource, distribution, context));

        return executable;
    }

    /// <summary>
    /// Adds a requirement that must hold inside the WSL distribution before a resource created by
    /// <see cref="AddWslExecutable"/> starts.
    /// </summary>
    /// <param name="builder">The WSL executable resource builder.</param>
    /// <param name="script">A POSIX <c>sh</c> script that exits with status 0 when the requirement is met. It should not write output.</param>
    /// <param name="failureMessage">The message to report when the requirement isn't met, including how to fix it.</param>
    /// <returns>A reference to the <see cref="IResourceBuilder{T}"/>.</returns>
    /// <exception cref="InvalidOperationException">The resource was not created by <see cref="AddWslExecutable"/>.</exception>
    [AspireExportIgnore(Reason = "WSLg playground helper; not intended for ATS export.")]
    public static IResourceBuilder<ExecutableResource> WithWslRequirement(this IResourceBuilder<ExecutableResource> builder, string script, string failureMessage)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureMessage);

        // AddWslExecutable always adds the command requirement, so its absence means this isn't a WSL resource and
        // nothing would run the check.
        if (!builder.Resource.Annotations.OfType<WslRequirementAnnotation>().Any())
        {
            throw new InvalidOperationException($"Resource '{builder.Resource.Name}' was not created with {nameof(AddWslExecutable)}.");
        }

        return builder.WithAnnotation(new WslRequirementAnnotation(script, [], failureMessage));
    }

    private static async Task<RequiredCommandValidationResult> ValidateRequirementsAsync(
        ExecutableResource resource,
        IResourceBuilder<ParameterResource>? distribution,
        RequiredCommandValidationContext context)
    {
        var distributionName = await GetDistributionAsync(distribution, context.CancellationToken).ConfigureAwait(false);
        var distributionLabel = distributionName is null ? "Default WSL distribution" : $"WSL distribution '{distributionName}'";

        foreach (var requirement in resource.Annotations.OfType<WslRequirementAnnotation>())
        {
            var (exitCode, output) = await RunRequirementScriptAsync(context.ResolvedPath, distributionName, requirement, context.CancellationToken).ConfigureAwait(false);
            if (exitCode == 0)
            {
                continue;
            }

            // Requirement scripts are silent, so any output comes from wsl.exe itself and explains why the script
            // couldn't run, for example:
            //   There is no distribution with the supplied name.
            //   Error code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND
            return context.Failure(string.IsNullOrEmpty(output)
                ? $"{distributionLabel}: {requirement.FailureMessage}"
                : $"{distributionLabel} couldn't run the requirement check: {output}");
        }

        return context.Success();
    }

    private static async Task<(int ExitCode, string Output)> RunRequirementScriptAsync(
        string wslPath,
        string? distributionName,
        WslRequirementAnnotation requirement,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(wslPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.Environment["WSL_UTF8"] = "1";

        if (distributionName is not null)
        {
            startInfo.ArgumentList.Add("--distribution");
            startInfo.ArgumentList.Add(distributionName);
        }

        // sh -c '<script>' sh <args...> sets $0 to "sh" and the requirement arguments to $1, $2, ...
        startInfo.ArgumentList.Add("--exec");
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(requirement.Script);
        startInfo.ArgumentList.Add("sh");
        foreach (var argument in requirement.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(s_requirementCheckTimeout);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start wsl.exe.");
        try
        {
            // Read both streams concurrently so a full pipe buffer can't block the process.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            var output = string.Join(' ', $"{await stdoutTask.ConfigureAwait(false)}\n{await stderrTask.ConfigureAwait(false)}"
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return (process.ExitCode, output);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            return (-1, $"wsl.exe didn't complete the requirement check within {s_requirementCheckTimeout.TotalSeconds} seconds.");
        }
    }

    private static async Task<string?> GetDistributionAsync(IResourceBuilder<ParameterResource>? distribution, CancellationToken cancellationToken)
    {
        if (distribution is null)
        {
            return null;
        }

        var value = await distribution.Resource.GetValueAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private sealed class WslRequirementAnnotation(string script, string[] arguments, string failureMessage) : IResourceAnnotation
    {
        public string Script { get; } = script;
        public string[] Arguments { get; } = arguments;
        public string FailureMessage { get; } = failureMessage;
    }
}
