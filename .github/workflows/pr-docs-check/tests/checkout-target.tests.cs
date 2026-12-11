#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:package xunit.v3
#:ref ../checkout-target.cs
#:include TestSupport.cs

using Xunit;

namespace PrDocsCheck.Tests;

/// <summary>
/// Tests for the pr-docs-check <c>checkout-target</c> command, which checks out the resolved
/// aspire.dev target branch, materializes the docs author's doc-writer skill, and keeps trusted
/// runtime configuration out of the documentation patch. Each test builds a local bare
/// "aspire.dev" remote with a <c>main</c> and a <c>release/13.5</c> branch.
/// </summary>
public sealed class CheckoutTargetTests : IDisposable
{
    private const string DefaultTarget = "release/13.5";
    private const string DefaultWorkBranch = "docs/pr-123-456-1";

    private readonly TempDirectory _workspace = new();
    private readonly string _remote;
    private readonly string _seed;

    public CheckoutTargetTests()
    {
        _remote = Path.Combine(_workspace.Path, "aspire.dev.git");
        _seed = Path.Combine(_workspace.Path, "seed");

        Git.Run(_workspace.Path, "init", "--bare", "--initial-branch=main", _remote);
        Git.Run(_workspace.Path, "init", "--initial-branch=main", _seed);
        Git.Run(_seed, "config", "user.name", "Checkout Target Tests");
        Git.Run(_seed, "config", "user.email", "checkout-target@example.test");

        Write(_seed, ".agents/source.md", "main agent\n");
        Write(_seed, ".agents/skills/doc-writer/SKILL.md", "main documentation skill\n");
        Write(_seed, ".github/workflow.yml", "main workflow\n");
        Write(_seed, ".mcp.json", "{\"source\":\"main\"}\n");
        Write(_seed, "src/content/docs/page.md", "main docs\n");
        Git.Run(_seed, "add", "-A");
        Git.Run(_seed, "commit", "-m", "Create main");
        Git.Run(_seed, "remote", "add", "origin", RemoteUrl);
        Git.Run(_seed, "push", "-u", "origin", "main");

        Git.Run(_seed, "checkout", "-b", DefaultTarget);
        Write(_seed, ".agents/source.md", "release agent\n");
        Write(_seed, ".agents/skills/doc-writer/SKILL.md", "release documentation skill\n");
        Write(_seed, ".agents/skills/doc-writer/references/terminal-recordings.md", "release terminal recording guidance\n");
        Write(_seed, "src/content/docs/page.md", "release docs\n");
        Git.Run(_seed, "add", "-A");
        Git.Run(_seed, "commit", "-m", "Create release branch");
        Git.Run(_seed, "push", "-u", "origin", DefaultTarget);
    }

