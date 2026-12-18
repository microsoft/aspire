// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;
using Aspire.TestUtilities;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Infrastructure.Tests;

public sealed class AnalyzeCiFailureCheckoutTests(ITestOutputHelper output)
{
    [Fact]
    [RequiresTools(["bash", "git"])]
    public async Task PublicationEntryPointIsAvailableInTheConfiguredSparseCheckout()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(await File.ReadAllTextAsync(Path.Combine(RepoRoot.Path, ".github/workflows/analyze-ci-failure.lock.yml"))));
        var root = Assert.IsType<YamlMappingNode>(Assert.Single(yaml.Documents).RootNode);
        var jobs = Assert.IsType<YamlMappingNode>(root.Children[new YamlScalarNode("jobs")]);
        var job = Assert.IsType<YamlMappingNode>(jobs.Children[new YamlScalarNode("publish_data")]);
        var steps = Assert.IsType<YamlSequenceNode>(job.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToArray();
        var publication = Assert.Single(steps, step => step.Children.TryGetValue(new YamlScalarNode("id"), out var id) && id.ToString() == "publish");
        // Discover the entry point from `bash .github/workflows/name.sh \`
        // so this fixture follows the production job rather than a copied path.
        var entryPoint = Regex.Match(
            publication.Children[new YamlScalarNode("run")].ToString(),
            @"(?m)^\s*bash\s+(\.github/workflows/[\w.-]+\.sh)(?:\s|$)").Groups[1].Value;
        Assert.NotEmpty(entryPoint);
        var checkout = Assert.Single(steps, step =>
            step.Children.TryGetValue(new YamlScalarNode("uses"), out var action) &&
            action.ToString().StartsWith("actions/checkout@", StringComparison.Ordinal));
        var settings = Assert.IsType<YamlMappingNode>(checkout.Children[new YamlScalarNode("with")]);
        var patterns = settings.Children[new YamlScalarNode("sparse-checkout")].ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mode = bool.Parse(settings.Children[new YamlScalarNode("sparse-checkout-cone-mode")].ToString()) ? "--cone" : "--no-cone";
        using var workspace = TemporaryWorkspace.Create(output);
        var seed = Directory.CreateDirectory(Path.Combine(workspace.Path, "seed")).FullName;
        var seededEntryPoint = Path.Combine(seed, entryPoint);
        Directory.CreateDirectory(Path.GetDirectoryName(seededEntryPoint)!);
        File.Copy(Path.Combine(RepoRoot.Path, entryPoint), seededEntryPoint);
        var sparse = Path.Combine(workspace.Path, "checkout");
        foreach (var arguments in new string[][]
        {
            ["--no-pager", "-C", seed, "init"],
            ["--no-pager", "-C", seed, "add", "--", entryPoint],
            ["--no-pager", "-C", seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "-m", "Seed publication checkout fixture"],
            ["--no-pager", "clone", "--no-checkout", seed, sparse],
            ["--no-pager", "-C", sparse, "sparse-checkout", "init", mode],
            ["--no-pager", "-C", sparse, "sparse-checkout", "set", mode, .. patterns],
            ["--no-pager", "-C", sparse, "checkout"],
        })
        {
            var setup = await TestProcessRunner.RunAsync(output, "git", arguments, workspace.Path);
            Assert.True(setup.ExitCode == 0, setup.Output);
        }

        var syntax = await TestProcessRunner.RunAsync(output, "bash", ["-n", entryPoint], sparse);

        Assert.True(syntax.ExitCode == 0, syntax.Output);
    }
}
