#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs
#:include Lib/Processes.cs

using System.CommandLine;
using System.Text;
using Aspire.PrDocsCheck;

var effectiveTargetArgument = new Argument<string>("effective_target") { Description = "Resolved aspire.dev branch, e.g. main or release/13.5." };
var docsWorkBranchArgument = new Argument<string>("docs_work_branch") { Description = "Unique branch to create for the documentation changes." };

var command = new RootCommand("Checks out the resolved aspire.dev target branch and restores trusted agent configuration.")
{
    effectiveTargetArgument,
    docsWorkBranchArgument,
};

command.SetAction(parseResult =>
{
    var docsWorkBranch = parseResult.GetRequiredValue(docsWorkBranchArgument);
    var workspace = Path.GetFullPath(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") is { Length: > 0 } configured ? configured : Environment.CurrentDirectory);
    var serverUrl = Environment.GetEnvironmentVariable("GITHUB_SERVER_URL") ?? "https://github.com";
    var repositoryUrl = Environment.GetEnvironmentVariable("ASPIRE_DEV_REPOSITORY_URL") ?? $"{serverUrl}/microsoft/aspire.dev.git";

    try
    {
        CheckoutTarget.PrepareWorkspace(
            workspace,
            parseResult.GetRequiredValue(effectiveTargetArgument),
            docsWorkBranch,
            repositoryUrl,
            path => CheckoutTarget.RestoreTrustedConfiguration(path, Environment.GetEnvironmentVariable("RUNNER_TEMP")));
        Text.WriteLine(Console.Out, $"Checked out   : {docsWorkBranch} ({CheckoutTarget.ShortHead(workspace)})");
        return 0;
    }
    catch (CheckoutException error)
    {
        Text.WriteLine(Console.Error, $"ERROR: {error.Message}");
        return 1;
    }
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();

internal sealed class CheckoutException(string message) : Exception(message);

/// <summary>
/// Checks out the resolved aspire.dev target before the documentation agent runs: creates a unique
/// work branch at the exact target tip, materializes the docs author's doc-writer skill, restores
/// trusted agent configuration, and keeps that runtime-only configuration out of Git patches.
/// </summary>
internal static class CheckoutTarget
{
    private static readonly string[] s_runtimePaths = [".agents", ".github", "AGENTS.md", ".mcp.json"];

    private static readonly string[] s_localExcludes =
    [
        "/.agents/",
        "/.github/",
        "/AGENTS.md",
        "/.mcp.json",
        "/.pr-docs-check/",
        "/_repos/",
    ];

    internal const string ExcludeMarker = "# gh-aw trusted runtime configuration";

    public static void PrepareWorkspace(
        string workspace,
        string effectiveTarget,
        string docsWorkBranch,
        string repositoryUrl,
        Action<string> restoreConfiguration)
    {
        if (Git(workspace, "rev-parse", "--is-inside-work-tree").ExitCode != 0)
        {
            throw new CheckoutException($"Workspace is not a Git work tree: {workspace}");
        }

        var remoteRef = EnsureRemoteRef(workspace, effectiveTarget, repositoryUrl);
        CheckOutWorkBranch(workspace, remoteRef, docsWorkBranch);
        ProtectRuntimeConfiguration(workspace);
        MaterializeDocWriter(workspace, remoteRef);
        restoreConfiguration(workspace);
        VerifyRuntimeConfigurationIsPatchClean(workspace);
    }

    /// <summary>Runs gh-aw's generated restore scripts for trusted agent configuration.</summary>
    public static void RestoreTrustedConfiguration(string workspace, string? runnerTemp)
    {
        if (string.IsNullOrEmpty(runnerTemp))
        {
            throw new CheckoutException("RUNNER_TEMP is required to restore trusted configuration.");
        }

        var actionsDir = Path.Combine(runnerTemp, "gh-aw", "actions");
        // These script names and environment variables mirror gh-aw's generated restore steps.
        // Reverify this contract whenever the pinned compiler changes.
        (string Script, Dictionary<string, string> Overrides)[] scripts =
        [
            (Path.Combine(actionsDir, "restore_base_github_folders.sh"), new()
            {
                ["GH_AW_AGENT_FOLDERS"] = ".agents .github",
                ["GH_AW_AGENT_FILES"] = "AGENTS.md",
            }),
            (Path.Combine(actionsDir, "restore_inline_sub_agents.sh"), new()
            {
                ["GH_AW_SUB_AGENT_DIR"] = ".github/agents",
                ["GH_AW_SUB_AGENT_EXT"] = ".agent.md",
            }),
            (Path.Combine(actionsDir, "restore_inline_skills.sh"), new()
            {
                ["GH_AW_SKILL_DIR"] = ".github/skills",
            }),
        ];

        foreach (var (script, overrides) in scripts)
        {
            if (!File.Exists(script))
            {
                throw new CheckoutException($"Trusted restore script is missing: {script}");
            }

            var result = Processes.Run("bash", [script], workingDirectory: workspace, environment: overrides);
            if (result.ExitCode != 0)
            {
                throw new CheckoutException(
                    $"Trusted restore script failed ({Path.GetFileName(script)}): {result.StandardError.Trim()}");
            }
        }
    }

    public static string ShortHead(string workspace) => GitOutput(workspace, "rev-parse", "--short=12", "HEAD");

    private static ProcessResult Git(string workspace, params string[] arguments)
        => Processes.Run("git", ["-C", workspace, .. arguments]);

    private static ProcessResult GitWithInput(string workspace, byte[] input, params string[] arguments)
        => Processes.Run("git", ["-C", workspace, .. arguments], standardInput: input);

    private static string GitOutput(string workspace, params string[] arguments)
    {
        var result = Git(workspace, arguments);
        if (result.ExitCode != 0)
        {
            var detail = result.StandardError.Trim();
            throw new CheckoutException(detail.Length > 0 ? detail : $"git {string.Join(' ', arguments)} failed");
        }

        return result.StandardOutputText.Trim();
    }

    private static bool VerifyRemoteRef(string workspace, string remoteRef)
        => Git(workspace, "rev-parse", "--verify", "--quiet", $"{remoteRef}^{{commit}}").ExitCode == 0;

    private static string EnsureRemoteRef(string workspace, string effectiveTarget, string repositoryUrl)
    {
        // The generated PR checkout can populate origin/* from the Aspire source repository.
        // Fetch the aspire.dev target into an isolated namespace so a source branch with the same
        // name cannot be mistaken for the docs target. gh-aw v0.85.4 later resolves the patch base
        // through origin/<base>, so overwrite that remote-tracking ref from the same explicit
        // aspire.dev fetch.
        var remoteRef = $"refs/remotes/gh-aw-target/{effectiveTarget}";
        var patchBaseRef = $"refs/remotes/origin/{effectiveTarget}";

        List<string> arguments =
        [
            "-c", "credential.helper=",
            "-c", "credential.helper=!gh auth git-credential",
            "fetch", "--no-tags",
        ];
        // Keep a shallow checkout shallow, but never shallowify a full clone.
        if (GitOutput(workspace, "rev-parse", "--is-shallow-repository") == "true")
        {
            arguments.Add("--depth=1");
        }

        arguments.AddRange(
        [
            repositoryUrl,
            $"+refs/heads/{effectiveTarget}:{remoteRef}",
            $"+refs/heads/{effectiveTarget}:{patchBaseRef}",
        ]);

        var fetch = Git(workspace, [.. arguments]);
        if (fetch.ExitCode != 0)
        {
            throw new CheckoutException(
                $"Resolved target branch '{effectiveTarget}' could not be fetched from microsoft/aspire.dev: {fetch.StandardError.Trim()}");
        }

        if (!VerifyRemoteRef(workspace, remoteRef))
        {
            throw new CheckoutException(
                $"Resolved target branch '{effectiveTarget}' is missing from the local checkout after fetch.");
        }

        if (!VerifyRemoteRef(workspace, patchBaseRef))
        {
            throw new CheckoutException(
                $"Resolved target branch '{effectiveTarget}' is missing from the patch base after fetch.");
        }

        var targetCommit = GitOutput(workspace, "rev-parse", $"{remoteRef}^{{commit}}");
        var patchBaseCommit = GitOutput(workspace, "rev-parse", $"{patchBaseRef}^{{commit}}");
        if (patchBaseCommit != targetCommit)
        {
            throw new CheckoutException(
                $"Resolved target branch '{effectiveTarget}' does not match its patch base after fetch.");
        }

        return remoteRef;
    }

    private static void CheckOutWorkBranch(string workspace, string remoteRef, string docsWorkBranch)
    {
        if (Git(workspace, "check-ref-format", "--branch", docsWorkBranch).ExitCode != 0)
        {
            throw new CheckoutException($"Invalid documentation work branch '{docsWorkBranch}'.");
        }

        var targetCommit = GitOutput(workspace, "rev-parse", $"{remoteRef}^{{commit}}");
        var checkout = Git(workspace, "checkout", "--force", "-B", docsWorkBranch, remoteRef);
        if (checkout.ExitCode != 0)
        {
            throw new CheckoutException(
                $"Could not create '{docsWorkBranch}' from '{remoteRef}': {checkout.StandardError.Trim()}");
        }

        var actualBranch = GitOutput(workspace, "branch", "--show-current");
        var actualCommit = GitOutput(workspace, "rev-parse", "HEAD^{commit}");
        if (actualBranch != docsWorkBranch || actualCommit != targetCommit)
        {
            throw new CheckoutException(
                $"Expected '{docsWorkBranch}' at {targetCommit}, got '{actualBranch}' at {actualCommit}.");
        }
    }

    private static void ProtectRuntimeConfiguration(string workspace)
    {
        var excludePath = GitOutput(workspace, "rev-parse", "--git-path", "info/exclude");
        if (!Path.IsPathRooted(excludePath))
        {
            excludePath = Path.Combine(workspace, excludePath);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(excludePath)!);

        var existing = File.Exists(excludePath) ? File.ReadAllText(excludePath, Encoding.UTF8) : "";
        if (!existing.Contains(ExcludeMarker, StringComparison.Ordinal))
        {
            var addition = new StringBuilder();
            if (existing.Length > 0 && !existing.EndsWith('\n'))
            {
                addition.Append('\n');
            }

            addition.Append(ExcludeMarker).Append('\n');
            foreach (var path in s_localExcludes)
            {
                addition.Append(path).Append('\n');
            }

            File.AppendAllText(excludePath, addition.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        // The trusted snapshot intentionally replaces tracked aspire.dev configuration while the
        // agent runs. Skip-worktree hides those runtime-only replacements, and the local excludes
        // cover trusted files that don't exist on the docs branch.
        var tracked = Git(workspace, ["ls-files", "-z", "--", .. s_runtimePaths]);
        if (tracked.ExitCode != 0)
        {
            var detail = tracked.StandardError.Trim();
            throw new CheckoutException(detail.Length > 0 ? detail : "Could not enumerate runtime configuration.");
        }

        if (tracked.StandardOutput.Length > 0)
        {
            var update = GitWithInput(workspace, tracked.StandardOutput, "update-index", "--skip-worktree", "-z", "--stdin");
            if (update.ExitCode != 0)
            {
                var detail = update.StandardError.Trim();
                throw new CheckoutException(detail.Length > 0 ? detail : "Could not protect runtime configuration.");
            }
        }
    }

    private static void VerifyRuntimeConfigurationIsPatchClean(string workspace)
    {
        var status = Git(workspace, ["status", "--porcelain=v1", "--untracked-files=all", "--", .. s_runtimePaths, ".pr-docs-check", "_repos"]);
        if (status.ExitCode != 0)
        {
            var detail = status.StandardError.Trim();
            throw new CheckoutException(detail.Length > 0 ? detail : "Could not verify runtime configuration status.");
        }

        if (status.StandardOutput.Length > 0)
        {
            throw new CheckoutException(
                $"Trusted runtime configuration is visible to Git and could leak into the documentation patch:\n{status.StandardOutputText.Trim()}");
        }
    }

    internal static void MaterializeDocWriter(string workspace, string remoteRef)
    {
        // Read the selected docs commit, not the working tree: trusted Aspire runtime restoration
        // replaces .agents and .github, including the docs author's skill.
        var source = ((string[])[".agents/skills/doc-writer", ".github/skills/doc-writer"])
            .FirstOrDefault(candidate => Git(workspace, "cat-file", "-e", $"{remoteRef}:{candidate}/SKILL.md").ExitCode == 0)
            ?? throw new CheckoutException(
                $"Required doc-writer/SKILL.md is missing from '{remoteRef}' under both .agents/skills and .github/skills.");

        // ls-tree emits repo-relative names such as ".../SKILL.md\0.../references/x.md\0";
        // NUL separation preserves spaces and newlines in filenames.
        var paths = GitOutput(workspace, "ls-tree", "-r", "-z", "--name-only", remoteRef, "--", source);
        foreach (var path in paths.Split('\0'))
        {
            if (path.Length == 0)
            {
                continue;
            }

            var relativePath = path[(source.Length + 1)..];
            var destination = Path.Combine([workspace, ".pr-docs-check", "doc-writer", .. relativePath.Split('/')]);
            var contents = Git(workspace, "show", $"{remoteRef}:{path}");
            if (contents.ExitCode != 0)
            {
                throw new CheckoutException(
                    $"Could not read documentation skill '{path}': {contents.StandardError.Trim()}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, contents.StandardOutput);
        }
    }
}