    private string RemoteUrl => new Uri(_remote).AbsoluteUri;

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void FetchesMissingTargetInShallowCloneAndKeepsRuntimeClean()
    {
        var workspace = Clone("shallow", "--depth=1", "--single-branch", "--branch", "main");
        Write(workspace, ".pr-docs-check/target.json", "{}\n");
        Write(workspace, "_repos/aspire/helper.py", "# helper\n");

        Prepare(workspace);

        Assert.Equal(DefaultWorkBranch, Git.Run(workspace, "branch", "--show-current"));
        Assert.Equal(
            Git.Run(workspace, "rev-parse", "refs/remotes/gh-aw-target/release/13.5"),
            Git.Run(workspace, "rev-parse", "HEAD"));
        Assert.Equal("true", Git.Run(workspace, "rev-parse", "--is-shallow-repository"));
        Assert.False(File.Exists(Path.Combine(workspace, ".mcp.json")));
        Assert.Equal("trusted agent\n", Read(workspace, ".agents/trusted.md"));
        Assert.Equal("", Git.Run(workspace, "status", "--porcelain"));
        Assert.Equal("release documentation skill\n", Read(workspace, ".pr-docs-check/doc-writer/SKILL.md"));
        Assert.Equal(
            "release terminal recording guidance\n",
            Read(workspace, ".pr-docs-check/doc-writer/references/terminal-recordings.md"));

        Write(workspace, "src/content/docs/page.md", "updated docs\n");
        Git.Run(workspace, "add", "-A");
        Assert.Equal("src/content/docs/page.md", Git.Run(workspace, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public void FetchPreservesFullCloneHistory()
    {
        var workspace = Clone("full-single-branch", "--single-branch", "--branch", "main");
        Assert.Throws<InvalidOperationException>(() => Git.Run(workspace, "rev-parse", "--verify", "origin/release/13.5"));

        Prepare(workspace);

        Assert.Equal("false", Git.Run(workspace, "rev-parse", "--is-shallow-repository"));
        Assert.Equal("2", Git.Run(workspace, "rev-list", "--count", "HEAD"));
    }

    [Fact]
    public void IgnoresCollidingOriginRefFromSourceRepository()
    {
        // The generated PR checkout can populate origin/* from microsoft/aspire; a source branch
        // with the docs target's name must not be mistaken for the docs target.
        var workspace = Clone("existing");
        var sourceCommit = Git.Run(workspace, "rev-parse", "origin/main");
        var targetCommit = Git.Run(_seed, "rev-parse", DefaultTarget);
        Git.Run(workspace, "update-ref", "refs/remotes/origin/release/13.5", sourceCommit);

        Prepare(workspace);

        Assert.Equal(targetCommit, Git.Run(workspace, "rev-parse", "HEAD"));
        Assert.Equal(targetCommit, Git.Run(workspace, "rev-parse", "refs/remotes/gh-aw-target/release/13.5"));
        Assert.Equal(targetCommit, Git.Run(workspace, "rev-parse", "refs/remotes/origin/release/13.5"));
    }

    [Fact]
    public void MissingTargetReportsClearError()
    {
        var workspace = Clone("missing", "--depth=1", "--single-branch", "--branch", "main");

        var error = Assert.Throws<CheckoutException>(() => Prepare(workspace, effectiveTarget: "release/99.9"));

        Assert.StartsWith(
            "Resolved target branch 'release/99.9' could not be fetched from microsoft/aspire.dev: ",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MaterializesMainSkillFromGitNotOverlaidWorkingTree()
    {
        var workspace = Clone("main-skill", "--branch", "main");
        RestoreTrustedConfiguration(workspace);

        CheckoutTarget.MaterializeDocWriter(workspace, "origin/main");

        Assert.Equal("main documentation skill\n", Read(workspace, ".pr-docs-check/doc-writer/SKILL.md"));
        Assert.Equal("trusted agent\n", Read(workspace, ".agents/trusted.md"));
    }

    [Fact]
    public void MaterializesLegacySkillLocation()
    {
        Directory.CreateDirectory(Path.Combine(_seed, ".github", "skills"));
        Git.Run(_seed, "mv", ".agents/skills/doc-writer", ".github/skills/doc-writer");
        Git.Run(_seed, "commit", "-m", "Use legacy skill location");
        Git.Run(_seed, "push", "origin", DefaultTarget);
        var workspace = Clone("legacy-skill");

        Prepare(workspace);

        Assert.Equal("release documentation skill\n", Read(workspace, ".pr-docs-check/doc-writer/SKILL.md"));
        Assert.Equal(
            "release terminal recording guidance\n",
            Read(workspace, ".pr-docs-check/doc-writer/references/terminal-recordings.md"));
        Assert.Equal("", Git.Run(workspace, "status", "--porcelain"));
    }

    [Fact]
    public void PrefersCurrentSkillWhenBothLocationsExist()
    {
        Write(_seed, ".github/skills/doc-writer/SKILL.md", "outdated legacy skill\n");
        Git.Run(_seed, "add", ".github/skills");
        Git.Run(_seed, "commit", "-m", "Add legacy skill");
        Git.Run(_seed, "push", "origin", DefaultTarget);
        var workspace = Clone("both-skills");

        Prepare(workspace);

        Assert.Equal("release documentation skill\n", Read(workspace, ".pr-docs-check/doc-writer/SKILL.md"));
    }

    [Fact]
    public void MissingSkillReportsClearError()
    {
        Git.Run(_seed, "rm", "-r", ".agents/skills/doc-writer");
        Git.Run(_seed, "commit", "-m", "Remove documentation skill");
        Git.Run(_seed, "push", "origin", DefaultTarget);
        var workspace = Clone("missing-skill");

        var error = Assert.Throws<CheckoutException>(() => Prepare(workspace));

        Assert.Equal(
            "Required doc-writer/SKILL.md is missing from 'refs/remotes/gh-aw-target/release/13.5' under both .agents/skills and .github/skills.",
            error.Message);
    }

    [Fact]
    public void RestoreUsesGeneratedGhAwScriptContract()
    {
        // Windows resolves `bash` to WSL's System32\bash.exe ahead of PATH, which cannot open the
        // Windows script paths. The workflow only runs this on Linux runners.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Process.Start resolves bash to WSL on Windows.");

        // Each stub records its name and the gh-aw contract variables into calls.log, relative to
        // its working directory, so the log also proves the scripts run inside the workspace.
        var workspace = Directory.CreateDirectory(Path.Combine(_workspace.Path, "restore-workspace")).FullName;
        var runnerTemp = Path.Combine(_workspace.Path, "runner-temp");
        string[] scriptNames = ["restore_base_github_folders.sh", "restore_inline_sub_agents.sh", "restore_inline_skills.sh"];
        foreach (var scriptName in scriptNames)
        {
            Write(
                runnerTemp,
                $"gh-aw/actions/{scriptName}",
                $"printf '%s|%s|%s|%s|%s|%s\\n' '{scriptName}' \"${{GH_AW_AGENT_FOLDERS-}}\" \"${{GH_AW_AGENT_FILES-}}\" "
                    + "\"${GH_AW_SUB_AGENT_DIR-}\" \"${GH_AW_SUB_AGENT_EXT-}\" \"${GH_AW_SKILL_DIR-}\" >> calls.log\n");
        }

        CheckoutTarget.RestoreTrustedConfiguration(workspace, runnerTemp);

        Assert.Equal(
            "restore_base_github_folders.sh|.agents .github|AGENTS.md|||\n"
                + "restore_inline_sub_agents.sh|||.github/agents|.agent.md|\n"
                + "restore_inline_skills.sh|||||.github/skills\n",
            File.ReadAllText(Path.Combine(workspace, "calls.log")));
    }

    private string Clone(string name, params string[] arguments)
    {
        var workspace = Path.Combine(_workspace.Path, name);
        Git.Run(_workspace.Path, ["clone", .. arguments, RemoteUrl, workspace]);
        return workspace;
    }

    private void Prepare(string workspace, string effectiveTarget = DefaultTarget, string docsWorkBranch = DefaultWorkBranch)
        => CheckoutTarget.PrepareWorkspace(workspace, effectiveTarget, docsWorkBranch, RemoteUrl, RestoreTrustedConfiguration);

    /// <summary>Stands in for gh-aw's restore scripts by replacing runtime configuration with trusted files.</summary>
    private static void RestoreTrustedConfiguration(string workspace)
    {
        foreach (var directory in (string[])[".agents", ".github"])
        {
            var path = Path.Combine(workspace, directory);
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }

        File.Delete(Path.Combine(workspace, ".mcp.json"));
        Write(workspace, ".agents/trusted.md", "trusted agent\n");
        Write(workspace, ".github/agents/trusted.agent.md", "trusted inline agent\n");
        Write(workspace, ".github/skills/trusted/SKILL.md", "trusted inline skill\n");
        Write(workspace, "AGENTS.md", "trusted instructions\n");
    }

    private static void Write(string root, string relativePath, string content)
    {
        var path = Path.Combine([root, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Read(string root, string relativePath) => File.ReadAllText(Path.Combine([root, .. relativePath.Split('/')]));
}
