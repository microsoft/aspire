// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.JavaScript.Internal.Workspace;

namespace Aspire.Hosting.JavaScript.Tests.Internal;

public class WorkspacePatternExpanderTests
{
    [Fact]
    public void TrailingStarResolvesOnlyChildDirsWithPackageJson()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/web");
        root.CreatePackage("packages/api");
        // A child directory without a package.json must not be treated as a member.
        root.CreateDir("packages/docs");
        root.CreateFile("packages/docs/README.md");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/*"]);

        Assert.Equal(["packages/api", "packages/web"], members);
    }

    [Fact]
    public void TrailingStarResultsAreSortedOrdinally()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/zeta");
        root.CreatePackage("packages/Alpha");
        root.CreatePackage("packages/beta");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/*"]);

        // Ordinal ordering: uppercase letters sort before lowercase.
        Assert.Equal(["packages/Alpha", "packages/beta", "packages/zeta"], members);
    }

    [Fact]
    public void TrailingStarSkipsDotDirectories()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/web");
        // Hidden tooling directories (e.g. .turbo) carry a package.json but are not members.
        root.CreatePackage("packages/.cache");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/*"]);

        Assert.Equal(["packages/web"], members);
    }

    [Fact]
    public void LiteralPathWithPackageJsonIncluded()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/web"]);

        Assert.Equal(["apps/web"], members);
    }

    [Fact]
    public void LiteralPathWithoutPackageJsonExcluded()
    {
        using var root = new TempWorkspace();
        root.CreateDir("apps/web");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/web"]);

        Assert.Empty(members);
    }

    [Fact]
    public void MissingParentDirectoryYieldsNoMembers()
    {
        using var root = new TempWorkspace();

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/*"]);

        Assert.Empty(members);
    }

    [Fact]
    public void NegatedAndEmptyPatternsAreSkipped()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/web");

        var members = WorkspacePatternExpander.Expand(root.Path, ["!apps/legacy", "", "  ", "packages/*"]);

        Assert.Equal(["packages/web"], members);
    }

    [Fact]
    public void RecursiveStarResolvesMembersAtAnyDepth()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");
        root.CreatePackage("apps/consumer");
        // pnpm "apps/**" matches packages nested at any depth, not just direct children.
        root.CreatePackage("apps/group/inner");
        // A parent directory without its own package.json is just a grouping folder, not a member.
        root.CreateDir("apps/group");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/**"]);

        Assert.Equal(["apps/consumer", "apps/group/inner", "apps/web"], members);
    }

    [Fact]
    public void RecursiveStarSkipsNodeModules()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/database");
        // Installed dependencies carry package.json files but are never workspace members.
        // Walking node_modules would also be pathologically slow on a real repo.
        root.CreatePackage("packages/database/node_modules/left-pad");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/**"]);

        Assert.Equal(["packages/database"], members);
    }

    [Fact]
    public void RecursiveStarSkipsDotDirectories()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");
        // Hidden tooling directories (e.g. .turbo, .cache) carry a package.json but are not members.
        root.CreatePackage("apps/.cache");
        root.CreatePackage("apps/web/.tmp/scratch");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/**"]);

        Assert.Equal(["apps/web"], members);
    }

    [Fact]
    public void NegatedRecursivePatternExcludesMatches()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");
        root.CreatePackage("apps/consumer");
        // "!**/test/**" excludes any member whose path contains a "test" segment.
        root.CreatePackage("apps/web/test");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/**", "!**/test/**"]);

        Assert.Equal(["apps/consumer", "apps/web"], members);
    }

    [Fact]
    public void NonTrailingStarMatchesWithinSegment()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/auth-svc");
        root.CreatePackage("apps/api-svc");
        root.CreatePackage("apps/web");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/*-svc"]);

        Assert.Equal(["apps/api-svc", "apps/auth-svc"], members);
    }

    [Fact]
    public void RealWorldPnpmCombinationResolvesAppsAndPackagesExcludingTests()
    {
        // Mirrors a real pnpm-workspace.yaml:
        //   packages:
        //     - apps/**
        //     - packages/**
        //     - "!**/test/**"
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");
        root.CreatePackage("apps/consumer");
        root.CreatePackage("packages/database");
        root.CreatePackage("apps/web/test");
        root.CreatePackage("packages/database/node_modules/dep");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/**", "packages/**", "!**/test/**"]);

        Assert.Equal(["apps/consumer", "apps/web", "packages/database"], members);
    }

    [Fact]
    public void DuplicatePatternsResolveToDistinctSortedSet()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");

        var members = WorkspacePatternExpander.Expand(root.Path, ["apps/web", "./apps/web", "apps/web/"]);

        Assert.Equal(["apps/web"], members);
    }

    [Fact]
    public void RecursiveStarDoesNotFollowDirectoryLinkToAncestor()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/shared");
        // packages/shared-link -> .. forms a cycle; following it would recurse until the OS
        // fails path resolution (ELOOP / path too long) and break discovery for the AppHost.
        root.CreateDirectoryLinkOrSkip("packages/shared-link", "..");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/**"]);

        Assert.Equal(["packages/shared"], members);
    }

    [Fact]
    public void TrailingStarDoesNotTreatDirectoryLinkAsMember()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/web");
        root.CreatePackage("external/lib");
        root.CreateDirectoryLinkOrSkip("packages/lib-link", "../external/lib");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/*"]);

        Assert.Equal(["packages/web"], members);
    }

    [Fact]
    public void BraceExpansionResolvesMemberAlternatives()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/api");
        root.CreatePackage("packages/shared");
        root.CreatePackage("packages/other");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/{api,shared}"]);

        Assert.Equal(["packages/api", "packages/shared"], members);
    }

    [Fact]
    public void BraceExpansionResolvesPrefixAlternativesWithWildcard()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");
        root.CreatePackage("packages/shared");
        root.CreatePackage("tools/cli");

        var members = WorkspacePatternExpander.Expand(root.Path, ["{apps,packages}/*"]);

        Assert.Equal(["apps/web", "packages/shared"], members);
    }

    [Fact]
    public void BraceExpansionResolvesNestedAndMultipleBraceGroups()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("apps/web");
        root.CreatePackage("apps/api");
        root.CreatePackage("packages/web");
        root.CreatePackage("packages/api");
        root.CreatePackage("packages/libs/ui");
        root.CreatePackage("packages/other");

        var cartesian = WorkspacePatternExpander.Expand(root.Path, ["{apps,packages}/{web,api}"]);
        Assert.Equal(["apps/api", "apps/web", "packages/api", "packages/web"], cartesian);

        var nested = WorkspacePatternExpander.Expand(root.Path, ["packages/{web,libs/*}"]);
        Assert.Equal(["packages/libs/ui", "packages/web"], nested);

        var deeplyNested = WorkspacePatternExpander.Expand(root.Path, ["{apps/{web,api},packages/libs/*}"]);
        Assert.Equal(["apps/api", "apps/web", "packages/libs/ui"], deeplyNested);
    }

    [Fact]
    public void BraceExpansionSupportsNegatedPatterns()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/api");
        root.CreatePackage("packages/test");
        root.CreatePackage("packages/fixtures");

        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/*", "!packages/{test,fixtures}"]);

        Assert.Equal(["packages/api"], members);
    }

    [Fact]
    public void BraceExpansionLeavesMalformedAndSingleElementBracesLiteral()
    {
        using var root = new TempWorkspace();
        root.CreatePackage("packages/api");

        // Unclosed brace and single-element brace (no comma) do not throw and are not expanded.
        var members = WorkspacePatternExpander.Expand(root.Path, ["packages/{unclosed,a", "packages/{api}"]);

        Assert.Empty(members);
    }

    private sealed class TempWorkspace : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("aspire-ws-expander-");

        public string Path => _dir.FullName;

        public void CreateDir(string relative) =>
            Directory.CreateDirectory(System.IO.Path.Combine(_dir.FullName, relative.Replace('/', System.IO.Path.DirectorySeparatorChar)));

        public void CreateFile(string relative)
        {
            var full = System.IO.Path.Combine(_dir.FullName, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, string.Empty);
        }

        public void CreatePackage(string relativeDir) =>
            CreateFile($"{relativeDir}/package.json");

        public void CreateDirectoryLinkOrSkip(string relativeLink, string relativeTarget)
        {
            var linkPath = System.IO.Path.Combine(_dir.FullName, relativeLink.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(linkPath)!);
            try
            {
                Directory.CreateSymbolicLink(linkPath, relativeTarget.Replace('/', System.IO.Path.DirectorySeparatorChar));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Creating symlinks on Windows requires Developer Mode or elevation.
                Assert.Skip($"Cannot create directory symlinks in this environment: {ex.Message}");
            }
        }

        // Directory.Delete removes links without following them, so a cyclic link is safe here.
        public void Dispose() => _dir.Delete(recursive: true);
    }
}
